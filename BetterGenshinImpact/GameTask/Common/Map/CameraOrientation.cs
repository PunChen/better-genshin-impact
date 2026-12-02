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
            // 手柄小地图用直接检测玩家箭头的方式，避免旋转模型在缩放/图标干扰下输出错误角度
            using var gamepadMiniMap = new Mat(mat, assets.MimiMapRect);
            var arrowAngle = ComputeByMinimapArrow(gamepadMiniMap);
            if (arrowAngle >= 0)
            {
                return arrowAngle;
            }
        }

        using var mimiMap = assets.GetMiniMapMat(mat);
        return ComputeMiniMap(mimiMap);
    }

    /// <summary>
    /// 通过小地图上的玩家箭头直接计算相机朝向。
    /// 白色菱形为玩家位置，青色三角为朝向，返回角度 0=东、90=北（与路径朝向一致）。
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
        var radius = width * 0.45f;
        var radiusSq = radius * radius;

        var cyanPoints = new List<Point2f>();
        var whitePoints = new List<(float X, float Y, float DistanceSq)>();

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var dx = x - centerX;
                var dy = y - centerY;
                var distanceSq = dx * dx + dy * dy;
                if (distanceSq > radiusSq)
                {
                    continue;
                }

                var pixel = miniMap.At<Vec3b>(y, x);
                var b = pixel.Item0;
                var g = pixel.Item1;
                var r = pixel.Item2;

                if (b > 140 && g > 120 && r < 120)
                {
                    cyanPoints.Add(new Point2f(x, y));
                }
                else if (r > 200 && g > 200 && b > 200)
                {
                    whitePoints.Add((x, y, distanceSq));
                }
            }
        }

        if (cyanPoints.Count < 20)
        {
            return -1;
        }

        // 取离中心最近的一圈白色像素作为玩家标记，避免被远处图标干扰
        float whiteX = centerX;
        float whiteY = centerY;
        if (whitePoints.Count > 0)
        {
            whitePoints.Sort((a, b2) => a.DistanceSq.CompareTo(b2.DistanceSq));
            var take = Math.Min(60, whitePoints.Count);
            var sumX = 0f;
            var sumY = 0f;
            for (var i = 0; i < take; i++)
            {
                sumX += whitePoints[i].X;
                sumY += whitePoints[i].Y;
            }

            whiteX = sumX / take;
            whiteY = sumY / take;
        }

        // 青色三角形离玩家最远的点作为箭头尖端
        var tipX = whiteX;
        var tipY = whiteY;
        var maxDistanceSq = -1f;
        foreach (var point in cyanPoints)
        {
            var dx = point.X - whiteX;
            var dy = point.Y - whiteY;
            var distanceSq = dx * dx + dy * dy;
            if (distanceSq > maxDistanceSq)
            {
                maxDistanceSq = distanceSq;
                tipX = point.X;
                tipY = point.Y;
            }
        }

        if (maxDistanceSq <= 1)
        {
            return -1;
        }

        var angle = (float)(Math.Atan2(-(tipY - whiteY), tipX - whiteX) * 180.0 / Math.PI);
        if (angle < 0)
        {
            angle += 360;
        }

        Debug.WriteLine($"手柄小地图箭头角度：{angle:F1}，tip=({tipX:F0},{tipY:F0})，player=({whiteX:F0},{whiteY:F0})");
        return angle;
    }

    /// <summary>
    /// 计算当前小地图摄像机朝向的角度
    /// </summary>
    /// <param name="mat">小地图彩色图</param>
    /// <returns>角度</returns>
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
