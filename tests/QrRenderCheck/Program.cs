using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using HongguoClient.Qr;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;

/// <summary>
/// 校验「渲染器真正画出来的像素」能被第三方解码器读出来。
/// 编码器对了但显示糊了/缩放了, 手机照样扫不上, 所以这一层也要验。
///
/// 用法: dotnet run --project QrRenderCheck -- [文本文件]
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var text = args.Length > 0 && File.Exists(args[0])
            ? File.ReadAllText(args[0], Encoding.UTF8).Trim()
            : "https://reading.snssdk.com/reading_offline/novelread/page/scan-code.html?qr_source_aid=513755&token=0123456789abcdef0123456789abcdef_lf&version_code=5.8.3&next_url=https%3A%2F%2Freading.snssdk.com%2Freading_offline%2Fnovelread%2Fpage%2Fscan-code.html";

        var matrix = QrEncoder.Encode(text);
        var modules = matrix.GetLength(0);
        Console.WriteLine($"文本 {Encoding.UTF8.GetByteCount(text)} 字节 → {modules}x{modules} 模块\n");

        var failed = 0;
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
        {
            var (bitmap, dipSize) = QrRenderer.RenderForDisplay(matrix, scale);
            var pixels = bitmap.PixelWidth;

            // 渲染出来的物理像素必须正好是「模块数 × 整数」, 否则边缘会被采样
            var perModule = pixels / (double)(modules + 8);
            var integral = Math.Abs(perModule - Math.Round(perModule)) < 0.0001;

            var decoded = Decode(bitmap);
            var ok = decoded == text && integral;

            Console.WriteLine(
                $"{(ok ? "PASS" : "FAIL")}  缩放 {scale:0.##}: 位图 {pixels}px, 显示 {dipSize:0.#} DIP, " +
                $"每模块 {perModule:0.##}px{(integral ? "" : "(非整数!)")}, " +
                $"解码={(decoded is null ? "失败" : decoded == text ? "一致" : "不一致")}");

            if (!ok)
            {
                failed++;
            }
        }

        Console.WriteLine(failed == 0 ? "\n全部通过" : $"\n{failed} 个失败");
        return failed == 0 ? 0 : 1;
    }

    private static string? Decode(BitmapSource bitmap)
    {
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        var stride = width * 4;
        var buffer = new byte[stride * height];
        bitmap.CopyPixels(new Int32Rect(0, 0, width, height), buffer, stride, 0);

        var source = new PixelLuminanceSource(buffer, width, height, stride);
        var hints = new Dictionary<DecodeHintType, object>
        {
            [DecodeHintType.TRY_HARDER] = true,
            [DecodeHintType.PURE_BARCODE] = true,
        };

        try
        {
            return new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(source)), hints)?.Text;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>把 Bgr32 像素缓冲当亮度图喂给解码器。</summary>
internal sealed class PixelLuminanceSource : LuminanceSource
{
    private readonly byte[] _luminances;

    public PixelLuminanceSource(byte[] bgr32, int width, int height, int stride)
        : base(width, height)
    {
        _luminances = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = (y * stride) + (x * 4);
                // 取绿色通道当亮度即可(黑白图三通道相同)
                _luminances[(y * width) + x] = bgr32[offset + 1];
            }
        }
    }

    public override byte[] Matrix => _luminances;

    public override byte[] getRow(int y, byte[]? row)
    {
        if (row is null || row.Length < Width)
        {
            row = new byte[Width];
        }

        Array.Copy(_luminances, y * Width, row, 0, Width);
        return row;
    }
}
