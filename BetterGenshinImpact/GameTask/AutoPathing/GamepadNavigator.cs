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

        var moveStartTime = DateTime.UtcNow;
        var lastPositionRecord = DateTime.UtcNow;
        var prevPositions = new List<Point2f>();
        var lastDistance = double.MaxValue;
        var noProgressCount = 0;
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

            if (position == default)
            {
                throw new Exception("手柄模式：初始位置识别失败");
            }

            var initialGamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
            if (initialGamePosition is null)
            {
                throw new Exception("手柄模式：初始位置转换失败");
            }

            // 先轻推左摇杆走一小段，让视角范围对齐角色朝向
            await NudgeAndAlignAsync(gamepad, target, map, mapName, mapMatchMethod, ct);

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

                var gamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
                if (gamePosition is null)
                {
                    await TaskControl.Delay(50, ct);
                    continue;
                }

                // 目标角度：0~359，逆时针（0=东、90=北）
                var frameTargetCcw = GetCcwBearing(target, gamePosition.Value);
                // 小地图屏幕角度：0=东、90=南（y 向下）
                var frameTargetScreen = Normalize360(360.0 - frameTargetCcw);

                var distance = Navigation.GetDistance(imageWaypoint, position);
                if (i % 20 == 0)
                {
                    var headingScreen = CameraOrientation.Compute(screen.SrcMat);
                    var headingCcw = Normalize360(360.0 - headingScreen);
                    var angleDelta = NormalizeAngle(frameTargetCcw - headingCcw);
                    Logger.LogInformation(
                        "手柄移动：游戏坐标({X:F1},{Y:F1})，JSON目标({TX:F1},{TY:F1})，目标角度 {Target:F1}°，当前角度 {Heading:F1}°，偏差 {Delta:F1}°，图像距离 {Distance:F1}",
                        gamePosition.Value.X, gamePosition.Value.Y, target.X, target.Y,
                        frameTargetCcw, headingCcw, angleDelta, distance);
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

                            var retryGamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(retryPosition);
                            if (retryGamePosition is not null)
                            {
                                var retryCcw = GetCcwBearing(target, retryGamePosition.Value);
                                var retryScreenAngle = Normalize360(360.0 - retryCcw);
                                var retryHeading = CameraOrientation.Compute(retryScreen.SrcMat);
                                var retryDelta = NormalizeAngle(retryScreenAngle - retryHeading);
                                if (Math.Abs(retryDelta) > 1)
                                {
                                    gamepad.TurnByAngle(retryDelta);
                                }
                            }
                            prevPositions.Clear();
                            beyondAngleCount = 0;
                            beyondAngleStartTime = DateTime.MinValue;
                            continue;
                        }
                    }
                }

                // 距离持续不减小：停下轻推一段重新对齐，再继续走
                if (distance < lastDistance - 0.5)
                {
                    noProgressCount = 0;
                }
                else
                {
                    noProgressCount++;
                }

                lastDistance = distance;
                if (noProgressCount > 20)
                {
                    ReleaseMove(gamepad, ref leftStickHeld);
                    Logger.LogInformation("手柄移动：距离未减小，轻推对齐后重新转向");
                    await NudgeAndAlignAsync(gamepad, target, map, mapName, mapMatchMethod, ct);
                    gamepad.HoldLeftStick(0, 1.0);
                    leftStickHeld = true;
                    noProgressCount = 0;
                    lastDistance = double.MaxValue;
                    continue;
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


    /// <summary>
    /// 左摇杆轻推一小段，让相机视角范围与角色朝向对齐；
    /// 然后用白色扇形中心计算与目标点的偏差并转动右摇杆。
    /// </summary>
    private static async Task NudgeAndAlignAsync(
        GamepadInputBackend gamepad,
        Waypoint target,
        ISceneMap map,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct)
    {
        // 轻推 300ms，让角色直走一小段
        gamepad.HoldLeftStick(0, 0.45);
        await TaskControl.Delay(300, ct);
        gamepad.ReleaseLeftStick();
        await TaskControl.Delay(150, ct);

        using var screen = TaskControl.CaptureToRectArea();
        var position = Navigation.GetPosition(screen, mapName, mapMatchMethod);
        if (position == default)
        {
            position = Navigation.GetPositionStable(screen, mapName, mapMatchMethod);
        }

        if (position == default)
        {
            return;
        }

        var gamePosition = map.ConvertImageCoordinatesToGenshinMapCoordinates(position);
        if (gamePosition is null)
        {
            return;
        }

        var targetCcw = GetCcwBearing(target, gamePosition.Value);
        var targetScreen = Normalize360(360.0 - targetCcw);
        var heading = CameraOrientation.Compute(screen.SrcMat);
        var delta = NormalizeAngle(targetScreen - heading);

        Logger.LogInformation(
            "手柄移动：轻推对齐后转向 游戏坐标({X:F1},{Y:F1})，当前 {Heading:F1}° 目标 {Target:F1}° 偏差 {Delta:F1}°",
            gamePosition.Value.X, gamePosition.Value.Y, heading, targetScreen, delta);

        if (Math.Abs(delta) > 1)
        {
            gamepad.TurnByAngle(delta);
        }

        await TaskControl.Delay(100, ct);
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

    /// <summary>
    /// 游戏坐标目标角度：0~359，逆时针（0=东、90=北）。
    /// </summary>
    private static double GetCcwBearing(Waypoint target, Point2f gamePosition)
    {
        var dx = target.X - gamePosition.X;
        var dy = target.Y - gamePosition.Y;
        return Normalize360(Math.Atan2(dy, dx) * 180.0 / Math.PI);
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
        var normalized = Math.IEEERemainder(angle, 360.0);
        if (normalized <= -180.0)
        {
            normalized += 360.0;
        }
        return normalized;
    }
}
