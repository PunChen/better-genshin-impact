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
/// 轻推摆正 → 三角标 θ → 投影得到 P → C→P → 横移 90° → RS 归位 → P 作为新 C 递归。
/// 全程不使用右摇杆轴转动视角。
/// </summary>
public static class GamepadNavigator
{
    private const int MaxCptDepth = 3;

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

        return await RunCptAsync(
            gamepad, map, targetGame, 0, true, mapName, mapMatchMethod, ct, timeoutSeconds, stopCondition);
    }

    /// <summary>
    /// 执行一次 C-P-T；到达 P 后把 P 当作新的 C 递归，最多 3 层。
    /// </summary>
    private static async Task<GamepadMoveOutcome> RunCptAsync(
        GamepadInputBackend gamepad,
        ISceneMap map,
        Point2f targetGame,
        int depth,
        bool nudge,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct,
        int timeoutSeconds,
        Func<ImageRegion, bool>? stopCondition)
    {
        if (nudge)
        {
            await NudgeForwardAsync(gamepad, ct);
        }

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
                return GamepadMoveOutcome.Failed;
            }

            var converted = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
            if (converted is null)
            {
                return GamepadMoveOutcome.Failed;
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
            return GamepadMoveOutcome.Failed;
        }

        // 已经到 T
        if (Distance(currentGame, targetGame) < 3)
        {
            return GamepadMoveOutcome.Arrived;
        }

        var rad = arrowAngle * Math.PI / 180.0;
        var ux = Math.Cos(rad);
        var uy = Math.Sin(rad);

        // 小地图屏幕方向：x 向东为正，y 向北为正；屏幕 y 向下
        var targetScreenX = targetGame.X - currentGame.X;
        var targetScreenY = -(targetGame.Y - currentGame.Y);

        var cpLength = targetScreenX * ux + targetScreenY * uy;
        var pGame = new Point2f(
            (float)(currentGame.X + cpLength * ux),
            (float)(currentGame.Y - cpLength * uy));

        Logger.LogInformation(
            "手柄移动：C=({CX:F1},{CY:F1}) T=({TX:F1},{TY:F1}) θ={Angle:F1}° P=({PX:F1},{PY:F1}) CP={CP:F1} depth={Depth}",
            currentGame.X, currentGame.Y, targetGame.X, targetGame.Y,
            arrowAngle, pGame.X, pGame.Y, cpLength, depth);

        // 递归深度到顶，或 P 与 C 重合：直接走 T
        if (depth >= MaxCptDepth || Math.Abs(cpLength) <= 2)
        {
            Logger.LogInformation("手柄移动：结束直角折线，直接走向 T");
            return await WalkForwardAsync(
                gamepad, currentGame, targetGame, mapName, mapMatchMethod, ct, timeoutSeconds, stopCondition);
        }

        var hasForwardLeg = cpLength > 2;

        // C → P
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
        }

        // P 点：左摇杆横移 90°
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

        // RS 归位
        Logger.LogInformation("手柄移动：按下 RS 归位");
        gamepad.PressButton(GamepadButton.RightThumb, 100);
        await TaskControl.Delay(200, ct);

        // 把 P（或当前点）当作新的 C，继续 C-P-T
        return await RunCptAsync(
            gamepad, map, targetGame, depth + 1, false, mapName, mapMatchMethod, ct, timeoutSeconds, stopCondition);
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
