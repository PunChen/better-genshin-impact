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
using BetterGenshinImpact.GameTask.Model.Area;
using Fischless.WindowsInput.Gamepad;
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
/// C-P-T 直角折线移动：
/// 1. 轻推左摇杆一小段，摆正角色朝向；
/// 2. 识别三角标朝向 θ，把目标 T 投影到 θ 方向得到直角顶点 P；
/// 3. C → P 直走；
/// 4. P 点左摇杆横移，完成 90° 视角转向；
/// 5. 按 RS 归位；
/// 6. P → T 直走。
/// 全程不使用右摇杆轴转动视角。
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

        var targetGame = new Point2f((float)target.X, (float)target.Y);

        // 0. 已经到达目标点则直接结束
        using (var initialScreen = TaskControl.CaptureToRectArea())
        {
            var initialPosition = Navigation.GetPosition(initialScreen, mapName, mapMatchMethod);
            if (initialPosition == default)
            {
                initialPosition = Navigation.GetPositionStable(initialScreen, mapName, mapMatchMethod);
            }

            if (initialPosition != default)
            {
                var initialGame = map.ConvertImageCoordinatesToGenshinMapCoordinates(initialPosition);
                if (initialGame is not null && Distance(initialGame.Value, targetGame) < 3)
                {
                    Logger.LogInformation(
                        "手柄移动：已在目标附近，游戏坐标({X:F1},{Y:F1})",
                        initialGame.Value.X, initialGame.Value.Y);
                    return GamepadMoveOutcome.Arrived;
                }
            }
        }

        // 1. 轻推一小段，摆正角色朝向
        await NudgeForwardAsync(gamepad, ct);

        // 2. 识别当前位置与三角标朝向
        Point2f currentGame;
        float arrowAngle;
        using (var screen = TaskControl.CaptureToRectArea())
        {
            var position = Navigation.GetPosition(screen, mapName, mapMatchMethod);
            if (position == default)
            {
                position = Navigation.GetPositionStable(screen, mapName, mapMatchMethod);
            }

            if (position == default)
            {
                throw new Exception("手柄模式：当前位置识别失败");
            }

            var converted = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
            if (converted is null)
            {
                throw new Exception("手柄模式：当前位置转换失败");
            }

            currentGame = converted.Value;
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

        // 小地图屏幕坐标：x 向东为正，y 向北为正；屏幕 y 向下
        var targetScreenX = targetGame.X - currentGame.X;
        var targetScreenY = -(targetGame.Y - currentGame.Y);

        // 3. 计算直角顶点 P：T 在 θ 方向上的投影
        var cpLength = targetScreenX * ux + targetScreenY * uy;
        var pGame = new Point2f(
            (float)(currentGame.X + cpLength * ux),
            (float)(currentGame.Y - cpLength * uy));

        Logger.LogInformation(
            "手柄移动：C=({CX:F1},{CY:F1}) T=({TX:F1},{TY:F1}) θ={Angle:F1}° P=({PX:F1},{PY:F1}) CP={CP:F1}",
            currentGame.X, currentGame.Y, targetGame.X, targetGame.Y,
            arrowAngle, pGame.X, pGame.Y, cpLength);

        var hasForwardLeg = cpLength > 2;

        // 4. C → P
        if (hasForwardLeg)
        {
            var toP = await WalkForwardAsync(
                gamepad, currentGame, pGame, mapName, mapMatchMethod, ct, timeoutSeconds, stopCondition);

            if (toP == GamepadMoveOutcome.Interacted)
            {
                return GamepadMoveOutcome.Interacted;
            }

            if (toP == GamepadMoveOutcome.Failed)
            {
                return GamepadMoveOutcome.Failed;
            }

            // toP == Arrived：只代表到达 P，继续执行 P 点转向和 P→T
        }

        // 5. P 点：左摇杆横移完成 90° 视角转向
        if (hasForwardLeg)
        {
            var ptScreenX = targetGame.X - pGame.X;
            var ptScreenY = -(targetGame.Y - pGame.Y);
            var cross = ux * ptScreenY - uy * ptScreenX;
            var strafeDir = cross > 0 ? 1.0 : -1.0;

            Logger.LogInformation("手柄移动：P 点横移 90°，方向 {Dir}", strafeDir > 0 ? "左" : "右");
            gamepad.HoldLeftStick(strafeDir * 0.45, 0);
            await TaskControl.Delay(250, ct);
            gamepad.ReleaseLeftStick();
            await TaskControl.Delay(100, ct);
        }

        // 6. 按 RS 归位（不是右摇杆轴转向）
        Logger.LogInformation("手柄移动：按下 RS 归位");
        gamepad.PressButton(GamepadButton.RightThumb, 100);
        await TaskControl.Delay(200, ct);

        // 7. P → T
        return await WalkForwardAsync(
            gamepad, pGame, targetGame, mapName, mapMatchMethod, ct, timeoutSeconds, stopCondition);
    }

    /// <summary>
    /// 左摇杆轻推 300ms，摆正角色朝向。
    /// </summary>
    private static async Task NudgeForwardAsync(GamepadInputBackend gamepad, CancellationToken ct)
    {
        gamepad.HoldLeftStick(0, 0.45);
        await TaskControl.Delay(300, ct);
        gamepad.ReleaseLeftStick();
        await TaskControl.Delay(150, ct);
    }

    /// <summary>
    /// 左摇杆直走，直到到达目标点、从目标旁边经过或越过目标。
    /// </summary>
    private static async Task<GamepadMoveOutcome> WalkForwardAsync(
        GamepadInputBackend gamepad,
        Point2f startGame,
        Point2f targetGame,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct,
        int timeoutSeconds,
        Func<ImageRegion, bool>? stopCondition)
    {
        var map = MapManager.GetMap(mapName, mapMatchMethod);
        var startedAt = DateTime.UtcNow;
        var leftStickHeld = false;
        var minDistance = double.MaxValue;
        var lastRecord = DateTime.UtcNow;
        var prevPositions = new List<Point2f>();

        var segDx = targetGame.X - startGame.X;
        var segDy = targetGame.Y - startGame.Y;
        var segLength = Math.Sqrt(segDx * segDx + segDy * segDy);

        try
        {
            gamepad.HoldLeftStick(0, 1.0);
            leftStickHeld = true;

            for (var i = 0; i < 4000 && !ct.IsCancellationRequested; i++)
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

                var distance = Distance(game.Value, targetGame);
                if (i % 20 == 0)
                {
                    Logger.LogInformation(
                        "手柄移动：直走 游戏坐标({X:F1},{Y:F1}) 目标({TX:F1},{TY:F1}) 距离 {D:F1}",
                        game.Value.X, game.Value.Y, targetGame.X, targetGame.Y, distance);
                }

                if (distance < 3)
                {
                    Logger.LogInformation("手柄移动：到达目标点，距离 {D:F1}", distance);
                    return GamepadMoveOutcome.Arrived;
                }

                minDistance = Math.Min(minDistance, distance);

                // 从目标旁边经过：先接近后又变远
                if (distance > minDistance + 2 && minDistance < 10)
                {
                    Logger.LogInformation(
                        "手柄移动：从目标旁边经过，最近 {Min:F1}，当前 {D:F1}",
                        minDistance, distance);
                    return GamepadMoveOutcome.Arrived;
                }

                // 越过目标：沿起点→目标方向的投影超过段长
                if (segLength > 1)
                {
                    var along = ((game.Value.X - startGame.X) * segDx +
                                 (game.Value.Y - startGame.Y) * segDy) / segLength;
                    if (along > segLength + 2)
                    {
                        Logger.LogInformation(
                            "手柄移动：越过目标点，沿线 {Along:F1} > {Length:F1}",
                            along, segLength);
                        return GamepadMoveOutcome.Arrived;
                    }
                }

                // 卡死：每秒记录一次，连续 8 次位移小于 3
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
                            return GamepadMoveOutcome.Failed;
                        }
                    }
                }

                if ((DateTime.UtcNow - startedAt).TotalSeconds > timeoutSeconds)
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
        }
        finally
        {
            ReleaseMove(gamepad, ref leftStickHeld);
        }

        return GamepadMoveOutcome.Failed;
    }

    private static double Distance(Point2f a, Point2f b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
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
}
