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
/// 手柄寻路：
/// 1. 计算 C→T 角度 A1 与白色扇形中线角度 A2；
/// 2. 右摇杆小步闭环旋转，每次重新识别 A2，直到 |A1-A2| &lt; 5°；
/// 3. 左摇杆前进，按距离调整推力；
/// 4. 距离连续增大时，左摇杆下微动 + RS 回正，再重新对准。
/// </summary>
public static class GamepadNavigator
{
    private const double ArriveDistance = 3;
    private const double FarDistance = 20;
    private const double NearDistance = 8;
    private const int MaxAlignPulses = 40;
    private const int MaxNoChangePulses = 8;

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

        // 1. 当前点
        var currentGame = await DetectGamePositionAsync(map, mapName, mapMatchMethod);
        if (currentGame is null)
        {
            throw new Exception("手柄模式：当前位置识别失败");
        }

        if (Distance(currentGame.Value, targetGame) < ArriveDistance)
        {
            return GamepadMoveOutcome.Arrived;
        }

        // 2. A1：C→T 相对 X 正方向、逆时针 0~360
        var a1 = Normalize360(Math.Atan2(
            targetGame.Y - currentGame.Value.Y,
            targetGame.X - currentGame.Value.X) * 180.0 / Math.PI);

        Logger.LogInformation(
            "手柄移动：C=({CX:F1},{CY:F1}) T=({TX:F1},{TY:F1}) A1={A1:F1}°",
            currentGame.Value.X, currentGame.Value.Y, targetGame.X, targetGame.Y, a1);

        // 3. 右摇杆小步旋转，直到白色扇形中线对准 A1
        var aligned = await AlignAsync(gamepad, a1, mapName, mapMatchMethod, ct);
        if (!aligned)
        {
            Logger.LogWarning("手柄移动：角度对准失败，停止移动");
            return GamepadMoveOutcome.Failed;
        }

        // 4. 距离闭环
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

                // 距离连续增大：方向反了，左摇杆下微动 + RS 回正，再重新对准
                if (increaseCount >= 5)
                {
                    Logger.LogWarning("手柄移动：距离连续增大，执行反向微动 + RS 回正");
                    gamepad.ReleaseLeftStick();

                    gamepad.HoldLeftStick(0, -0.45);
                    await TaskControl.Delay(150, ct);
                    gamepad.ReleaseLeftStick();

                    gamepad.PressButton(GamepadButton.RightThumb, 100);
                    await TaskControl.Delay(200, ct);

                    var moved = await DetectGamePositionAsync(map, mapName, mapMatchMethod);
                    if (moved is null)
                    {
                        return GamepadMoveOutcome.Failed;
                    }

                    currentGame = moved;
                    a1 = Normalize360(Math.Atan2(
                        targetGame.Y - currentGame.Value.Y,
                        targetGame.X - currentGame.Value.X) * 180.0 / Math.PI);

                    if (!await AlignAsync(gamepad, a1, mapName, mapMatchMethod, ct))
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

                // 距离越远推得越满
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
    /// 右摇杆小步闭环对准 A1。
    /// </summary>
    private static async Task<bool> AlignAsync(
        GamepadInputBackend gamepad,
        double a1,
        string mapName,
        string mapMatchMethod,
        CancellationToken ct)
    {
        var noChangeCount = 0;
        var lastDiff = 0.0;

        for (var attempt = 0; attempt < MaxAlignPulses; attempt++)
        {
            using var screen = TaskControl.CaptureToRectArea();
            var a2Screen = CameraOrientation.Compute(screen.SrcMat);
            if (a2Screen < 0)
            {
                Logger.LogWarning("手柄移动：白色扇形中线识别失败");
                return false;
            }

            var a2 = Normalize360(360.0 - a2Screen);
            var diff = NormalizeAngle(a1 - a2);

            if (Math.Abs(diff) < 5)
            {
                Logger.LogInformation(
                    "手柄移动：角度已对准 A1={A1:F1}° A2={A2:F1}° diff={Diff:F1}°",
                    a1, a2, diff);
                return true;
            }

            // 近距离加大脉冲；连续无变化时逐级加大
            var near = Math.Abs(diff) < 15;
            var magnitude = near ? 0.6 : 0.35;
            var duration = near
                ? 150
                : Math.Clamp((int)(Math.Abs(diff) * 1.5), 80, 200);

            var escalation = Math.Min(noChangeCount / 2, 3);
            magnitude = Math.Min(0.9, magnitude + escalation * 0.1);
            duration = Math.Min(300, duration + escalation * 30);

            if (lastDiff != 0 && Math.Sign(diff) != Math.Sign(lastDiff))
            {
                duration = Math.Max(50, duration / 2);
            }

            var stickX = -Math.Sign(diff) * magnitude;
            lastDiff = diff;

            Logger.LogInformation(
                "手柄移动：右摇杆脉冲前 A1={A1:F1}° A2={A2:F1}° diff={Diff:F1}° stickX={X:F2} 幅度={Mag:F2} 时长={D}ms 无变化次数={NoChange} 加强={Escalation}",
                a1, a2, diff, stickX, magnitude, duration, noChangeCount, escalation);

            gamepad.SetRightStick(stickX, 0, duration);
            await TaskControl.Delay(150, ct);

            using var afterScreen = TaskControl.CaptureToRectArea();
            var afterA2Screen = CameraOrientation.Compute(afterScreen.SrcMat);
            var afterA2 = afterA2Screen < 0 ? -1 : Normalize360(360.0 - afterA2Screen);
            var change = afterA2 < 0 ? 0 : NormalizeAngle(afterA2 - a2);

            Logger.LogInformation(
                "手柄移动：右摇杆脉冲后 A2={A2:F1}° 变化={Change:F1}°",
                afterA2, change);

            if (afterA2 >= 0 && Math.Abs(change) < 0.5)
            {
                noChangeCount++;
                if (noChangeCount >= MaxNoChangePulses)
                {
                    Logger.LogWarning(
                        "手柄移动：右摇杆连续 {N} 次脉冲后 A2 无变化，停止对准",
                        noChangeCount);
                    return false;
                }
            }
            else
            {
                noChangeCount = 0;
            }
        }

        return false;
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
