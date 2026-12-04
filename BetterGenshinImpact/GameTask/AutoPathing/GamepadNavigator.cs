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
/// 手柄模式移动到指定路径点，参考键鼠 PathExecutor.MoveTo：
/// 起步转向对准 → 按住左摇杆前进 → 每帧按目标方位微调右摇杆 → 距离 &lt;3 停止。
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

        var rotateTask = new CameraRotateTask(ct);
        var moveStartTime = DateTime.UtcNow;
        var lastPositionRecord = DateTime.UtcNow;
        var prevPositions = new List<Point2f>();
        var leftStickHeld = false;
        var beyondAngleStartTime = DateTime.MinValue;
        var beyondAngleCount = 0;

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

            // 1. 起步：先转到目标方位，再按住左摇杆
            await RotateToTargetAsync(gamepad, map, target, mapName, mapMatchMethod, ct);

            gamepad.HoldLeftStick(0, 1.0);
            leftStickHeld = true;

            // 2. 边走边用右摇杆修正视角，参考键鼠 MoveTo
            for (var i = 0; i < 3000 && !ct.IsCancellationRequested; i++)
            {
                using var ra = TaskControl.CaptureToRectArea();

                if (stopCondition is not null && stopCondition(ra))
                {
                    Logger.LogInformation("手柄移动：识别到交互条件，停止移动");
                    return GamepadMoveOutcome.Interacted;
                }

                var position = Navigation.GetPosition(ra, mapName, mapMatchMethod);
                if (position == default)
                {
                    position = Navigation.GetPositionStable(ra, mapName, mapMatchMethod);
                }

                if (position == default)
                {
                    Logger.LogWarning("手柄移动：当前位置识别失败，暂停移动等待重新识别");
                    ReleaseMove(gamepad, ref leftStickHeld);
                    await TaskControl.Delay(50, ct);
                    continue;
                }

                var gamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
                if (gamePosition is null)
                {
                    ReleaseMove(gamepad, ref leftStickHeld);
                    await TaskControl.Delay(50, ct);
                    continue;
                }

                var distance = GetDistance(target.X, target.Y, gamePosition.Value.X, gamePosition.Value.Y);
                if (i % 20 == 0)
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

                if ((DateTime.UtcNow - moveStartTime).TotalSeconds > timeoutSeconds)
                {
                    throw new Exception($"手柄模式：移动到目标超时（距离 {distance:F1}）");
                }

                // 卡死检测：每秒记录一次位置，连续 8 秒位移小于 3 视为卡住
                if ((DateTime.UtcNow - lastPositionRecord).TotalMilliseconds > 1000)
                {
                    lastPositionRecord = DateTime.UtcNow;
                    prevPositions.Add(new Point2f(gamePosition.Value.X, gamePosition.Value.Y));
                    if (prevPositions.Count > 8)
                    {
                        prevPositions.RemoveAt(0);
                    }

                    if (prevPositions.Count == 8)
                    {
                        var deltaX = Math.Abs(prevPositions[^1].X - prevPositions[0].X);
                        var deltaY = Math.Abs(prevPositions[^1].Y - prevPositions[0].Y);
                        if (deltaX + deltaY < 3)
                        {
                            Logger.LogWarning("手柄移动：疑似卡死，重新定位后对准目标");
                            ReleaseMove(gamepad, ref leftStickHeld);
                            Navigation.Reset();
                            await TaskControl.Delay(300, ct);
                            await RotateToTargetAsync(gamepad, map, target, mapName, mapMatchMethod, ct);
                            gamepad.HoldLeftStick(0, 1.0);
                            leftStickHeld = true;
                            prevPositions.Clear();
                            beyondAngleCount = 0;
                            beyondAngleStartTime = DateTime.MinValue;
                            continue;
                        }
                    }
                }

                // 每帧按目标方位微调视角（键鼠模式同款闭环）
                var targetOrientation = GetScreenBearing(target, gamePosition.Value);
                var diff = rotateTask.RotateToApproach((float)targetOrientation, ra);

                // 偏角持续 >5° 超过 2 秒：停下站定转向，转完再继续走
                if ((DateTime.UtcNow - moveStartTime).TotalSeconds > 2 && i >= 5)
                {
                    if (Math.Abs(diff) > 5)
                    {
                        beyondAngleCount++;
                        if (beyondAngleStartTime == DateTime.MinValue)
                        {
                            beyondAngleStartTime = DateTime.UtcNow;
                        }
                    }
                    else
                    {
                        beyondAngleCount = 0;
                        beyondAngleStartTime = DateTime.MinValue;
                    }

                    if (beyondAngleCount >= 3 &&
                        (DateTime.UtcNow - beyondAngleStartTime).TotalSeconds > 2)
                    {
                        Logger.LogInformation("手柄移动：偏角过大，站定转向 {Target:F1}°", targetOrientation);
                        ReleaseMove(gamepad, ref leftStickHeld);
                        await rotateTask.WaitUntilRotatedTo((int)Math.Round(targetOrientation), 2);
                        gamepad.HoldLeftStick(0, 1.0);
                        leftStickHeld = true;
                        beyondAngleCount = 0;
                        beyondAngleStartTime = DateTime.MinValue;
                    }
                }

                if (!leftStickHeld)
                {
                    gamepad.HoldLeftStick(0, 1.0);
                    leftStickHeld = true;
                }

                await TaskControl.Delay(30, ct);
            }
        }
        finally
        {
            ReleaseMove(gamepad, ref leftStickHeld);
        }

        return GamepadMoveOutcome.Failed;
    }

    /// <summary>
    /// 起步转向：用右摇杆转到目标方位，误差 &lt;5°。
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

            var targetOrientation = GetScreenBearing(target, gamePosition.Value);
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

            gamepad.TurnByAngle(delta);
            await TaskControl.Delay(150, ct);
        }
    }

    /// <summary>
    /// 游戏坐标计算目标屏幕方位：
    /// 游戏 x 增大 = 图像向左，游戏 y 增大 = 图像向上。
    /// </summary>
    private static double GetScreenBearing(Waypoint target, Point2f gamePosition)
    {
        var imageDx = -(target.X - gamePosition.X);
        var imageDy = -(target.Y - gamePosition.Y);
        return NormalizeAngle(Math.Atan2(imageDy, imageDx) * 180.0 / Math.PI);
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
