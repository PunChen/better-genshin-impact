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
        return ComputeByMiniMap(mat, assets.MimiMapRect);
    }

    /// <summary>
    /// 按指定小地图矩形裁剪、缩放，再复用键鼠模式的极坐标边缘投票算法。
    /// 键鼠与手柄共用此入口，仅裁剪矩形不同。
    /// </summary>
    public static float ComputeByMiniMap(Mat mat, Rect miniMapRect)
    {
        using var miniMap = new Mat(mat, miniMapRect);
        if (miniMap.Width == MapAssets.MiniMapReferenceSize
            && miniMap.Height == MapAssets.MiniMapReferenceSize)
        {
            return ComputeMiniMap(miniMap.Clone());
        }

        using var normalized = new Mat();
        Cv2.Resize(miniMap, normalized,
            new OpenCvSharp.Size(MapAssets.MiniMapReferenceSize, MapAssets.MiniMapReferenceSize));
        return ComputeMiniMap(normalized);
    }

    /// <summary>
    /// 手柄模式：裁出手柄小地图，缩放到键盘参考尺寸后，
    /// 复用键鼠模式的极坐标边缘投票算法。
    /// </summary>
    public static float ComputeByGamepadMiniMap(Mat mat)
    {
        var assets = MapAssets.Get(mat.Width, mat.Height);
        return ComputeByMiniMap(mat, assets.MimiMapRect);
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

        var white = new bool[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = miniMap.At<Vec3b>(y, x);
                var b = pixel.Item0;
                var g = pixel.Item1;
                var r = pixel.Item2;
                var max = Math.Max(b, Math.Max(g, r));
                var min = Math.Min(b, Math.Min(g, r));
                white[y * width + x] = max > 175 && max - min < 45;
            }
        }

        var centerX = width / 2f;
        var centerY = height / 2f;
        var score = new double[360];
        for (var degree = 0; degree < 360; degree++)
        {
            var rad = degree * Math.PI / 180.0;
            var count = 0;
            var total = 0;
            for (var radius = 12; radius <= 70; radius++)
            {
                var x = (int)Math.Round(centerX + radius * Math.Cos(rad));
                var y = (int)Math.Round(centerY + radius * Math.Sin(rad));
                if (x < 0 || x >= width || y < 0 || y >= height)
                {
                    continue;
                }

                total++;
                if (white[y * width + x])
                {
                    count++;
                }
            }

            score[degree] = total > 0 ? (double)count / total : 0;
        }

        // 平滑，抑制地图道路的单点噪声
        var smoothed = new double[360];
        for (var i = 0; i < 360; i++)
        {
            var sum = 0.0;
            for (var k = -4; k <= 4; k++)
            {
                sum += score[(i + k + 360) % 360];
            }

            smoothed[i] = sum / 9.0;
        }

        var peaks = new List<(int Angle, double Score)>();
        for (var i = 0; i < 360; i++)
        {
            if (smoothed[i] >= 0.30
                && smoothed[i] >= smoothed[(i - 1 + 360) % 360]
                && smoothed[i] > smoothed[(i + 1) % 360])
            {
                peaks.Add((i, smoothed[i]));
            }
        }

        peaks.Sort((a, b) => b.Score.CompareTo(a.Score));

        var bestAngle = -1.0;
        var bestScore = -1.0;
        for (var i = 0; i < Math.Min(peaks.Count, 10); i++)
        {
            for (var j = i + 1; j < Math.Min(peaks.Count, 10); j++)
            {
                var a = peaks[i].Angle;
                var b = peaks[j].Angle;
                var rawDiff = Math.Abs(a - b);
                var diff = Math.Min(rawDiff, 360 - rawDiff);
                if (diff < 60 || diff > 120)
                {
                    continue;
                }

                var sum = peaks[i].Score + peaks[j].Score;
                if (sum <= bestScore)
                {
                    continue;
                }

                bestScore = sum;
                var bisector = (a + b) / 2.0;
                if (rawDiff > 180)
                {
                    bisector = (bisector + 180) % 360;
                }

                bestAngle = bisector;
            }
        }

        if (bestAngle >= 0)
        {
            Debug.WriteLine("手柄小地图白线角平分线：" + bestAngle.ToString("F1"));
            return (float)bestAngle;
        }

        return -1;
    }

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
