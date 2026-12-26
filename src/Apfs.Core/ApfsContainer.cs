using System.Buffers.Binary;
using Apfs.Core.IO;

namespace Apfs.Core;

/// <summary>容器打开结果与降级原因。</summary>
public sealed class ContainerOpenResult
{
    public required ApfsContainer Container { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
}

/// <summary>
/// APFS 容器。
///
/// 打开流程（顺序不可颠倒，每一步都在为下一步缩小风险面）：
/// 1) 探测块大小并校验 NXSB 魔数；
/// 2) 扫描检查点描述区，选出 xid 最大且校验和有效的超级块（**不要**直接用块 0，
///    块 0 不是最新状态，直接使用会读到已释放对象）；
/// 3) 通过容器 omap 解析卷超级块 oid；
/// 4) 逐卷构建对象映射树与文件系统树。
/// </summary>
public sealed class ApfsContainer : IDisposable
{
    private readonly List<ApfsVolume> _volumes = new();
    private readonly List<string> _warnings = new();
    private bool _disposed;

    private ApfsContainer(IBlockDevice device, uint blockSize)
    {
        Device = device;
        BlockSize = blockSize;
        Cache = new BlockCache(device, (int)blockSize, capacity: 512);
    }

    public IBlockDevice Device { get; }

    public BlockCache Cache { get; }

    public uint BlockSize { get; }

    /// <summary>当前生效的最新检查点超级块。</summary>
    public NxSuperblock Superblock { get; private set; } = null!;

    /// <summary>块 0 中的初始超级块（用于对比检查点是否落后）。</summary>
    public NxSuperblock BaseSuperblock { get; private set; } = null!;

    public ApfsObjectMap Omap { get; private set; } = null!;

    public IReadOnlyList<ApfsVolume> Volumes => _volumes;

    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>未找到有效检查点时置为 true，此时使用块 0 的数据，仅可只读浏览。</summary>
    public bool IsDegraded { get; private set; }

    public ulong BlockCount => Superblock.BlockCount;

    public long ContainerBytes => Superblock.ContainerBytes;

    /// <summary>当前挂载点对应的 xid，omap 查询以此为可见性上界。</summary>
    public ulong MountXid => Superblock.Header.Xid;

    public static ApfsContainer Open(IBlockDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);

        if (device.Length < ApfsConstants.DefaultBlockSize)
        {
            throw new ApfsCorruptionException(
                $"设备长度 {device.Length} 不足一个 APFS 块，无法是合法容器");
        }

        // 第 1 步：读首个 4K，判断真实块大小。
        byte[] probe = new byte[ApfsConstants.DefaultBlockSize];
        device.Read(0, probe);

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(probe.AsSpan(32, 4));
        if (magic != ApfsConstants.NxMagic)
        {
            throw new ApfsCorruptionException("未找到 NXSB 魔数，该设备不是 APFS 容器");
        }

        uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(probe.AsSpan(36, 4));
        if (blockSize is < 512 or > 65536 || (blockSize & (blockSize - 1)) != 0)
        {
            throw new ApfsCorruptionException($"容器块大小非法：{blockSize}");
        }

        ApfsContainer container = new(device, blockSize);

        // 第 2 步：块 0 只作参考，真实状态取最新检查点。
        byte[] block0 = new byte[blockSize];
        device.Read(0, block0);
        container.BaseSuperblock = NxSuperblock.Parse(block0, 0);

        NxSuperblock selected = container.SelectCheckpoint(block0);
        container.Superblock = selected;

        if ((selected.BlockCount * blockSize) > (ulong)device.Length)
        {
            container._warnings.Add(
                $"容器声明 {selected.BlockCount} 个块（{selected.BlockCount * (ulong)blockSize} 字节），" +
                $"超过设备长度 {device.Length} 字节，可能存在截断或分区表错误");
        }

        if (selected.IsFusion)
        {
            container._warnings.Add("检测到 Fusion 融合容器（SSD+HDD），本工具不支持跨盘块映射，仅可浏览主盘数据");
        }

        if (selected.HasKeylocker)
        {
            container._warnings.Add("容器包含钥匙串（nx_keylocker），其中可能存在加密卷");
        }

        // 第 3 步：容器对象映射表。
        container.Omap = ApfsObjectMap.Open(
            container.Cache,
            blockSize,
            selected.OmapOid,
            container.MountXid,
            "容器 OMAP");

        // 第 4 步：逐卷解析。
        for (int index = 0; index < selected.VolumeOids.Count; index++)
        {
            ulong volumeOid = selected.VolumeOids[index];
            try
            {
                if (!container.Omap.TryLookup(volumeOid, out ulong volumePaddr))
                {
                    container._warnings.Add($"卷对象 {volumeOid} 在 omap 中不存在，已跳过");
                    continue;
                }

                container._volumes.Add(ApfsVolume.Open(container, volumeOid, volumePaddr));
            }
            catch (Exception ex) when (ex is ApfsCorruptionException or IOException or BlockDeviceException)
            {
                container._warnings.Add($"卷 {index}（oid={volumeOid}）解析失败：{ex.Message}");
            }
        }

        return container;
    }

    /// <summary>
    /// 扫描检查点描述区，返回 xid 最大且结构完整的超级块。
    ///
    /// 真实 APFS 的检查点布局（对齐 apfs-fuse 的加载语义）：
    /// - 描述区是环形缓冲，其中**直接存放** NXSB 副本（type=0x01）、checkpoint_map（type=0x0C）
    ///   以及 omap 等对象的物理副本；
    /// - checkpoint_map 中记录的 NXSB paddr 可能指向描述区之外；
    /// - 因此候选收集采用双通道：直接识别描述区内的 NXSB 对象 + 解析 checkpoint_map 的映射，
    ///   按 xid 降序逐个尝试；
    /// - 每个候选必须通过 omap 有效性验证（nx_omap_oid 处是 type=0x0B 的 omap 对象），
    ///   否则说明该检查点未提交完成或已被重用，跳过——这正是"取最大 xid 却读到 B 树节点"
    ///   问题的修复。
    /// </summary>
    private NxSuperblock SelectCheckpoint(byte[] block0)
    {
        uint blockSize = BlockSize;
        uint descBlocks = BaseSuperblock.XpDescBlocks;
        ulong descBase = BaseSuperblock.XpDescBase;

        if (descBlocks == 0 || descBase == 0)
        {
            IsDegraded = true;
            _warnings.Add("容器未声明检查点描述区，退化为块 0 快照（可能不是最新状态）");
            return BaseSuperblock;
        }

        // 描述区可能很大（真实盘常见数百块），限制扫描量并记录告警。
        uint maxScan = Math.Min(descBlocks, 4096);
        if (maxScan < descBlocks)
        {
            _warnings.Add($"检查点描述区共 {descBlocks} 块，仅扫描前 {maxScan} 块");
        }

        List<(ulong Xid, ulong Paddr)> candidates = new();

        for (uint i = 0; i < maxScan; i++)
        {
            ulong paddr = descBase + i;
            byte[] block;
            try
            {
                block = ReadBlockRaw(paddr);
            }
            catch (Exception ex) when (ex is BlockDeviceException or IOException)
            {
                continue;
            }

            if (!Fletcher64.Verify(block, out _, out _, out _))
            {
                continue;
            }

            ObjPhys header;
            try
            {
                header = ObjPhys.Parse(block, "checkpoint");
            }
            catch (ApfsCorruptionException)
            {
                continue;
            }

            uint fundamentalType = header.Type & ApfsConstants.ObjectTypeMask;

            // 通道 1：描述区内直接存放的 NXSB 副本。
            if (fundamentalType == ApfsConstants.ObjectTypeNxSuperblock)
            {
                candidates.Add((header.Xid, paddr));
                continue;
            }

            // 通道 2：checkpoint_map 中记录的 NXSB 映射。
            if (fundamentalType != ApfsConstants.ObjectTypeCheckpointMap)
            {
                continue;
            }

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(36, 4));
            if (count == 0 || 40 + (long)count * CheckpointMapping.Size > block.Length)
            {
                continue;
            }

            for (uint m = 0; m < count; m++)
            {
                CheckpointMapping map = CheckpointMapping.Parse(block, 40 + (int)m * CheckpointMapping.Size);
                if ((map.Type & ApfsConstants.ObjectTypeMask) == ApfsConstants.ObjectTypeNxSuperblock)
                {
                    candidates.Add((header.Xid, map.Paddr));
                }
            }
        }

        foreach (var candidate in candidates.OrderByDescending(c => c.Xid).Distinct().Take(16))
        {
            try
            {
                byte[] block = ReadBlockRaw(candidate.Paddr);
                if (!Fletcher64.Verify(block, out _, out _, out _))
                {
                    continue;
                }

                NxSuperblock nx = NxSuperblock.Parse(block, candidate.Paddr);
                if (nx.BlockSize != blockSize || nx.BlockCount == 0)
                {
                    continue;
                }

                if (nx.Header.Xid != candidate.Xid)
                {
                    // 描述区记录与目标块 xid 不一致，说明该检查点写入被中断，跳过。
                    continue;
                }

                if (!VerifyOmapReadable(nx))
                {
                    _warnings.Add(
                        $"检查点 xid={candidate.Xid} 的 omap（oid={nx.OmapOid}）无效或被重用，" +
                        "该检查点未完成提交，跳过");
                    continue;
                }

                return nx;
            }
            catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException)
            {
                _warnings.Add($"检查点 xid={candidate.Xid} 读取失败，继续尝试更早的检查点：{ex.Message}");
            }
        }

        IsDegraded = true;
        _warnings.Add("未找到有效检查点，退化为块 0 快照（可能不是最新状态，建议只读浏览）");
        return BaseSuperblock;
    }

    /// <summary>
    /// 验证候选超级块的容器 omap 可读且类型正确。
    /// 注意 nx_omap_oid 是物理对象（OBJ_PHYSICAL），其 oid 即物理块地址，无需映射。
    /// </summary>
    private bool VerifyOmapReadable(NxSuperblock nx)
    {
        if (nx.OmapOid == 0 || nx.OmapOid >= nx.BlockCount)
        {
            return false;
        }

        try
        {
            byte[] block = ReadBlockRaw(nx.OmapOid);
            if (!Fletcher64.Verify(block, out _, out _, out _))
            {
                return false;
            }

            ObjPhys header = ObjPhys.Parse(block, "container_omap");
            return (header.Type & ApfsConstants.ObjectTypeMask) == ApfsConstants.ObjectTypeOmap
                   && header.Xid <= nx.Header.Xid;
        }
        catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException)
        {
            return false;
        }
    }

    /// <summary>绕过缓存直接读一个块（检查点扫描期间缓存可能尚未预热）。</summary>
    private byte[] ReadBlockRaw(ulong paddr)
    {
        // 注意：此方法在检查点选择阶段调用，此时 Superblock 尚未赋值，
        // 必须用 BaseSuperblock 做范围校验，否则会空引用。
        ulong limit = BaseSuperblock.BlockCount;
        if (limit != 0 && paddr >= limit)
        {
            throw new ApfsCorruptionException($"块地址 {paddr} 超出容器范围 {limit}");
        }

        byte[] buffer = new byte[BlockSize];
        Device.Read((long)paddr * BlockSize, buffer);
        return buffer;
    }

    /// <summary>读取一个块（走缓存，返回只读切片）。</summary>
    public ReadOnlySpan<byte> ReadBlock(ulong paddr)
    {
        if (paddr >= BlockCount)
        {
            throw new ApfsCorruptionException($"块地址 {paddr} 超出容器范围 {BlockCount}");
        }

        return Cache.GetBlock((long)paddr);
    }

    /// <summary>读取一个块并复制（跨越多次 IO 时使用，避免缓存淘汰影响）。</summary>
    public byte[] ReadBlockCopy(ulong paddr)
    {
        byte[] buffer = new byte[BlockSize];
        if (paddr >= BlockCount)
        {
            throw new ApfsCorruptionException($"块地址 {paddr} 超出容器范围 {BlockCount}");
        }

        Device.Read((long)paddr * BlockSize, buffer);
        return buffer;
    }

    /// <summary>读取对象并校验校验和，返回副本。</summary>
    public byte[] ReadVerifiedObject(ulong paddr, string context)
    {
        byte[] block = ReadBlockCopy(paddr);
        if (!Fletcher64.Verify(block, out ulong stored, out ulong computed, out string? warning))
        {
            throw new ApfsCorruptionException(
                $"{context}：块 {paddr} 校验失败（存储 0x{stored:X16}，计算 0x{computed:X16}）");
        }

        if (warning is not null)
        {
            _warnings.Add($"{context}：块 {paddr} {warning}");
        }

        return block;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Cache.Clear();
        Device.Dispose();
    }
}

/// <summary>
/// 对象映射表（omap）：把虚拟 oid 解析为物理块地址。
///
/// 为什么需要缓存：fs-tree 遍历时每个内部节点的子引用都要查一次 omap，
/// 不加缓存时目录遍历会放大成 O(n log n) 次 omap 扫描。
/// </summary>
public sealed class ApfsObjectMap
{
    private readonly ApfsBTreeReader _tree;
    private readonly ulong _maxXid;
    private readonly Dictionary<ulong, ulong> _cache = new();
    private readonly object _gate = new();

    private ApfsObjectMap(ApfsBTreeReader tree, ulong maxXid, ulong snapshotTreeOid)
    {
        _tree = tree;
        _maxXid = maxXid;
        SnapshotTreeOid = snapshotTreeOid;
    }

    /// <summary>快照对象映射树的根 oid（用于快照只读浏览，本工具暂不展开）。</summary>
    public ulong SnapshotTreeOid { get; }

    /// <summary> omap B 树根节点的物理块地址（诊断用）。 </summary>
    public ulong RootPaddr => _tree.RootPaddr;

    /// <summary>内部 B 树读取器，供完整性校验遍历使用。</summary>
    internal ApfsBTreeReader TreeReader => _tree;

    public static ApfsObjectMap Open(
        BlockCache cache,
        uint blockSize,
        ulong omapPaddr,
        ulong maxXid,
        string name)
    {
        if (omapPaddr == 0)
        {
            throw new ApfsCorruptionException($"{name}：omap 物理地址为 0");
        }

        ReadOnlySpan<byte> block = cache.GetBlock((long)omapPaddr);
        OmapPhys phys = OmapPhys.Parse(block);

        ApfsBTreeReader tree = new(
            cache,
            blockSize,
            phys.TreeOid,
            physicalChildren: true,
            childResolver: null,
            treeName: name,
            fixedKeySize: 16,
            fixedValueSize: 16);

        return new ApfsObjectMap(tree, maxXid, phys.SnapshotTreeOid);
    }

    /// <summary>解析 oid 对应的物理块地址；不存在时返回 false。</summary>
    public bool TryLookup(ulong oid, out ulong paddr)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(oid, out paddr))
            {
                return true;
            }
        }

        byte[] lower = OmapKeyComparer.MakeKey(oid, 0);
        byte[] upper = OmapKeyComparer.MakeKey(oid, _maxXid);
        ulong resolved = 0;
        bool found = false;

        _tree.Scan(lower, upper, OmapKeyComparer.Compare, (key, value) =>
        {
            if (value.Length < 16)
            {
                return;
            }

            ulong candidate = BinaryPrimitives.ReadUInt64LittleEndian(value.Slice(8, 8));
            if (candidate != 0)
            {
                resolved = candidate;
                found = true;
            }
        });

        if (found)
        {
            lock (_gate)
            {
                _cache[oid] = resolved;
            }
        }

        paddr = resolved;
        return found;
    }

    /// <summary>解析 oid；找不到时抛出异常（用于必须存在的对象，如树根）。</summary>
    public ulong Lookup(ulong oid, string context)
    {
        if (!TryLookup(oid, out ulong paddr))
        {
            throw new ApfsCorruptionException($"{context}：omap 中不存在 oid={oid}");
        }

        return paddr;
    }

    public void InvalidateCache()
    {
        lock (_gate)
        {
            _cache.Clear();
        }
    }
}
