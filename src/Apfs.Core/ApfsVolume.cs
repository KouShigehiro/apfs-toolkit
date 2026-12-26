using System.Buffers.Binary;
using Apfs.Core.IO;

namespace Apfs.Core;

/// <summary>卷角色（apfs_role）名称。</summary>
public static class VolumeRole
{
    public static string ToName(ushort role) => role switch
    {
        0x0000 => "无",
        0x0001 => "系统",
        0x0002 => "用户",
        0x0004 => "恢复",
        0x0008 => "虚拟内存",
        0x0010 => "预启动",
        0x0020 => "安装器",
        0x0040 => "数据",
        0x0080 => "基带",
        0x00C0 => "更新",
        _ => $"0x{role:X2}",
    };
}

/// <summary>
/// APFS 卷。对外提供目录遍历、inode 查询、数据流读取、扩展属性与快照列举。
///
/// 安全边界：加密卷在这里被标记为 <see cref="IsReadable"/> == false，
/// 只保留超级块元数据，绝不尝试解析加密的元数据树，避免把密文当结构解析。
/// </summary>
public sealed class ApfsVolume
{
    private readonly ApfsContainer _container;
    private ApfsBTreeReader? _fsTree;
    private ApfsBTreeReader? _snapTree;
    private ApfsBTreeReader? _extentRefTree;
    private HashSet<ulong>? _sharedBlocks;

    private ApfsVolume(ApfsContainer container, ulong volumeOid, ApfsSuperblock superblock)
    {
        _container = container;
        VolumeOid = volumeOid;
        Superblock = superblock;
    }

    /// <summary>卷对象 oid（容器 omap 中的键）。</summary>
    public ulong VolumeOid { get; }

    public ApfsSuperblock Superblock { get; }

    public string Name => string.IsNullOrEmpty(Superblock.VolumeName)
        ? $"未命名卷 {Superblock.FsIndex}"
        : Superblock.VolumeName;

    public Guid Uuid => Superblock.VolumeUuid;

    public bool IsEncrypted => Superblock.IsEncrypted;

    /// <summary>是否可读取文件内容。加密卷当前仅支持元数据展示。</summary>
    public bool IsReadable => !IsEncrypted && _fsTree is not null;

    /// <summary>是否为只读快照视图。</summary>
    public bool IsSnapshotView { get; private set; }

    /// <summary>快照视图对应的快照名称。</summary>
    public string? SnapshotName { get; private set; }

    public string? UnsupportedReason { get; private set; }

    public ApfsObjectMap? Omap { get; private set; }

    /// <summary>fs-tree 根节点物理块地址（诊断用）。</summary>
    public ulong RootTreePaddr { get; private set; }

    public ulong FileCount => Superblock.NumFiles;

    public ulong DirectoryCount => Superblock.NumDirectories;

    public ulong AllocatedBlocks => Superblock.TotalBlocksAllocated;

    /// <summary>fs-tree 读取器（供完整性校验与写引擎使用）。</summary>
    internal ApfsBTreeReader? FsTreeReader => _fsTree;

    /// <summary>
    /// 共享块集合（引用计数 &gt; 1，或 extent 可能被快照共享的物理块）。
    ///
    /// 为什么必须检查：APFS 克隆文件（cp -c）与快照都会让同一个物理块被多个逻辑文件引用。
    /// 直接原位覆盖会让「另一个文件」的内容被静默改写，这是复制级数据事故。
    ///
    /// 真实格式（extentref / blockref 树）：
    /// - 树根是**物理**块地址（apfs_extentref_tree_oid 即块号）；
    /// - 键 j_phys_ext_key_t：j_key（8 字节，type=2，obj_id=extent 起始物理块号）；
    /// - 值 j_phys_ext_val_t（20 字节）：len_and_kind（高 4 位 kind、低 60 位块数）、
    ///   owning_obj_id、refcnt（int32，偏移 16）。
    /// kind 为 APFS_KIND_NEW(1) 且 refcnt==1 才是独占块；其余按共享处理（失败关闭）。
    /// </summary>
    public IReadOnlySet<ulong> GetSharedBlocks()
    {
        if (_sharedBlocks is not null)
        {
            return _sharedBlocks;
        }

        ApfsBTreeReader tree = RequireExtentRefTree();
        HashSet<ulong> shared = new();
        const int MaxEntries = 4_000_000;

        tree.ScanAll(FsKeyComparer.Compare, (key, value) =>
        {
            if (key.Length < JKey.Size || value.Length < 20)
            {
                return;
            }

            if (JKey.RecordType(key) != ApfsConstants.FsTypeExtent)
            {
                return;
            }

            ulong lenAndKind = BinaryPrimitives.ReadUInt64LittleEndian(value[..8]);
            uint refCount = BinaryPrimitives.ReadUInt32LittleEndian(value.Slice(16, 4));
            ulong kind = lenAndKind >> 60;
            ulong blockCount = lenAndKind & ApfsConstants.ObjIdMask;

            // 独占判定：NEW 类型且引用计数恰为 1；其余情况（共享、被快照引用、异常值）都视为共享。
            if (kind == 1 && refCount == 1)
            {
                return;
            }

            ulong paddr = JKey.ObjectId(key);
            ulong end = paddr + Math.Max(blockCount, 1UL);
            if (end < paddr || end > _container.BlockCount)
            {
                end = Math.Min(_container.BlockCount, paddr + 1);
            }

            for (ulong block = paddr; block < end; block++)
            {
                shared.Add(block);
                if (shared.Count > MaxEntries)
                {
                    throw new NotSupportedException(
                        $"共享块数量超过 {MaxEntries}，为避免误判已中止。请先导出数据再重建卷");
                }
            }
        });

        _sharedBlocks = shared;
        return shared;
    }

    private ApfsBTreeReader RequireExtentRefTree()
    {
        if (_extentRefTree is not null)
        {
            return _extentRefTree;
        }

        if (Superblock.ExtentRefTreeOid == 0 ||
            Superblock.ExtentRefTreeOid >= _container.BlockCount)
        {
            // 失败关闭：无法确认块是否被共享时绝不允许写。
            throw new NotSupportedException(
                $"卷「{Name}」缺少可用的 extentref 树，无法确认数据块是否被克隆/快照共享，已禁止写入");
        }

        // apfs_extentref_tree_oid 是物理对象标识：直接就是块地址，不能经 omap 映射。
        ulong paddr = Superblock.ExtentRefTreeOid;

        // 从根节点 btree_info_t 读取真实的键/值尺寸，避免硬编码猜错导致跨界或漏检。
        byte[] root = _container.ReadVerifiedObject(paddr, $"卷「{Name}」的 extentref 树根");
        ushort rootFlags = SpanRead.U16(root, ApfsConstants.ObjPhysSize, "btn_flags");
        bool fixedKv = (rootFlags & ApfsConstants.BtnodeFixedKvSize) != 0;

        int keySize = 0;
        int valueSize = 0;
        if (fixedKv)
        {
            int infoOffset = (int)_container.BlockSize - 40;
            keySize = (int)SpanRead.U32(root, infoOffset + 8, "bt_key_size");
            valueSize = (int)SpanRead.U32(root, infoOffset + 12, "bt_val_size");
        }

        _extentRefTree = new ApfsBTreeReader(
            _container.Cache,
            _container.BlockSize,
            paddr,
            physicalChildren: true,
            childResolver: null,
            treeName: $"卷「{Name}」的 extentref 树",
            fixedKeySize: keySize,
            fixedValueSize: valueSize);

        return _extentRefTree;
    }

    public override string ToString() => $"{Name}（{Superblock.VolumeUuid}）";

    internal static ApfsVolume Open(ApfsContainer container, ulong volumeOid, ulong paddr)
    {
        byte[] block = container.ReadVerifiedObject(paddr, $"卷超级块 oid={volumeOid}");
        ApfsSuperblock superblock = ApfsSuperblock.Parse(block, paddr);
        ApfsVolume volume = new(container, volumeOid, superblock);

        if (superblock.IsEncrypted)
        {
            volume.UnsupportedReason = "该卷已加密（FileVault / 按类加密），当前版本仅展示元数据并禁止一切写操作";
            return volume;
        }

        try
        {
            volume.Omap = ApfsObjectMap.Open(
                container.Cache,
                container.BlockSize,
                superblock.OmapOid,
                container.MountXid,
                $"卷 {superblock.VolumeName} 的 OMAP");

            ulong rootPaddr = volume.Omap.Lookup(superblock.RootTreeOid, $"卷 {superblock.VolumeName} 的根树");
            volume.RootTreePaddr = rootPaddr;

            volume._fsTree = new ApfsBTreeReader(
                container.Cache,
                container.BlockSize,
                rootPaddr,
                physicalChildren: false,
                childResolver: oid =>
                {
                    // 解析失败返回 0，由 BTreeReader 统一抛「omap 缺项」，
                    // 这样错误信息里带有树名，便于定位。
                    return volume.Omap.TryLookup(oid, out ulong childPaddr) ? childPaddr : 0;
                },
                treeName: $"卷 {superblock.VolumeName} 的 fs-tree");

            if (superblock.SnapMetaTreeOid != 0)
            {
                if (volume.Omap.TryLookup(superblock.SnapMetaTreeOid, out ulong snapPaddr) && snapPaddr != 0)
                {
                    volume._snapTree = new ApfsBTreeReader(
                        container.Cache,
                        container.BlockSize,
                        snapPaddr,
                        physicalChildren: false,
                        childResolver: oid => volume.Omap.TryLookup(oid, out ulong child) ? child : 0,
                        treeName: $"卷 {superblock.VolumeName} 的快照元数据树");
                }
            }
        }
        catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException)
        {
            volume.UnsupportedReason = $"元数据树解析失败：{ex.Message}";
            volume._fsTree = null;
        }

        return volume;
    }

    /// <summary>读取 inode 记录；不存在时抛出。</summary>
    public InodeRecord GetInode(ulong inodeId)
    {
        return TryGetInode(inodeId)
               ?? throw new ApfsCorruptionException($"inode {inodeId} 不存在");
    }

    /// <summary>读取 inode 记录；不存在返回 null。</summary>
    public InodeRecord? TryGetInode(ulong inodeId)
    {
        ApfsBTreeReader tree = RequireTree();

        byte[] lower = FsKeyComparer.HeaderKey(inodeId, ApfsConstants.FsTypeInode);
        byte[] upper = FsKeyComparer.UpperKey(inodeId, ApfsConstants.FsTypeInode, subKeyBytes: 0);

        InodeRecord? result = null;
        tree.Scan(lower, upper, FsKeyComparer.Compare, (key, value) =>
        {
            if (result is not null)
            {
                return;
            }

            if (JKey.RecordType(key) != ApfsConstants.FsTypeInode)
            {
                return;
            }

            result = InodeRecord.Parse(JKey.ObjectId(key), value);
        });

        return result;
    }

    /// <summary>列出目录项。返回结果按名称做序数排序，保证界面稳定。</summary>
    public IReadOnlyList<DirectoryEntry> ListDirectory(ulong directoryId)
    {
        ApfsBTreeReader tree = RequireTree();

        byte[] lower = FsKeyComparer.HeaderKey(directoryId, ApfsConstants.FsTypeDirRec);
        byte[] upper = FsKeyComparer.UpperKey(directoryId, ApfsConstants.FsTypeDirRec);

        List<DirectoryEntry> entries = new();
        tree.Scan(lower, upper, FsKeyComparer.Compare, (key, value) =>
        {
            if (JKey.RecordType(key) != ApfsConstants.FsTypeDirRec)
            {
                return;
            }

            try
            {
                entries.Add(DirectoryEntry.Parse(directoryId, key, value));
            }
            catch (ApfsCorruptionException)
            {
                // 单条目录项损坏不应导致整个目录无法浏览，跳过并继续。
            }
        });

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return entries;
    }

    /// <summary>列出文件的所有数据块映射，按逻辑偏移升序。</summary>
    public IReadOnlyList<FileExtent> GetExtents(ulong fileId)
    {
        ApfsBTreeReader tree = RequireTree();

        byte[] lower = FsKeyComparer.HeaderKey(fileId, ApfsConstants.FsTypeFileExtent);
        byte[] upper = FsKeyComparer.UpperKey(fileId, ApfsConstants.FsTypeFileExtent, subKeyBytes: 8);

        List<FileExtent> extents = new();
        tree.Scan(lower, upper, FsKeyComparer.Compare, (key, value) =>
        {
            if (JKey.RecordType(key) != ApfsConstants.FsTypeFileExtent)
            {
                return;
            }

            try
            {
                extents.Add(FileExtent.Parse(fileId, key, value));
            }
            catch (ApfsCorruptionException)
            {
                // 忽略损坏的 extent，读取时表现为空洞（全 0），不会崩溃。
            }
        });

        extents.Sort(static (a, b) => a.LogicalOffset.CompareTo(b.LogicalOffset));
        return extents;
    }

    /// <summary>列出全部扩展属性。</summary>
    public IReadOnlyList<XattrRecord> ListXattrs(ulong fileId)
    {
        ApfsBTreeReader tree = RequireTree();

        byte[] lower = FsKeyComparer.HeaderKey(fileId, ApfsConstants.FsTypeXattr);
        byte[] upper = FsKeyComparer.UpperKey(fileId, ApfsConstants.FsTypeXattr);

        List<XattrRecord> attrs = new();
        tree.Scan(lower, upper, FsKeyComparer.Compare, (key, value) =>
        {
            if (JKey.RecordType(key) != ApfsConstants.FsTypeXattr)
            {
                return;
            }

            try
            {
                attrs.Add(XattrRecord.Parse(key, value));
            }
            catch (ApfsCorruptionException)
            {
            }
        });

        return attrs;
    }

    /// <summary>按名称读取单个扩展属性。</summary>
    public byte[]? TryReadXattr(ulong fileId, string name)
    {
        ApfsBTreeReader tree = RequireTree();

        byte[] key = FsKeyComparer.NameSubKey(fileId, ApfsConstants.FsTypeXattr, name);
        byte[]? result = null;

        tree.Scan(key, key, FsKeyComparer.Compare, (k, v) =>
        {
            if (JKey.RecordType(k) != ApfsConstants.FsTypeXattr)
            {
                return;
            }

            XattrRecord record = XattrRecord.Parse(k, v);
            if (string.Equals(record.Name, name, StringComparison.Ordinal))
            {
                result = record.Value;
            }
        });

        return result;
    }

    /// <summary>读取符号链接指向的路径。</summary>
    public string? TryReadSymlinkTarget(ulong fileId)
    {
        byte[]? value = TryReadXattr(fileId, "com.apple.fs.symlink");
        return value is null ? null : SpanRead.Utf8Z(value);
    }

    /// <summary>判断文件是否被透明压缩（decmpfs）。</summary>
    public bool IsCompressed(ulong fileId) => TryReadXattr(fileId, "com.apple.decmpfs") is not null;

    /// <summary>打开文件数据流。</summary>
    public ApfsFileStream OpenFile(ulong fileId)
    {
        InodeRecord inode = GetInode(fileId);
        if (!inode.IsRegularFile)
        {
            throw new ApfsCorruptionException($"inode {fileId} 不是普通文件，无法作为文件流打开");
        }

        return new ApfsFileStream(_container, this, inode, GetExtents(fileId));
    }

    /// <summary>
    /// 扫描全树收集所有文件的数据块映射（type=8）。
    /// 用途：写入前后做镜像块级比对时，用于区分「数据块」与「元数据块」，
    /// 从而证明写操作没有触碰任何元数据对象。
    /// </summary>
    public IReadOnlyList<FileExtent> GetAllFileExtents()
    {
        ApfsBTreeReader tree = RequireTree();
        List<FileExtent> extents = new();

        tree.ScanAll(FsKeyComparer.Compare, (key, value) =>
        {
            if (JKey.RecordType(key) != ApfsConstants.FsTypeFileExtent || key.Length < 16)
            {
                return;
            }

            try
            {
                extents.Add(FileExtent.Parse(JKey.ObjectId(key), key, value));
            }
            catch (ApfsCorruptionException)
            {
            }
        });

        return extents;
    }

    /// <summary>
    /// 打开快照只读视图。快照超级块是物理块（sblock_oid 即块号），其 fs-tree 与当前卷共享
    /// 同一棵 omap，但可见性上界是快照创建时的 xid。
    /// </summary>
    public ApfsVolume OpenSnapshot(SnapshotRecord snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.SnapTreeOid == 0 || snapshot.SnapTreeOid >= _container.BlockCount)
        {
            throw new ApfsCorruptionException(
                $"快照「{snapshot.Name}」的超级块块号非法：{snapshot.SnapTreeOid}");
        }

        byte[] block = _container.ReadVerifiedObject(snapshot.SnapTreeOid, $"快照「{snapshot.Name}」超级块");
        ApfsSuperblock snapSuper = ApfsSuperblock.Parse(block, snapshot.SnapTreeOid);

        ApfsVolume view = new(_container, VolumeOid, snapSuper)
        {
            IsSnapshotView = true,
            SnapshotName = snapshot.Name,
        };

        if (snapSuper.IsEncrypted)
        {
            view.UnsupportedReason = "该快照所在卷已加密，无法读取";
            return view;
        }

        try
        {
            view.Omap = ApfsObjectMap.Open(
                _container.Cache,
                _container.BlockSize,
                Superblock.OmapOid,
                snapshot.Xid,
                $"快照「{snapshot.Name}」的 OMAP");

            ulong rootPaddr = view.Omap.Lookup(snapSuper.RootTreeOid, $"快照「{snapshot.Name}」的根树");
            view.RootTreePaddr = rootPaddr;
            view._fsTree = new ApfsBTreeReader(
                _container.Cache,
                _container.BlockSize,
                rootPaddr,
                physicalChildren: false,
                childResolver: oid => view.Omap.TryLookup(oid, out ulong childPaddr) ? childPaddr : 0,
                treeName: $"快照「{snapshot.Name}」的 fs-tree");
        }
        catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException)
        {
            view.UnsupportedReason = $"快照元数据树解析失败：{ex.Message}";
            view._fsTree = null;
        }

        return view;
    }

    /// <summary>列出快照（仅读取元数据，本工具不对快照做任何修改）。</summary>
    public IReadOnlyList<SnapshotRecord> ListSnapshots()
    {
        if (_snapTree is null)
        {
            return Array.Empty<SnapshotRecord>();
        }

        List<SnapshotRecord> snapshots = new();
        _snapTree.ScanAll(FsKeyComparer.Compare, (key, value) =>
        {
            if (JKey.RecordType(key) != ApfsConstants.FsTypeSnapMetadata)
            {
                return;
            }

            try
            {
                snapshots.Add(SnapshotRecord.Parse(JKey.ObjectId(key), key, value));
            }
            catch (ApfsCorruptionException)
            {
            }
        });

        return snapshots;
    }

    /// <summary>按绝对路径解析 inode（以 / 分隔，大小写不敏感匹配，符合多数使用场景）。</summary>
    public InodeRecord? ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return TryGetInode(ApfsConstants.RootDirInode);
        }

        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        ulong current = ApfsConstants.RootDirInode;

        foreach (string segment in segments)
        {
            DirectoryEntry? match = ListDirectory(current).FirstOrDefault(
                e => string.Equals(e.Name, segment, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                return null;
            }

            if (segment != segments[^1])
            {
                InodeRecord child = GetInode(match.FileId);
                if (!child.IsDirectory)
                {
                    return null;
                }
            }

            current = match.FileId;
        }

        return TryGetInode(current);
    }

    /// <summary>获取子项（目录项 + inode），用于界面展示。</summary>
    public IReadOnlyList<FsItem> ListItems(ulong directoryId)
    {
        List<FsItem> items = new();

        foreach (DirectoryEntry entry in ListDirectory(directoryId))
        {
            InodeRecord? inode = null;
            try
            {
                inode = TryGetInode(entry.FileId);
            }
            catch (ApfsCorruptionException)
            {
            }

            items.Add(new FsItem
            {
                Name = entry.Name,
                Inode = entry.FileId,
                ParentInode = directoryId,
                IsDirectory = inode?.IsDirectory ?? false,
                IsSymlink = inode?.IsSymlink ?? false,
                Size = inode?.Size ?? 0,
                AllocatedSize = inode?.Dstream?.AllocatedSize ?? 0,
                ModifiedTime = ToDateTime(inode?.ModTime ?? entry.DateAdded),
                Mode = inode?.ModeString ?? "?",
                Owner = inode?.Owner ?? 0,
                Group = inode?.Group ?? 0,
                IsHidden = entry.IsHidden,
                IsSparse = inode?.IsSparse ?? false,
            });
        }

        return items;
    }

    /// <summary>
    /// APFS 时间戳是纳秒（自 1970 起）。超出 .NET 表示范围时钳制到边界，
    /// 避免损坏的元数据让界面抛异常。
    /// </summary>
    public static DateTime ToDateTime(ulong nanoseconds)
    {
        if (nanoseconds == 0)
        {
            return DateTime.UnixEpoch;
        }

        // DateTime 上限是 9999 年（约 3.15e18 ticks）。纳秒换算成 ticks 后
        // 最大约 1.84e17，恒小于该上限，因此只需处理 0 值与 ticks 溢出保护。
        long ticks = (long)(nanoseconds / 100);
        if (ticks > DateTime.MaxValue.Ticks)
        {
            return DateTime.MaxValue;
        }

        return new DateTime(ticks, DateTimeKind.Utc);
    }

    private ApfsBTreeReader RequireTree()
    {
        if (_fsTree is null)
        {
            throw new ApfsCorruptionException(
                UnsupportedReason ?? $"卷 {Name} 的文件系统树不可用");
        }

        return _fsTree;
    }
}

/// <summary>界面使用的文件系统条目视图模型（与 APFS 结构解耦）。</summary>
public sealed class FsItem
{
    public required string Name { get; init; }
    public required ulong Inode { get; init; }
    public required ulong ParentInode { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsSymlink { get; init; }
    public ulong Size { get; init; }
    public ulong AllocatedSize { get; init; }
    public DateTime ModifiedTime { get; init; }
    public required string Mode { get; init; }
    public uint Owner { get; init; }
    public uint Group { get; init; }
    public bool IsHidden { get; init; }
    public bool IsSparse { get; init; }

    public string SizeText => IsDirectory
        ? "—"
        : ApfsDeviceScanner.FormatSize((long)Math.Min(Size, long.MaxValue));

    public string AllocatedText => IsDirectory
        ? "—"
        : ApfsDeviceScanner.FormatSize((long)Math.Min(AllocatedSize, long.MaxValue));
}
