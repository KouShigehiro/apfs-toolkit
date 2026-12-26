using System.Buffers.Binary;

namespace Apfs.Core.Write;

/// <summary>B 树构建器生成的节点。</summary>
public sealed class BuiltBTreeNode
{
    public required ulong Paddr { get; init; }
    public required ulong Oid { get; init; }
    public required ushort Level { get; init; }
    public required bool IsLeaf { get; init; }
    public required bool IsRoot { get; init; }
    public required int EntryCount { get; init; }
}

/// <summary>B 树构建结果。</summary>
public sealed class BTreeBuildResult
{
    public required ulong RootPaddr { get; init; }
    public required ulong RootOid { get; init; }
    public required IReadOnlyList<BuiltBTreeNode> Nodes { get; init; }
    public required int KeyCount { get; init; }
}

/// <summary>
/// 从有序键值对重建 APFS B 树（支持定长/变长键值、物理/虚拟树）。
/// 节点按 APFS 规范布局：TOC 在表空间、键区向前增长、值区从块尾反向增长、
/// 根节点末尾保留 40 字节 btree_info_t；每个块写入 Fletcher64 校验和。
/// </summary>
public sealed class ApfsBTreeBuilder
{
    private readonly uint _blockSize;
    private readonly ulong _xid;
    private readonly uint _subtype;
    private readonly bool _fixed;
    private readonly bool _physical;
    private readonly uint _btFlags;
    private readonly int _fixedKeySize;
    private readonly int _fixedValueSize;
    private readonly Func<ulong> _allocateBlock;
    private readonly Action<ulong, byte[]> _writeBlock;
    private readonly Func<ulong>? _allocateOid;
    private readonly List<BuiltBTreeNode> _nodes = new();

    public ApfsBTreeBuilder(
        uint blockSize,
        ulong xid,
        uint subtype,
        bool fixedKv,
        bool physical,
        int fixedKeySize,
        int fixedValueSize,
        Func<ulong> allocateBlock,
        Action<ulong, byte[]> writeBlock,
        Func<ulong>? allocateOid)
    {
        _blockSize = blockSize;
        _xid = xid;
        _subtype = subtype;
        _fixed = fixedKv;
        _physical = physical;
        _fixedKeySize = fixedKeySize;
        _fixedValueSize = fixedValueSize;
        _btFlags = physical
            ? ApfsConstants.BtreePhysical | ApfsConstants.BtreeSequentialInsert
            : ApfsConstants.BtreeSequentialInsert;
        _allocateBlock = allocateBlock;
        _writeBlock = writeBlock;
        _allocateOid = allocateOid;
    }

    /// <summary>按 <paramref name="comparer"/> 排序并构建整棵树。</summary>
    public BTreeBuildResult Build(IReadOnlyList<(byte[] Key, byte[] Value)> entries, ApfsKeyComparer comparer)
    {
        List<(byte[] Key, byte[] Value)> sorted = entries.ToList();
        sorted.Sort((a, b) => comparer(a.Key, b.Key));
        for (int i = 1; i < sorted.Count; i++)
        {
            if (comparer(sorted[i - 1].Key, sorted[i].Key) == 0)
            {
                throw new ApfsTransactionException("重建 B 树失败：存在重复键");
            }
        }

        int longestKey = 0;
        int longestVal = 0;
        foreach ((byte[] key, byte[] value) in sorted)
        {
            longestKey = Math.Max(longestKey, key.Length);
            longestVal = Math.Max(longestVal, value.Length);
        }

        // 第 0 层：叶子节点。
        List<ChildRef> level = BuildLeaves(sorted);
        ushort levelIndex = 0;

        while (level.Count > 1)
        {
            levelIndex++;
            level = BuildInternalLevel(level, levelIndex);
        }

        ChildRef root = level[0];

        return new BTreeBuildResult
        {
            RootPaddr = root.Paddr,
            RootOid = root.Oid,
            Nodes = _nodes,
            KeyCount = sorted.Count,
        };
    }

    private List<ChildRef> BuildLeaves(List<(byte[] Key, byte[] Value)> entries)
    {
        if (entries.Count == 0)
        {
            byte[] empty = BuildNodeBlock(entries, true, 0, out ulong paddr, out ulong oid);
            _writeBlock(paddr, empty);
            _nodes.Add(new BuiltBTreeNode { Paddr = paddr, Oid = oid, Level = 0, IsLeaf = true, IsRoot = true, EntryCount = 0 });
            return new List<ChildRef> { new(Array.Empty<byte>(), paddr, oid) };
        }

        List<List<(byte[] Key, byte[] Value)>> groups = GroupEntries(entries, isLeaf: true);
        bool single = groups.Count == 1;
        List<ChildRef> refs = new();
        foreach (List<(byte[] Key, byte[] Value)> group in groups)
        {
            ulong oid;
            byte[] block = BuildNodeBlock(group, single, 0, out ulong paddr, out oid, out _);
            _writeBlock(paddr, block);
            _nodes.Add(new BuiltBTreeNode
            {
                Paddr = paddr,
                Oid = oid,
                Level = 0,
                IsLeaf = true,
                IsRoot = single,
                EntryCount = group.Count,
            });
            refs.Add(new ChildRef(group[0].Key, paddr, oid));
        }

        return refs;
    }

    private List<ChildRef> BuildInternalLevel(List<ChildRef> children, ushort level)
    {
        // 内部节点条目：键=子节点最小键，值=子节点引用（oid 或 paddr）。
        List<(byte[] Key, byte[] Value)> entries = new(children.Count);
        foreach (ChildRef child in children)
        {
            byte[] value = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(value, child.Oid);
            entries.Add((child.Key, value));
        }

        bool single = entries.Count <= 1 || FitsInNode(entries, isLeaf: false, isRoot: true);
        List<List<(byte[] Key, byte[] Value)>> groups = single
            ? new List<List<(byte[] Key, byte[] Value)>> { entries }
            : GroupEntries(entries, isLeaf: false);

        // GroupEntries 返回一组时表示整组可放入根节点（或已按根容量拆为两组）。
        bool singleRoot = groups.Count == 1 && FitsInNode(groups[0], isLeaf: false, isRoot: true);
        List<ChildRef> refs = new();
        foreach (List<(byte[] Key, byte[] Value)> group in groups)
        {
            byte[] block = BuildNodeBlock(group, singleRoot, level, out ulong paddr, out ulong oid, out _);
            _writeBlock(paddr, block);
            _nodes.Add(new BuiltBTreeNode
            {
                Paddr = paddr,
                Oid = oid,
                Level = level,
                IsLeaf = false,
                IsRoot = singleRoot,
                EntryCount = group.Count,
            });
            refs.Add(new ChildRef(group[0].Key, paddr, oid));
        }

        return refs;
    }

    private List<List<(byte[] Key, byte[] Value)>> GroupEntries(
        List<(byte[] Key, byte[] Value)> entries,
        bool isLeaf)
    {
        // 先尝试整组放进根节点（根节点可用空间少 40 字节 btree_info）。
        if (FitsInNode(entries, isLeaf, isRoot: true))
        {
            return new List<List<(byte[] Key, byte[] Value)>> { entries };
        }

        List<List<(byte[] Key, byte[] Value)>> groups = new();
        List<(byte[] Key, byte[] Value)> current = new();
        foreach ((byte[] Key, byte[] Value) entry in entries)
        {
            current.Add(entry);
            if (!FitsInNode(current, isLeaf, isRoot: false))
            {
                current.RemoveAt(current.Count - 1);
                if (current.Count == 0)
                {
                    throw new ApfsTransactionException(
                        $"B 树条目过大，无法放入 {_blockSize} 字节节点（key={entry.Key.Length}, value={entry.Value.Length}）");
                }

                groups.Add(current);
                current = new List<(byte[] Key, byte[] Value)> { entry };
            }
        }

        if (current.Count > 0)
        {
            groups.Add(current);
        }

        // 刚好能放进非根节点但放不进根节点（差 40 字节 btree_info）时，必须拆成两个节点。
        if (groups.Count == 1 && !FitsInNode(groups[0], isLeaf, isRoot: true))
        {
            List<(byte[] Key, byte[] Value)> all = groups[0];
            if (all.Count < 2)
            {
                throw new ApfsTransactionException("B 树根节点容量不足，无法拆分");
            }

            int half = all.Count / 2;
            groups = new List<List<(byte[] Key, byte[] Value)>>
            {
                all.GetRange(0, half),
                all.GetRange(half, all.Count - half),
            };
        }

        return groups;
    }

    private bool FitsInNode(List<(byte[] Key, byte[] Value)> entries, bool isLeaf, bool isRoot)
    {
        int tocEntry = _fixed ? 4 : 8;
        int keySize = _fixed ? _fixedKeySize : 0;
        int valSize = _fixed ? (isLeaf ? _fixedValueSize : 8) : 0;
        int usedKeys = 0;
        int usedVals = 0;
        foreach ((byte[] key, byte[] value) in entries)
        {
            usedKeys += ApfsRecordCodec.Align8(_fixed ? keySize : key.Length);
            usedVals += ApfsRecordCodec.Align8(_fixed ? valSize : value.Length);
        }

        int tableLen = entries.Count * tocEntry;
        int total = 56 + tableLen + usedKeys + usedVals + (isRoot ? 40 : 0);
        return total <= _blockSize;
    }

    private byte[] BuildNodeBlock(
        List<(byte[] Key, byte[] Value)> entries,
        bool isRoot,
        ushort level,
        out ulong paddr,
        out ulong oid) => BuildNodeBlock(entries, isRoot, level, out paddr, out oid, out _);

    private byte[] BuildNodeBlock(
        List<(byte[] Key, byte[] Value)> entries,
        bool isRoot,
        ushort level,
        out ulong paddr,
        out ulong oid,
        out bool isLeaf)
    {
        isLeaf = level == 0;
        paddr = _allocateBlock();
        oid = _physical ? paddr : (_allocateOid?.Invoke() ?? throw new ApfsTransactionException("虚拟 B 树缺少 oid 分配器"));

        byte[] block = new byte[_blockSize];
        bool isLeafNode = isLeaf;
        ushort btnFlags = 0;
        if (isRoot)
        {
            btnFlags |= ApfsConstants.BtnodeRoot;
        }

        if (isLeafNode)
        {
            btnFlags |= ApfsConstants.BtnodeLeaf;
        }

        if (_fixed)
        {
            btnFlags |= ApfsConstants.BtnodeFixedKvSize;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(8), oid);
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(16), _xid);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(24), isRoot ? 0x40000002u : 0x40000003u);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(28), _subtype);

        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(32), btnFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(34), level);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(36), (uint)entries.Count);

        int tocStart = 56;
        int entrySize = _fixed ? 4 : 8;
        int tableLen = entries.Count * entrySize;
        int keyAreaStart = tocStart + tableLen;
        int valueAreaBase = isRoot ? (int)_blockSize - 40 : (int)_blockSize;

        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(40), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(42), (ushort)tableLen);

        int keyCursor = keyAreaStart;
        int valCursor = valueAreaBase;
        int longestKey = 0;
        int longestVal = 0;

        for (int i = 0; i < entries.Count; i++)
        {
            byte[] key = entries[i].Key;
            byte[] value = entries[i].Value;
            longestKey = Math.Max(longestKey, key.Length);
            longestVal = Math.Max(longestVal, value.Length);

            int keyStart = keyCursor;
            int keyStoredLen = _fixed ? _fixedKeySize : key.Length;
            keyCursor = ApfsRecordCodec.Align8(keyStart + keyStoredLen);

            int valueStoredLen = _fixed ? (isLeafNode ? _fixedValueSize : 8) : value.Length;
            valCursor -= valueStoredLen;
            valCursor &= ~7;
            int valueStart = valCursor;

            if (keyStoredLen > key.Length || valueStoredLen > value.Length)
            {
                throw new ApfsTransactionException("B 树定长条目长度不足");
            }

            if (keyCursor > valueStart)
            {
                throw new ApfsTransactionException("B 树节点容量溢出");
            }

            key.AsSpan(0, keyStoredLen).CopyTo(block.AsSpan(keyStart, keyStoredLen));
            value.AsSpan(0, valueStoredLen).CopyTo(block.AsSpan(valueStart, valueStoredLen));

            int toc = tocStart + (i * entrySize);
            int kOff = keyStart - keyAreaStart;
            int vOff = valueAreaBase - valueStart;
            if (kOff > ushort.MaxValue || vOff > ushort.MaxValue)
            {
                throw new ApfsTransactionException("B 树节点偏移超出 16 位上限");
            }

            if (_fixed)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(toc), (ushort)kOff);
                BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(toc + 2), (ushort)vOff);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(toc), (ushort)kOff);
                BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(toc + 2), (ushort)key.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(toc + 4), (ushort)vOff);
                BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(toc + 6), (ushort)value.Length);
            }
        }

        if (isRoot)
        {
            int info = (int)_blockSize - 40;
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(info + 0), _btFlags);
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(info + 4), _blockSize);
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(info + 8), (uint)(_fixed ? _fixedKeySize : 0));
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(info + 12), (uint)(_fixed ? _fixedValueSize : 0));
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(info + 16), (uint)longestKey);
            BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(info + 20), (uint)longestVal);
            BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(info + 24), (ulong)entries.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(info + 32), (ulong)_nodes.Count + 1);
        }

        Fletcher64.Write(block);
        return block;
    }

    private readonly record struct ChildRef(byte[] Key, ulong Paddr, ulong Oid);
}
