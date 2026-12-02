using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Input.Backends.Gamepad;
using BetterGenshinImpact.Core.Simulator.Extensions;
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
/// 手柄模式移动到指定游戏坐标：
/// 识别当前位置/朝向 → 转到目标方位 → 左摇杆持续向正前方走 → 到达目标。
/// 角度约定：北=+y、东=+x，从 +x 逆时针为正（0/90/180/270）。
/// </summary>
public static class GamepadNavigator
{
    public static async Task<GamepadMoveOutcome> MoveToAsync(
        double gameX,
        double gameY,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct,
        double arriveDistance = 3,
        double heavyPushDistance = 10,
        int timeoutSeconds = 120,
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
            // 1. 先转到“当前位置 -> 目标点”的方位
            if (!await RotateToBearingAsync(gamepad, map, gameX, gameY, mapName, mapMatchMethod, ct))
            {
                Logger.LogWarning("手柄移动：转向目标方位失败");
            }

            // 2. 正前方持续推杆，直到接近目标点
            for (var i = 0; i < 600 && !ct.IsCancellationRequested; i++)
            {
                using var ra = TaskControl.CaptureToRectArea();

                if (stopCondition is not null && stopCondition(ra))
                {
                    Logger.LogInformation("手柄移动：识别到交互条件，停止移动");
                    return GamepadMoveOutcome.Interacted;
                }

                var position = Navigation.GetPositionStable(ra, mapName, mapMatchMethod);
                if (position == default)
                {
                    ReleaseMove(gamepad, ref leftStickHeld);
                    Logger.LogWarning("手柄移动：当前位置识别失败，暂停移动等待重新识别");
                    await TaskControl.Delay(150, ct);
                    continue;
                }

                var gamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
                if (gamePosition is null)
                {
                    ReleaseMove(gamepad, ref leftStickHeld);
                    await TaskControl.Delay(150, ct);
                    continue;
                }

                var distance = GetDistance(gameX, gameY, gamePosition.Value.X, gamePosition.Value.Y);
                if (i % 10 == 0)
                {
                    Logger.LogInformation(
                        "手柄移动：位置({X:F1},{Y:F1})，目标({TX:F1},{TY:F1})，距离 {Distance:F1}",
                        gamePosition.Value.X, gamePosition.Value.Y, gameX, gameY, distance);
                }

                if (distance < arriveDistance)
                {
                    Logger.LogInformation("手柄移动：已到达目标附近，距离 {Distance:F1}", distance);
                    return GamepadMoveOutcome.Arrived;
                }

                if ((DateTime.UtcNow - startTime).TotalSeconds > timeoutSeconds)
                {
                    throw new Exception($"手柄模式：移动到目标超时（距离 {distance:F1}）");
                }

                var magnitude = distance > heavyPushDistance ? 1.0 : 0.45;
                gamepad.HoldLeftStick(0, magnitude);
                leftStickHeld = true;

                await TaskControl.Delay(100, ct);
            }
        }
        finally
        {
            ReleaseMove(gamepad, ref leftStickHeld);
        }

        return GamepadMoveOutcome.Failed;
    }

    /// <summary>
    /// 用右摇杆转到目标方位。角度为正表示逆时针，为负表示顺时针。
    /// </summary>
    private static async Task<bool> RotateToBearingAsync(
        GamepadInputBackend gamepad,
        ISceneMap map,
        double targetX,
        double targetY,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 8 && !ct.IsCancellationRequested; attempt++)
        {
            using var ra = TaskControl.CaptureToRectArea();
            var position = Navigation.GetPositionStable(ra, mapName, mapMatchMethod);
            if (position == default)
            {
                await TaskControl.Delay(150, ct);
                continue;
            }

            var gamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
            if (gamePosition is null)
            {
                await TaskControl.Delay(150, ct);
                continue;
            }

            var bearing = GetBearing(targetX - gamePosition.Value.X, targetY - gamePosition.Value.Y);
            var headingScreen = CameraOrientation.Compute(ra.SrcMat);
            var heading = NormalizeAngle(-headingScreen);
            var delta = NormalizeAngle(bearing - heading);

            if (Math.Abs(delta) < 5)
            {
                Logger.LogInformation("手柄移动：已对准目标，朝向 {Heading:F1}°，目标方位 {Bearing:F1}°", heading, bearing);
                return true;
            }

            // 右摇杆向右=顺时针（角度减小），所以传入 -delta
            Logger.LogInformation(
                "手柄移动：转向 当前 {Heading:F1}° 目标 {Bearing:F1}° 夹角 {Delta:F1}°",
                heading, bearing, delta);
            gamepad.TurnByAngle(-delta);
            await TaskControl.Delay(200, ct);
        }

        return false;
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

    private static double GetBearing(double dx, double dy)
    {
        var angle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        return NormalizeAngle(angle);
    }

    private static double GetDistance(double x1, double y1, double x2, double y2)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>
    /// 归一化到 (-180, 180]：逆时针最多 180°，顺时针最多 -180°。
    /// 例如 190 -> -170（顺时针 170°），-190 -> 170（逆时针 170°）。
    /// </summary>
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
