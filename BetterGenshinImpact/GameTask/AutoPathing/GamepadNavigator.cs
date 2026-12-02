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
/// 手柄模式移动到指定游戏坐标的标准流程：
/// 小地图定位 → 计算目标角度 → 右摇杆转到目标角度 → 左摇杆持续前推走过去。
/// </summary>
public static class GamepadNavigator
{
    /// <summary>
    /// 手柄模式移动到指定游戏坐标。
    /// </summary>
    /// <param name="gameX">目标游戏坐标 X</param>
    /// <param name="gameY">目标游戏坐标 Y</param>
    /// <param name="mapName">地图名称</param>
    /// <param name="mapMatchMethod">地图匹配方式</param>
    /// <param name="ct">取消令牌</param>
    /// <param name="arriveDistance">到达判定距离</param>
    /// <param name="heavyPushDistance">超过该距离使用重推（跑），否则轻推（走）</param>
    /// <param name="timeoutSeconds">超时时间</param>
    /// <param name="stopCondition">每轮识别后调用，返回 true 表示已交互，立即停止移动</param>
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
        var imagePoint = map.ConvertGenshinMapCoordinatesToImageCoordinates(
            new Point2f((float)gameX, (float)gameY));
        var imageWaypoint = new Waypoint { X = imagePoint.X, Y = imagePoint.Y };

        var gamepad = InputHub.Backend as GamepadInputBackend;
        var startTime = DateTime.UtcNow;
        var leftStickHeld = false;
        var directionReady = false;
        var stickX = 0.0;
        var stickY = 0.0;
        var lastDistance = double.MaxValue;
        var noProgressCount = 0;

        try
        {
            for (var i = 0; i < 600 && !ct.IsCancellationRequested; i++)
            {
                using var ra = TaskControl.CaptureToRectArea();

                // 先检查交互条件：键盘模式每帧都会检查 EndAction，这里同样在移动中检查
                if (stopCondition is not null && stopCondition(ra))
                {
                    Logger.LogInformation("手柄移动：识别到交互条件，停止移动");
                    return GamepadMoveOutcome.Interacted;
                }

                var position = Navigation.GetPositionStable(ra, mapName, mapMatchMethod);
                if (position == default)
                {
                    // 位置识别失败时松开摇杆，避免盲走
                    if (leftStickHeld)
                    {
                        ReleaseMove(gamepad, ref leftStickHeld);
                    }

                    Logger.LogWarning("手柄移动：当前位置识别失败，暂停移动等待重新识别");
                    await TaskControl.Delay(150, ct);
                    continue;
                }

                var distance = Navigation.GetDistance(imageWaypoint, position);
                if (i % 10 == 0)
                {
                    Logger.LogInformation("手柄移动：识别到位置({X:F1},{Y:F1})，目标({TX:F1},{TY:F1})，距离 {Distance:F1}",
                        position.X, position.Y, imageWaypoint.X, imageWaypoint.Y, distance);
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

                // 只在进入新路径点或长时间没有前进时计算一次方向，不每帧检查相机角度
                if (!directionReady || noProgressCount > 40)
                {
                    var targetOrientation = Navigation.GetTargetOrientation(imageWaypoint, position);
                    var cameraOrientation = CameraOrientation.Compute(ra.SrcMat);
                    var relativeAngle = NormalizeAngle(targetOrientation - cameraOrientation + 90);
                    var relativeRad = relativeAngle * Math.PI / 180.0;

                    stickX = Math.Sin(relativeRad);
                    stickY = -Math.Cos(relativeRad);
                    directionReady = true;
                    noProgressCount = 0;

                    Logger.LogInformation(
                        "手柄移动：锁定方向 相机 {Camera:F1}°，目标 {Target:F1}°，相对 {Relative:F1}°，摇杆({X:F2},{Y:F2})",
                        cameraOrientation, targetOrientation, relativeAngle, stickX, stickY);
                }

                // 进度检测：距离减少不足时累计，长时间不前进才重新计算一次方向
                if (distance < lastDistance - 0.5)
                {
                    noProgressCount = 0;
                }
                else
                {
                    noProgressCount++;
                }

                lastDistance = distance;

                var magnitude = distance > heavyPushDistance ? 1.0 : 0.45;
                if (gamepad is not null)
                {
                    gamepad.HoldLeftStick(stickX * magnitude, stickY * magnitude);
                }
                else
                {
                    InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                }

                leftStickHeld = true;
                await TaskControl.Delay(100, ct);
            }
        }
        finally
        {
            if (gamepad is not null)
            {
                gamepad.ReleaseLeftStick();
            }
            else
            {
                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            }
        }

        return GamepadMoveOutcome.Failed;
    }

    private static void ReleaseMove(GamepadInputBackend? gamepad, ref bool leftStickHeld)
    {
        if (!leftStickHeld)
        {
            return;
        }

        if (gamepad is not null)
        {
            gamepad.ReleaseLeftStick();
        }
        else
        {
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        }

        leftStickHeld = false;
    }

    private static double NormalizeAngle(double angle)
    {
        angle %= 360;
        if (angle > 180)
        {
            angle -= 360;
        }
        else if (angle < -180)
        {
            angle += 360;
        }

        return angle;
    }
}
