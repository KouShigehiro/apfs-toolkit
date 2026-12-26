using System.Buffers.Binary;
using Apfs.Core.IO;

namespace Apfs.Core.Write;

/// <summary>写事务中的块分配器：以位图记录占用，并区分「本次事务新分配」的块。</summary>
public sealed class ApfsBlockAllocator
{
    private readonly ulong _blockCount;
    private readonly ulong[] _bits;
    private readonly HashSet<ulong> _newBlocks = new();
    private readonly object _gate = new();
    private ulong _usedCount;
    private ulong _cursor;

    public ApfsBlockAllocator(ulong blockCount)
    {
        _blockCount = blockCount;
        long words = checked((long)((blockCount + 63) / 64));
        if (words > 64L * 1024 * 1024)
        {
            throw new ApfsUnsupportedFeatureException(
                $"容器块数量过大（{blockCount}），超出内存位图可管理范围");
        }

        _bits = new ulong[words];
    }

    public ulong BlockCount => _blockCount;

    public ulong UsedCount => _usedCount;

    public ulong FreeCount => _blockCount > _usedCount ? _blockCount - _usedCount : 0;

    public bool IsMarked(ulong paddr)
    {
        lock (_gate)
        {
            return GetBit(paddr);
        }
    }

    public bool IsNewlyAllocated(ulong paddr)
    {
        lock (_gate)
        {
            return _newBlocks.Contains(paddr);
        }
    }

    public void MarkUsed(ulong paddr)
    {
        if (paddr >= _blockCount)
        {
            return;
        }

        lock (_gate)
        {
            if (!GetBit(paddr))
            {
                SetBit(paddr);
                _usedCount++;
            }
        }
    }

    public void MarkRange(ulong start, ulong count)
    {
        if (start >= _blockCount)
        {
            return;
        }

        ulong end = count == 0 ? start + 1 : start + count;
        if (end < start || end > _blockCount)
        {
            end = _blockCount;
        }

        lock (_gate)
        {
            for (ulong p = start; p < end; p++)
            {
                if (!GetBit(p))
                {
                    SetBit(p);
                    _usedCount++;
                }
            }
        }
    }

    public ulong Allocate()
    {
        lock (_gate)
        {
            if (_usedCount >= _blockCount)
            {
                throw new ApfsTransactionException("APFS 卷空间不足，无法分配新块");
            }

            ulong total = _blockCount;
            ulong start = _cursor % total;
            for (ulong offset = 0; offset < total; offset++)
            {
                ulong candidate = start + offset;
                if (candidate >= total)
                {
                    candidate -= total;
                }

                if (GetBit(candidate))
                {
                    continue;
                }

                SetBit(candidate);
                _usedCount++;
                _newBlocks.Add(candidate);
                _cursor = candidate + 1;
                return candidate;
            }

            throw new ApfsTransactionException("APFS 卷空间不足，无法分配新块");
        }
    }

    private bool GetBit(ulong paddr) => (_bits[paddr >> 6] & (1UL << (int)(paddr & 63))) != 0;

    private void SetBit(ulong paddr) => _bits[paddr >> 6] |= 1UL << (int)(paddr & 63);
}

/// <summary>
/// 计算当前容器中所有已被引用的块，供写事务避让（原结构与快照数据永不覆盖）。
/// </summary>
internal static class ApfsReachability
{
    public static ApfsBlockAllocator Build(ApfsContainer container)
    {
        ApfsBlockAllocator allocator = new(container.BlockCount);
        uint blockSize = container.BlockSize;
        BlockCache cache = container.Cache;
        NxSuperblock nx = container.Superblock;

        // 块 0 与检查点描述/数据环形区整体保留。
        allocator.MarkUsed(0);
        allocator.MarkRange(nx.XpDescBase, nx.XpDescBlocks);
        allocator.MarkRange(nx.XpDataBase, nx.XpDataBlocks);

        // 容器 omap 对象及其 B 树（物理树）。
        if (nx.OmapOid != 0 && nx.OmapOid < container.BlockCount)
        {
            allocator.MarkUsed(nx.OmapOid);
            try
            {
                OmapPhys phys = OmapPhys.Parse(cache.GetBlock((long)nx.OmapOid));
                MarkTreeNodes(container, allocator, phys.TreeOid, physical: true, resolver: null, depth: 0);
            }
            catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException)
            {
            }
        }

        // 空间管理器对象（若存在，保守标记其所在块；其内部池位图由空间管理器自身管理）。
        if (nx.SpacemanOid != 0 && nx.SpacemanOid < container.BlockCount)
        {
            allocator.MarkUsed(nx.SpacemanOid);
        }

        foreach (ApfsVolume volume in container.Volumes)
        {
            MarkVolume(container, allocator, volume);
        }

        return allocator;
    }

    private static void MarkVolume(ApfsContainer container, ApfsBlockAllocator allocator, ApfsVolume volume)
    {
        ApfsSuperblock sb = volume.Superblock;
        allocator.MarkUsed(sb.Paddr);

        if (!volume.IsReadable || volume.Omap is null)
        {
            return;
        }

        // 卷 omap 对象与物理 B 树。
        if (sb.OmapOid != 0 && sb.OmapOid < container.BlockCount)
        {
            allocator.MarkUsed(sb.OmapOid);
            try
            {
                OmapPhys omapPhys = OmapPhys.Parse(container.Cache.GetBlock((long)sb.OmapOid));
                MarkTreeNodes(container, allocator, omapPhys.TreeOid, physical: true, resolver: null, depth: 0);

                // 快照对象映射树（omap snapshot tree）也保留。
                if (omapPhys.SnapshotTreeOid != 0)
                {
                    MarkTreeNodes(container, allocator, omapPhys.SnapshotTreeOid, physical: true, resolver: null, depth: 0);
                }
            }
            catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException)
            {
            }
        }

        // fs-tree（虚拟树）。
        if (volume.RootTreePaddr != 0)
        {
            MarkTreeNodes(
                container,
                allocator,
                volume.RootTreePaddr,
                physical: false,
                resolver: oid => volume.Omap.TryLookup(oid, out ulong p) ? p : 0,
                depth: 0);
        }

        // extentref 树（物理树）。
        if (sb.ExtentRefTreeOid != 0 && sb.ExtentRefTreeOid < container.BlockCount)
        {
            MarkTreeNodes(container, allocator, sb.ExtentRefTreeOid, physical: true, resolver: null, depth: 0);
        }

        // 快照元数据树（虚拟树）。
        if (sb.SnapMetaTreeOid != 0 && volume.Omap.TryLookup(sb.SnapMetaTreeOid, out ulong snapPaddr) && snapPaddr != 0)
        {
            MarkTreeNodes(
                container,
                allocator,
                snapPaddr,
                physical: false,
                resolver: oid => volume.Omap.TryLookup(oid, out ulong p) ? p : 0,
                depth: 0);
        }

        // 当前文件数据块。
        try
        {
            foreach (FileExtent extent in volume.GetAllFileExtents())
            {
                if (extent.IsHole)
                {
                    continue;
                }

                ulong blocks = (extent.Length + container.BlockSize - 1) / container.BlockSize;
                allocator.MarkRange(extent.PhysicalBlock, blocks);
            }
        }
        catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException or NotSupportedException)
        {
        }

        // 快照引用的元数据与数据块：确保写入时不会破坏历史快照。
        try
        {
            IReadOnlyList<SnapshotRecord> snapshots = volume.ListSnapshots();
            foreach (SnapshotRecord snapshot in snapshots)
            {
                // 快照超级块副本（物理块，sblock_oid 即物理块号）。
                if (snapshot.SnapTreeOid != 0 && snapshot.SnapTreeOid < container.BlockCount)
                {
                    allocator.MarkUsed(snapshot.SnapTreeOid);
                }

                // 快照 extentref 树：叶子条目列出了快照时刻全部存活物理块。
                if (snapshot.ExtentRefTreeOid != 0 && snapshot.ExtentRefTreeOid < container.BlockCount)
                {
                    MarkTreeNodes(container, allocator, snapshot.ExtentRefTreeOid, physical: true, resolver: null, depth: 0);
                    MarkExtentRefLeaves(container, allocator, snapshot.ExtentRefTreeOid);
                }

                // 快照自己的 fs-tree 节点（共享卷 omap，按快照 xid 解析）。
                if (snapshot.SnapTreeOid != 0 && snapshot.SnapTreeOid < container.BlockCount &&
                    snapshot.Xid != 0)
                {
                    try
                    {
                        ApfsVolume snapView = volume.OpenSnapshot(snapshot);
                        if (snapView.IsReadable && snapView.RootTreePaddr != 0 && snapView.Omap is not null)
                        {
                            MarkTreeNodes(
                                container,
                                allocator,
                                snapView.RootTreePaddr,
                                physical: false,
                                resolver: oid => snapView.Omap.TryLookup(oid, out ulong p) ? p : 0,
                                depth: 0);
                        }
                    }
                    catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException or NotSupportedException)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException or NotSupportedException)
        {
        }
    }

    private static void MarkExtentRefLeaves(ApfsContainer container, ApfsBlockAllocator allocator, ulong treeRootPaddr)
    {
        uint blockSize = container.BlockSize;
        BlockCache cache = container.Cache;
        ReadOnlySpan<byte> root = cache.GetBlock((long)treeRootPaddr);
        ushort flags = SpanRead.U16(root, ApfsConstants.ObjPhysSize, "btn_flags");
        bool fixedKv = (flags & ApfsConstants.BtnodeFixedKvSize) != 0;
        int keySize = 0;
        int valSize = 0;
        if (fixedKv)
        {
            int info = (int)blockSize - 40;
            keySize = (int)SpanRead.U32(root, info + 8, "bt_key_size");
            valSize = (int)SpanRead.U32(root, info + 12, "bt_val_size");
        }

        ApfsBTreeReader tree = new(
            cache,
            blockSize,
            treeRootPaddr,
            physicalChildren: true,
            childResolver: null,
            "snapshot extentref",
            fixedKeySize: keySize,
            fixedValueSize: valSize);

        tree.ScanAll(FsKeyComparer.Compare, (key, value) =>
        {
            if (key.Length < 8 || value.Length < 20)
            {
                return;
            }

            if (JKey.RecordType(key) != ApfsConstants.FsTypeExtent)
            {
                return;
            }

            ulong paddr = JKey.ObjectId(key);
            ulong lenAndKind = BinaryPrimitives.ReadUInt64LittleEndian(value[..8]);
            ulong blocks = lenAndKind & ApfsConstants.ObjIdMask;
            if (blocks > 0 && paddr < container.BlockCount)
            {
                allocator.MarkRange(paddr, blocks);
            }
        });
    }

    private static void MarkTreeNodes(
        ApfsContainer container,
        ApfsBlockAllocator allocator,
        ulong paddr,
        bool physical,
        Func<ulong, ulong>? resolver,
        int depth)
    {
        if (paddr == 0 || paddr >= container.BlockCount || depth > 32)
        {
            return;
        }

        if (allocator.IsMarked(paddr))
        {
            // 本方法在深度优先遍历里没有环，但不同树可能共享节点（快照）；重复访问直接跳过。
            return;
        }

        allocator.MarkUsed(paddr);
        uint blockSize = container.BlockSize;
        ReadOnlySpan<byte> block = container.Cache.GetBlock((long)paddr);
        ushort flags = SpanRead.U16(block, ApfsConstants.ObjPhysSize, "btn_flags");
        ushort level = SpanRead.U16(block, ApfsConstants.ObjPhysSize + 2, "btn_level");
        uint nkeys = SpanRead.U32(block, ApfsConstants.ObjPhysSize + 4, "btn_nkeys");
        if ((flags & ApfsConstants.BtnodeLeaf) != 0 || nkeys == 0 || level == 0)
        {
            return;
        }

        bool isRoot = (flags & ApfsConstants.BtnodeRoot) != 0;
        bool isFixed = (flags & ApfsConstants.BtnodeFixedKvSize) != 0;
        int tableOff = SpanRead.U16(block, ApfsConstants.ObjPhysSize + 8, "btn_table_off");
        int tableLen = SpanRead.U16(block, ApfsConstants.ObjPhysSize + 10, "btn_table_len");
        int entrySize = isFixed ? 4 : 8;
        int tocStart = 56 + tableOff;
        int valueBase = (int)blockSize - (isRoot ? 40 : 0);
        if (tocStart < 56 || tocStart + (int)nkeys * entrySize > blockSize)
        {
            return;
        }

        for (uint i = 0; i < nkeys; i++)
        {
            int toc = tocStart + (int)i * entrySize;
            int vOff = isFixed
                ? SpanRead.U16(block, toc + 2, "kv.v_off")
                : SpanRead.U16(block, toc + 4, "kv.v_off");
            ulong childRef;
            int valueStart = valueBase - vOff;
            if (valueStart < 0 || valueStart + 8 > blockSize)
            {
                continue;
            }

            childRef = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(valueStart, 8));
            ulong childPaddr = physical ? childRef : (resolver?.Invoke(childRef) ?? 0);
            if (childPaddr == 0 || childPaddr >= container.BlockCount)
            {
                continue;
            }

            MarkTreeNodes(container, allocator, childPaddr, physical, resolver, depth + 1);
        }
    }
}
