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
/// 手柄寻路：
/// 1. 手柄小地图复用键鼠极坐标算法得到相机朝向 A2；
/// 2. 计算 C→T 角度 A1；
/// 3. 右摇杆小步闭环旋转，每次重新识别 A2，直到 |A1-A2| &lt; 5°；
/// 4. 左摇杆直走，按距离调整推力，距离连续增大时重新对准。
/// </summary>
public static class GamepadNavigator
{
    private const double ArriveDistance = 3;
    private const double FarDistance = 20;
    private const double NearDistance = 8;
    private const int MaxAlignAttempts = 30;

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

        var a1 = ComputeTargetAngle(current.Value, targetGame);
        Logger.LogInformation(
            "手柄移动：C=({CX:F1},{CY:F1}) T=({TX:F1},{TY:F1}) A1={A1:F1}°",
            current.Value.X, current.Value.Y, targetGame.X, targetGame.Y, a1);

        if (!await AlignByCameraAsync(gamepad, a1, ct))
        {
            Logger.LogWarning("手柄移动：相机方向对准失败");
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

                if (increaseCount >= 5)
                {
                    Logger.LogWarning("手柄移动：距离连续增大，重新识别相机方向");
                    gamepad.ReleaseLeftStick();

                    var moved = await DetectGamePositionAsync(map, mapName, mapMatchMethod);
                    if (moved is null)
                    {
                        return GamepadMoveOutcome.Failed;
                    }

                    a1 = ComputeTargetAngle(moved.Value, targetGame);
                    if (!await AlignByCameraAsync(gamepad, a1, ct))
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
    /// 右摇杆小步闭环，把相机朝向转到 A1。
    /// 每次脉冲后重新计算 A2，不依赖白色扇形。
    /// </summary>
    private static async Task<bool> AlignByCameraAsync(
        GamepadInputBackend gamepad,
        double a1,
        CancellationToken ct)
    {
        var lastDiff = 0.0;

        for (var attempt = 0; attempt < MaxAlignAttempts; attempt++)
        {
            using var screen = TaskControl.CaptureToRectArea();
            var a2Screen = CameraOrientation.Compute(screen.SrcMat);
            if (a2Screen < 0)
            {
                Logger.LogWarning("手柄移动：相机方向识别失败");
                return false;
            }

            var a2 = Normalize360(360.0 - a2Screen);
            var diff = NormalizeAngle(a1 - a2);

            Logger.LogInformation(
                "手柄移动：相机对准 A1={A1:F1}° A2={A2:F1}° diff={Diff:F1}° attempt={Attempt}",
                a1, a2, diff, attempt);

            if (Math.Abs(diff) < 5)
            {
                return true;
            }

            var duration = Math.Clamp((int)(Math.Abs(diff) * 0.8), 40, 150);
            if (lastDiff != 0 && Math.Sign(diff) != Math.Sign(lastDiff))
            {
                duration = Math.Max(20, duration / 2);
            }

            lastDiff = diff;

            // diff > 0 需要逆时针 → 右摇杆左推
            var stickX = -Math.Sign(diff) * 0.35;
            Logger.LogInformation(
                "手柄移动：相机脉冲 diff={Diff:F1}° stickX={X:F2} 时长={D}ms",
                diff, stickX, duration);

            gamepad.SetRightStick(stickX, 0, duration);
            await TaskControl.Delay(150, ct);
        }

        return false;
    }

    private static double ComputeTargetAngle(Point2f current, Point2f target)
    {
        return Normalize360(Math.Atan2(
            target.Y - current.Y,
            target.X - current.X) * 180.0 / Math.PI);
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
