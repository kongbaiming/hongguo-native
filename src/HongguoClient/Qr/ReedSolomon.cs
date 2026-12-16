namespace HongguoClient.Qr;

/// <summary>
/// GF(256) 上的 Reed-Solomon 纠错编码, 本原多项式 0x11D。
/// 只做编码(生成纠错码字); 自检用解码在 <see cref="ReedSolomon"/> 的 Syndrone 检查里完成。
/// </summary>
internal static class ReedSolomon
{
    private static readonly byte[] Exp = new byte[512];
    private static readonly byte[] Log = new byte[256];

    static ReedSolomon()
    {
        var value = 1;
        for (var i = 0; i < 255; i++)
        {
            Exp[i] = (byte)value;
            Log[value] = (byte)i;
            value <<= 1;
            if ((value & 0x100) != 0)
            {
                value ^= 0x11D;
            }
        }

        for (var i = 255; i < 512; i++)
        {
            Exp[i] = Exp[i - 255];
        }
    }

    public static byte Multiply(byte a, byte b)
        => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];

    /// <summary>生成多项式 (x - a^0)(x - a^1)...(x - a^(degree-1)), 高次项在前。</summary>
    public static byte[] Generator(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;

        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < result.Length - 1; j++)
            {
                result[j] = (byte)(Multiply(result[j], root) ^ result[j + 1]);
            }

            result[result.Length - 1] = Multiply(result[result.Length - 1], root);
            root = Multiply(root, 0x02);
        }

        return result;
    }

    /// <summary>返回 degree 个纠错码字。</summary>
    public static byte[] Encode(byte[] data, int degree)
    {
        var generator = Generator(degree);
        var remainder = new byte[degree];

        foreach (var value in data)
        {
            var factor = (byte)(value ^ remainder[0]);
            Array.Copy(remainder, 1, remainder, 0, degree - 1);
            remainder[degree - 1] = 0;

            for (var i = 0; i < degree; i++)
            {
                remainder[i] ^= Multiply(generator[i], factor);
            }
        }

        return remainder;
    }

    /// <summary>
    /// 校验一个码字块(数据 + 纠错)是否自洽: 码字多项式在 a^0..a^(eccCount-1) 处必须全为 0。
    /// 自检用 —— 编码器写错时能立刻发现, 而不是等到用户扫码失败。
    /// 注意只能查前 eccCount 个根: RS 只保证这些根为零, 查全部 255 个会误判。
    /// </summary>
    public static bool IsValidBlock(byte[] block, int eccCount)
    {
        for (var i = 0; i < eccCount; i++)
        {
            var evaluated = 0;
            var root = Exp[i];
            foreach (var coefficient in block)
            {
                evaluated = Multiply((byte)evaluated, root) ^ coefficient;
            }

            if (evaluated != 0)
            {
                return false;
            }
        }

        return true;
    }
}
