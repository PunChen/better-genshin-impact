using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Input.Backends.Gamepad;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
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
/// 手柄版本的单路径点移动，严格复用键鼠 PathExecutor.MoveTo 的流程：
/// 初始转向 → 按住前进 → 每帧识别位置/距离/目标方位 → 边走边修正视角 → 到达/超时/卡死处理。
/// 仅将 W 键替换为左摇杆、鼠标转视角替换为右摇杆。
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
        var imagePoint = map.ConvertGenshinMapCoordinatesToImageCoordinates(
            new Point2f((float)target.X, (float)target.Y));
        var imageWaypoint = new Waypoint { X = imagePoint.X, Y = imagePoint.Y };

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
            // 键鼠：GetPositionAndTime + GetTargetOrientation + WaitUntilRotatedTo(5)
            Point2f position;
            using (var initialScreen = TaskControl.CaptureToRectArea())
            {
                position = Navigation.GetPosition(initialScreen, mapName, mapMatchMethod);
                if (position == default)
                {
                    position = Navigation.GetPositionStable(initialScreen, mapName, mapMatchMethod);
                }
            }

            var targetOrientation = Navigation.GetTargetOrientation(imageWaypoint, position);
            await rotateTask.WaitUntilRotatedTo(targetOrientation, 5);

            // 键鼠：按下 W，一直走
            gamepad.HoldLeftStick(0, 1.0);
            leftStickHeld = true;

            for (var i = 0; i < 5000 && !ct.IsCancellationRequested; i++)
            {
                if (!leftStickHeld)
                {
                    gamepad.HoldLeftStick(0, 1.0);
                    leftStickHeld = true;
                }

                if ((DateTime.UtcNow - moveStartTime).TotalSeconds > timeoutSeconds)
                {
                    throw new Exception("手柄模式：路径点执行超时");
                }

                using var screen = TaskControl.CaptureToRectArea();

                // 键鼠：EndJudgment(screen)
                if (stopCondition is not null && stopCondition(screen))
                {
                    Logger.LogInformation("手柄移动：识别到交互条件，停止移动");
                    return GamepadMoveOutcome.Interacted;
                }

                // 键鼠：GetPositionAndTime
                position = Navigation.GetPosition(screen, mapName, mapMatchMethod);
                if (position == default)
                {
                    position = Navigation.GetPositionStable(screen, mapName, mapMatchMethod);
                }

                if (position == default)
                {
                    Logger.LogWarning("手柄移动：位置识别失败");
                    await TaskControl.Delay(50, ct);
                    continue;
                }

                var distance = Navigation.GetDistance(imageWaypoint, position);
                if (i % 20 == 0)
                {
                    var gamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
                    if (gamePosition is not null)
                    {
                        Logger.LogInformation(
                            "手柄移动：游戏坐标({X:F1},{Y:F1})，JSON目标({TX:F1},{TY:F1})，图像距离 {Distance:F1}",
                            gamePosition.Value.X, gamePosition.Value.Y, target.X, target.Y, distance);
                    }
                }

                // 键鼠：距离 <4 到达
                if (distance < 4)
                {
                    Logger.LogInformation("手柄移动：到达路径点附近，距离 {Distance:F1}", distance);
                    return GamepadMoveOutcome.Arrived;
                }

                // 键鼠：距离过远重试
                if (distance > 500)
                {
                    Logger.LogWarning("手柄移动：距离过远({Distance:F1})，重置定位", distance);
                    Navigation.Reset();
                    await TaskControl.Delay(100, ct);
                    continue;
                }

                // 键鼠：每秒记录位置，连续 8 次位移 <3 判定卡死
                if ((DateTime.UtcNow - lastPositionRecord).TotalMilliseconds > 1000)
                {
                    lastPositionRecord = DateTime.UtcNow;
                    prevPositions.Add(position);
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

                            using var retryScreen = TaskControl.CaptureToRectArea();
                            var retryPosition = Navigation.GetPosition(retryScreen, mapName, mapMatchMethod);
                            if (retryPosition == default)
                            {
                                retryPosition = Navigation.GetPositionStable(retryScreen, mapName, mapMatchMethod);
                            }

                            var retryOrientation = Navigation.GetTargetOrientation(imageWaypoint, retryPosition);
                            await rotateTask.WaitUntilRotatedTo(retryOrientation, 5);
                            prevPositions.Clear();
                            beyondAngleCount = 0;
                            beyondAngleStartTime = DateTime.MinValue;
                            continue;
                        }
                    }
                }

                // 键鼠：每帧 RotateToApproach
                targetOrientation = Navigation.GetTargetOrientation(imageWaypoint, position);
                var diff = rotateTask.RotateToApproach(targetOrientation, screen);

                // 键鼠：偏角 >5° 持续 2 秒时松 W 站定转向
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
                        await rotateTask.WaitUntilRotatedTo(targetOrientation, 2);
                        gamepad.HoldLeftStick(0, 1.0);
                        leftStickHeld = true;
                        beyondAngleCount = 0;
                        beyondAngleStartTime = DateTime.MinValue;
                    }
                }

                // 键鼠：根据移动模式调整速度；合成台路径均为 walk，这里保持前进
                await TaskControl.Delay(50, ct);
            }
        }
        finally
        {
            ReleaseMove(gamepad, ref leftStickHeld);
        }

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
}
