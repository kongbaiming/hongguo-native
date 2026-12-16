using System.Text;

namespace HongguoClient.Qr;

/// <summary>
/// QR 码编码器(零外部依赖)。
///
/// 只实现扫码登录需要的部分: Byte 模式、纠错级别 M、版本 1-20 自适应。
/// 红果扫码 URL 约 250 字节, M 级别落在版本 12 左右, 20 的上限留足余量。
///
/// 规范参考: ISO/IEC 18004。实现要点:
///   1. 比特流 = 模式指示符(4) + 字符计数(8/16) + 数据 + 终止符 + 填充字节
///   2. 按块做 Reed-Solomon 纠错, 再交织数据码字与纠错码字
///   3. 铺功能图案(定位/对齐/时序/暗模块), 再按蛇形填数据
///   4. 8 种掩码逐一评估惩罚分, 选最小者, 写入格式信息
/// </summary>
public static class QrEncoder
{
    public const int MaxVersion = QrTables.MaxVersion;

    /// <summary>编码为模块矩阵, true = 深色。返回 size×size。</summary>
    public static bool[,] Encode(string text) => Encode(text, null);

    /// <summary>
    /// 编码并可强制指定掩码(0-7)。正常路径由惩罚分自动选掩码;
    /// 强制掩码只给校验用, 便于和标准实现逐模块比对。
    /// </summary>
    internal static bool[,] Encode(string text, int? forcedMask)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var version = ChooseVersion(data.Length);
        var codewords = BuildCodewords(data, version);
        var final = InterleaveWithEcc(codewords, version);
        return BuildMatrix(final, version, forcedMask);
    }

    /// <summary>功能图案占用图(校验用): true = 该模块属于功能图案, 不承载数据。</summary>
    internal static bool[,] BuildFunctionMap(int version)
    {
        var size = version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];
        PlaceFunctionPatterns(modules, isFunction, version);
        return isFunction;
    }

    /// <summary>选能容纳数据的最小版本(M 级别容量)。</summary>
    private static int ChooseVersion(int byteLength)
    {
        for (var version = 1; version <= MaxVersion; version++)
        {
            if (byteLength <= QrTables.DataCapacityBytes(version))
            {
                return version;
            }
        }

        throw new ArgumentException($"数据过长({byteLength} 字节), 超出版本 {MaxVersion} 的 M 级别容量");
    }

    private static byte[] BuildCodewords(byte[] data, int version)
    {
        var capacity = QrTables.DataCodewords(version);
        var bits = new BitWriter(capacity * 8);

        bits.Write(0b0100, 4);                                   // Byte 模式
        bits.Write(data.Length, version <= 9 ? 8 : 16);          // 字符计数
        foreach (var value in data)
        {
            bits.Write(value, 8);
        }

        // 终止符: 最多 4 个 0
        var terminator = Math.Min(4, capacity * 8 - bits.Length);
        bits.Write(0, terminator);

        // 补齐到字节边界
        while (bits.Length % 8 != 0)
        {
            bits.Write(0, 1);
        }

        // 交替填充字节 0xEC / 0x11
        var pad = new byte[] { 0xEC, 0x11 };
        var index = 0;
        while (bits.Length < capacity * 8)
        {
            bits.Write(pad[index++ % 2], 8);
        }

        return bits.ToBytes();
    }

    /// <summary>分块 RS 纠错后交织, 得到最终码字序列。</summary>
    private static byte[] InterleaveWithEcc(byte[] data, int version)
    {
        var (eccPerBlock, group1Blocks, group1Data, group2Blocks, group2Data) = QrTables.Blocks(version);

        var dataBlocks = new List<byte[]>();
        var eccBlocks = new List<byte[]>();
        var offset = 0;

        for (var i = 0; i < group1Blocks; i++)
        {
            var block = new byte[group1Data];
            Array.Copy(data, offset, block, 0, group1Data);
            offset += group1Data;
            dataBlocks.Add(block);
            eccBlocks.Add(ReedSolomon.Encode(block, eccPerBlock));
        }

        for (var i = 0; i < group2Blocks; i++)
        {
            var block = new byte[group2Data];
            Array.Copy(data, offset, block, 0, group2Data);
            offset += group2Data;
            dataBlocks.Add(block);
            eccBlocks.Add(ReedSolomon.Encode(block, eccPerBlock));
        }

        var result = new List<byte>();

        // 数据码字交织: 逐列取
        var maxData = Math.Max(group1Data, group2Data);
        for (var column = 0; column < maxData; column++)
        {
            foreach (var block in dataBlocks)
            {
                if (column < block.Length)
                {
                    result.Add(block[column]);
                }
            }
        }

        // 纠错码字交织
        for (var column = 0; column < eccPerBlock; column++)
        {
            foreach (var block in eccBlocks)
            {
                result.Add(block[column]);
            }
        }

        return result.ToArray();
    }

    private static bool[,] BuildMatrix(byte[] codewords, int version, int? forcedMask)
    {
        var size = version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        PlaceFunctionPatterns(modules, isFunction, version);

        // 几何自检: 数据区模块数必须正好等于 总码字数 * 8 + remainder bits。
        // 功能图案铺漏/铺多、或版本表写错, 都会在这里暴露, 而不是等到用户扫码失败。
        var functionCount = 0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (isFunction[y, x])
                {
                    functionCount++;
                }
            }
        }

        var dataModules = size * size - functionCount;
        var expected = QrTables.TotalCodewordCount(version) * 8 + QrTables.RemainderBitCount(version);
        if (dataModules != expected)
        {
            throw new InvalidOperationException(
                $"QR 几何自检失败: v{version} 数据区 {dataModules} 模块, 应为 {expected} " +
                $"(总码字 {QrTables.TotalCodewordCount(version)} × 8 + remainder {QrTables.RemainderBitCount(version)})");
        }

        PlaceData(modules, isFunction, codewords, size);

        // 8 种掩码评估, 选惩罚最小
        var bestPenalty = int.MaxValue;
        bool[,]? best = null;

        for (var mask = 0; mask < 8; mask++)
        {
            if (forcedMask.HasValue && mask != forcedMask.Value)
            {
                continue;
            }

            var candidate = (bool[,])modules.Clone();
            ApplyMask(candidate, isFunction, mask);
            WriteFormatBits(candidate, mask);
            WriteVersionBits(candidate, version);
            var penalty = Penalty(candidate, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                best = candidate;
            }
        }

        return best!;
    }

    /// <summary>版本信息(18 位 BCH(18,6), 生成多项式 0x1F25, 不异或), 版本 >= 7 才需要。</summary>
    private static void WriteVersionBits(bool[,] modules, int version)
    {
        if (version < 7)
        {
            return;
        }

        var remainder = version;
        for (var i = 0; i < 12; i++)
        {
            remainder = (remainder << 1) ^ ((remainder >> 11) * 0x1F25);
        }

        var bits = (version << 12) | remainder;
        var size = modules.GetLength(0);

        for (var i = 0; i < 18; i++)
        {
            var dark = ((bits >> i) & 1) == 1;
            var a = i / 3;
            var b = i % 3;

            // 左下: 行 size-11+b, 列 a
            modules[size - 11 + b, a] = dark;
            // 右上: 行 a, 列 size-11+b
            modules[a, size - 11 + b] = dark;
        }
    }

    private static void PlaceFunctionPatterns(bool[,] modules, bool[,] isFunction, int version)
    {
        var size = version * 4 + 17;

        // 三个定位图案 + 分隔符
        PlaceFinder(modules, isFunction, 0, 0);
        PlaceFinder(modules, isFunction, size - 7, 0);
        PlaceFinder(modules, isFunction, 0, size - 7);

        // 时序图案
        for (var i = 8; i < size - 8; i++)
        {
            var dark = i % 2 == 0;
            SetFunction(modules, isFunction, i, 6, dark);
            SetFunction(modules, isFunction, 6, i, dark);
        }

        // 对齐图案
        var positions = QrTables.AlignmentPositions(version);
        foreach (var row in positions)
        {
            foreach (var column in positions)
            {
                // 跳过与三个定位图案重叠的三个角
                var overlapsFinder =
                    (row == positions[0] && column == positions[0]) ||
                    (row == positions[0] && column == positions[^1]) ||
                    (row == positions[^1] && column == positions[0]);
                if (!overlapsFinder)
                {
                    PlaceAlignment(modules, isFunction, row, column);
                }
            }
        }

        // 暗模块(固定深色) 与格式信息占位
        SetFunction(modules, isFunction, 8, size - 8, true);
        for (var i = 0; i < 9; i++)
        {
            if (i != 6)
            {
                SetFunction(modules, isFunction, 8, i, false);
                SetFunction(modules, isFunction, i, 8, false);
            }
        }

        for (var i = 0; i < 8; i++)
        {
            SetFunction(modules, isFunction, 8, size - 1 - i, false);
            SetFunction(modules, isFunction, size - 1 - i, 8, false);
        }

        // 版本信息占位(版本 >= 7)
        if (version >= 7)
        {
            for (var i = 0; i < 18; i++)
            {
                var a = i / 3;
                var b = i % 3;
                SetFunction(modules, isFunction, a, size - 11 + b, false);
                SetFunction(modules, isFunction, size - 11 + b, a, false);
            }
        }
    }

    private static void PlaceFinder(bool[,] modules, bool[,] isFunction, int top, int left)
    {
        for (var dy = -1; dy <= 7; dy++)
        {
            for (var dx = -1; dx <= 7; dx++)
            {
                var y = top + dy;
                var x = left + dx;
                if (y < 0 || x < 0 || y >= modules.GetLength(0) || x >= modules.GetLength(1))
                {
                    continue;
                }

                // 7x7 定位图案: 外框深色, 中间 3x3 深色, 其余浅色; 外围一圈是分隔符(浅色)
                var inOuter = dx is >= 0 and <= 6 && dy is >= 0 and <= 6;
                var onBorder = dx is 0 or 6 || dy is 0 or 6;
                var inCenter = dx is >= 2 and <= 4 && dy is >= 2 and <= 4;
                SetFunction(modules, isFunction, x, y, inOuter && (onBorder || inCenter));
            }
        }
    }

    private static void PlaceAlignment(bool[,] modules, bool[,] isFunction, int centerRow, int centerColumn)
    {
        for (var dy = -2; dy <= 2; dy++)
        {
            for (var dx = -2; dx <= 2; dx++)
            {
                var dark = Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1;
                SetFunction(modules, isFunction, centerColumn + dx, centerRow + dy, dark);
            }
        }
    }

    private static void SetFunction(bool[,] modules, bool[,] isFunction, int x, int y, bool dark)
    {
        modules[y, x] = dark;
        isFunction[y, x] = true;
    }

    /// <summary>按蛇形(从右下角起, 交替向上/向下, 跳过第 6 列)填充数据码字。</summary>
    private static void PlaceData(bool[,] modules, bool[,] isFunction, byte[] codewords, int size)
    {
        var bitIndex = 0;
        var totalBits = codewords.Length * 8;
        var upward = true;

        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
            {
                right = 5; // 跳过垂直时序列
            }

            for (var step = 0; step < size; step++)
            {
                var y = upward ? size - 1 - step : step;
                for (var dx = 0; dx < 2; dx++)
                {
                    var x = right - dx;
                    if (isFunction[y, x])
                    {
                        continue;
                    }

                    var dark = false;
                    if (bitIndex < totalBits)
                    {
                        var byteIndex = bitIndex / 8;
                        var bitInByte = 7 - bitIndex % 8;
                        dark = ((codewords[byteIndex] >> bitInByte) & 1) == 1;
                        bitIndex++;
                    }

                    modules[y, x] = dark;
                }
            }

            upward = !upward;
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int mask)
    {
        var size = modules.GetLength(0);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (isFunction[y, x])
                {
                    continue;
                }

                var invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (y / 2 + x / 3) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                };

                if (invert)
                {
                    modules[y, x] = !modules[y, x];
                }
            }
        }
    }

    /// <summary>
    /// 写入格式信息(15 位 BCH(15,5), 异或 0x5412)。纠错级别 M = 0b00。
    ///
    /// 注意坐标方向: modules[y, x]。第一份贴着左上定位图案, 竖条在 x=8, 横条在 y=8;
    /// 第二份贴着左下与右上, 竖条在 x=8(靠底部), 横条在 y=8(靠右侧)。
    /// </summary>
    private static void WriteFormatBits(bool[,] modules, int mask)
    {
        var data = (0b00 << 3) | mask;
        var remainder = data;
        for (var i = 0; i < 10; i++)
        {
            remainder = (remainder << 1) ^ ((remainder >> 9) * 0x537);
        }

        var bits = ((data << 10) | remainder) ^ 0x5412;
        var size = modules.GetLength(0);

        // 第一份: 左上角
        for (var i = 0; i <= 5; i++)
        {
            modules[i, 8] = ((bits >> i) & 1) == 1;          // x=8, y=i
        }

        modules[7, 8] = ((bits >> 6) & 1) == 1;              // x=8, y=7
        modules[8, 8] = ((bits >> 7) & 1) == 1;              // x=8, y=8
        modules[8, 7] = ((bits >> 8) & 1) == 1;              // x=7, y=8
        for (var i = 9; i < 15; i++)
        {
            modules[8, 14 - i] = ((bits >> i) & 1) == 1;     // x=14-i, y=8
        }

        // 第二份: 左下竖条 + 右上横条
        for (var i = 0; i < 8; i++)
        {
            modules[8, size - 1 - i] = ((bits >> i) & 1) == 1;       // x=size-1-i, y=8
        }

        for (var i = 8; i < 15; i++)
        {
            modules[size - 15 + i, 8] = ((bits >> i) & 1) == 1;      // x=8, y=size-15+i
        }

        modules[size - 8, 8] = true; // 暗模块: x=8, y=size-8
    }

    /// <summary>四个惩罚规则, 分数越低越容易扫出。</summary>
    private static int Penalty(bool[,] modules, int size)
    {
        var penalty = 0;

        // 规则 1: 行/列连续同色 >= 5
        for (var y = 0; y < size; y++)
        {
            var runLength = 1;
            for (var x = 1; x < size; x++)
            {
                if (modules[y, x] == modules[y, x - 1])
                {
                    runLength++;
                    if (runLength == 5)
                    {
                        penalty += 3;
                    }
                    else if (runLength > 5)
                    {
                        penalty += 1;
                    }
                }
                else
                {
                    runLength = 1;
                }
            }
        }

        for (var x = 0; x < size; x++)
        {
            var runLength = 1;
            for (var y = 1; y < size; y++)
            {
                if (modules[y, x] == modules[y - 1, x])
                {
                    runLength++;
                    if (runLength == 5)
                    {
                        penalty += 3;
                    }
                    else if (runLength > 5)
                    {
                        penalty += 1;
                    }
                }
                else
                {
                    runLength = 1;
                }
            }
        }

        // 规则 2: 2x2 同色块
        for (var y = 0; y < size - 1; y++)
        {
            for (var x = 0; x < size - 1; x++)
            {
                var value = modules[y, x];
                if (value == modules[y, x + 1] && value == modules[y + 1, x] && value == modules[y + 1, x + 1])
                {
                    penalty += 3;
                }
            }
        }

        // 规则 3: 类似定位图案的 1:1:3:1:1 序列
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x <= size - 11; x++)
            {
                if (MatchesFinderLike(modules, y, x, horizontal: true))
                {
                    penalty += 40;
                }
            }
        }

        for (var x = 0; x < size; x++)
        {
            for (var y = 0; y <= size - 11; y++)
            {
                if (MatchesFinderLike(modules, y, x, horizontal: false))
                {
                    penalty += 40;
                }
            }
        }

        // 规则 4: 深色比例偏离 50%
        var dark = 0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                if (modules[y, x])
                {
                    dark++;
                }
            }
        }

        var total = size * size;
        var ratio = dark * 100 / total;
        var step = Math.Abs(ratio - 50) / 5;
        penalty += step * 10;

        return penalty;
    }

    private static bool MatchesFinderLike(bool[,] modules, int y, int x, bool horizontal)
    {
        // 1:1:3:1:1 深色序列, 两侧各有 4 个浅色
        int[] pattern = { 1, 0, 1, 1, 1, 0, 1, 0, 0, 0, 0 };
        for (var i = 0; i < pattern.Length; i++)
        {
            var value = horizontal ? modules[y, x + i] : modules[y + i, x];
            if ((pattern[i] == 1) != value)
            {
                return false;
            }
        }

        return true;
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = new();
        private int _bitCount;

        public BitWriter(int capacityBits)
        {
            _ = capacityBits;
        }

        public int Length => _bitCount;

        public void Write(int value, int bitLength)
        {
            for (var i = bitLength - 1; i >= 0; i--)
            {
                var bit = (value >> i) & 1;
                var byteIndex = _bitCount / 8;
                var bitInByte = 7 - _bitCount % 8;
                if (byteIndex >= _bytes.Count)
                {
                    _bytes.Add(0);
                }

                if (bit == 1)
                {
                    _bytes[byteIndex] |= (byte)(1 << bitInByte);
                }

                _bitCount++;
            }
        }

        public byte[] ToBytes() => _bytes.ToArray();
    }
}
