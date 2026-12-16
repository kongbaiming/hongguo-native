using System.Text;
using HongguoClient.Qr;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

/// <summary>
/// 逐模块比对自研编码器与标准实现(ZXing), 用来定位「扫不出来」到底错在哪。
/// </summary>
internal static class Diagnose
{
    public static void Run(string text)
    {
        var mine = QrEncoder.Encode(text);
        var reference = EncodeWithZxing(text);
        var refSize = reference.GetLength(0);

        Console.WriteLine($"文本: {text.Length} 字符 / {Encoding.UTF8.GetByteCount(text)} 字节");
        Console.WriteLine($"尺寸: 自研 {mine.GetLength(0)}x{mine.GetLength(1)}  标准 {refSize}x{reference.GetLength(1)}");

        if (mine.GetLength(0) != refSize)
        {
            Console.WriteLine("版本就不一致, 先查容量表。");
            return;
        }

        var version = (refSize - 17) / 4;
        var mineFormat = ReadFormat(mine);
        var refFormat = ReadFormat(reference);

        Console.WriteLine(
            $"自研格式信息: 0x{mineFormat.Bits:X4} 纠错级别={mineFormat.Ecc} 掩码={mineFormat.Mask} BCH校验={mineFormat.Valid}");
        Console.WriteLine(
            $"标准格式信息: 0x{refFormat.Bits:X4} 纠错级别={refFormat.Ecc} 掩码={refFormat.Mask} BCH校验={refFormat.Valid}");

        // 强制用标准实现选的那个掩码, 这样两边只在「内容/铺法」上有差异
        var mineSameMask = QrEncoder.Encode(text, refFormat.Mask);
        var function = QrEncoder.BuildFunctionMap(version);

        var functionDiff = 0;
        var dataDiff = 0;
        var samples = new List<string>();
        for (var y = 0; y < refSize; y++)
        {
            for (var x = 0; x < refSize; x++)
            {
                if (mineSameMask[y, x] == reference[y, x])
                {
                    continue;
                }

                if (function[y, x])
                {
                    functionDiff++;
                }
                else
                {
                    dataDiff++;
                }

                if (samples.Count < 12)
                {
                    samples.Add($"({x},{y}) {(function[y, x] ? "功能区" : "数据区")} 自研={(mineSameMask[y, x] ? "黑" : "白")} 标准={(reference[y, x] ? "黑" : "白")}");
                }
            }
        }

        Console.WriteLine($"\n同掩码({refFormat.Mask})下与标准矩阵差异: 功能区 {functionDiff} 个, 数据区 {dataDiff} 个");
        foreach (var sample in samples)
        {
            Console.WriteLine($"  {sample}");
        }

        // 数据区按铺码顺序读回码字, 看差异是「顺序错」还是「内容错」
        var mineCodewords = ReadCodewords(mineSameMask, function, refFormat.Mask);
        var refCodewords = ReadCodewords(reference, function, refFormat.Mask);

        Console.WriteLine($"\n读回码字: 自研 {mineCodewords.Length} 个, 标准 {refCodewords.Length} 个");
        var firstDiff = -1;
        for (var i = 0; i < Math.Min(mineCodewords.Length, refCodewords.Length); i++)
        {
            if (mineCodewords[i] != refCodewords[i])
            {
                firstDiff = i;
                break;
            }
        }

        if (firstDiff < 0 && mineCodewords.Length == refCodewords.Length)
        {
            Console.WriteLine("数据区码字完全一致: 铺码顺序与内容都对, 问题只可能出在功能图案或格式/版本信息。");
        }
        else
        {
            Console.WriteLine($"第一个不同码字在第 {firstDiff} 个");
            var start = Math.Max(0, firstDiff - 4);
            Console.WriteLine($"  自研[{start}..]: {Hex(mineCodewords, start, 12)}");
            Console.WriteLine($"  标准[{start}..]: {Hex(refCodewords, start, 12)}");
        }

        if (refSize <= 29)
        {
            Console.WriteLine("\n左: 自研(同掩码)   右: 标准");
            for (var y = 0; y < refSize; y++)
            {
                var left = new StringBuilder();
                var right = new StringBuilder();
                for (var x = 0; x < refSize; x++)
                {
                    left.Append(mineSameMask[y, x] ? '█' : '·');
                    right.Append(reference[y, x] ? '█' : '·');
                }

                Console.WriteLine($"{left}   {right}");
            }
        }
    }

    /// <summary>用 ZXing 自己的编码器生成模块矩阵(不带静区)。</summary>
    public static bool[,] EncodeWithZxing(string text)
    {
        var hints = new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M,
            [EncodeHintType.MARGIN] = 0,
            [EncodeHintType.CHARACTER_SET] = "UTF-8",
        };

        var bitMatrix = new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, 0, 0, hints);
        var matrix = new bool[bitMatrix.Height, bitMatrix.Width];
        for (var y = 0; y < bitMatrix.Height; y++)
        {
            for (var x = 0; x < bitMatrix.Width; x++)
            {
                matrix[y, x] = bitMatrix[x, y];
            }
        }

        return matrix;
    }

    /// <summary>读两份格式信息(左上那份), 异或 0x5412 后取 5 位数据并做 BCH 校验。</summary>
    private static (int Bits, int Ecc, int Mask, bool Valid) ReadFormat(bool[,] matrix)
    {
        var size = matrix.GetLength(0);
        var bits = 0;

        int Bit(int x, int y) => matrix[y, x] ? 1 : 0;

        // 第一份: 左上角, 竖条 x=8, 横条 y=8
        for (var i = 0; i <= 5; i++)
        {
            bits |= Bit(8, i) << i;
        }

        bits |= Bit(8, 7) << 6;
        bits |= Bit(8, 8) << 7;
        bits |= Bit(7, 8) << 8;
        for (var i = 9; i < 15; i++)
        {
            bits |= Bit(14 - i, 8) << i;
        }

        // 第二份: 左下竖条 + 右上横条
        var second = 0;
        for (var i = 0; i < 8; i++)
        {
            second |= Bit(size - 1 - i, 8) << i;
        }

        for (var i = 8; i < 15; i++)
        {
            second |= Bit(8, size - 15 + i) << i;
        }

        var unmasked = bits ^ 0x5412;
        var data = unmasked >> 10;
        var valid = ((data << 10) | BchRemainder(data)) == unmasked && second == bits;
        return (bits, data >> 3, data & 0b111, valid);
    }

    private static int BchRemainder(int data)
    {
        var remainder = data;
        for (var i = 0; i < 10; i++)
        {
            remainder = (remainder << 1) ^ ((remainder >> 9) * 0x537);
        }

        return remainder;
    }

    /// <summary>按标准铺码顺序读回数据区码字(先脱掩码)。</summary>
    private static byte[] ReadCodewords(bool[,] matrix, bool[,] function, int mask)
    {
        var size = matrix.GetLength(0);
        var bits = new List<int>();
        var upward = true;

        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5;
            }

            for (var step = 0; step < size; step++)
            {
                var y = upward ? size - 1 - step : step;
                for (var dx = 0; dx < 2; dx++)
                {
                    var x = right - dx;
                    if (function[y, x])
                    {
                        continue;
                    }

                    var dark = matrix[y, x];
                    if (MaskInverts(mask, x, y))
                    {
                        dark = !dark;
                    }

                    bits.Add(dark ? 1 : 0);
                }
            }

            upward = !upward;
        }

        var bytes = new byte[bits.Count / 8];
        for (var i = 0; i < bytes.Length; i++)
        {
            var value = 0;
            for (var b = 0; b < 8; b++)
            {
                value = (value << 1) | bits[(i * 8) + b];
            }

            bytes[i] = (byte)value;
        }

        return bytes;
    }

    private static bool MaskInverts(int mask, int x, int y) => mask switch
    {
        0 => (x + y) % 2 == 0,
        1 => y % 2 == 0,
        2 => x % 3 == 0,
        3 => (x + y) % 3 == 0,
        4 => ((y / 2) + (x / 3)) % 2 == 0,
        5 => ((x * y) % 2) + ((x * y) % 3) == 0,
        6 => (((x * y) % 2) + ((x * y) % 3)) % 2 == 0,
        _ => (((x + y) % 2) + ((x * y) % 3)) % 2 == 0,
    };

    private static string Hex(byte[] data, int start, int count)
    {
        var builder = new StringBuilder();
        for (var i = start; i < Math.Min(data.Length, start + count); i++)
        {
            builder.Append(data[i].ToString("X2")).Append(' ');
        }

        return builder.ToString().TrimEnd();
    }
}
