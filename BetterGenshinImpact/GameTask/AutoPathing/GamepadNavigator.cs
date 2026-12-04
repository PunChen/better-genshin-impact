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
/// 手柄寻路，严格镜像键鼠 PathExecutor.MoveTo：
/// 1. 每个路径点开始先 WaitUntilRotatedTo(5)；
/// 2. 按住左摇杆前进；
/// 3. 每帧重新计算 targetOrientation，右摇杆比例修正；
/// 4. 距离 &lt; 4 到达；
/// 5. 距离 &gt; 20 疾跑；
/// 6. EndAction 优先。
/// </summary>
public static class GamepadNavigator
{
    private const double ArriveDistance = 4;
    private const double SprintDistance = 20;
    private const int MaxRotateAttempts = 40;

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
        var targetImagePoint = map.ConvertGenshinMapCoordinatesToImageCoordinates(targetGame);
        var targetImageWaypoint = new Waypoint
        {
            X = targetImagePoint.X,
            Y = targetImagePoint.Y,
            Type = target.Type
        };

        var startedAt = DateTime.UtcNow;
        var sprinting = false;
        var leftStickHeld = false;

        try
        {
            // 与键鼠一致：每个点开始先对准
            if (!await RotateToTargetAsync(
                    gamepad, targetImageWaypoint, mapName, mapMatchMethod, maxDiff: 5, ct))
            {
                Logger.LogWarning("手柄移动：初始对准失败");
                return GamepadMoveOutcome.Failed;
            }

            gamepad.HoldLeftStick(0, 1.0);
            leftStickHeld = true;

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
                Logger.LogInformation(
                    "手柄移动：游戏坐标({X:F1},{Y:F1}) 目标({TX:F1},{TY:F1}) 距离 {D:F1}",
                    game.Value.X, game.Value.Y, targetGame.X, targetGame.Y, distance);

                // 与键鼠一致：distance < 4 到达
                if (distance < ArriveDistance)
                {
                    Logger.LogInformation("手柄移动：到达目标点，距离 {D:F1}", distance);
                    return GamepadMoveOutcome.Arrived;
                }

                // 与键鼠一致：每帧重新计算目标朝向并连续修正
                var targetOrientation = Navigation.GetTargetOrientation(targetImageWaypoint, position);
                var cameraOrientation = CameraOrientation.Compute(screen.SrcMat);
                if (cameraOrientation >= 0)
                {
                    var diff = NormalizeAngle(targetOrientation - cameraOrientation);
                    var abs = Math.Abs(diff);
                    if (abs > 2)
                    {
                        var magnitude =
                            abs > 90 ? 0.90 :
                            abs > 30 ? 0.70 :
                            abs > 5 ? 0.50 : 0.30;
                        gamepad.HoldRightStick(Math.Sign(diff) * magnitude, 0);
                    }
                    else
                    {
                        gamepad.ReleaseRightStick();
                    }
                }

                // 与键鼠一致：距离 >20 疾跑
                if (distance > SprintDistance && !sprinting)
                {
                    gamepad.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyDown);
                    sprinting = true;
                }
                else if (distance <= SprintDistance && sprinting)
                {
                    gamepad.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
                    sprinting = false;
                }

                if ((DateTime.UtcNow - startedAt).TotalSeconds > timeoutSeconds)
                {
                    throw new Exception($"手柄模式：移动超时（距离 {distance:F1}）");
                }

                await TaskControl.Delay(30, ct);
            }
        }
        finally
        {
            gamepad.ReleaseRightStick();

            if (sprinting)
            {
                gamepad.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
            }

            if (leftStickHeld)
            {
                gamepad.ReleaseLeftStick();
            }
        }

        return GamepadMoveOutcome.Failed;
    }

    /// <summary>
    /// 镜像键鼠 WaitUntilRotatedTo：右摇杆小步闭环，直到角度差 &lt;= maxDiff。
    /// </summary>
    private static async Task<bool> RotateToTargetAsync(
        GamepadInputBackend gamepad,
        Waypoint targetImageWaypoint,
        string mapName,
        string mapMatchMethod,
        int maxDiff,
        CancellationToken ct)
    {
        var lastCamera = double.NaN;
        var noChangeCount = 0;

        for (var attempt = 0; attempt < MaxRotateAttempts; attempt++)
        {
            using var screen = TaskControl.CaptureToRectArea();
            var position = Navigation.GetPosition(screen, mapName, mapMatchMethod);
            if (position == default)
            {
                await TaskControl.Delay(50, ct);
                continue;
            }

            var targetOrientation = Navigation.GetTargetOrientation(targetImageWaypoint, position);
            var cameraOrientation = CameraOrientation.Compute(screen.SrcMat);
            if (cameraOrientation < 0)
            {
                return false;
            }

            if (!double.IsNaN(lastCamera) && Math.Abs(cameraOrientation - lastCamera) < 0.5)
            {
                noChangeCount++;
            }
            else
            {
                noChangeCount = 0;
            }

            lastCamera = cameraOrientation;

            var diff = NormalizeAngle(targetOrientation - cameraOrientation);
            Logger.LogInformation(
                "手柄移动：初始对准 target={Target:F1}° camera={Camera:F1}° diff={Diff:F1}° attempt={Attempt} noChange={NoChange}",
                targetOrientation, cameraOrientation, diff, attempt, noChangeCount);

            if (Math.Abs(diff) <= maxDiff)
            {
                return true;
            }

            RotateCameraByDiff(gamepad, diff, noChangeCount);
            await TaskControl.Delay(150, ct);
        }

        return false;
    }

    private static void RotateCameraByDiff(
        GamepadInputBackend gamepad,
        double diff,
        int noChangeCount = 0)
    {
        var abs = Math.Abs(diff);
        double magnitude;
        int duration;

        if (abs > 15)
        {
            magnitude = 0.6;
            duration = Math.Clamp((int)(abs * 2), 80, 250);
        }
        else
        {
            magnitude = 0.4;
            duration = 50;
        }

        // 连续无变化时逐级加强
        var escalation = Math.Min(noChangeCount / 2, 3);
        magnitude = Math.Min(0.9, magnitude + escalation * 0.1);
        duration = Math.Min(350, duration + escalation * 50);

        // 屏幕角顺时针增大，diff>0 需要右转 → 右摇杆右推
        var stickX = Math.Sign(diff) * magnitude;
        Logger.LogInformation(
            "手柄移动：相机脉冲 diff={Diff:F1}° stickX={X:F2} 时长={D}ms noChange={NoChange}",
            diff, stickX, duration, noChangeCount);

        gamepad.SetRightStick(stickX, 0, duration);
    }

    private static double Distance(Point2f a, Point2f b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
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
