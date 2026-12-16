using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HongguoClient.Qr;

/// <summary>把模块矩阵画成位图。零依赖, 直接写像素。</summary>
public static class QrRenderer
{
    /// <summary>
    /// 渲染二维码。
    /// </summary>
    /// <param name="matrix">模块矩阵, true = 深色</param>
    /// <param name="moduleSize">每个模块的像素边长, 必须是整数</param>
    /// <param name="quietZone">四周静区宽度(模块数), 规范要求至少 4</param>
    /// <param name="dpi">位图声明的 DPI, 传 96×缩放比 让位图像素与屏幕物理像素 1:1</param>
    public static BitmapSource Render(bool[,] matrix, int moduleSize = 8, int quietZone = 4, double dpi = 96.0)
    {
        var modules = matrix.GetLength(0);
        var total = (modules + (quietZone * 2)) * moduleSize;
        var stride = total * 4;
        var pixels = new byte[stride * total];

        // 白色背景(Bgr32: B, G, R, A)
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = 255;
            pixels[offset + 1] = 255;
            pixels[offset + 2] = 255;
            pixels[offset + 3] = 255;
        }

        for (var my = 0; my < modules; my++)
        {
            for (var mx = 0; mx < modules; mx++)
            {
                if (!matrix[my, mx])
                {
                    continue;
                }

                var startX = (mx + quietZone) * moduleSize;
                var startY = (my + quietZone) * moduleSize;

                for (var y = startY; y < startY + moduleSize; y++)
                {
                    for (var x = startX; x < startX + moduleSize; x++)
                    {
                        var offset = (y * stride) + (x * 4);
                        pixels[offset] = 0;
                        pixels[offset + 1] = 0;
                        pixels[offset + 2] = 0;
                        pixels[offset + 3] = 255;
                    }
                }
            }
        }

        var bitmap = new WriteableBitmap(total, total, dpi, dpi, PixelFormats.Bgr32, null);
        bitmap.WritePixels(new Int32Rect(0, 0, total, total), pixels, stride, 0);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// 按屏幕显示尺寸渲染: 模块边长取整数, 位图像素与物理像素 1:1, 不做任何缩放采样。
    /// 返回位图与它在 WPF 里应占的逻辑尺寸(DIP)。
    /// </summary>
    /// <param name="matrix">模块矩阵</param>
    /// <param name="scale">屏幕 DPI 缩放比(1.0 = 100%)</param>
    /// <param name="maxDevicePixels">二维码在屏幕上占的最大物理像素边长</param>
    public static (BitmapSource Bitmap, double DipSize) RenderForDisplay(
        bool[,] matrix, double scale = 1.0, int maxDevicePixels = 620)
    {
        var modules = matrix.GetLength(0);
        var totalModules = modules + 8; // 两侧各 4 模块静区

        // 模块必须是整数个物理像素, 否则边缘会被采样糊掉, 手机扫不出来
        var modulePixels = Math.Max(3, maxDevicePixels / totalModules);
        var devicePixels = totalModules * modulePixels;

        var bitmap = Render(matrix, modulePixels, quietZone: 4, dpi: 96.0 * scale);
        return (bitmap, devicePixels / scale);
    }
}
