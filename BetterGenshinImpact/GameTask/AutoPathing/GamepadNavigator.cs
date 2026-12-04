using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Input.Backends.Gamepad;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

public enum GamepadMoveOutcome
{
    Arrived,
    Interacted,
    Failed
}

/// <summary>
/// 直角折线寻路：
/// 1. 轻推直走摆正角色朝向；
/// 2. 识别三角标朝向 θ；
/// 3. 以 θ 为一条直角边，把目标 T 投影到该边得到直角顶点 P；
/// 4. C → P 直走；
/// 5. P 点左摇杆横移完成 90° 视角转向，再用右摇杆归正；
/// 6. P → T 直走。
/// </summary>
public static class GamepadNavigator
{
    public static async Task<GamepadMoveOutcome> MoveToAsync(
        Waypoint target,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct,
        int timeoutSeconds = 240,
        Func<ImageRegion, bool>? stopCondition = null)
    {
        var map = MapManager.GetMap(mapName, mapMatchMethod);
        var gamepad = InputHub.Backend as GamepadInputBackend;
        if (gamepad is null)
        {
            throw new Exception("手柄模式：未找到手柄输入后端");
        }

        var startTime = DateTime.UtcNow;
        var leftStickHeld = false;

        try
        {
            // 1. 轻推一小段，摆正角色朝向
            await NudgeForwardAsync(gamepad, ct);

            // 2. 识别当前位置与三角标朝向
            Point2f position;
            using (var screen = TaskControl.CaptureToRectArea())
            {
                position = Navigation.GetPosition(screen, mapName, mapMatchMethod);
                if (position == default)
                {
                    position = Navigation.GetPositionStable(screen, mapName, mapMatchMethod);
                }
            }

            if (position == default)
            {
                throw new Exception("手柄模式：当前位置识别失败");
            }

            var currentGame = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
            if (currentGame is null)
            {
                throw new Exception("手柄模式：当前位置转换失败");
            }

            var targetImage = map.ConvertGenshinMapCoordinatesToImageCoordinates(
                new Point2f((float)target.X, (float)target.Y));
            var currentImage = position;

            float arrowAngle;
            using (var screen = TaskControl.CaptureToRectArea())
            {
                arrowAngle = CameraOrientation.ComputeByMinimapArrow(screen.SrcMat);
                if (arrowAngle < 0)
                {
                    arrowAngle = CameraOrientation.Compute(screen.SrcMat);
                }
            }

            if (arrowAngle < 0)
            {
                throw new Exception("手柄模式：三角标朝向识别失败");
            }

            var rad = arrowAngle * Math.PI / 180.0;
            var ux = Math.Cos(rad);
            var uy = Math.Sin(rad);

            // 3. 计算直角顶点 P：T 在 θ 方向上的投影
            var dx = targetImage.X - currentImage.X;
            var dy = targetImage.Y - currentImage.Y;
            var cpLength = dx * ux + dy * uy;
            var pImage = new Point2f(
                (float)(currentImage.X + cpLength * ux),
                (float)(currentImage.Y + cpLength * uy));

            Logger.LogInformation(
                "手柄移动：C=({CX:F1},{CY:F1}) T=({TX:F1},{TY:F1}) θ={Angle:F1}° P=({PX:F1},{PY:F1}) CP={CP:F1}",
                currentGame.Value.X, currentGame.Value.Y, target.X, target.Y,
                arrowAngle, pImage.X, pImage.Y, cpLength);

            // 4. C → P
            var pGame = currentGame.Value;
            if (cpLength > 2)
            {
                var convertedP = map.ConvertImageCoordinatesToGenshinMapCoordinates(pImage);
                if (convertedP is not null)
                {
                    pGame = convertedP.Value;
                    var walk = await WalkForwardAsync(
                        gamepad, currentGame.Value, pGame, mapName, mapMatchMethod, ct, startTime, timeoutSeconds,
                        stopCondition);
                    if (walk != GamepadMoveOutcome.Failed)
                    {
                        return walk;
                    }
                }
            }

            // 5. P 点：判断目标在左/右，横移完成 90° 视角转向
            var cross = ux * (targetImage.Y - pImage.Y) - uy * (targetImage.X - pImage.X);
            var strafeDir = cross > 0 ? 1.0 : -1.0; // 左/右
            Logger.LogInformation("手柄移动：P 点横移 90°，方向 {Dir}", strafeDir > 0 ? "左" : "右");

            gamepad.HoldLeftStick(strafeDir * 0.45, 0);
            await TaskControl.Delay(250, ct);
            gamepad.ReleaseLeftStick();

            // 6. 右摇杆归正到 P → T 方向
            var ptBearing = NormalizeAngle(
                Math.Atan2(targetImage.Y - pImage.Y, targetImage.X - pImage.X) * 180.0 / Math.PI);
            using (var screen = TaskControl.CaptureToRectArea())
            {
                var heading = CameraOrientation.Compute(screen.SrcMat);
                var delta = NormalizeAngle(ptBearing - heading);
                Logger.LogInformation(
                    "手柄移动：P 点归正 当前 {Heading:F1}° 目标 {Bearing:F1}° 偏差 {Delta:F1}°",
                    heading, ptBearing, delta);
                if (Math.Abs(delta) > 1)
                {
                    gamepad.TurnByAngle(delta);
                }
            }

            // 7. P → T
            var finalGame = map.ConvertImageCoordinatesToGenshinMapCoordinates(targetImage);
            if (finalGame is null)
            {
                throw new Exception("手柄模式：目标点转换失败");
            }

            return await WalkForwardAsync(
                gamepad, pGame, finalGame.Value, mapName, mapMatchMethod, ct, startTime, timeoutSeconds,
                stopCondition);
        }
        finally
        {
            ReleaseMove(gamepad, ref leftStickHeld);
        }
    }

    /// <summary>
    /// 轻推 300ms，让角色朝向与视角范围摆正。
    /// </summary>
    private static async Task NudgeForwardAsync(GamepadInputBackend gamepad, CancellationToken ct)
    {
        gamepad.HoldLeftStick(0, 0.45);
        await TaskControl.Delay(300, ct);
        gamepad.ReleaseLeftStick();
        await TaskControl.Delay(150, ct);
    }

    /// <summary>
    /// 左摇杆直走，直到距离目标小于 3 游戏单位。
    /// </summary>
    private static async Task<GamepadMoveOutcome> WalkForwardAsync(
        GamepadInputBackend gamepad,
        Point2f startGame,
        Point2f targetGame,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct,
        DateTime startTime,
        int timeoutSeconds,
        Func<ImageRegion, bool>? stopCondition)
    {
        var map = MapManager.GetMap(mapName, mapMatchMethod);
        gamepad.HoldLeftStick(0, 1.0);
        var leftStickHeld = true;
        var minDistance = double.MaxValue;
        var lastRecord = DateTime.UtcNow;
        var prevPositions = new List<Point2f>();
        var segDx = targetGame.X - startGame.X;
        var segDy = targetGame.Y - startGame.Y;
        var segLength = Math.Sqrt(segDx * segDx + segDy * segDy);

        for (var i = 0; i < 3000 && !ct.IsCancellationRequested; i++)
        {
            using var screen = TaskControl.CaptureToRectArea();

            if (stopCondition is not null && stopCondition(screen))
            {
                return GamepadMoveOutcome.Interacted;
            }

            var position = Navigation.GetPosition(screen, mapName, mapMatchMethod);
            if (position == default)
            {
                position = Navigation.GetPositionStable(screen, mapName, mapMatchMethod);
            }

            if (position == default)
            {
                await TaskControl.Delay(50, ct);
                continue;
            }

            var game = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
            if (game is null)
            {
                await TaskControl.Delay(50, ct);
                continue;
            }

            var distance = Math.Sqrt(
                Math.Pow(game.Value.X - targetGame.X, 2) +
                Math.Pow(game.Value.Y - targetGame.Y, 2));

            if (i % 20 == 0)
            {
                Logger.LogInformation(
                    "手柄移动：直走 游戏坐标({X:F1},{Y:F1}) 目标({TX:F1},{TY:F1}) 距离 {D:F1}",
                    game.Value.X, game.Value.Y, targetGame.X, targetGame.Y, distance);
            }

            minDistance = Math.Min(minDistance, distance);

            if (distance < 3)
            {
                ReleaseMove(gamepad, ref leftStickHeld);
                return GamepadMoveOutcome.Arrived;
            }

            // 最近点判定：已经接近过目标又开始变远，视为从目标旁边经过
            if (distance > minDistance + 2 && minDistance < 10)
            {
                Logger.LogInformation(
                    "手柄移动：已从目标旁边经过，最近 {Min:F1}，当前 {D:F1}",
                    minDistance, distance);
                ReleaseMove(gamepad, ref leftStickHeld);
                return GamepadMoveOutcome.Arrived;
            }

            // 沿线投影判定：沿 C→P 方向已经越过目标
            if (segLength > 1)
            {
                var along = ((game.Value.X - startGame.X) * segDx +
                             (game.Value.Y - startGame.Y) * segDy) / segLength;
                if (along > segLength + 2)
                {
                    Logger.LogInformation(
                        "手柄移动：已越过目标点，沿线 {Along:F1} > {Length:F1}",
                        along, segLength);
                    ReleaseMove(gamepad, ref leftStickHeld);
                    return GamepadMoveOutcome.Arrived;
                }
            }

            // 卡住判定：每秒记录一次位置，连续 8 次位移 <3 视为卡死
            if ((DateTime.UtcNow - lastRecord).TotalMilliseconds > 1000)
            {
                lastRecord = DateTime.UtcNow;
                prevPositions.Add(new Point2f(game.Value.X, game.Value.Y));
                if (prevPositions.Count > 8)
                {
                    prevPositions.RemoveAt(0);
                }

                if (prevPositions.Count == 8)
                {
                    var dx = Math.Abs(prevPositions[^1].X - prevPositions[0].X);
                    var dy = Math.Abs(prevPositions[^1].Y - prevPositions[0].Y);
                    if (dx + dy < 3)
                    {
                        Logger.LogWarning("手柄移动：直走卡死，距离 {D:F1}", distance);
                        ReleaseMove(gamepad, ref leftStickHeld);
                        return GamepadMoveOutcome.Failed;
                    }
                }
            }

            if ((DateTime.UtcNow - startTime).TotalSeconds > timeoutSeconds)
            {
                throw new Exception($"手柄模式：直走超时（距离 {distance:F1}）");
            }

            if (!leftStickHeld)
            {
                gamepad.HoldLeftStick(0, 1.0);
                leftStickHeld = true;
            }

            await TaskControl.Delay(50, ct);
        }

        ReleaseMove(gamepad, ref leftStickHeld);
        return GamepadMoveOutcome.Failed;
    }

    private static void ReleaseMove(GamepadInputBackend gamepad, ref bool leftStickHeld)
    {
        if (!leftStickHeld)
        {
            return;
        }

        gamepad.ReleaseLeftStick();
        leftStickHeld = false;
    }

    private static double NormalizeAngle(double angle)
    {
        var normalized = Math.IEEERemainder(angle, 360.0);
        if (normalized <= -180.0)
        {
            normalized += 360.0;
        }

        return normalized;
    }
}
