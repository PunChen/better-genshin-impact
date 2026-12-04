using System;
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
/// 轻推摆正 → 三角标 θ → 投影得到 P → C→P → 横移 90° → RS 归位 → P→T。
/// CP 为负时先用左摇杆反向移动，再按 RS 重置视野，然后重新计算一次 P。
/// 不使用 CPT 递归，不使用右摇杆轴转向。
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

        // 0. 已到达
        var initial = await DetectPositionAsync(map, mapName, mapMatchMethod);
        if (initial is not null && Distance(initial.Value, targetGame) < 3)
        {
            Logger.LogInformation(
                "手柄移动：已在目标附近，游戏坐标({X:F1},{Y:F1})",
                initial.Value.X, initial.Value.Y);
            return GamepadMoveOutcome.Arrived;
        }

        // 1. 轻推摆正
        await NudgeForwardAsync(gamepad, ct);

        // 2. 识别 C 与 θ
        var currentGame = await DetectPositionAsync(map, mapName, mapMatchMethod);
        if (currentGame is null)
        {
            throw new Exception("手柄模式：当前位置识别失败");
        }

        var arrowAngle = await DetectArrowAngleAsync();
        if (arrowAngle < 0)
        {
            throw new Exception("手柄模式：三角标朝向识别失败");
        }

        var rad = arrowAngle * Math.PI / 180.0;
        var ux = Math.Cos(rad);
        var uy = Math.Sin(rad);

        var cp = ComputeCp(currentGame.Value, targetGame, ux, uy);
        var pGame = ComputeP(currentGame.Value, cp, ux, uy);

        Logger.LogInformation(
            "手柄移动：C=({CX:F1},{CY:F1}) T=({TX:F1},{TY:F1}) θ={Angle:F1}° P=({PX:F1},{PY:F1}) CP={CP:F1}",
            currentGame.Value.X, currentGame.Value.Y, targetGame.X, targetGame.Y,
            arrowAngle, pGame.X, pGame.Y, cp);

        // 3. CP 为负：左摇杆反向移动，直到 CP >= 0 或超时，然后 RS 重置视野
        if (cp < 0)
        {
            var reverseStart = DateTime.UtcNow;
            while (cp < 0 && (DateTime.UtcNow - reverseStart).TotalSeconds < 2 && !ct.IsCancellationRequested)
            {
                gamepad.HoldLeftStick(0, -0.45);
                await TaskControl.Delay(120, ct);
                gamepad.ReleaseLeftStick();
                await TaskControl.Delay(80, ct);

                var moved = await DetectPositionAsync(map, mapName, mapMatchMethod);
                if (moved is null)
                {
                    break;
                }

                currentGame = moved;
                cp = ComputeCp(currentGame.Value, targetGame, ux, uy);
                pGame = ComputeP(currentGame.Value, cp, ux, uy);

                Logger.LogInformation(
                    "手柄移动：CP 为负，反向移动后 C=({CX:F1},{CY:F1}) CP={CP:F1}",
                    currentGame.Value.X, currentGame.Value.Y, cp);
            }

            Logger.LogInformation("手柄移动：按下 RS 重置视野");
            gamepad.PressButton(GamepadButton.RightThumb, 100);
            await TaskControl.Delay(200, ct);

            // 重新识别一次朝向和 P
            arrowAngle = await DetectArrowAngleAsync();
            if (arrowAngle >= 0)
            {
                rad = arrowAngle * Math.PI / 180.0;
                ux = Math.Cos(rad);
                uy = Math.Sin(rad);
                cp = ComputeCp(currentGame.Value, targetGame, ux, uy);
                pGame = ComputeP(currentGame.Value, cp, ux, uy);
                Logger.LogInformation(
                    "手柄移动：RS 后重新计算 θ={Angle:F1}° P=({PX:F1},{PY:F1}) CP={CP:F1}",
                    arrowAngle, pGame.X, pGame.Y, cp);
            }
        }

        // 4. C → P
        var hasForwardLeg = cp > 2;
        if (hasForwardLeg)
        {
            var toP = await WalkForwardAsync(
                gamepad, currentGame.Value, pGame, mapName, mapMatchMethod, ct, timeoutSeconds, stopCondition);

            if (toP == GamepadMoveOutcome.Interacted)
            {
                return GamepadMoveOutcome.Interacted;
            }

            if (toP == GamepadMoveOutcome.Failed)
            {
                return GamepadMoveOutcome.Failed;
            }
        }

        // 5. P 点横移 90°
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

        // 6. RS 归位
        Logger.LogInformation("手柄移动：按下 RS 归位");
        gamepad.PressButton(GamepadButton.RightThumb, 100);
        await TaskControl.Delay(200, ct);

        // 7. P → T（不再递归）
        return await WalkForwardAsync(
            gamepad, pGame, targetGame, mapName, mapMatchMethod, ct, timeoutSeconds, stopCondition);
    }

    private static async Task<Point2f?> DetectPositionAsync(
        ISceneMap map, string mapName, string mapMatchMethod)
    {
        using var screen = TaskControl.CaptureToRectArea();
        var position = Navigation.GetPosition(screen, mapName, mapMatchMethod);
        if (position == default)
        {
            position = Navigation.GetPositionStable(screen, mapName, mapMatchMethod);
        }

        if (position == default)
        {
            return null;
        }

        return map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
    }

    private static async Task<float> DetectArrowAngleAsync()
    {
        await TaskControl.Delay(50, CancellationToken.None);
        using var screen = TaskControl.CaptureToRectArea();
        var angle = CameraOrientation.ComputeByMinimapArrow(screen.SrcMat);
        if (angle < 0)
        {
            angle = CameraOrientation.Compute(screen.SrcMat);
        }

        return angle;
    }

    private static double ComputeCp(Point2f current, Point2f target, double ux, double uy)
    {
        var screenX = target.X - current.X;
        var screenY = -(target.Y - current.Y);
        return screenX * ux + screenY * uy;
    }

    private static Point2f ComputeP(Point2f current, double cp, double ux, double uy)
    {
        return new Point2f(
            (float)(current.X + cp * ux),
            (float)(current.Y - cp * uy));
    }

    private static async Task NudgeForwardAsync(GamepadInputBackend gamepad, CancellationToken ct)
    {
        gamepad.HoldLeftStick(0, 0.45);
        await TaskControl.Delay(300, ct);
        gamepad.ReleaseLeftStick();
        await TaskControl.Delay(150, ct);
    }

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
        var prevPositions = new System.Collections.Generic.List<Point2f>();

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
                    return GamepadMoveOutcome.Arrived;
                }

                minDistance = Math.Min(minDistance, distance);
                if (distance > minDistance + 2 && minDistance < 10)
                {
                    Logger.LogInformation(
                        "手柄移动：从目标旁边经过，最近 {Min:F1}，当前 {D:F1}",
                        minDistance, distance);
                    return GamepadMoveOutcome.Arrived;
                }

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
