using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Input.Backends.Gamepad;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Model.Area;
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

public class CameraRotateTask(CancellationToken ct)
{
    private readonly double _dpi = TaskContext.Instance().DpiScale;

    /// <summary>
    /// 向目标角度旋转
    /// </summary>
    /// <param name="targetOrientation"></param>
    /// <param name="imageRegion"></param>
    /// <returns></returns>
    public float RotateToApproach(float targetOrientation, ImageRegion imageRegion)
    {
        var cao = CameraOrientation.Compute(imageRegion.SrcMat);
        var diff = (cao - targetOrientation + 180) % 360 - 180;
        diff += diff < -180 ? 360 : 0;
        if (diff == 0)
        {
            return diff;
        }

        // 平滑的旋转视角
        // todo dpi 和分辨率都会影响转动速度
        double controlRatio = 1;
        if (Math.Abs(diff) > 90)
        {
            controlRatio = 4;
        }
        else if (Math.Abs(diff) > 30)
        {
            controlRatio = 3;
        }
        else if (Math.Abs(diff) > 5)
        {
            controlRatio = 2;
        }

        var gamepad = GamepadMode.Enabled ? InputHub.Backend as GamepadInputBackend : null;
        if (gamepad is not null)
        {
            // 手柄模式：鼠标移动会被忽略，改用右摇杆按角度转动视角
            Logger.LogDebug("手柄视角：当前 {Cao:F1}°，目标 {Target:F1}°，diff {Diff:F1}°",
                cao, targetOrientation, diff);
            // 逐帧连续修正：幅度按角度分档，模拟键鼠的 controlRatio
            var turn = -diff;
            var abs = Math.Abs(turn);
            if (abs > 5)
            {
                var magnitude =
                    abs > 90 ? 0.90 :
                    abs > 30 ? 0.70 :
                    abs > 5 ? 0.50 : 0.30;
                gamepad.HoldRightStick(Math.Sign(turn) * magnitude, 0);
            }
            else
            {
                gamepad.ReleaseRightStick();
            }

            Logger.LogDebug(
                "手柄转向：前 {Before:F1}°，目标 {Target:F1}°，diff {Diff:F1}°",
                cao, targetOrientation, diff);
            return diff;
        }

        InputHub.Foreground.Mouse.MoveMouseBy((int)Math.Round(-controlRatio * diff * _dpi), 0);
        return diff;
    }

    /// <summary>
    /// 转动视角到目标角度
    /// </summary>
    /// <param name="targetOrientation">目标角度</param>
    /// <param name="maxDiff">最大误差</param>
    /// <param name="maxTryTimes">最大尝试次数（超时时间）</param>
    /// <returns></returns>
    public async Task<bool> WaitUntilRotatedTo(int targetOrientation, int maxDiff, int maxTryTimes = 50)
    {
        bool isSuccessful = false;
        int count = 0;
        while (!ct.IsCancellationRequested)
        {
            using var screen = CaptureToRectArea();
            if (Math.Abs(RotateToApproach(targetOrientation, screen)) < maxDiff)
            {
                isSuccessful = true;
                break;
            }

            if (count > maxTryTimes)
            {
                Logger.LogWarning("视角转动到目标角度超时，停止转动");
                break;
            }

            await Delay(50, ct);
            count++;
        }
        return isSuccessful;
    }
}
