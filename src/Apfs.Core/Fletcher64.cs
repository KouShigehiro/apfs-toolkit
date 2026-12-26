using System.Buffers.Binary;

namespace Apfs.Core;

/// <summary>
/// APFS 使用的 Fletcher-64 校验算法。
///
/// 为什么不用 CRC/SHA：APFS 全部元数据块（obj_phys_t）的第一个 8 字节就是
/// Fletcher-64 校验值，覆盖该块剩余全部字节。读取元数据前先校验可以避免
/// 把损坏的 B 树节点当成有效数据解析，从而引发越界或误删。
///
/// 参数选择：模数 0xFFFFFFFF（2^32-1，非 2^32），对 4096 字节块计算速度约
/// 数百纳秒，足够覆盖热路径。
/// </summary>
public static class Fletcher64
{
    private const ulong Modulus = 0xFFFFFFFFUL;

    /// <summary>
    /// 计算校验值。数据起点必须是对象头之后的第 8 字节（跳过 cksum 字段）。
    /// </summary>
    /// <param name="data">完整对象字节（含 cksum 字段占位）。</param>
    public static ulong Compute(ReadOnlySpan<byte> data)
    {
        // 规范要求对象长度按 4 字节对齐，未对齐时尾部补零处理，避免越界读取。
        int words = data.Length / 4;
        if (words <= 2)
        {
            return 0;
        }

        ulong sum1 = 0;
        ulong sum2 = 0;

        for (int i = 2; i < words; i++)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i * 4, 4));
            sum1 = (sum1 + value) % Modulus;
            sum2 = (sum2 + sum1) % Modulus;
        }

        // 尾部不足 4 字节的部分按小端补零参与计算（APFS 实际块大小恒为 4K 对齐，
        // 这里仅作为防御性处理）。
        int tail = data.Length & 3;
        if (tail != 0)
        {
            uint value = 0;
            for (int i = 0; i < tail; i++)
            {
                value |= (uint)data[(words * 4) + i] << (8 * i);
            }

            sum1 = (sum1 + value) % Modulus;
            sum2 = (sum2 + sum1) % Modulus;
        }

        ulong lower = Modulus - ((sum1 + sum2) % Modulus);
        ulong upper = Modulus - ((sum1 + lower) % Modulus);
        return (upper << 32) | lower;
    }

    /// <summary>
    /// 校验对象头。返回值 true 表示校验通过；校验失败时通过 <paramref name="warning"/>
    /// 输出可读原因（便于操作日志记录）。
    /// </summary>
    public static bool Verify(ReadOnlySpan<byte> block, out ulong stored, out ulong computed, out string? warning)
    {
        stored = 0;
        computed = 0;
        warning = null;

        if (block.Length < ApfsConstants.ObjPhysSize)
        {
            warning = "对象长度小于 obj_phys_t 头长度";
            return false;
        }

        stored = BinaryPrimitives.ReadUInt64LittleEndian(block);
        computed = Compute(block);

        if (stored == computed)
        {
            return true;
        }

        // 部分第三方实现按 (lower << 32 | upper) 存储，两种字节序都接受，
        // 但记录告警，便于排查非标准镜像。
        ulong reversed = (computed >> 32) | (computed << 32);
        if (stored == reversed)
        {
            warning = "校验值字节序为非标准顺序（lower/upper 互换）";
            return true;
        }

        warning = $"校验值不匹配：存储 0x{stored:X16}，计算 0x{computed:X16}";
        return false;
    }

    /// <summary>把校验值写入对象头（写盘前调用）。</summary>
    public static void Write(Span<byte> block)
    {
        ulong checksum = Compute(block);
        BinaryPrimitives.WriteUInt64LittleEndian(block, checksum);
    }
}
