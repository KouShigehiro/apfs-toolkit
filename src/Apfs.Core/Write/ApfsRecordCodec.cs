using System.Buffers.Binary;
using System.Text;

namespace Apfs.Core.Write;

/// <summary>APFS 目录项/扩展属性/数据流记录的编码与就地修补工具。</summary>
public static class ApfsRecordCodec
{
    private static readonly uint[] Crc32cTable = BuildCrc32cTable();

    /// <summary>USHORT 名称长度上限（含结尾 NUL）。</summary>
    public const int MaxNameBytes = 1023;

    public static byte[] InodeKey(ulong inodeId) => FsKeyComparer.HeaderKey(inodeId, ApfsConstants.FsTypeInode);

    public static byte[] ExtentKey(ulong fileId, ulong logicalOffset) =>
        FsKeyComparer.U64SubKey(fileId, ApfsConstants.FsTypeFileExtent, logicalOffset);

    public static byte[] XattrKey(ulong fileId, string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] key = new byte[8 + 2 + nameBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(key, JKey.Combine(fileId, ApfsConstants.FsTypeXattr));
        BinaryPrimitives.WriteUInt16LittleEndian(key.AsSpan(8), (ushort)nameBytes.Length);
        nameBytes.CopyTo(key.AsSpan(10));
        return key;
    }

    /// <summary>规范化文件名（NFD），并计算 APFS 目录项键的 22 位哈希。</summary>
    public static byte[] NormalizeName(string name)
    {
        try
        {
            return Encoding.UTF8.GetBytes(name.Normalize(NormalizationForm.FormD));
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8.GetBytes(name);
        }
    }

    public static uint DirectoryNameHash(ReadOnlySpan<byte> nfdName)
    {
        string text = Encoding.UTF8.GetString(nfdName);
        uint crc = 0xFFFFFFFFu;
        Span<byte> buffer = stackalloc byte[4];
        foreach (Rune rune in text.EnumerateRunes())
        {
            Rune folded = Rune.ToLowerInvariant(rune);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)folded.Value);
            crc = AppendCrc32c(crc, buffer);
        }

        return (crc << ApfsConstants.DrecHashShift) & ApfsConstants.DrecHashMask;
    }

    public static byte[] DrecKey(ulong parentId, string name, bool hashed)
    {
        byte[] nameBytes = NormalizeName(name);
        if (hashed)
        {
            uint hash = DirectoryNameHash(nameBytes);
            int lenWithNul = nameBytes.Length + 1;
            byte[] key = new byte[12 + lenWithNul];
            BinaryPrimitives.WriteUInt64LittleEndian(key, JKey.Combine(parentId, ApfsConstants.FsTypeDirRec));
            uint lenAndHash = hash | ((uint)lenWithNul & 0x3FFu);
            BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(8), lenAndHash);
            nameBytes.CopyTo(key.AsSpan(12));
            return key;
        }

        int unhashedLen = nameBytes.Length + 1;
        byte[] unhashed = new byte[10 + unhashedLen];
        BinaryPrimitives.WriteUInt64LittleEndian(unhashed, JKey.Combine(parentId, ApfsConstants.FsTypeDirRec));
        BinaryPrimitives.WriteUInt16LittleEndian(unhashed.AsSpan(8), (ushort)unhashedLen);
        nameBytes.CopyTo(unhashed.AsSpan(10));
        return unhashed;
    }

    public static byte[] DrecValue(ulong fileId, ulong dateAdded, ushort flags)
    {
        byte[] value = new byte[22];
        BinaryPrimitives.WriteUInt64LittleEndian(value, fileId);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), dateAdded);
        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(16), flags);
        return value;
    }

    public static byte[] ExtentValue(ulong length, ulong physicalBlock)
    {
        byte[] value = new byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(value, length & ApfsConstants.FileExtentLenMask);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), physicalBlock);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(16), 0);
        return value;
    }

    /// <summary>构造全新的 j_inode_val_t（92 字节固定头 + 名称/数据流扩展字段）。</summary>
    public static byte[] BuildInodeValue(
        ulong inodeId,
        ulong parentId,
        ushort mode,
        string name,
        ulong size,
        ulong allocatedSize,
        ulong timestampNs,
        uint linkCount = 1)
    {
        bool isDirectory = (mode & ApfsConstants.ModeTypeMask) == ApfsConstants.ModeTypeDir;
        List<(byte Type, byte[] Data)> fields = new();
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        fields.Add((ApfsConstants.InodeExtName, nameBytes));
        if (!isDirectory)
        {
            byte[] dstream = new byte[40];
            BinaryPrimitives.WriteUInt64LittleEndian(dstream, size);
            BinaryPrimitives.WriteUInt64LittleEndian(dstream.AsSpan(8), allocatedSize);
            BinaryPrimitives.WriteUInt64LittleEndian(dstream.AsSpan(16), 0);
            fields.Add((ApfsConstants.InodeExtDstream, dstream));
        }

        int entriesEnd = 4 + (fields.Count * 4);
        int used = 0;
        foreach ((_, byte[] data) in fields)
        {
            used += Align8(data.Length);
        }

        byte[] value = new byte[92 + entriesEnd + used];
        BinaryPrimitives.WriteUInt64LittleEndian(value, parentId);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), inodeId);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(16), timestampNs);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(24), timestampNs);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(32), timestampNs);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(40), timestampNs);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(48), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(56), linkCount);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(72), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(76), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(80), mode);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(84), size);

        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(92), (ushort)fields.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(94), (ushort)used);
        int dataCursor = 92 + entriesEnd;
        for (int i = 0; i < fields.Count; i++)
        {
            int entryOffset = 96 + (i * 4);
            value[entryOffset] = fields[i].Type;
            BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(entryOffset + 2), (ushort)fields[i].Data.Length);
            fields[i].Data.CopyTo(value.AsSpan(dataCursor));
            dataCursor = Align8(dataCursor + fields[i].Data.Length);
        }

        return value;
    }

    public static void PatchInodeU64(byte[] raw, int offset, ulong value)
    {
        if (offset >= 0 && offset + 8 <= raw.Length)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(offset), value);
        }
    }

    public static void PatchInodeU32(byte[] raw, int offset, uint value)
    {
        if (offset >= 0 && offset + 4 <= raw.Length)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(offset), value);
        }
    }

    public static void PatchInodeU16(byte[] raw, int offset, ushort value)
    {
        if (offset >= 0 && offset + 2 <= raw.Length)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(offset), value);
        }
    }

    /// <summary>修补 inode 内嵌的数据流大小与分配大小（若存在 type=8 扩展字段）。</summary>
    public static bool PatchInodeDstream(byte[] raw, ulong size, ulong allocatedSize)
    {
        int dstream = FindXFieldOffset(raw, ApfsConstants.InodeExtDstream);
        if (dstream < 0)
        {
            return false;
        }

        if (dstream + 24 <= raw.Length)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(dstream), size);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(dstream + 8), allocatedSize);
            BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(dstream + 16), 0);
        }

        return true;
    }

    /// <summary>定位 inode 扩展字段数据区偏移；找不到返回 -1。</summary>
    public static int FindXFieldOffset(byte[] raw, byte type)
    {
        if (raw.Length < 96)
        {
            return -1;
        }

        int numExts = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(92));
        if (numExts <= 0 || 96 + (numExts * 4) > raw.Length)
        {
            return -1;
        }

        int dataCursor = 96 + (numExts * 4);
        for (int i = 0; i < numExts; i++)
        {
            int entry = 96 + (i * 4);
            byte extType = raw[entry];
            int extSize = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(entry + 2));
            if (dataCursor + extSize > raw.Length)
            {
                return -1;
            }

            if (extType == type)
            {
                return dataCursor;
            }

            dataCursor = Align8(dataCursor + extSize);
        }

        return -1;
    }

    public static ulong NowNs()
    {
        long ticks = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
        return ticks > 0 ? (ulong)ticks * 100UL : 0;
    }

    public static ulong ToNs(DateTime time)
    {
        DateTime utc = time.Kind == DateTimeKind.Utc ? time : time.ToUniversalTime();
        long ticks = utc.Ticks - DateTime.UnixEpoch.Ticks;
        return ticks <= 0 ? 0 : (ulong)ticks * 100UL;
    }

    public static int Align8(int value) => (value + 7) & ~7;

    private static uint[] BuildCrc32cTable()
    {
        uint[] table = new uint[256];
        const uint Poly = 0x82F63B78u;
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ Poly : crc >> 1;
            }

            table[i] = crc;
        }

        return table;
    }

    private static uint AppendCrc32c(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc = Crc32cTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }
}
