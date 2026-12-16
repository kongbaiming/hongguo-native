using System.Text;
using HongguoClient.Qr;

// 独立实现的 QR 解码器, 用来交叉验证编码器。
// 故意不复用编码器的任何填充/交织代码: 按规范从头实现一遍,
// 编码器只要位序、蛇形方向、交织顺序或 RS 有错, 这里就会读不出原文或 RS 校验失败。

var samples = new List<string>
{
    "HELLO",
    "https://reading.snssdk.com/reading_offline/novelread/page/scan-code.html?custom_brightness=1&hide_nav_bar=1&hide_status_bar=1&need_custom_brightness=1&next_url=https%3A%2F%2Freading.snssdk.com%2Freading_offline%2Fnovelread%2Fpage%2Fscan-code.html&qr_source_aid=513755&token=eaa5de15627e160be1d6f6892b1d4f95_lf&version_code=5.8.3",
    new string('A', 100),
    new string('B', 200),
    new string('C', 300),
    new string('D', 400),
};

var failures = 0;
foreach (var sample in samples)
{
    var bytes = Encoding.UTF8.GetByteCount(sample);
    try
    {
        var matrix = QrEncoder.Encode(sample);
        var size = matrix.GetLength(0);
        var version = (size - 17) / 4;
        var decoded = Decode(matrix, out var mask, out var rsOk);

        VerifyFunctionShapes(matrix, size, version);

        var ok = decoded == sample && rsOk;
        if (!ok)
        {
            failures++;
        }

        Console.WriteLine(
            $"{(ok ? "PASS" : "FAIL")}  bytes={bytes,3} v{version,-2} size={size,-3} mask={mask} rs={(rsOk ? "ok" : "BAD")} " +
            $"roundtrip={(decoded == sample ? "ok" : "MISMATCH")}");
    }
    catch (Exception error)
    {
        failures++;
        Console.WriteLine($"FAIL  bytes={bytes,3} {error.GetType().Name}: {error.Message}");
    }
}

Console.WriteLine(failures == 0 ? "\n全部通过" : $"\n{failures} 个失败");
return failures == 0 ? 0 : 1;

static string Decode(bool[,] matrix, out int mask, out bool rsOk)
{
    var size = matrix.GetLength(0);
    var version = (size - 17) / 4;
    if (version < 1 || version > QrTables.MaxVersion)
    {
        throw new InvalidOperationException($"尺寸 {size} 对应版本 {version} 超出支持范围");
    }

    var isFunction = BuildFunctionMap(size, version);
    mask = ReadMask(matrix, size);

    // 去掩码
    var modules = (bool[,])matrix.Clone();
    for (var y = 0; y < size; y++)
    {
        for (var x = 0; x < size; x++)
        {
            if (isFunction[y, x])
            {
                continue;
            }

            if (MaskBit(mask, x, y))
            {
                modules[y, x] = !modules[y, x];
            }
        }
    }

    var sequence = ReadCodewords(modules, isFunction, size);

    var (ecc, g1Blocks, g1Data, g2Blocks, g2Data) = QrTables.Blocks(version);
    var blockCount = g1Blocks + g2Blocks;
    var dataLengths = new int[blockCount];
    for (var i = 0; i < g1Blocks; i++)
    {
        dataLengths[i] = g1Data;
    }

    for (var i = 0; i < g2Blocks; i++)
    {
        dataLengths[g1Blocks + i] = g2Data;
    }

    // 反交织数据码字
    var dataBlocks = new byte[blockCount][];
    for (var i = 0; i < blockCount; i++)
    {
        dataBlocks[i] = new byte[dataLengths[i]];
    }

    var index = 0;
    var maxData = Math.Max(g1Data, g2Data);
    for (var column = 0; column < maxData; column++)
    {
        for (var block = 0; block < blockCount; block++)
        {
            if (column < dataLengths[block])
            {
                dataBlocks[block][column] = sequence[index++];
            }
        }
    }

    // 反交织纠错码字
    var eccBlocks = new byte[blockCount][];
    for (var i = 0; i < blockCount; i++)
    {
        eccBlocks[i] = new byte[ecc];
    }

    for (var column = 0; column < ecc; column++)
    {
        for (var block = 0; block < blockCount; block++)
        {
            eccBlocks[block][column] = sequence[index++];
        }
    }

    // RS 校验: 数据 + 纠错拼起来, 伴随式必须全 0
    rsOk = true;
    for (var i = 0; i < blockCount; i++)
    {
        var combined = new byte[dataBlocks[i].Length + ecc];
        Array.Copy(dataBlocks[i], combined, dataBlocks[i].Length);
        Array.Copy(eccBlocks[i], 0, combined, dataBlocks[i].Length, ecc);
        if (!ReedSolomon.IsValidBlock(combined, ecc))
        {
            rsOk = false;
        }
    }

    var data = new List<byte>();
    foreach (var block in dataBlocks)
    {
        data.AddRange(block);
    }

    // 解析比特流
    var reader = new BitReader(data.ToArray());
    var mode = reader.Read(4);
    if (mode != 0b0100)
    {
        throw new InvalidOperationException($"模式指示符不是 Byte(0100), 读到 {mode:B4}");
    }

    var count = reader.Read(version <= 9 ? 8 : 16);
    var text = new byte[count];
    for (var i = 0; i < count; i++)
    {
        text[i] = (byte)reader.Read(8);
    }

    return Encoding.UTF8.GetString(text);
}

static bool MaskBit(int mask, int x, int y) => mask switch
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

/// <summary>
/// 校验功能图案的**形状**(而不只是位置): 定位图案、时序图案、暗模块、版本信息。
/// 位置已由往返解码间接验证, 但形状画错时外部解码器会直接认不出, 所以单独查。
/// </summary>
static void VerifyFunctionShapes(bool[,] m, int size, int version)
{
    // 1. 三个定位图案: 7x7 外框深色 + 中间 3x3 深色, 其余浅色
    foreach (var (top, left) in new[] { (0, 0), (0, size - 7), (size - 7, 0) })
    {
        for (var dy = 0; dy < 7; dy++)
        {
            for (var dx = 0; dx < 7; dx++)
            {
                var onBorder = dx is 0 or 6 || dy is 0 or 6;
                var inCenter = dx is >= 2 and <= 4 && dy is >= 2 and <= 4;
                var expected = onBorder || inCenter;
                if (m[top + dy, left + dx] != expected)
                {
                    throw new InvalidOperationException(
                        $"定位图案形状错误 @({top + dy},{left + dx}): 期望 {expected}");
                }
            }
        }
    }

    // 2. 分隔符: 定位图案外一圈必须是浅色
    foreach (var (top, left) in new[] { (0, 0), (0, size - 7), (size - 7, 0) })
    {
        for (var dy = -1; dy <= 7; dy++)
        {
            for (var dx = -1; dx <= 7; dx++)
            {
                var inside = dx is >= 0 and <= 6 && dy is >= 0 and <= 6;
                if (inside)
                {
                    continue;
                }

                var y = top + dy;
                var x = left + dx;
                if (y < 0 || x < 0 || y >= size || x >= size)
                {
                    continue;
                }

                if (m[y, x])
                {
                    throw new InvalidOperationException($"分隔符必须是浅色 @({y},{x})");
                }
            }
        }
    }

    // 3. 时序图案: 交替深浅
    for (var i = 8; i < size - 8; i++)
    {
        var expected = i % 2 == 0;
        if (m[6, i] != expected || m[i, 6] != expected)
        {
            throw new InvalidOperationException($"时序图案错误 @i={i}");
        }
    }

    // 4. 暗模块
    if (!m[size - 8, 8])
    {
        throw new InvalidOperationException("暗模块必须是深色");
    }

    // 5. 版本信息(v >= 7): 18 位 BCH(18,6) 自校验
    if (version >= 7)
    {
        var bits = 0;
        for (var i = 0; i < 18; i++)
        {
            var a = i / 3;
            var b = i % 3;
            if (m[size - 11 + b, a])
            {
                bits |= 1 << i;
            }
        }

        var data = bits >> 12;
        var remainder = bits & 0xFFF;
        var check = data;
        for (var i = 0; i < 12; i++)
        {
            check = (check << 1) ^ ((check >> 11) * 0x1F25);
        }

        if (data != version || check != remainder)
        {
            throw new InvalidOperationException(
                $"版本信息错误: 读到版本 {data}(应为 {version}), BCH {(check == remainder ? "ok" : "BAD")}");
        }

        // 右上那份必须与左下一致
        var mirror = 0;
        for (var i = 0; i < 18; i++)
        {
            var a = i / 3;
            var b = i % 3;
            if (m[a, size - 11 + b])
            {
                mirror |= 1 << i;
            }
        }

        if (mirror != bits)
        {
            throw new InvalidOperationException("右上版本信息与左下不一致");
        }
    }
}

static int ReadMask(bool[,] matrix, int size)
{
    // 第一份格式信息(标准位置): 竖条 x=8 行 0-5 = bit0-5, (x=8,y=7)=bit6, (8,8)=bit7,
    // (x=7,y=8)=bit8, 横条 y=8 列 5..0 = bit9-14。matrix 下标是 [y, x]。
    var bits = 0;
    for (var i = 0; i <= 5; i++)
    {
        bits |= (matrix[i, 8] ? 1 : 0) << i;
    }

    bits |= (matrix[7, 8] ? 1 : 0) << 6;
    bits |= (matrix[8, 8] ? 1 : 0) << 7;
    bits |= (matrix[8, 7] ? 1 : 0) << 8;
    for (var i = 9; i < 15; i++)
    {
        bits |= (matrix[8, 14 - i] ? 1 : 0) << i;
    }

    var unmasked = bits ^ 0x5412;
    var data = unmasked >> 10;
    var remainder = unmasked & 0x3FF;

    // BCH(15,5) 校验
    var check = data;
    for (var i = 0; i < 10; i++)
    {
        check = (check << 1) ^ ((check >> 9) * 0x537);
    }

    if (check != remainder)
    {
        throw new InvalidOperationException($"格式信息 BCH 校验失败: data={data:B5} remainder={remainder} 计算得 {check}");
    }

    var eccBits = data >> 3;
    if (eccBits != 0b00)
    {
        throw new InvalidOperationException($"纠错级别不是 M(00), 读到 {eccBits:B2}");
    }

    return data & 0b111;
}

static byte[] ReadCodewords(bool[,] modules, bool[,] isFunction, int size)
{
    var bits = new List<bool>();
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
                if (isFunction[y, x])
                {
                    continue;
                }

                bits.Add(modules[y, x]);
            }
        }

        upward = !upward;
    }

    var count = bits.Count / 8;
    var result = new byte[count];
    for (var i = 0; i < count; i++)
    {
        var value = 0;
        for (var b = 0; b < 8; b++)
        {
            value = (value << 1) | (bits[i * 8 + b] ? 1 : 0);
        }

        result[i] = (byte)value;
    }

    return result;
}

static bool[,] BuildFunctionMap(int size, int version)
{
    var map = new bool[size, size];

    void Mark(int x, int y)
    {
        if (x >= 0 && y >= 0 && x < size && y < size)
        {
            map[y, x] = true;
        }
    }

    // 定位图案 + 分隔符
    foreach (var (top, left) in new[] { (0, 0), (0, size - 7), (size - 7, 0) })
    {
        for (var dy = -1; dy <= 7; dy++)
        {
            for (var dx = -1; dx <= 7; dx++)
            {
                Mark(left + dx, top + dy);
            }
        }
    }

    // 时序图案
    for (var i = 0; i < size; i++)
    {
        Mark(i, 6);
        Mark(6, i);
    }

    // 对齐图案
    var positions = QrTables.AlignmentPositions(version);
    foreach (var row in positions)
    {
        foreach (var column in positions)
        {
            var overlaps =
                (row == positions[0] && column == positions[0]) ||
                (row == positions[0] && column == positions[^1]) ||
                (row == positions[^1] && column == positions[0]);
            if (overlaps)
            {
                continue;
            }

            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    Mark(column + dx, row + dy);
                }
            }
        }
    }

    // 格式信息区域 + 暗模块
    for (var i = 0; i <= 8; i++)
    {
        Mark(i, 8);
        Mark(8, i);
    }

    for (var i = 0; i < 8; i++)
    {
        Mark(size - 1 - i, 8);
        Mark(8, size - 1 - i);
    }

    // 版本信息区域
    if (version >= 7)
    {
        for (var i = 0; i < 18; i++)
        {
            var a = i / 3;
            var b = i % 3;
            Mark(a, size - 11 + b);
            Mark(size - 11 + b, a);
        }
    }

    return map;
}

internal sealed class BitReader
{
    private readonly byte[] _data;
    private int _position;

    public BitReader(byte[] data) => _data = data;

    public int Read(int bitCount)
    {
        var value = 0;
        for (var i = 0; i < bitCount; i++)
        {
            var byteIndex = _position / 8;
            var bitInByte = 7 - _position % 8;
            if (byteIndex >= _data.Length)
            {
                throw new InvalidOperationException("比特流读取越界");
            }

            value = (value << 1) | ((_data[byteIndex] >> bitInByte) & 1);
            _position++;
        }

        return value;
    }
}
