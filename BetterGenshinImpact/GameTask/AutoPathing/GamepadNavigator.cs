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
/// 手柄模式移动到指定路径点：
/// 识别当前位置与朝向 → 转向到路径点方位 → 左摇杆正前直走 → 到达。
/// 角度按小地图屏幕坐标：0=东、90=南、180=西、270=北（y 向下）。
/// </summary>
public static class GamepadNavigator
{
    public static async Task<GamepadMoveOutcome> MoveToAsync(
        Waypoint target,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct,
        double arriveDistance = 3,
        double heavyPushDistance = 5,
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
        var lastDistance = double.MaxValue;
        var increaseCount = 0;
        var sameCount = 0;

        try
        {
            // 0. 如果已经在该路径点附近，直接算到达，避免原地转向
            using (var initialRa = TaskControl.CaptureToRectArea())
            {
                var initialPosition = Navigation.GetPosition(initialRa, mapName, mapMatchMethod);
                if (initialPosition == default)
                {
                    initialPosition = Navigation.GetPositionStable(initialRa, mapName, mapMatchMethod);
                }

                if (initialPosition != default)
                {
                    var initialGamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(initialPosition);
                    if (initialGamePosition is not null)
                    {
                        var initialDistance = GetDistance(
                            target.X, target.Y, initialGamePosition.Value.X, initialGamePosition.Value.Y);
                        if (initialDistance < arriveDistance)
                        {
                            Logger.LogInformation(
                                "手柄移动：已在路径点附近，游戏坐标({X:F1},{Y:F1})，距离 {Distance:F1}",
                                initialGamePosition.Value.X, initialGamePosition.Value.Y, initialDistance);
                            return GamepadMoveOutcome.Arrived;
                        }
                    }
                }
            }

            // 1. 转向目标路径点
            await RotateToTargetAsync(gamepad, map, target, mapName, mapMatchMethod, ct);

            // 2. 朝正前方持续推杆，高频识别位置直到接近目标
            for (var i = 0; i < 2000 && !ct.IsCancellationRequested; i++)
            {
                using var ra = TaskControl.CaptureToRectArea();

                if (stopCondition is not null && stopCondition(ra))
                {
                    Logger.LogInformation("手柄移动：识别到交互条件，停止移动");
                    return GamepadMoveOutcome.Interacted;
                }

                // 优先局部匹配，速度远快于带全局回退的 GetPositionStable
                var position = Navigation.GetPosition(ra, mapName, mapMatchMethod);
                if (position == default)
                {
                    position = Navigation.GetPositionStable(ra, mapName, mapMatchMethod);
                }

                if (position == default)
                {
                    ReleaseMove(gamepad, ref leftStickHeld);
                    Logger.LogWarning("手柄移动：当前位置识别失败，暂停移动等待重新识别");
                    await TaskControl.Delay(50, ct);
                    continue;
                }

                var gamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
                if (gamePosition is null)
                {
                    ReleaseMove(gamepad, ref leftStickHeld);
                    Logger.LogWarning("手柄移动：图像坐标转换游戏坐标失败");
                    await TaskControl.Delay(50, ct);
                    continue;
                }

                var distance = GetDistance(target.X, target.Y, gamePosition.Value.X, gamePosition.Value.Y);
                if (i % 10 == 0)
                {
                    Logger.LogInformation(
                        "手柄移动：游戏坐标({X:F1},{Y:F1})，JSON目标({TX:F1},{TY:F1})，距离 {Distance:F1}",
                        gamePosition.Value.X, gamePosition.Value.Y, target.X, target.Y, distance);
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

                // 距离变大说明走过头，距离长时间不变说明定位卡住，都需要重新对准
                if (distance > lastDistance + 0.5)
                {
                    increaseCount++;
                }
                else
                {
                    increaseCount = 0;
                }

                if (Math.Abs(distance - lastDistance) < 0.1)
                {
                    sameCount++;
                }
                else
                {
                    sameCount = 0;
                }

                lastDistance = distance;

                if (increaseCount > 5 || sameCount > 8)
                {
                    ReleaseMove(gamepad, ref leftStickHeld);
                    Logger.LogWarning(
                        "手柄移动：距离没有持续减小（增加 {Increase} 次，不变 {Same} 次），重新对准目标",
                        increaseCount, sameCount);
                    if (sameCount > 8)
                    {
                        Navigation.Reset();
                    }

                    await RotateToTargetAsync(gamepad, map, target, mapName, mapMatchMethod, ct);
                    increaseCount = 0;
                    sameCount = 0;
                    lastDistance = double.MaxValue;
                    continue;
                }

                var magnitude = distance > heavyPushDistance ? 1.0 : 0.45;

                // 对准后不再调整方向，左摇杆固定推到正北（正前方）
                const double northStickX = 0.0;
                const double northStickY = 1.0;
                gamepad.HoldLeftStick(northStickX, northStickY * magnitude);
                leftStickHeld = true;

                // 高频循环：不额外等待，识别本身已是节流
                await TaskControl.Delay(10, ct);
            }
        }
        finally
        {
            ReleaseMove(gamepad, ref leftStickHeld);
        }

        return GamepadMoveOutcome.Failed;
    }

    /// <summary>
    /// 用小地图朝向和“当前位置 → 目标点”的方位计算夹角，转动右摇杆对准目标。
    /// 夹角范围 (-180,180]：正数为逆时针，负数为顺时针。
    /// </summary>
    private static async Task RotateToTargetAsync(
        GamepadInputBackend gamepad,
        ISceneMap map,
        Waypoint target,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 8 && !ct.IsCancellationRequested; attempt++)
        {
            using var ra = TaskControl.CaptureToRectArea();
            var position = Navigation.GetPosition(ra, mapName, mapMatchMethod);
            if (position == default)
            {
                position = Navigation.GetPositionStable(ra, mapName, mapMatchMethod);
            }
            if (position == default)
            {
                await TaskControl.Delay(50, ct);
                continue;
            }

            var gamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
            if (gamePosition is null)
            {
                await TaskControl.Delay(50, ct);
                continue;
            }

            // 图像坐标与游戏坐标的 x/y 都相反：
            // 游戏 x 增大 = 图像向左，游戏 y 增大 = 图像向上
            var imageDx = -(target.X - gamePosition.Value.X);
            var imageDy = -(target.Y - gamePosition.Value.Y);
            var targetOrientation = NormalizeAngle(Math.Atan2(imageDy, imageDx) * 180.0 / Math.PI);

            var heading = CameraOrientation.Compute(ra.SrcMat);
            var delta = NormalizeAngle(targetOrientation - heading);

            if (Math.Abs(delta) < 5)
            {
                Logger.LogInformation(
                    "手柄移动：已对准目标，游戏坐标({X:F1},{Y:F1})，朝向 {Heading:F1}°，目标方位 {Target:F1}°",
                    gamePosition.Value.X, gamePosition.Value.Y, heading, targetOrientation);
                return;
            }

            Logger.LogInformation(
                "手柄移动：转向 游戏坐标({X:F1},{Y:F1})，朝向 {Heading:F1}°，目标方位 {Target:F1}°，夹角 {Delta:F1}°",
                gamePosition.Value.X, gamePosition.Value.Y, heading, targetOrientation, delta);

            // 屏幕角度顺时针为正，右摇杆向右也是顺时针
            gamepad.TurnByAngle(delta);
            await TaskControl.Delay(200, ct);
        }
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

    private static double GetDistance(double x1, double y1, double x2, double y2)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        return Math.Sqrt(dx * dx + dy * dy);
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
