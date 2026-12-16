using System.Text;
using HongguoClient.Qr;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

/// <summary>
/// 用第三方解码器(ZXing.Net)反向验证自研 QR 编码器。
/// 这里只做校验, 客户端工程本身仍然零 NuGet 依赖。
///
/// 用法: dotnet run --project QrDecodeCheck -- &lt;文本文件&gt;
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--diagnose")
        {
            Diagnose.Run(args.Length > 1 ? args[1] : new string('a', 5));
            return 0;
        }

        var inputs = new List<(string Name, string Text)>();

        if (args.Length > 0 && File.Exists(args[0]))
        {
            inputs.Add(("worker 真实二维码文本", File.ReadAllText(args[0], Encoding.UTF8).Trim()));
        }

        // 固定用例: 覆盖 v1 ~ v15 的容量边界
        inputs.Add(("5 字节", new string('a', 5)));
        inputs.Add(("100 字节", new string('b', 100)));
        inputs.Add(("200 字节", new string('c', 200)));
        inputs.Add(("300 字节", new string('d', 300)));
        inputs.Add(("328 字节", new string('e', 328)));
        inputs.Add(("400 字节", new string('f', 400)));
        inputs.Add(("中文 UTF-8", "红果短剧 扫码登录 测试 ✓"));

        // 对照组: ZXing 自己编码的矩阵, 走同一套脚手架。
        // 它也读不出来说明脚手架有问题; 读得出来才说明自研编码器有问题。
        Console.WriteLine("== 对照: ZXing 自产矩阵走同一脚手架 ==");
        foreach (var (_, text) in inputs)
        {
            var reference = EncodeWithZxing(text);
            var decoded = TryDecode(reference, quietZone: 0, out var via);
            Console.WriteLine(decoded is null
                ? $"  脚手架 FAIL  {text.Length} 字符: ZXing 自产矩阵也读不出来"
                : $"  脚手架 OK    {text.Length} 字符: 经 {via}, 内容一致={decoded == text}");
        }

        Console.WriteLine("\n== 自研编码器 ==");
        var failed = 0;
        foreach (var (name, text) in inputs)
        {
            var matrix = QrEncoder.Encode(text);
            var modules = matrix.GetLength(0);

            if (matrix.GetLength(1) != modules)
            {
                Console.WriteLine($"FAIL  {name}: 矩阵不是方阵");
                failed++;
                continue;
            }

            var decoded = TryDecode(matrix, quietZone: 4, out var via);
            if (decoded is null)
            {
                Console.WriteLine($"FAIL  {name}: {modules}x{modules} 模块, 所有组合都没读出来");
                failed++;
                continue;
            }

            if (!string.Equals(decoded, text, StringComparison.Ordinal))
            {
                Console.WriteLine($"FAIL  {name}: 读出来了但内容不一致 ({via})");
                Console.WriteLine($"      期望 {text.Length} 字符, 实际 {decoded.Length} 字符");
                failed++;
                continue;
            }

            Console.WriteLine(
                $"PASS  {name}: {modules}x{modules} 模块, " +
                $"{Encoding.UTF8.GetByteCount(text)} 字节, 经 {via}");
        }

        Console.WriteLine(failed == 0 ? "\n全部通过" : $"\n{failed} 个失败");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>用 ZXing 自己的编码器生成模块矩阵(含它自带的静区)。</summary>
    private static bool[,] EncodeWithZxing(string text)
    {
        var hints = new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M,
            [EncodeHintType.MARGIN] = 0,
            [EncodeHintType.CHARACTER_SET] = "UTF-8",
        };

        var bitMatrix = new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, 0, 0, hints);
        var width = bitMatrix.Width;
        var height = bitMatrix.Height;
        var matrix = new bool[height, width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                matrix[y, x] = bitMatrix[x, y];
            }
        }

        return matrix;
    }

    /// <summary>把矩阵喂给 ZXing 解码器, 依次尝试方向/二值化/纯条码组合。</summary>
    private static string? TryDecode(bool[,] matrix, int quietZone, out string via)
    {
        via = string.Empty;

        foreach (var transpose in new[] { false, true })
        {
            foreach (var binarizer in new[] { "hybrid", "global" })
            {
                foreach (var pure in new[] { false, true })
                {
                    var source = new MatrixLuminanceSource(matrix, quietZone, transpose);
                    BinaryBitmap bitmap = binarizer == "hybrid"
                        ? new BinaryBitmap(new HybridBinarizer(source))
                        : new BinaryBitmap(new GlobalHistogramBinarizer(source));

                    var hints = new Dictionary<DecodeHintType, object>
                    {
                        [DecodeHintType.TRY_HARDER] = true,
                    };
                    if (pure)
                    {
                        hints[DecodeHintType.PURE_BARCODE] = true;
                    }

                    Result? result;
                    try
                    {
                        result = new QRCodeReader().decode(bitmap, hints);
                    }
                    catch
                    {
                        continue;
                    }

                    if (result?.Text is { Length: > 0 } text)
                    {
                        via = $"{(transpose ? "转置" : "原样")}/{binarizer}/pure={pure}";
                        return text;
                    }
                }
            }
        }

        return null;
    }
}

/// <summary>把模块矩阵直接当亮度图喂给解码器, 不经过图像文件。</summary>
internal sealed class MatrixLuminanceSource : LuminanceSource
{
    private readonly byte[] _luminances;

    public MatrixLuminanceSource(bool[,] matrix, int quietZone, bool transpose = false)
        : base(matrix.GetLength(0) + (quietZone * 2), matrix.GetLength(0) + (quietZone * 2))
    {
        var modules = matrix.GetLength(0);
        var size = modules + (quietZone * 2);

        _luminances = new byte[size * size];
        Array.Fill(_luminances, (byte)255);

        for (var y = 0; y < modules; y++)
        {
            for (var x = 0; x < modules; x++)
            {
                var dark = transpose ? matrix[x, y] : matrix[y, x];
                if (dark)
                {
                    _luminances[((y + quietZone) * size) + (x + quietZone)] = 0;
                }
            }
        }
    }

    public override byte[] Matrix => _luminances;

    public override byte[] getRow(int y, byte[]? row)
    {
        var width = Width;
        if (row is null || row.Length < width)
        {
            row = new byte[width];
        }

        Array.Copy(_luminances, y * width, row, 0, width);
        return row;
    }
}
