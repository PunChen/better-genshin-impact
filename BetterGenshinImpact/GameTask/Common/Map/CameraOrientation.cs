using BetterGenshinImpact.Core.Input.Backends.Gamepad;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.Camera;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using Point = OpenCvSharp.Point;

namespace BetterGenshinImpact.GameTask.Common.Map;

public class CameraOrientation
{
    private static readonly MiniMapPreprocessor _coV2 = new();
    
    /// <summary>
    /// 计算当前小地图摄像机朝向的角度
    /// </summary>
    /// <param name="mat">完整游戏截图彩色</param>
    /// <returns>角度</returns>
    public static float Compute(Mat mat)
    {
        var assets = MapAssets.Get(mat.Width, mat.Height);
        if (GamepadMode.Enabled)
        {
            using var gamepadMiniMap = new Mat(mat, assets.MimiMapRect);

            // 优先用玩家箭头（青色三角形）：实测转动 90° 时箭头角度同步变化
            var arrowAngle = ComputeByMinimapArrow(gamepadMiniMap);
            if (arrowAngle >= 0)
            {
                return arrowAngle;
            }

            // 箭头不可见时退回白色扇形
            var sectorAngle = ComputeByMinimapSector(gamepadMiniMap);
            if (sectorAngle >= 0)
            {
                return sectorAngle;
            }
        }

        using var mimiMap = assets.GetMiniMapMat(mat);
        return ComputeMiniMap(mimiMap);
    }

    /// <summary>
    /// 通过小地图中心的白色扇形计算朝向。
    /// 扇形区域饱和度最低，取环带内饱和度最小的角度作为相机朝向。
    /// 返回屏幕角度：0=东、90=南、180=西、270=北（y 向下）。
    /// </summary>
    public static float ComputeByMinimapSector(Mat miniMap)
    {
        var width = miniMap.Width;
        var height = miniMap.Height;
        if (width < 40 || height < 40)
        {
            return -1;
        }

        var centerX = width / 2f;
        var centerY = height / 2f;
        var radiusMin = width * 0.12f;
        var radiusMax = width * 0.42f;
        var radiusMinSq = radiusMin * radiusMin;
        var radiusMaxSq = radiusMax * radiusMax;

        var saturationSum = new double[360];
        var sampleCount = new int[360];

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var dx = x - centerX;
                var dy = y - centerY;
                var distanceSq = dx * dx + dy * dy;
                if (distanceSq < radiusMinSq || distanceSq > radiusMaxSq)
                {
                    continue;
                }

                var pixel = miniMap.At<Vec3b>(y, x);
                var b = pixel.Item0;
                var g = pixel.Item1;
                var r = pixel.Item2;
                var maxChannel = Math.Max(b, Math.Max(g, r));
                var minChannel = Math.Min(b, Math.Min(g, r));
                var saturation = maxChannel <= 0 ? 0 : (maxChannel - minChannel) / (double)maxChannel;

                var degree = (int)((Math.Atan2(dy, dx) * 180.0 / Math.PI + 360) % 360);
                saturationSum[degree] += saturation;
                sampleCount[degree]++;
            }
        }

        var profile = new double[360];
        for (var i = 0; i < 360; i++)
        {
            profile[i] = sampleCount[i] > 0 ? saturationSum[i] / sampleCount[i] : 1.0;
        }

        // 平滑，避免单个地图图标的干扰
        var smoothed = new double[360];
        for (var i = 0; i < 360; i++)
        {
            var sum = 0.0;
            for (var k = -6; k <= 6; k++)
            {
                sum += profile[(i + k + 360) % 360];
            }

            smoothed[i] = sum / 13.0;
        }

        var bestAngle = 0;
        var bestSaturation = double.MaxValue;
        var meanSaturation = 0.0;
        for (var i = 0; i < 360; i++)
        {
            meanSaturation += smoothed[i];
            if (smoothed[i] < bestSaturation)
            {
                bestSaturation = smoothed[i];
                bestAngle = i;
            }
        }

        meanSaturation /= 360.0;
        Debug.WriteLine(
            $"手柄小地图扇形朝向：{bestAngle}°，饱和度 {bestSaturation:F3}，平均 {meanSaturation:F3}");
        return bestAngle;
    }

    /// <summary>
    /// 计算当前小地图摄像机朝向的角度
    /// </summary>
    /// <param name="mat">小地图彩色图</param>
    /// <returns>角度</returns>
    /// <summary>
    /// 通过小地图中心的青色玩家箭头计算朝向。
    /// 以青色像素质心为原点，离质心最远的青色点作为箭头尖端。
    /// 返回屏幕角度：0=东、90=南、180=西、270=北（y 向下）。
    /// </summary>
    public static float ComputeByMinimapArrow(Mat miniMap)
    {
        var width = miniMap.Width;
        var height = miniMap.Height;
        if (width < 40 || height < 40)
        {
            return -1;
        }

        var centerX = width / 2f;
        var centerY = height / 2f;
        var radius = width * 0.20f;
        var radiusSq = radius * radius;

        var cyanPoints = new List<Point2f>();
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var dx = x - centerX;
                var dy = y - centerY;
                if (dx * dx + dy * dy > radiusSq)
                {
                    continue;
                }

                var pixel = miniMap.At<Vec3b>(y, x);
                var b = pixel.Item0;
                var g = pixel.Item1;
                var r = pixel.Item2;
                if (b > 150 && g > 130 && r < 110)
                {
                    cyanPoints.Add(new Point2f(x, y));
                }
            }
        }

        if (cyanPoints.Count < 20)
        {
            return -1;
        }

        var sumX = 0f;
        var sumY = 0f;
        foreach (var point in cyanPoints)
        {
            sumX += point.X;
            sumY += point.Y;
        }

        var centerOfMassX = sumX / cyanPoints.Count;
        var centerOfMassY = sumY / cyanPoints.Count;

        var tipX = centerOfMassX;
        var tipY = centerOfMassY;
        var maxDistanceSq = -1f;
        foreach (var point in cyanPoints)
        {
            var dx = point.X - centerOfMassX;
            var dy = point.Y - centerOfMassY;
            var distanceSq = dx * dx + dy * dy;
            if (distanceSq > maxDistanceSq)
            {
                maxDistanceSq = distanceSq;
                tipX = point.X;
                tipY = point.Y;
            }
        }

        if (maxDistanceSq <= 25)
        {
            return -1;
        }

        var angle = (float)(Math.Atan2(tipY - centerOfMassY, tipX - centerOfMassX) * 180.0 / Math.PI);
        if (angle < 0)
        {
            angle += 360;
        }

        Debug.WriteLine("手柄小地图箭头角度：" + angle.ToString("F1") + "，tip=(" + tipX.ToString("F0") + "," + tipY.ToString("F0") + ")，质心=(" + centerOfMassX.ToString("F0") + "," + centerOfMassY.ToString("F0") + ")");
        return angle;
    }

    public static float ComputeMiniMap(Mat mat)
    {
       var (angle, confidence)  = _coV2.PredictRotationWithConfidence(mat);
       if (confidence < 0.2)
       {
           Debug.WriteLine($"置信度过低, {confidence}<0.2, 不可靠视角 {angle}");
           Cv2.CvtColor(mat, mat, ColorConversionCodes.BGR2GRAY);
           return CameraOrientationFromGia.ComputeMiniMap(mat);
       }
       return angle;
    }

    public static void DrawDirection(ImageRegion region, double angle, string name = "camera", Pen? pen = null)
    {
        // 绘图
        var scale = TaskContext.Instance().SystemInfo.AssetScale;
        const int r = 100;
        var center = new Point(168 * scale, 125 * scale); // 地图中心点 后续建议调整
        var x1 = center.X + r * Math.Cos(angle * Math.PI / 180);
        var y1 = center.Y + r * Math.Sin(angle * Math.PI / 180);

        // var line = new LineDrawable(center, new Point(x1, y1))
        // {
        //     Pen = new Pen(Color.Yellow, 1)
        // };
        // VisionContext.Instance().DrawContent.PutLine("camera", line);

        pen ??= new Pen(Color.Yellow, 1);

        region.DrawLine(center.X, center.Y, (int)x1, (int)y1, name, pen);
    }
}
