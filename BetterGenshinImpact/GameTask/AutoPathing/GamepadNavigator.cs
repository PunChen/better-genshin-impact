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
/// 手柄移动：用“实际位移方向”代替相机角度识别。
/// 1. 轻推左摇杆，记录 C0→C1 的实际位移方向 A_move；
/// 2. 计算目标方向 A_target；
/// 3. 右摇杆小步旋转，再轻推重新测 A_move，直到 |A_target-A_move| &lt; 5°；
/// 4. 左摇杆直走到 T，距离连续增大时重新测位移对准。
/// </summary>
public static class GamepadNavigator
{
    private const double ArriveDistance = 3;
    private const double FarDistance = 20;
    private const double NearDistance = 8;
    private const int MaxAlignAttempts = 25;
    private const int NudgeMs = 500;
    private const double NudgeMagnitude = 1.0;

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
        var startedAt = DateTime.UtcNow;

        var current = await DetectGamePositionAsync(map, mapName, mapMatchMethod);
        if (current is null)
        {
            throw new Exception("手柄模式：当前位置识别失败");
        }

        if (Distance(current.Value, targetGame) < ArriveDistance)
        {
            return GamepadMoveOutcome.Arrived;
        }

        var align = await AlignByMovementAsync(
            gamepad, map, targetGame, mapName, mapMatchMethod, ct);
        if (align.Arrived)
        {
            return GamepadMoveOutcome.Arrived;
        }

        if (align.Position is null)
        {
            Logger.LogWarning("手柄移动：位移方向对准失败");
            return GamepadMoveOutcome.Failed;
        }

        var lastDistance = double.MaxValue;
        var increaseCount = 0;

        try
        {
            while (!ct.IsCancellationRequested)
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

                var game = position == default
                    ? null
                    : map.ConvertImageCoordinatesToGenshinMapCoordinates(position);

                if (game is null)
                {
                    await TaskControl.Delay(50, ct);
                    continue;
                }

                var distance = Distance(game.Value, targetGame);
                Logger.LogInformation(
                    "手柄移动：游戏坐标({X:F1},{Y:F1}) 目标({TX:F1},{TY:F1}) 距离 {D:F1}",
                    game.Value.X, game.Value.Y, targetGame.X, targetGame.Y, distance);

                if (distance < ArriveDistance)
                {
                    Logger.LogInformation("手柄移动：到达目标点，距离 {D:F1}", distance);
                    return GamepadMoveOutcome.Arrived;
                }

                if (distance > lastDistance + 0.5)
                {
                    increaseCount++;
                }
                else
                {
                    increaseCount = 0;
                }

                lastDistance = distance;

                // 距离连续增大：方向反了，停下重新测位移并对准
                if (increaseCount >= 5)
                {
                    Logger.LogWarning("手柄移动：距离连续增大，重新测位移方向");
                    gamepad.ReleaseLeftStick();

                    align = await AlignByMovementAsync(
                        gamepad, map, targetGame, mapName, mapMatchMethod, ct);
                    if (align.Arrived)
                    {
                        return GamepadMoveOutcome.Arrived;
                    }

                    if (align.Position is null)
                    {
                        return GamepadMoveOutcome.Failed;
                    }

                    increaseCount = 0;
                    lastDistance = double.MaxValue;
                    continue;
                }

                if ((DateTime.UtcNow - startedAt).TotalSeconds > timeoutSeconds)
                {
                    throw new Exception($"手柄模式：移动超时（距离 {distance:F1}）");
                }

                var magnitude = distance > FarDistance ? 1.0 : distance > NearDistance ? 0.75 : 0.45;
                gamepad.HoldLeftStick(0, magnitude);
                await TaskControl.Delay(100, ct);
            }
        }
        finally
        {
            gamepad.ReleaseLeftStick();
        }

        return GamepadMoveOutcome.Failed;
    }

    /// <summary>
    /// 通过“轻推后的实际位移方向”对准目标，不使用白色扇形。
    /// </summary>
    private static async Task<(Point2f? Position, bool Arrived)> AlignByMovementAsync(
        GamepadInputBackend gamepad,
        ISceneMap map,
        Point2f targetGame,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct)
    {
        var lastDiff = 0.0;

        for (var attempt = 0; attempt < MaxAlignAttempts; attempt++)
        {
            var c0 = await DetectGamePositionAsync(map, mapName, mapMatchMethod);
            if (c0 is null)
            {
                return (null, false);
            }

            if (Distance(c0.Value, targetGame) < ArriveDistance)
            {
                return (c0, true);
            }

            // 轻推一小段
            gamepad.HoldLeftStick(0, NudgeMagnitude);
            await TaskControl.Delay(NudgeMs, ct);
            gamepad.ReleaseLeftStick();
            await TaskControl.Delay(120, ct);

            var c1 = await DetectGamePositionAsync(map, mapName, mapMatchMethod);
            if (c1 is null)
            {
                continue;
            }

            var dx = c1.Value.X - c0.Value.X;
            var dy = c1.Value.Y - c0.Value.Y;
            var moved = Math.Sqrt(dx * dx + dy * dy);
            if (moved < 1)
            {
                Logger.LogWarning(
                    "手柄移动：轻推位移过小（{Moved:F1}）C0=({X0:F1},{Y0:F1}) C1=({X1:F1},{Y1:F1})，重试",
                    moved, c0.Value.X, c0.Value.Y, c1.Value.X, c1.Value.Y);
                continue;
            }

            if (Distance(c1.Value, targetGame) < ArriveDistance)
            {
                return (c1, true);
            }

            // 实际移动方向
            var moveAngle = Normalize360(Math.Atan2(dy, dx) * 180.0 / Math.PI);
            var targetAngle = Normalize360(Math.Atan2(
                targetGame.Y - c1.Value.Y,
                targetGame.X - c1.Value.X) * 180.0 / Math.PI);
            var diff = NormalizeAngle(targetAngle - moveAngle);

            Logger.LogInformation(
                "手柄移动：测位移 C0=({X0:F1},{Y0:F1}) C1=({X1:F1},{Y1:F1}) 位移={Moved:F1} 移动角={Move:F1}° 目标角={Target:F1}° diff={Diff:F1}° attempt={Attempt}",
                c0.Value.X, c0.Value.Y, c1.Value.X, c1.Value.Y,
                moved, moveAngle, targetAngle, diff, attempt);

            if (Math.Abs(diff) < 5)
            {
                Logger.LogInformation("手柄移动：位移方向已对准，diff={Diff:F1}°", diff);
                return (c1, false);
            }

            // 近距离小脉冲；已转过头则减半
            var duration = Math.Clamp((int)(Math.Abs(diff) * 0.8), 30, 120);
            if (lastDiff != 0 && Math.Sign(diff) != Math.Sign(lastDiff))
            {
                duration = Math.Max(20, duration / 2);
            }

            lastDiff = diff;

            // diff > 0 需要逆时针 → 右摇杆左推
            var stickX = -Math.Sign(diff) * 0.35;
            Logger.LogInformation(
                "手柄移动：位移对准脉冲 diff={Diff:F1}° stickX={X:F2} 时长={D}ms",
                diff, stickX, duration);

            gamepad.SetRightStick(stickX, 0, duration);
            await TaskControl.Delay(150, ct);
        }

        return (null, false);
    }

    private static async Task<Point2f?> DetectGamePositionAsync(
        ISceneMap map,
        string mapName,
        string mapMatchMethod)
    {
        using var screen = TaskControl.CaptureToRectArea();
        var position = Navigation.GetPosition(screen, mapName, mapMatchMethod);
        if (position == default)
        {
            position = Navigation.GetPositionStable(screen, mapName, mapMatchMethod);
        }

        return position == default
            ? null
            : map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
    }

    private static double Distance(Point2f a, Point2f b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double Normalize360(double angle)
    {
        angle %= 360.0;
        if (angle < 0)
        {
            angle += 360.0;
        }

        return angle;
    }

    private static double NormalizeAngle(double angle)
    {
        angle = (angle % 360.0 + 360.0) % 360.0;
        if (angle > 180.0)
        {
            angle -= 360.0;
        }

        return angle;
    }
}
