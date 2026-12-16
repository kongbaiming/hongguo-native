namespace HongguoClient.Qr;

/// <summary>
/// QR 码版本表(纠错级别 M, 版本 1-15)。
///
/// 为什么只到 15: 红果扫码 URL 实测约 253 字节, M 级别版本 15 容量 412 字节, 余量充足。
/// 版本 16 以上的块结构我无法可靠核对, 不做猜测 —— 宁可容量小, 不能生成扫不出的码。
///
/// 每张表都在构造时用「总码字数」交叉校验:
/// 数据码字 + 纠错码字 必须等于该版本的总码字数, 否则直接抛异常。
/// </summary>
internal static class QrTables
{
    public const int MaxVersion = 15;

    /// <summary>(每块纠错码字, 组1块数, 组1数据码字, 组2块数, 组2数据码字)</summary>
    private static readonly (int Ecc, int G1Blocks, int G1Data, int G2Blocks, int G2Data)[] BlocksM =
    {
        (10, 1, 16, 0, 0),   // v1
        (16, 1, 28, 0, 0),   // v2
        (26, 1, 44, 0, 0),   // v3
        (18, 2, 32, 0, 0),   // v4
        (24, 2, 43, 0, 0),   // v5
        (16, 4, 27, 0, 0),   // v6
        (18, 4, 31, 0, 0),   // v7
        (22, 2, 38, 2, 39),  // v8
        (22, 3, 36, 2, 37),  // v9
        (26, 4, 43, 1, 44),  // v10
        (30, 1, 50, 4, 51),  // v11
        (22, 6, 36, 2, 37),  // v12
        (22, 8, 37, 1, 38),  // v13
        (24, 4, 40, 5, 41),  // v14
        (24, 5, 41, 5, 42),  // v15
    };

    /// <summary>各版本总码字数(数据 + 纠错)。</summary>
    private static readonly int[] TotalCodewords =
    {
        26, 44, 70, 100, 134, 172, 196, 242, 292, 346, 404, 466, 532, 581, 655,
    };

    private static readonly int[][] Alignment =
    {
        Array.Empty<int>(),      // v1
        new[] { 6, 18 },         // v2
        new[] { 6, 22 },         // v3
        new[] { 6, 26 },         // v4
        new[] { 6, 30 },         // v5
        new[] { 6, 34 },         // v6
        new[] { 6, 22, 38 },     // v7
        new[] { 6, 24, 42 },     // v8
        new[] { 6, 26, 46 },     // v9
        new[] { 6, 28, 50 },     // v10
        new[] { 6, 30, 54 },     // v11
        new[] { 6, 32, 58 },     // v12
        new[] { 6, 34, 62 },     // v13
        new[] { 6, 26, 46, 66 }, // v14
        new[] { 6, 26, 48, 70 }, // v15
    };

    static QrTables()
    {
        // 表写错时宁可启动就炸, 也不要生成扫不出的二维码
        for (var version = 1; version <= MaxVersion; version++)
        {
            var (ecc, g1Blocks, g1Data, g2Blocks, g2Data) = BlocksM[version - 1];
            var data = g1Blocks * g1Data + g2Blocks * g2Data;
            var total = data + ecc * (g1Blocks + g2Blocks);
            if (total != TotalCodewords[version - 1])
            {
                throw new InvalidOperationException(
                    $"QR 版本表自检失败: v{version} 数据 {data} + 纠错 {ecc * (g1Blocks + g2Blocks)} = {total}, " +
                    $"但总码字数应为 {TotalCodewords[version - 1]}");
            }
        }
    }

    /// <summary>
    /// 数据区末尾不足一个码字的填充位数(remainder bits)。
    /// 规范值: v1=0, v2-6=7, v7-13=0, v14-20=3。
    /// 几何自检要用它: 数据区模块数 == 总码字数 * 8 + remainder。
    /// </summary>
    private static readonly int[] RemainderBits =
    {
        0, 7, 7, 7, 7, 7, 0, 0, 0, 0, 0, 0, 0, 3, 3,
    };

    public static int RemainderBitCount(int version)
    {
        EnsureVersion(version);
        return RemainderBits[version - 1];
    }

    public static (int Ecc, int G1Blocks, int G1Data, int G2Blocks, int G2Data) Blocks(int version)
    {
        EnsureVersion(version);
        return BlocksM[version - 1];
    }

    public static int DataCodewords(int version)
    {
        EnsureVersion(version);
        var (_, g1Blocks, g1Data, g2Blocks, g2Data) = BlocksM[version - 1];
        return g1Blocks * g1Data + g2Blocks * g2Data;
    }

    public static int TotalCodewordCount(int version)
    {
        EnsureVersion(version);
        return TotalCodewords[version - 1];
    }

    /// <summary>Byte 模式能装多少字节: (数据码字 * 8 - 模式 4 位 - 字符计数位) / 8。</summary>
    public static int DataCapacityBytes(int version)
    {
        var countBits = version <= 9 ? 8 : 16;
        return (DataCodewords(version) * 8 - 4 - countBits) / 8;
    }

    public static int[] AlignmentPositions(int version)
    {
        EnsureVersion(version);
        return Alignment[version - 1];
    }

    private static void EnsureVersion(int version)
    {
        if (version < 1 || version > MaxVersion)
        {
            throw new ArgumentOutOfRangeException(nameof(version), $"仅支持版本 1-{MaxVersion}, 收到 {version}");
        }
    }
}
