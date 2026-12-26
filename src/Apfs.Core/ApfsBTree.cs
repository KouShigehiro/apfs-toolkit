using System.Buffers.Binary;
using Apfs.Core.IO;

namespace Apfs.Core;

/// <summary>B 树键比较器。用 Span 重载避免遍历时产生键数组分配。</summary>
public delegate int ApfsKeyComparer(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right);

/// <summary>B 树叶子条目访问器。</summary>
public delegate void ApfsEntryVisitor(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);

/// <summary>
/// 通用 APFS B 树读取器。
///
/// 关键点（依据 Apple File System Reference 与真实盘验证）：
/// 1) 键区紧跟在表空间之后，TOC 中的键偏移相对**键区起点**正向计算；
/// 2) 值区从块末尾向低地址增长（根节点的基准在末尾 40 字节 btree_info_t 之前），
///    TOC 中的值偏移是相对值区基准的**负偏移**；
/// 3) 固定长度键值树（omap / spaceman 等）的 TOC 条目为 kvoff_t(4 字节)，
///    变长树为 kvloc_t(8 字节，k(off,len) + v(off,len))；
/// 4) 内部节点的子节点引用：物理树存 paddr，虚拟树存 oid，需要经 omap 解析，
///    由构造函数注入 <c>childResolver</c> 区分，避免把 oid 当块号读而毁坏解析；
/// 5) 值偏移 0xFFFF/0xFFFE 是幽灵/空值哨兵，必须按「无值」处理而不是当偏移。
/// </summary>
public sealed class ApfsBTreeReader
{
    private readonly BlockCache _cache;
    private readonly uint _blockSize;
    private readonly bool _physicalChildren;
    private readonly Func<ulong, ulong>? _childResolver;
    private readonly int _fixedKeySize;
    private readonly int _fixedValueSize;
    private readonly int _maxDepth;

    public ApfsBTreeReader(
        BlockCache cache,
        uint blockSize,
        ulong rootPaddr,
        bool physicalChildren,
        Func<ulong, ulong>? childResolver,
        string treeName,
        int fixedKeySize = 0,
        int fixedValueSize = 0,
        int maxDepth = 32)
    {
        _cache = cache;
        _blockSize = blockSize;
        RootPaddr = rootPaddr;
        _physicalChildren = physicalChildren;
        _childResolver = childResolver;
        TreeName = treeName;
        _fixedKeySize = fixedKeySize;
        _fixedValueSize = fixedValueSize;
        _maxDepth = maxDepth;
    }

    public ulong RootPaddr { get; }

    public string TreeName { get; }

    /// <summary>遍历统计：访问的节点数（用于完整性校验报告）。</summary>
    public long VisitedNodes { get; private set; }

    /// <summary>
    /// 有序区间扫描。lower/upper 为闭区间边界（可为 null 表示不限制）。
    /// 只下探与区间相交的子树，因此定位单个 inode 或单目录时开销为 O(log n + k)。
    /// </summary>
    public void Scan(byte[]? lower, byte[]? upper, ApfsKeyComparer comparer, ApfsEntryVisitor visitor)
    {
        if (RootPaddr == 0 || RootPaddr >= (ulong)(_cacheLengthBlocks()))
        {
            throw new ApfsCorruptionException($"{TreeName}：根节点块地址非法（{RootPaddr}）");
        }

        ScanNode(RootPaddr, lower, upper, comparer, visitor, 0);
    }

    /// <summary>全树遍历。</summary>
    public void ScanAll(ApfsKeyComparer comparer, ApfsEntryVisitor visitor) => Scan(null, null, comparer, visitor);

    /// <summary>
    /// 定位第一个满足 key >= target 的条目。
    /// </summary>
    public bool TryFindFirst(byte[] target, ApfsKeyComparer comparer, out byte[] key, out byte[] value)
    {
        byte[]? foundKey = null;
        byte[]? foundValue = null;

        Scan(target, null, comparer, (k, v) =>
        {
            if (foundKey is null && comparer(k, target) >= 0)
            {
                foundKey = k.ToArray();
                foundValue = v.ToArray();
            }
        });

        key = foundKey ?? Array.Empty<byte>();
        value = foundValue ?? Array.Empty<byte>();
        return foundKey is not null;
    }

    private long _cacheLengthBlocks()
    {
        // BlockCache 不暴露容量，这里用 paddr 的合理上限做保护：2^48 个块 = 1 EiB，
        // 足以覆盖任何真实设备，同时拦截 0xFFFFFFFFFFFFFFFF 这类明显脏值。
        return 1L << 48;
    }

    private void ScanNode(
        ulong paddr,
        byte[]? lower,
        byte[]? upper,
        ApfsKeyComparer comparer,
        ApfsEntryVisitor visitor,
        int depth)
    {
        if (depth > _maxDepth)
        {
            throw new ApfsCorruptionException($"{TreeName}：B 树深度超过 {_maxDepth}，疑似存在环");
        }

        VisitedNodes++;

        ReadOnlySpan<byte> block = _cache.GetBlock((long)paddr);
        NodeView node = new(block, _blockSize, _fixedKeySize, _fixedValueSize, TreeName);

        if (node.IsHashed)
        {
            throw new ApfsCorruptionException($"{TreeName}：不支持 BTNODE_HASHED 哈希树节点");
        }

        if (node.IsLeaf)
        {
            ReadOnlySpan<byte> lowerSpan = lower;
            ReadOnlySpan<byte> upperSpan = upper;

            for (uint i = 0; i < node.NKeys; i++)
            {
                node.GetEntry(i, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value);

                if (lower is not null && comparer(key, lowerSpan) < 0)
                {
                    continue;
                }

                if (upper is not null && comparer(key, upperSpan) > 0)
                {
                    break;
                }

                visitor(key, value);
            }

            return;
        }

        // 内部节点：第 i 个条目的键是其子树的**最小键**。
        ReadOnlySpan<byte> lowerBound = lower;
        ReadOnlySpan<byte> upperBound = upper;

        for (uint i = 0; i < node.NKeys; i++)
        {
            node.GetEntry(i, out ReadOnlySpan<byte> subTreeMin, out ReadOnlySpan<byte> childRef);

            if (upper is not null && comparer(subTreeMin, upperBound) > 0)
            {
                break;
            }

            if (lower is not null && i + 1 < node.NKeys)
            {
                node.GetEntry(i + 1, out ReadOnlySpan<byte> nextMin, out _);
                if (comparer(nextMin, lowerBound) <= 0)
                {
                    continue;
                }
            }

            if (childRef.Length < 8)
            {
                throw new ApfsCorruptionException($"{TreeName}：内部节点子引用长度不足（{childRef.Length}）");
            }

            ulong childRefValue = BinaryPrimitives.ReadUInt64LittleEndian(childRef);
            ulong childPaddr = _physicalChildren
                ? childRefValue
                : (_childResolver?.Invoke(childRefValue)
                   ?? throw new ApfsCorruptionException($"{TreeName}：虚拟树缺少 omap 解析器"));

            if (childPaddr == 0)
            {
                throw new ApfsCorruptionException(
                    $"{TreeName}：子节点 {childRefValue} 无法解析为物理块（omap 缺项）");
            }

            ScanNode(childPaddr, lower, upper, comparer, visitor, depth + 1);
        }
    }

    /// <summary>节点视图（ref struct，零拷贝）。</summary>
    private ref struct NodeView
    {
        private const int DataOffset = ApfsConstants.ObjPhysSize + 24; // 56

        /// <summary>根节点末尾附带的 btree_info_t 长度。</summary>
        private const int BTreeInfoSize = 40;

        /// <summary>哨兵：幽灵条目（仅有键无值）。</summary>
        private const int ValueOffsetGhost = 0xFFFF;

        /// <summary>哨兵：空值条目。</summary>
        private const int ValueOffsetEmpty = 0xFFFE;

        private readonly ReadOnlySpan<byte> _block;
        private readonly uint _blockSize;
        private readonly int _fixedKeySize;
        private readonly int _fixedValueSize;
        private readonly int _tocStart;
        private readonly int _entrySize;

        /// <summary>键区起点：表空间之后。TOC 中的键偏移相对此位置。</summary>
        private readonly int _keyAreaStart;

        /// <summary>值区基准：根节点在 btree_info_t 之前，非根节点在块末尾。值偏移是相对此位置的负偏移。</summary>
        private readonly int _valueAreaBase;

        public readonly ushort Flags;
        public readonly ushort Level;
        public readonly uint NKeys;

        public NodeView(
            ReadOnlySpan<byte> block,
            uint blockSize,
            int fixedKeySize,
            int fixedValueSize,
            string treeName)
        {
            _block = block;
            _blockSize = blockSize;
            _fixedKeySize = fixedKeySize;
            _fixedValueSize = fixedValueSize;

            if (block.Length < blockSize || blockSize < 64)
            {
                throw new ApfsCorruptionException($"{treeName}：节点大小 {block.Length} 与块大小 {blockSize} 不符");
            }

            Flags = SpanRead.U16(block, ApfsConstants.ObjPhysSize, "btn_flags");
            Level = SpanRead.U16(block, ApfsConstants.ObjPhysSize + 2, "btn_level");
            NKeys = SpanRead.U32(block, ApfsConstants.ObjPhysSize + 4, "btn_nkeys");

            int tableOff = SpanRead.U16(block, ApfsConstants.ObjPhysSize + 8, "btn_table_space.off");
            int tableLen = SpanRead.U16(block, ApfsConstants.ObjPhysSize + 10, "btn_table_space.len");

            _entrySize = (Flags & ApfsConstants.BtnodeFixedKvSize) != 0 ? 4 : 8;
            _tocStart = DataOffset + tableOff;
            _keyAreaStart = _tocStart + tableLen;
            bool isRoot = (Flags & ApfsConstants.BtnodeRoot) != 0;
            _valueAreaBase = (int)blockSize - (isRoot ? BTreeInfoSize : 0);

            if (NKeys > 65535)
            {
                throw new ApfsCorruptionException($"{treeName}：节点键数异常（{NKeys}）");
            }

            long needed = (long)NKeys * _entrySize;
            if (_tocStart < DataOffset || _tocStart + needed > blockSize || tableLen < needed)
            {
                throw new ApfsCorruptionException(
                    $"{treeName}：TOC 越界（tocStart={_tocStart}, nkeys={NKeys}, entrySize={_entrySize}, tableLen={tableLen}）");
            }

            if (_keyAreaStart < DataOffset || _keyAreaStart > _valueAreaBase)
            {
                throw new ApfsCorruptionException(
                    $"{treeName}：键区/值区边界异常（keyAreaStart={_keyAreaStart}, valueAreaBase={_valueAreaBase}）");
            }
        }

        public bool IsRoot => (Flags & ApfsConstants.BtnodeRoot) != 0;

        public bool IsLeaf => (Flags & ApfsConstants.BtnodeLeaf) != 0;

        public bool IsHashed => (Flags & ApfsConstants.BtnodeHashed) != 0;

        public bool IsFixed => (Flags & ApfsConstants.BtnodeFixedKvSize) != 0;

        public void GetEntry(uint index, out ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value)
        {
            // TOC 条目布局（APFS 规范）：
            //   定长：kvoff_t { uint16 k; uint16 v; }
            //   变长：kvloc_t { nloc k{off,len}; nloc v{off,len}; }
            // 键偏移相对键区起点（正向）；值偏移相对值区基准（负偏移，取值位置 = 基准 - v）。
            int tocOffset = _tocStart + (int)index * _entrySize;
            int keyOff;
            int valueOff;
            int keyLen;
            int valueLen;

            if (IsFixed)
            {
                keyOff = SpanRead.U16(_block, tocOffset, "kv.k_off");
                valueOff = SpanRead.U16(_block, tocOffset + 2, "kv.v_off");
                keyLen = _fixedKeySize;
                // 规范：非叶节点的值固定为 8 字节子对象标识（oid_t），
                // 只有叶节点才使用 btree_info 中的定长值大小。
                valueLen = IsLeaf ? _fixedValueSize : 8;
            }
            else
            {
                keyOff = SpanRead.U16(_block, tocOffset, "kv.k_off");
                keyLen = SpanRead.U16(_block, tocOffset + 2, "kv.k_len");
                valueOff = SpanRead.U16(_block, tocOffset + 4, "kv.v_off");
                valueLen = SpanRead.U16(_block, tocOffset + 6, "kv.v_len");
            }

            int keyStart = _keyAreaStart + keyOff;

            if (keyLen <= 0 || keyStart < _keyAreaStart || keyStart + keyLen > _block.Length)
            {
                throw new ApfsCorruptionException(
                    $"键越界（idx={index}, keyAreaStart={_keyAreaStart}, k_off={keyOff}, start={keyStart}, len={keyLen}, block={_block.Length}）");
            }

            key = _block.Slice(keyStart, keyLen);

            // 幽灵 / 空值条目：没有可读取的值，返回空切片，避免把哨兵当偏移使用。
            if (valueOff is ValueOffsetGhost or ValueOffsetEmpty)
            {
                value = ReadOnlySpan<byte>.Empty;
                return;
            }

            int valueStart = _valueAreaBase - valueOff;

            if (valueLen < 0 || valueOff < 0 || valueStart < 0 || valueStart + valueLen > _valueAreaBase)
            {
                throw new ApfsCorruptionException(
                    $"值越界（idx={index}, valueAreaBase={_valueAreaBase}, v_off={valueOff}, start={valueStart}, len={valueLen}）");
            }

            value = _block.Slice(valueStart, valueLen);
        }
    }
}

/// <summary>
/// 文件系统树键比较规则。
///
/// 为什么不能直接 memcmp：j_key 的 obj_id_and_type 是小端存储的 uint64，
/// 但 APFS 的排序语义是「先 obj_id 再记录类型」，等价于把该 uint64 当数值比较；
/// 按字节比较会得到完全不同的顺序，导致二分下探拿到错误分支。
/// </summary>
public static class FsKeyComparer
{
    public static readonly ApfsKeyComparer Compare = static (left, right) =>
    {
        if (left.Length < JKey.Size || right.Length < JKey.Size)
        {
            return left.Length.CompareTo(right.Length);
        }

        ulong lk = BinaryPrimitives.ReadUInt64LittleEndian(left[..JKey.Size]);
        ulong rk = BinaryPrimitives.ReadUInt64LittleEndian(right[..JKey.Size]);

        // j_key 位布局：高 4 位类型、低 60 位 obj_id。
        // 排序语义是「先 obj_id、再类型」，不能直接按 uint64 数值比较
        //（那样会先比较高位的类型，得到 type 优先的错误顺序）。
        ulong lObj = lk & ApfsConstants.ObjIdMask;
        ulong rObj = rk & ApfsConstants.ObjIdMask;
        if (lObj != rObj)
        {
            return lObj < rObj ? -1 : 1;
        }

        ulong lType = lk >> 60;
        ulong rType = rk >> 60;
        if (lType != rType)
        {
            return lType < rType ? -1 : 1;
        }

        // 子键按 APFS 规范语义比较，而不是简单按原始字节：
        // 目录项（哈希格式）先比 22 位哈希（数值序）再比名字；
        // 文件 extent 的逻辑偏移是 uint64 数值序；扩展属性/快照键比名字。
        switch (lType)
        {
            case ApfsConstants.FsTypeDirRec when left.Length >= 12 && right.Length >= 12:
            {
                uint lh = BinaryPrimitives.ReadUInt32LittleEndian(left.Slice(8, 4)) & ApfsConstants.DrecHashMask;
                uint rh = BinaryPrimitives.ReadUInt32LittleEndian(right.Slice(8, 4)) & ApfsConstants.DrecHashMask;
                if (lh != rh)
                {
                    return lh < rh ? -1 : 1;
                }

                return CompareCString(left[12..], right[12..]);
            }

            case ApfsConstants.FsTypeDirRec when left.Length >= 10 && right.Length >= 10:
                return CompareCString(left[10..], right[10..]);

            case ApfsConstants.FsTypeFileExtent when left.Length >= 16 && right.Length >= 16:
            {
                ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(left.Slice(8, 8));
                ulong ro = BinaryPrimitives.ReadUInt64LittleEndian(right.Slice(8, 8));
                if (lo != ro)
                {
                    return lo < ro ? -1 : 1;
                }

                return 0;
            }

            case ApfsConstants.FsTypeXattr when left.Length >= 10 && right.Length >= 10:
                return CompareCString(left[10..], right[10..]);

            case ApfsConstants.FsTypeSnapMetadata when left.Length >= 10 && right.Length >= 10:
                return CompareCString(left[10..], right[10..]);
        }

        ReadOnlySpan<byte> ls = left[JKey.Size..];
        ReadOnlySpan<byte> rs = right[JKey.Size..];
        int common = Math.Min(ls.Length, rs.Length);

        for (int i = 0; i < common; i++)
        {
            if (ls[i] != rs[i])
            {
                return ls[i] < rs[i] ? -1 : 1;
            }
        }

        return ls.Length.CompareTo(rs.Length);
    };

    private static int CompareCString(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int lend = left.IndexOf((byte)0);
        int rend = right.IndexOf((byte)0);
        if (lend < 0)
        {
            lend = left.Length;
        }

        if (rend < 0)
        {
            rend = right.Length;
        }

        int common = Math.Min(lend, rend);
        for (int i = 0; i < common; i++)
        {
            if (left[i] != right[i])
            {
                return left[i] < right[i] ? -1 : 1;
            }
        }

        return lend.CompareTo(rend);
    }

    /// <summary>构造 j_key 前缀键（只含 obj_id + 类型）。</summary>
    public static byte[] HeaderKey(ulong objId, byte type)
    {
        byte[] key = new byte[JKey.Size];
        BinaryPrimitives.WriteUInt64LittleEndian(key, JKey.Combine(objId, type));
        return key;
    }

    /// <summary>
    /// 构造「某对象某类型的全部子键」上界：前缀键 + 全 0xFF 子键。
    /// 用于把区间扫描限制在一个对象的某一类记录内。
    /// </summary>
    public static byte[] UpperKey(ulong objId, byte type, int subKeyBytes = 1024)
    {
        byte[] key = new byte[JKey.Size + subKeyBytes];
        BinaryPrimitives.WriteUInt64LittleEndian(key, JKey.Combine(objId, type));
        key.AsSpan(JKey.Size).Fill(0xFF);
        return key;
    }

    /// <summary>构造带 u64 子键的键（文件 extent 的 logical_addr）。</summary>
    public static byte[] U64SubKey(ulong objId, byte type, ulong subKey)
    {
        byte[] key = new byte[JKey.Size + 8];
        BinaryPrimitives.WriteUInt64LittleEndian(key, JKey.Combine(objId, type));
        BinaryPrimitives.WriteUInt64LittleEndian(key.AsSpan(JKey.Size), subKey);
        return key;
    }

    /// <summary>构造带名称子键的键（目录项 / 扩展属性）。</summary>
    public static byte[] NameSubKey(ulong objId, byte type, string name)
    {
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        byte[] key = new byte[JKey.Size + 2 + nameBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(key, JKey.Combine(objId, type));
        BinaryPrimitives.WriteUInt16LittleEndian(key.AsSpan(JKey.Size), (ushort)nameBytes.Length);
        nameBytes.CopyTo(key.AsSpan(JKey.Size + 2));
        return key;
    }
}

/// <summary>对象映射树键比较：先 oid，再 xid，均为 uint64 数值序。</summary>
public static class OmapKeyComparer
{
    public static readonly ApfsKeyComparer Compare = static (left, right) =>
    {
        if (left.Length < 16 || right.Length < 16)
        {
            return left.Length.CompareTo(right.Length);
        }

        ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(left[..8]);
        ulong ro = BinaryPrimitives.ReadUInt64LittleEndian(right[..8]);
        if (lo != ro)
        {
            return lo < ro ? -1 : 1;
        }

        ulong lx = BinaryPrimitives.ReadUInt64LittleEndian(left.Slice(8, 8));
        ulong rx = BinaryPrimitives.ReadUInt64LittleEndian(right.Slice(8, 8));
        if (lx != rx)
        {
            return lx < rx ? -1 : 1;
        }

        return 0;
    };

    public static byte[] MakeKey(ulong oid, ulong xid)
    {
        byte[] key = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(key, oid);
        BinaryPrimitives.WriteUInt64LittleEndian(key.AsSpan(8), xid);
        return key;
    }
}
