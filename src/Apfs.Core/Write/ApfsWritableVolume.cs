using System.Buffers.Binary;
using System.IO;
using System.Text;
using Apfs.Core.IO;
using Apfs.Core.Safety;

namespace Apfs.Core.Write;

/// <summary>
/// 支持完整文件操作（新建/删除/改名/移动/复制/截断/随机写）的 APFS 卷。
///
/// 写事务采用「数据块写时分配 + 元数据整树重建 + 检查点原子切换」：
///   * 任何被覆盖的数据都写入新分配的物理块，从不原地改写旧数据/旧元数据；
///   * 提交时在空闲块中重建 fs-tree、extentref、卷 omap、容器 omap 和卷超级块，
///     最后写入新的检查点（checkpoint map + NXSB）完成原子切换；
///   * 提交前所有被改写的旧块（检查点区域）先写入撤销日志，失败可完整回滚；
///   * 快照引用的元数据与数据块在分配阶段全部避让，不会被覆盖；
///   * 挂载读取阶段不写任何字节，只有显式写入并提交时才修改磁盘。
/// </summary>
public sealed class ApfsWritableVolume : IApfsFileSystem
{
    private const ushort ModeRegularFile = 0x81A4; // 0100644
    private const ushort ModeDirectory = 0x41ED;   // 040755

    private readonly IBlockDevice _device;
    private readonly ApfsContainer _container;
    private readonly ApfsVolume _volume;
    private readonly WriteOptions _options;
    private readonly uint _blockSize;
    private readonly ulong _blockCount;
    private readonly ulong _volumeOid;
    private readonly bool _caseInsensitive;
    private readonly bool _hashedDrec;
    private readonly bool _caseSensitiveNameMatch;
    private readonly SortedDictionary<byte[], byte[]> _records = new(new KeyComparer());
    private readonly Dictionary<ulong, Node> _nodes = new();
    private readonly Dictionary<ulong, Dictionary<string, ulong>> _children = new();
    private readonly HashSet<ulong> _dirtyNodes = new();
    private readonly ApfsBlockAllocator _allocator;
    private readonly List<(byte[] Key, byte[] Value)> _volumeOmapEntries;
    private readonly List<(byte[] Key, byte[] Value)> _containerOmapEntries;
    private readonly List<SnapshotInfo> _snapshots = new();

    private byte[] _nxsbBlock;
    private byte[] _apsbBlock;
    private ulong _nextXid;
    private ulong _nextOid;
    private uint _descIndex;
    private uint _descNext;
    private uint _dataIndex;
    private uint _dataNext;
    private bool _dirty;
    private bool _disposed;

    private sealed class Node
    {
        public ulong Id;
        public ulong ParentId;
        public string Name = string.Empty;
        public ushort Mode;
        public uint Owner;
        public uint Group;
        public uint NchildrenOrNlink;
        public uint BsdFlags;
        public ushort DrecFlags;
        public ulong CreateTime;
        public ulong ModTime;
        public ulong ChangeTime;
        public ulong AccessTime;
        public ulong Size;
        public ulong AllocatedSize;
        public byte[] InodeRaw = Array.Empty<byte>();
        public byte[]? DrecKey;
        public byte[]? DrecValue;
        public List<FileExtent> Extents = new();
        public List<XattrRecord> Xattrs = new();
        public Dictionary<long, ulong>? Blocks;
        public bool ExtentsDirty;
        public bool Deleted;

        public bool IsDirectory => (Mode & ApfsConstants.ModeTypeMask) == ApfsConstants.ModeTypeDir;
        public bool IsRegularFile => (Mode & ApfsConstants.ModeTypeMask) == ApfsConstants.ModeTypeReg;
        public bool IsSymlink => (Mode & ApfsConstants.ModeTypeMask) == ApfsConstants.ModeTypeLnk;
        public bool IsHidden => (DrecFlags & ApfsConstants.DrecFlagHidden) != 0;
        public bool IsReadOnlyMode => (Mode & 0x80) == 0 || (Mode & ApfsConstants.ModeTypeMask) != ApfsConstants.ModeTypeReg;
        public bool IsCompressed => Xattrs.Any(x => x.Name == "com.apple.decmpfs");
    }

    private sealed class KeyComparer : IComparer<byte[]>
    {
        public int Compare(byte[]? x, byte[]? y) => FsKeyComparer.Compare(x, y);
    }

    private ApfsWritableVolume(
        ApfsContainer container,
        ApfsVolume volume,
        WriteOptions options)
    {
        _container = container;
        _volume = volume;
        _options = options;
        _device = container.Device;
        _blockSize = container.BlockSize;
        _blockCount = container.BlockCount;
        _volumeOid = volume.VolumeOid;
        _caseInsensitive = volume.Superblock.IsCaseInsensitive;
        _hashedDrec = (volume.Superblock.IncompatibleFeatures &
                       ApfsConstants.ApfsIncompatNormalizationInsensitive) != 0;
        _caseSensitiveNameMatch = !_caseInsensitive;
        StringComparer comparer = _caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        _nameComparer = comparer;

        _nxsbBlock = container.ReadBlockCopy(container.Superblock.Paddr);
        _apsbBlock = container.ReadBlockCopy(volume.Superblock.Paddr);
        _nextXid = Math.Max(container.MountXid + 1, container.Superblock.NextXid);
        _descIndex = container.Superblock.XpDescIndex;
        _dataIndex = container.Superblock.XpDataIndex;
        _descNext = NextRingIndex(_descIndex, container.Superblock.XpDescLen, container.Superblock.XpDescBlocks);
        _dataNext = NextRingIndex(_dataIndex, container.Superblock.XpDataLen, container.Superblock.XpDataBlocks);

        LoadRecords();
        LoadNodes();
        _nextOid = Math.Max(volume.Superblock.NextObjId, ComputeMaxInode() + 1);
        _allocator = ApfsReachability.Build(container);
        _volumeOmapEntries = ScanOmapEntries(volume.Omap);
        _containerOmapEntries = ScanOmapEntries(container.Omap);

        foreach (SnapshotRecord snapshot in volume.ListSnapshots())
        {
            _snapshots.Add(new SnapshotInfo
            {
                Name = snapshot.Name,
                Xid = snapshot.Xid,
                CreateTime = ApfsVolume.ToDateTime(snapshot.CreateTime),
                ModifyTime = ApfsVolume.ToDateTime(snapshot.ModifyTime),
            });
        }
    }

    private readonly StringComparer _nameComparer;

    // ------------------------------------------------------------------
    // 打开与校验
    // ------------------------------------------------------------------

    public static ApfsWritableVolume Open(ApfsContainer container, ApfsVolume volume, WriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(options);

        if (container.Device.IsReadOnly)
        {
            throw new ApfsPermissionException(
                $"底层设备「{container.Device.DisplayName}」处于只读状态，无法挂载为读写卷");
        }

        if (volume.IsSnapshotView)
        {
            throw new ApfsUnsupportedFeatureException(
                "快照视图是只读的，不支持直接写入，请挂载卷的实时视图");
        }

        NxSuperblock nx = container.Superblock;
        if (nx.IsFusion)
        {
            throw new ApfsUnsupportedFeatureException(
                "检测到 APFS Fusion 融合盘容器：本工具不支持跨多物理盘的 Fusion 写入，已拒绝挂载以避免数据损坏");
        }

        if (container.IsDegraded)
        {
            throw new ApfsUnsupportedFeatureException(
                "容器处于降级状态（没有有效检查点）：请先修复文件系统，不能在其上写入");
        }

        if (volume.IsEncrypted)
        {
            throw new ApfsVolumeLockedException(
                $"卷「{volume.Name}」已启用 APFS 加密（FileVault/每文件密钥），当前无法解密挂载。" +
                "请在 macOS 中关闭该卷加密或使用受支持的明文 APFS 卷；本工具不会把密文当作明文解析");
        }

        if (!volume.IsReadable)
        {
            throw new ApfsUnsupportedFeatureException(
                $"卷「{volume.Name}」不可读取：{volume.UnsupportedReason ?? "元数据树无效或包含不兼容特性"}");
        }

        if (nx.XpDescBlocks == 0 || nx.XpDataBlocks == 0)
        {
            throw new ApfsUnsupportedFeatureException(
                "容器缺少检查点描述区/数据区，无法建立可恢复的写事务");
        }

        if (nx.SpacemanOid != 0)
        {
            throw new ApfsUnsupportedFeatureException(
                "检测到标准 APFS 空间管理器（spaceman / CIB 池位图）：当前写引擎的事务提交只保证" +
                "无 spaceman 的兼容布局；为避免破坏原盘的空间分配位图与临时对象，已拒绝对该容器进行写入。" +
                "可以关闭「写入模式」后以只读方式挂载浏览");
        }

        return new ApfsWritableVolume(container, volume, options);
    }

    // ------------------------------------------------------------------
    // 加载模型
    // ------------------------------------------------------------------

    private void LoadRecords()
    {
        _volume.FsTreeReader.ScanAll(FsKeyComparer.Compare, (key, value) =>
        {
            _records[key.ToArray()] = value.ToArray();
        });
    }

    private void LoadNodes()
    {
        // 1) inode
        foreach ((byte[] key, byte[] value) in _records)
        {
            if (key.Length < 8 || JKey.RecordType(key) != ApfsConstants.FsTypeInode)
            {
                continue;
            }

            ulong inodeId = JKey.ObjectId(key);
            try
            {
                InodeRecord inode = InodeRecord.Parse(inodeId, value);
                Node node = new()
                {
                    Id = inodeId,
                    ParentId = inode.ParentId,
                    Name = inode.Name ?? string.Empty,
                    Mode = inode.Mode,
                    Owner = inode.Owner,
                    Group = inode.Group,
                    NchildrenOrNlink = inode.NchildrenOrNlink,
                    BsdFlags = inode.BsdFlags,
                    CreateTime = inode.CreateTime,
                    ModTime = inode.ModTime,
                    ChangeTime = inode.ChangeTime,
                    AccessTime = inode.AccessTime,
                    Size = inode.Size,
                    AllocatedSize = inode.Dstream?.AllocatedSize ?? 0,
                    InodeRaw = value.ToArray(),
                };
                _nodes[inodeId] = node;
            }
            catch (ApfsCorruptionException)
            {
            }
        }

        // 2) 目录项
        foreach ((byte[] key, byte[] value) in _records)
        {
            if (key.Length < 8 || JKey.RecordType(key) != ApfsConstants.FsTypeDirRec)
            {
                continue;
            }

            ulong parentId = JKey.ObjectId(key);
            try
            {
                DirectoryEntry entry = DirectoryEntry.Parse(parentId, key, value);
                if (!_nodes.TryGetValue(entry.FileId, out Node? node))
                {
                    // 目录项指向缺失 inode：保留可列出但内容为空的占位节点。
                    node = new Node
                    {
                        Id = entry.FileId,
                        ParentId = parentId,
                        Name = entry.Name,
                        Mode = ModeRegularFile,
                    };
                    _nodes[entry.FileId] = node;
                    node.InodeRaw = ApfsRecordCodec.BuildInodeValue(
                        entry.FileId, parentId, ModeRegularFile, entry.Name, 0, 0, 0);
                }

                node.ParentId = parentId;
                node.Name = entry.Name;
                node.DrecFlags = entry.Flags;
                node.DrecKey = key.ToArray();
                node.DrecValue = value.ToArray();
                GetChildMap(parentId)[NormalizeNameKey(entry.Name)] = entry.FileId;
            }
            catch (ApfsCorruptionException)
            {
            }
        }

        // 3) 扩展属性
        foreach ((byte[] key, byte[] value) in _records)
        {
            if (key.Length < 10 || JKey.RecordType(key) != ApfsConstants.FsTypeXattr)
            {
                continue;
            }

            ulong inodeId = JKey.ObjectId(key);
            if (!_nodes.TryGetValue(inodeId, out Node? node))
            {
                continue;
            }

            try
            {
                node.Xattrs.Add(XattrRecord.Parse(key, value));
            }
            catch (ApfsCorruptionException)
            {
            }
        }

        // 4) 文件 extent
        foreach ((byte[] key, byte[] value) in _records)
        {
            if (key.Length < 16 || JKey.RecordType(key) != ApfsConstants.FsTypeFileExtent)
            {
                continue;
            }

            ulong fileId = JKey.ObjectId(key);
            if (!_nodes.TryGetValue(fileId, out Node? node))
            {
                continue;
            }

            try
            {
                node.Extents.Add(FileExtent.Parse(fileId, key, value));
            }
            catch (ApfsCorruptionException)
            {
            }
        }

        foreach (Node node in _nodes.Values)
        {
            node.Extents.Sort((a, b) => a.LogicalOffset.CompareTo(b.LogicalOffset));
        }

        if (!_nodes.TryGetValue(ApfsConstants.RootDirInode, out Node? root))
        {
            throw new ApfsCorruptionException("卷缺少根目录 inode（inode 2），无法挂载");
        }

        root.ParentId = root.Id;
        if (string.IsNullOrEmpty(root.Name))
        {
            root.Name = "root";
        }

        GetChildMap(root.Id); // 确保根目录子表存在
    }

    private ulong ComputeMaxInode() => _nodes.Count == 0 ? 100 : _nodes.Keys.Max();

    private static uint NextRingIndex(uint index, uint len, uint ringSize)
    {
        if (ringSize == 0)
        {
            return 0;
        }

        return (uint)(((ulong)index + Math.Max(1u, len)) % ringSize);
    }

    private static List<(byte[] Key, byte[] Value)> ScanOmapEntries(ApfsObjectMap omap)
    {
        List<(byte[] Key, byte[] Value)> entries = new();
        omap.TreeReader.ScanAll(OmapKeyComparer.Compare, (key, value) =>
        {
            entries.Add((key.ToArray(), value.ToArray()));
        });
        return entries;
    }

    // ------------------------------------------------------------------
    // IApfsFileSystem 只读属性
    // ------------------------------------------------------------------

    public string Label => _volume.Name;

    public string VolumeId => _volume.Superblock.VolumeUuid.ToString("D");

    public bool IsReadOnly => false;

    public bool CaseInsensitive => _caseInsensitive;

    public long TotalBytes => checked((long)_blockCount * _blockSize);

    public long FreeBytes => checked((long)_allocator.FreeCount * _blockSize);

    public IReadOnlyList<SnapshotInfo> Snapshots => _snapshots;

    // ------------------------------------------------------------------
    // 路径解析
    // ------------------------------------------------------------------

    private string NormalizeNameKey(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            return name;
        }
    }

    private Dictionary<string, ulong> GetChildMap(ulong dirId)
    {
        if (!_children.TryGetValue(dirId, out Dictionary<string, ulong>? map))
        {
            map = new Dictionary<string, ulong>(_nameComparer);
            _children[dirId] = map;
        }

        return map;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/" || path == "\\")
        {
            return "/";
        }

        string unified = path.Replace('\\', '/');
        string[] parts = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        List<string> clean = new(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                throw new ApfsUnsupportedFeatureException("路径中不允许出现 '..'");
            }

            if (part.Contains('\0'))
            {
                throw new IOException("路径包含非法字符");
            }

            clean.Add(part);
        }

        return "/" + string.Join('/', clean);
    }

    private static string[] SplitPath(string normalizedPath) =>
        normalizedPath == "/" ? Array.Empty<string>() : normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private Node? TryResolveNode(string path, out string parentPath, out string leafName)
    {
        string normalized = NormalizePath(path);
        string[] segments = SplitPath(normalized);
        if (segments.Length == 0)
        {
            parentPath = "/";
            leafName = string.Empty;
            return _nodes.GetValueOrDefault(ApfsConstants.RootDirInode);
        }

        ulong current = ApfsConstants.RootDirInode;
        for (int i = 0; i < segments.Length; i++)
        {
            if (!_nodes.TryGetValue(current, out Node? dir) || !dir.IsDirectory)
            {
                parentPath = "/" + string.Join('/', segments.Take(i));
                leafName = segments[i];
                return null;
            }

            if (!FindChild(dir.Id, segments[i], out ulong childId) || !_nodes.TryGetValue(childId, out Node? child) || child.Deleted)
            {
                parentPath = "/" + string.Join('/', segments.Take(i));
                leafName = segments[i];
                return null;
            }

            current = childId;
        }

        parentPath = segments.Length > 1 ? "/" + string.Join('/', segments.Take(segments.Length - 1)) : "/";
        leafName = segments[^1];
        return _nodes.GetValueOrDefault(current);
    }

    private bool FindChild(ulong parentId, string name, out ulong childId)
    {
        childId = 0;
        if (!_children.TryGetValue(parentId, out Dictionary<string, ulong>? map))
        {
            return false;
        }

        string key = NormalizeNameKey(name);
        if (map.TryGetValue(key, out childId))
        {
            return true;
        }

        // 兼容非规范化名称（NFC/NFD 混用）：退化扫描一次。
        string normalizedLookup = NormalizeNameKey(name);
        StringComparison comparison = _caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach ((string childName, ulong id) in map)
        {
            if (string.Equals(NormalizeNameKey(childName), normalizedLookup, comparison))
            {
                childId = id;
                return true;
            }
        }

        return false;
    }

    private Node RequireNode(string path, bool allowRoot = true)
    {
        Node? node = TryResolveNode(path, out string parentPath, out string leafName);
        if (node is null)
        {
            throw new DirectoryNotFoundException($"路径不存在：{NormalizePath(path)}");
        }

        if (!allowRoot && node.Id == ApfsConstants.RootDirInode)
        {
            throw new IOException("不能对根目录执行该操作");
        }

        return node;
    }

    private (Node Parent, string LeafName, Node? Existing) ResolveParentAndLeaf(string path)
    {
        string normalized = NormalizePath(path);
        Node? existing = TryResolveNode(normalized, out string parentPath, out string leafName);
        if (string.IsNullOrEmpty(leafName))
        {
            throw new IOException("不能对根目录执行该操作");
        }

        if (leafName.Contains('/'))
        {
            throw new IOException("非法文件名");
        }

        if (Encoding.UTF8.GetByteCount(NormalizeNameKey(leafName)) > 255)
        {
            throw new IOException("文件名过长（APFS 上限 255 字节）");
        }

        Node? parent = TryResolveNode(parentPath, out _, out _);
        if (parent is null)
        {
            throw new DirectoryNotFoundException($"父目录不存在：{parentPath}");
        }

        if (!parent.IsDirectory)
        {
            throw new ApfsNotDirectoryException(parentPath);
        }

        return (parent, leafName, existing);
    }

    // ------------------------------------------------------------------
    // 查询
    // ------------------------------------------------------------------

    public bool Exists(string path)
    {
        try
        {
            Node? node = TryResolveNode(path, out _, out _);
            return node is not null && !node.Deleted;
        }
        catch (ApfsUnsupportedFeatureException)
        {
            return false;
        }
    }

    public FsNodeInfo GetInfo(string path)
    {
        Node node = RequireNode(path);
        return ToInfo(node);
    }

    private FsNodeInfo ToInfo(Node node)
    {
        FileAttributes attributes = 0;
        if (node.IsDirectory)
        {
            attributes |= FileAttributes.Directory;
        }

        if (node.IsSymlink)
        {
            attributes |= FileAttributes.ReparsePoint;
        }

        if (node.IsReadOnlyMode)
        {
            attributes |= FileAttributes.ReadOnly;
        }

        if (node.IsHidden)
        {
            attributes |= FileAttributes.Hidden;
        }

        return new FsNodeInfo
        {
            Name = node.Name,
            IsDirectory = node.IsDirectory,
            IsSymlink = node.IsSymlink,
            IsHidden = node.IsHidden,
            Length = node.IsDirectory ? 0 : (long)Math.Min(node.Size, long.MaxValue),
            CreationTime = ApfsVolume.ToDateTime(node.CreateTime),
            LastWriteTime = ApfsVolume.ToDateTime(node.ModTime),
            LastAccessTime = ApfsVolume.ToDateTime(node.AccessTime),
            Attributes = attributes,
            Inode = node.Id,
        };
    }

    public IReadOnlyList<FsNodeInfo> ListDirectory(string path)
    {
        Node dir = RequireNode(path);
        if (!dir.IsDirectory)
        {
            throw new ApfsNotDirectoryException(NormalizePath(path));
        }

        List<FsNodeInfo> result = new();
        if (_children.TryGetValue(dir.Id, out Dictionary<string, ulong>? map))
        {
            // 同名不同大小写（大小写敏感卷）时按名称排序。
            foreach (ulong childId in map.Values.Distinct())
            {
                if (_nodes.TryGetValue(childId, out Node? child) && !child.Deleted)
                {
                    result.Add(ToInfo(child));
                }
            }
        }

        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    // ------------------------------------------------------------------
    // 文件数据读写
    // ------------------------------------------------------------------

    private static void EnsureRegularFile(Node node, string path)
    {
        if (node.IsDirectory)
        {
            throw new ApfsIsDirectoryException(path);
        }

        if (!node.IsRegularFile)
        {
            throw new ApfsUnsupportedFeatureException($"「{path}」不是普通文件，无法作为文件读写");
        }

        if (node.IsCompressed)
        {
            throw new ApfsUnsupportedFeatureException(
                $"「{path}」使用了 APFS 透明压缩（com.apple.decmpfs），当前版本不支持直接读写压缩文件");
        }
    }

    private Dictionary<long, ulong> GetBlockMap(Node node)
    {
        if (node.Blocks is not null)
        {
            return node.Blocks;
        }

        Dictionary<long, ulong> map = new();
        foreach (FileExtent extent in node.Extents)
        {
            if (extent.IsHole)
            {
                continue;
            }

            if (extent.IsEncrypted)
            {
                throw new ApfsUnsupportedFeatureException(
                    $"文件 inode {node.Id} 的 extent 带有加密密钥（crypto_id={extent.CryptoId}），不支持解密");
            }

            long startBlock = (long)(extent.LogicalOffset / _blockSize);
            long blockCount = (long)((extent.Length + _blockSize - 1) / _blockSize);
            for (long i = 0; i < blockCount; i++)
            {
                map[startBlock + i] = extent.PhysicalBlock + (ulong)i;
            }
        }

        node.Blocks = map;
        return map;
    }

    public int ReadFile(string path, Span<byte> buffer, long offset)
    {
        Node node = RequireNode(path);
        EnsureRegularFile(node, path);
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (buffer.Length == 0)
        {
            return 0;
        }

        long size = (long)Math.Min(node.Size, long.MaxValue);
        if (offset >= size)
        {
            return 0;
        }

        int want = (int)Math.Min(buffer.Length, size - offset);
        Dictionary<long, ulong> map = GetBlockMap(node);
        int done = 0;
        long pos = offset;
        byte[]? scratch = null;

        while (done < want)
        {
            long blockIndex = pos / _blockSize;
            int inBlock = (int)(pos % _blockSize);
            int chunk = (int)Math.Min(want - done, (long)_blockSize - inBlock);
            if (map.TryGetValue(blockIndex, out ulong paddr))
            {
                _device.Read((long)paddr * _blockSize + inBlock, buffer.Slice(done, chunk));
            }
            else
            {
                buffer.Slice(done, chunk).Clear();
            }

            done += chunk;
            pos += chunk;
        }

        _ = scratch;
        return done;
    }

    public void WriteFile(string path, ReadOnlySpan<byte> data, long offset, bool writeToEnd)
    {
        Node node = RequireNode(path);
        EnsureRegularFile(node, path);
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        long oldSize = (long)Math.Min(node.Size, long.MaxValue);
        if (writeToEnd)
        {
            offset = oldSize;
        }

        if (offset > long.MaxValue - data.Length)
        {
            throw new IOException("写入偏移超出支持范围");
        }

        long end = offset + data.Length;
        if (data.Length == 0)
        {
            if (end > oldSize)
            {
                ExtendZeroTail(node, oldSize, end);
            }

            return;
        }

        // 先确保普通旧文件已物化 block map。
        Dictionary<long, ulong> map = GetBlockMap(node);

        // 若原文件大小未按块对齐，扩展写入前先把旧尾块超出 EOF 的残留字节清零。
        if (oldSize % _blockSize != 0 && offset >= oldSize)
        {
            long tailBlock = oldSize / _blockSize;
            if (map.TryGetValue(tailBlock, out ulong tailPaddr))
            {
                byte[] tail = new byte[_blockSize];
                _device.Read((long)tailPaddr * _blockSize, tail);
                Array.Clear(tail, (int)(oldSize % _blockSize), (int)(_blockSize - (oldSize % _blockSize)));
                ulong newPaddr = _allocator.Allocate();
                WriteDataBlock(newPaddr, tail);
                map[tailBlock] = newPaddr;
            }
        }

        long writePos = offset;
        int consumed = 0;
        byte[] blockBuffer = new byte[_blockSize];
        int blockSizeInt = (int)_blockSize;
        while (consumed < data.Length)
        {
            long blockIndex = writePos / _blockSize;
            int inBlock = (int)(writePos % _blockSize);
            int chunk = Math.Min(data.Length - consumed, blockSizeInt - inBlock);

            ulong paddr;
            bool reuse = map.TryGetValue(blockIndex, out ulong oldPaddr) && _allocator.IsNewlyAllocated(oldPaddr);
            if (reuse)
            {
                paddr = oldPaddr;
                _device.Read((long)paddr * _blockSize, blockBuffer);
            }
            else
            {
                paddr = _allocator.Allocate();
            }

            if (!reuse)
            {
                blockBuffer.AsSpan().Clear();
                if (map.TryGetValue(blockIndex, out ulong existingPaddr))
                {
                    _device.Read((long)existingPaddr * _blockSize, blockBuffer);
                }
                else if (writePos < oldSize)
                {
                    // 旧块存在但已不在 map（不应发生），按空洞处理。
                }

                // 清零旧 EOF 之后的尾字节，避免延长文件时暴露旧数据。
                if (writePos < oldSize && oldSize < (long)(blockIndex + 1) * _blockSize)
                {
                    int eofInBlock = (int)(oldSize - blockIndex * _blockSize);
                    if (eofInBlock < _blockSize)
                    {
                        blockBuffer.AsSpan(eofInBlock).Clear();
                    }
                }
            }

            data.Slice(consumed, chunk).CopyTo(blockBuffer.AsSpan(inBlock, chunk));
            WriteDataBlock(paddr, blockBuffer);
            map[blockIndex] = paddr;
            consumed += chunk;
            writePos += chunk;
        }

        long newSize = Math.Max(oldSize, end);
        node.Size = (ulong)newSize;
        node.AllocatedSize = (ulong)map.Count * _blockSize;
        node.ExtentsDirty = true;
        TouchNode(node);
        MarkDirty();
    }

    private void ExtendZeroTail(Node node, long oldSize, long newSize)
    {
        Dictionary<long, ulong> map = GetBlockMap(node);
        if (oldSize % _blockSize != 0)
        {
            long tailBlock = oldSize / _blockSize;
            if (map.TryGetValue(tailBlock, out ulong tailPaddr))
            {
                byte[] tail = new byte[_blockSize];
                _device.Read((long)tailPaddr * _blockSize, tail);
                int eofInBlock = (int)(oldSize % _blockSize);
                tail.AsSpan(eofInBlock).Clear();
                ulong newPaddr = _allocator.Allocate();
                WriteDataBlock(newPaddr, tail);
                map[tailBlock] = newPaddr;
            }
        }

        node.Size = (ulong)newSize;
        node.AllocatedSize = (ulong)map.Count * _blockSize;
        node.ExtentsDirty = true;
        TouchNode(node);
        MarkDirty();
    }

    public void SetFileLength(string path, long length)
    {
        if (length < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        Node node = RequireNode(path);
        EnsureRegularFile(node, path);
        long oldSize = (long)Math.Min(node.Size, long.MaxValue);
        if (length == oldSize)
        {
            return;
        }

        Dictionary<long, ulong> map = GetBlockMap(node);
        if (length < oldSize)
        {
            long keepBlocks = (length + _blockSize - 1) / _blockSize;
            foreach (long blockIndex in map.Keys.Where(k => k >= keepBlocks).ToList())
            {
                map.Remove(blockIndex);
            }

            if (length % _blockSize != 0)
            {
                long lastBlock = length / _blockSize;
                if (map.TryGetValue(lastBlock, out ulong paddr))
                {
                    byte[] block = new byte[_blockSize];
                    _device.Read((long)paddr * _blockSize, block);
                    block.AsSpan((int)(length % _blockSize)).Clear();
                    ulong newPaddr = _allocator.Allocate();
                    WriteDataBlock(newPaddr, block);
                    map[lastBlock] = newPaddr;
                }
            }
        }
        else
        {
            // 扩展为稀疏文件；同时清零旧尾块 EOF 后的残留字节。
            if (oldSize % _blockSize != 0)
            {
                long tailBlock = oldSize / _blockSize;
                if (map.TryGetValue(tailBlock, out ulong paddr))
                {
                    byte[] block = new byte[_blockSize];
                    _device.Read((long)paddr * _blockSize, block);
                    block.AsSpan((int)(oldSize % _blockSize)).Clear();
                    ulong newPaddr = _allocator.Allocate();
                    WriteDataBlock(newPaddr, block);
                    map[tailBlock] = newPaddr;
                }
            }
        }

        node.Size = (ulong)length;
        node.AllocatedSize = (ulong)map.Count * _blockSize;
        node.ExtentsDirty = true;
        TouchNode(node);
        MarkDirty();
    }

    private void WriteDataBlock(ulong paddr, byte[] data)
    {
        if (paddr >= _blockCount)
        {
            throw new ApfsTransactionException($"数据块号越界：{paddr}");
        }

        _device.Write((long)paddr * _blockSize, data);
        _container.Cache.Invalidate((long)paddr);
    }

    // ------------------------------------------------------------------
    // 目录与命名空间操作
    // ------------------------------------------------------------------

    private void MarkDirty()
    {
        _dirty = true;
    }

    private void TouchNode(Node node)
    {
        ulong now = ApfsRecordCodec.NowNs();
        node.ModTime = now;
        node.ChangeTime = now;
        _dirtyNodes.Add(node.Id);
        MarkDirty();
    }

    private void SyncInodeRecord(Node node)
    {
        if (node.Deleted)
        {
            return;
        }

        if (node.IsRegularFile)
        {
            ApfsRecordCodec.PatchInodeU64(node.InodeRaw, 84, node.Size);
            if (!ApfsRecordCodec.PatchInodeDstream(node.InodeRaw, node.Size, node.AllocatedSize))
            {
                node.InodeRaw = ApfsRecordCodec.BuildInodeValue(
                    node.Id, node.ParentId, node.Mode, node.Name, node.Size, node.AllocatedSize,
                    node.ModTime, node.IsDirectory ? node.NchildrenOrNlink : 1);
            }
        }

        ApfsRecordCodec.PatchInodeU64(node.InodeRaw, 0, node.ParentId);
        ApfsRecordCodec.PatchInodeU64(node.InodeRaw, 16, node.CreateTime);
        ApfsRecordCodec.PatchInodeU64(node.InodeRaw, 24, node.ModTime);
        ApfsRecordCodec.PatchInodeU64(node.InodeRaw, 32, node.ChangeTime);
        ApfsRecordCodec.PatchInodeU64(node.InodeRaw, 40, node.AccessTime);
        ApfsRecordCodec.PatchInodeU32(node.InodeRaw, 56, node.NchildrenOrNlink);
        ApfsRecordCodec.PatchInodeU16(node.InodeRaw, 80, node.Mode);
        _records[ApfsRecordCodec.InodeKey(node.Id)] = node.InodeRaw;
    }

    public void CreateFile(string path) => CreateNode(path, isDirectory: false);

    public void CreateDirectory(string path) => CreateNode(path, isDirectory: true);

    private void CreateNode(string path, bool isDirectory)
    {
        (Node parent, string leafName, Node? existing) = ResolveParentAndLeaf(path);
        if (existing is not null && !existing.Deleted && existing.Id != ApfsConstants.RootDirInode)
        {
            // CreateFile 对已存在同名项：Windows 通过 CreateFile 的 OpenIf 处理，这里严格报已存在。
            throw new ApfsAlreadyExistsException(NormalizePath(path));
        }

        ulong id = _nextOid++;
        while (_nodes.ContainsKey(id))
        {
            id = _nextOid++;
        }

        ulong now = ApfsRecordCodec.NowNs();
        string storedName = NormalizeNameKey(leafName);
        ushort mode = isDirectory ? ModeDirectory : ModeRegularFile;
        byte[] inodeRaw = ApfsRecordCodec.BuildInodeValue(
            id, parent.Id, mode, storedName, 0, 0, now, isDirectory ? 0u : 1u);

        byte[] drecKey = ApfsRecordCodec.DrecKey(parent.Id, storedName, _hashedDrec);
        byte[] drecValue = ApfsRecordCodec.DrecValue(id, now, 0);

        Node node = new()
        {
            Id = id,
            ParentId = parent.Id,
            Name = storedName,
            Mode = mode,
            Owner = 0,
            Group = 0,
            NchildrenOrNlink = isDirectory ? 0u : 1u,
            DrecFlags = 0,
            CreateTime = now,
            ModTime = now,
            ChangeTime = now,
            AccessTime = now,
            Size = 0,
            AllocatedSize = 0,
            InodeRaw = inodeRaw,
            DrecKey = drecKey,
            DrecValue = drecValue,
        };

        _nodes[id] = node;
        _records[inodeRaw.Length == 0 ? ApfsRecordCodec.InodeKey(id) : ApfsRecordCodec.InodeKey(id)] = inodeRaw;
        _records[drecKey] = drecValue;
        GetChildMap(parent.Id)[NormalizeNameKey(storedName)] = id;
        if (isDirectory)
        {
            GetChildMap(id);
        }

        parent.NchildrenOrNlink++;
        TouchNode(parent);
        _dirtyNodes.Add(id);
        MarkDirty();
    }

    public void DeleteFile(string path)
    {
        string normalized = NormalizePath(path);
        Node node = RequireNode(normalized, allowRoot: false);
        if (node.IsDirectory)
        {
            throw new ApfsIsDirectoryException(normalized);
        }

        RemoveNode(node);
        RemoveRecordRange(node.Id, 0);
        MarkDirty();
    }

    public void DeleteDirectory(string path)
    {
        string normalized = NormalizePath(path);
        Node node = RequireNode(normalized, allowRoot: false);
        if (!node.IsDirectory)
        {
            throw new ApfsNotDirectoryException(normalized);
        }

        if (_children.TryGetValue(node.Id, out Dictionary<string, ulong>? map) &&
            map.Values.Any(id => _nodes.TryGetValue(id, out Node? child) && !child.Deleted))
        {
            throw new ApfsDirectoryNotEmptyException(normalized);
        }

        RemoveNode(node);
        RemoveRecordRange(node.Id, 0);
        _children.Remove(node.Id);
        MarkDirty();
    }

    private void RemoveNode(Node node)
    {
        if (node.ParentId != node.Id && _nodes.TryGetValue(node.ParentId, out Node? parent))
        {
            if (node.DrecKey is not null)
            {
                _records.Remove(node.DrecKey);
            }

            if (_children.TryGetValue(parent.Id, out Dictionary<string, ulong>? siblings))
            {
                foreach (KeyValuePair<string, ulong> pair in siblings.Where(p => p.Value == node.Id).ToList())
                {
                    siblings.Remove(pair.Key);
                }
            }

            if (parent.NchildrenOrNlink > 0)
            {
                parent.NchildrenOrNlink--;
            }

            TouchNode(parent);
        }

        node.Deleted = true;
        _dirtyNodes.Remove(node.Id);
        _nodes.Remove(node.Id);
    }

    private void RemoveRecordRange(ulong inodeId, byte type)
    {
        List<byte[]> remove = new();
        foreach (byte[] key in _records.Keys)
        {
            if (key.Length < 8 || JKey.ObjectId(key) != inodeId)
            {
                continue;
            }

            if (type == 0 || JKey.RecordType(key) == type)
            {
                remove.Add(key);
            }
        }

        foreach (byte[] key in remove)
        {
            _records.Remove(key);
        }
    }

    public void Move(string sourcePath, string destinationPath, bool replace)
    {
        string srcNorm = NormalizePath(sourcePath);
        string dstNorm = NormalizePath(destinationPath);
        if (srcNorm == dstNorm)
        {
            RequireNode(srcNorm, allowRoot: false);
            return;
        }

        Node node = RequireNode(srcNorm, allowRoot: false);
        (Node dstParent, string dstLeaf, Node? dstExisting) = ResolveParentAndLeaf(dstNorm);

        if (node.IsDirectory && IsAncestorOrSelf(node.Id, dstParent.Id))
        {
            throw new IOException("不能把目录移动到自身或其后代目录中");
        }

        if (dstExisting is not null && !dstExisting.Deleted && dstExisting.Id != node.Id)
        {
            if (!replace)
            {
                throw new ApfsAlreadyExistsException(dstNorm);
            }

            if (dstExisting.IsDirectory)
            {
                if (!node.IsDirectory)
                {
                    throw new ApfsIsDirectoryException(dstNorm);
                }

                if (_children.TryGetValue(dstExisting.Id, out Dictionary<string, ulong>? dstChildren) &&
                    dstChildren.Values.Any(id => _nodes.TryGetValue(id, out Node? child) && !child.Deleted))
                {
                    throw new ApfsDirectoryNotEmptyException(dstNorm);
                }

                RemoveNode(dstExisting);
                RemoveRecordRange(dstExisting.Id, 0);
                _children.Remove(dstExisting.Id);
            }
            else
            {
                if (node.IsDirectory)
                {
                    throw new ApfsNotDirectoryException(dstNorm);
                }

                RemoveNode(dstExisting);
                RemoveRecordRange(dstExisting.Id, 0);
            }
        }

        // 移出旧目录项。
        if (node.DrecKey is not null)
        {
            _records.Remove(node.DrecKey);
        }

        if (_children.TryGetValue(node.ParentId, out Dictionary<string, ulong>? oldSiblings))
        {
            foreach (KeyValuePair<string, ulong> pair in oldSiblings.Where(p => p.Value == node.Id).ToList())
            {
                oldSiblings.Remove(pair.Key);
            }
        }

        if (_nodes.TryGetValue(node.ParentId, out Node? oldParent) && oldParent.Id != node.Id)
        {
            if (oldParent.NchildrenOrNlink > 0)
            {
                oldParent.NchildrenOrNlink--;
            }

            TouchNode(oldParent);
        }

        ulong now = ApfsRecordCodec.NowNs();
        string storedLeaf = NormalizeNameKey(dstLeaf);
        byte[] newKey = ApfsRecordCodec.DrecKey(dstParent.Id, storedLeaf, _hashedDrec);
        byte[] newValue = ApfsRecordCodec.DrecValue(node.Id, now, node.DrecFlags);
        _records[newKey] = newValue;
        node.DrecKey = newKey;
        node.DrecValue = newValue;
        node.ParentId = dstParent.Id;
        node.Name = storedLeaf;
        GetChildMap(dstParent.Id)[storedLeaf] = node.Id;
        dstParent.NchildrenOrNlink++;
        TouchNode(dstParent);
        TouchNode(node);
        MarkDirty();
    }

    private bool IsAncestorOrSelf(ulong ancestorId, ulong nodeId)
    {
        ulong current = nodeId;
        int guard = 0;
        while (guard++ < 100000)
        {
            if (current == ancestorId)
            {
                return true;
            }

            if (current == ApfsConstants.RootDirInode || !_nodes.TryGetValue(current, out Node? node))
            {
                return false;
            }

            if (node.ParentId == current)
            {
                return false;
            }

            current = node.ParentId;
        }

        return true;
    }

    public void CopyFile(string sourcePath, string destinationPath, bool replace)
    {
        string srcNorm = NormalizePath(sourcePath);
        string dstNorm = NormalizePath(destinationPath);
        if (string.Equals(srcNorm, dstNorm, _caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new IOException("源文件与目标文件相同");
        }

        Node src = RequireNode(srcNorm);
        EnsureRegularFile(src, srcNorm);

        Node? dstExisting = TryResolveNode(dstNorm, out _, out _);
        if (dstExisting is not null && !dstExisting.Deleted && dstExisting.Id != ApfsConstants.RootDirInode)
        {
            if (!replace)
            {
                throw new ApfsAlreadyExistsException(dstNorm);
            }

            if (dstExisting.IsDirectory)
            {
                throw new ApfsIsDirectoryException(dstNorm);
            }

            DeleteFile(dstNorm);
        }

        CreateFile(dstNorm);
        long total = (long)Math.Min(src.Size, long.MaxValue);
        const int ChunkSize = 1024 * 1024;
        byte[] buffer = new byte[ChunkSize];
        long position = 0;
        while (position < total)
        {
            int want = (int)Math.Min(ChunkSize, total - position);
            int read = ReadFile(srcNorm, buffer.AsSpan(0, want), position);
            if (read <= 0)
            {
                break;
            }

            WriteFile(dstNorm, buffer.AsSpan(0, read), position, writeToEnd: false);
            position += read;
        }

        if (total == 0)
        {
            WriteFile(dstNorm, ReadOnlySpan<byte>.Empty, 0, writeToEnd: false);
        }
    }

    public void SetTimes(string path, DateTime? creationTime, DateTime? accessTime, DateTime? writeTime)
    {
        Node node = RequireNode(path);
        if (creationTime is { } c)
        {
            node.CreateTime = ApfsRecordCodec.ToNs(c);
        }

        if (accessTime is { } a)
        {
            node.AccessTime = ApfsRecordCodec.ToNs(a);
        }

        if (writeTime is { } w)
        {
            node.ModTime = ApfsRecordCodec.ToNs(w);
            node.ChangeTime = node.ModTime;
        }

        _dirtyNodes.Add(node.Id);
        MarkDirty();
    }

    public void SetAttributes(string path, FileAttributes attributes)
    {
        Node node = RequireNode(path, allowRoot: false);
        bool wantReadOnly = (attributes & FileAttributes.ReadOnly) != 0;
        if (node.IsRegularFile)
        {
            if (wantReadOnly)
            {
                node.Mode &= unchecked((ushort)~0x92); // 清除写位
            }
            else
            {
                node.Mode |= 0x80;
                if ((node.Mode & 0x1B6) == 0)
                {
                    node.Mode |= 0x124;
                }
            }
        }

        bool wantHidden = (attributes & FileAttributes.Hidden) != 0;
        ushort newFlags = (ushort)((node.DrecFlags & ~ApfsConstants.DrecFlagHidden) |
                                   (wantHidden ? ApfsConstants.DrecFlagHidden : 0));
        if (newFlags != node.DrecFlags && node.DrecKey is not null)
        {
            node.DrecFlags = newFlags;
            byte[] value = ApfsRecordCodec.DrecValue(node.Id, node.CreateTime, newFlags);
            _records[node.DrecKey] = value;
            node.DrecValue = value;
        }

        _dirtyNodes.Add(node.Id);
        MarkDirty();
    }

    // ------------------------------------------------------------------
    // 刷新与事务提交
    // ------------------------------------------------------------------

    public void Flush()
    {
        // 数据块在写入时已立即落到新分配的物理块；元数据在 Sync 中原子提交。
        _device.Flush();
    }

    public void Sync()
    {
        if (!_dirty)
        {
            return;
        }

        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(ApfsWritableVolume));
        }

        UndoJournal? journal = null;
        try
        {
            journal = UndoJournal.Create(
                _options.BackupDirectory,
                _container.Superblock.Uuid,
                _blockSize,
                _nextXid,
                _device.DevicePath,
                $"APFS 卷「{Label}」写事务提交",
                _options.BaseOffset);

            CommitInternal(journal);
            _device.Flush();
            journal.MarkCommitted();
            _dirty = false;
        }
        catch (Exception ex)
        {
            string? journalPath = journal?.JournalPath;
            if (journal is not null)
            {
                try
                {
                    journal.Dispose();
                    IReadOnlyList<JournalInfo> pending = UndoJournal.FindPending(_options.BackupDirectory)
                        .Where(j => j.JournalPath == journalPath)
                        .ToList();
                    foreach (JournalInfo info in pending)
                    {
                        UndoJournal.Restore(info, _device, null, CancellationToken.None);
                    }

                    journal.MarkRolledBack();
                }
                catch
                {
                    // 回滚尽力而为；原异常更重要。
                }
            }

            if (ex is ApfsTransactionException)
            {
                throw;
            }

            throw new ApfsTransactionException($"提交 APFS 写事务失败，已回滚：{ex.Message}", ex);
        }
        finally
        {
            journal?.Dispose();
        }
    }

    private byte[] _latestNewNxsb = Array.Empty<byte>();

    private void CommitInternal(UndoJournal journal)
    {
        ulong newXid = _nextXid;

        // 1) 把脏节点的内存修改写回记录表（inode 记录 + extent 记录）。
        foreach (ulong nodeId in _dirtyNodes.ToList())
        {
            if (!_nodes.TryGetValue(nodeId, out Node? node) || node.Deleted)
            {
                continue;
            }

            if (node.ExtentsDirty)
            {
                RebuildExtentRecordsForNode(node);
                node.ExtentsDirty = false;
            }

            SyncInodeRecord(node);
        }

        _dirtyNodes.Clear();

        // 2) 在空闲块中重建 fs-tree（虚拟树，节点 oid 通过卷 omap 解析）。
        List<(byte[] Key, byte[] Value)> fsEntries = _records.Select(kv => (kv.Key, kv.Value)).ToList();
        ApfsBTreeBuilder fsBuilder = new(
            _blockSize,
            newXid,
            ApfsConstants.ObjectTypeFsTree,
            fixedKv: false,
            physical: false,
            fixedKeySize: 0,
            fixedValueSize: 0,
            allocateBlock: _allocator.Allocate,
            writeBlock: (p, data) => WriteNewMetadataBlock(p, data),
            allocateOid: () => _nextOid++);
        BTreeBuildResult fsResult = fsBuilder.Build(fsEntries, FsKeyComparer.Compare);

        // 3) 卷 omap：保留全部历史映射（快照依赖旧 xid 映射），追加新 fs-tree 节点映射。
        List<(byte[] Key, byte[] Value)> omapEntries = new(_volumeOmapEntries);
        foreach (BuiltBTreeNode node in fsResult.Nodes)
        {
            omapEntries.Add((
                OmapKeyComparer.MakeKey(node.Oid, newXid),
                BuildOmapValue(node.Paddr)));
        }

        BTreeBuildResult omapTreeResult = BuildFixedTree(
            omapEntries,
            newXid,
            fixedKeySize: 16,
            fixedValueSize: 16,
            physical: true,
            OmapKeyComparer.Compare);
        ulong newVolumeOmapPaddr = BuildOmapPhysObject(omapTreeResult.RootPaddr, newXid, physicalTree: true);

        // 4) extentref 树：根据当前所有存活文件 extent 重建。
        List<(byte[] Key, byte[] Value)> extentRefEntries = BuildExtentRefEntries();
        BTreeBuildResult extentRefResult = BuildFixedTree(
            extentRefEntries,
            newXid,
            fixedKeySize: 8,
            fixedValueSize: 20,
            physical: true,
            FsKeyComparer.Compare);

        // 5) 卷超级块（复制原块，只修改必要字段）。
        byte[] newApsb = (byte[])_apsbBlock.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(newApsb.AsSpan(16), newXid);
        PatchSuperblockCounts(newApsb, newXid, newVolumeOmapPaddr, fsResult.RootOid, extentRefResult.RootPaddr);
        Fletcher64.Write(newApsb);
        ulong newApsbPaddr = _allocator.Allocate();
        WriteNewMetadataBlock(newApsbPaddr, newApsb);

        // 6) 容器 omap：追加卷 oid -> 新 APSB 物理块映射。
        List<(byte[] Key, byte[] Value)> containerOmapEntries = new(_containerOmapEntries);
        containerOmapEntries.Add((OmapKeyComparer.MakeKey(_volumeOid, newXid), BuildOmapValue(newApsbPaddr)));
        BTreeBuildResult containerOmapTree = BuildFixedTree(
            containerOmapEntries,
            newXid,
            fixedKeySize: 16,
            fixedValueSize: 16,
            physical: true,
            OmapKeyComparer.Compare);
        ulong newContainerOmapPaddr = BuildOmapPhysObject(containerOmapTree.RootPaddr, newXid, physicalTree: true);

        // 7) 新 NXSB 与检查点：写入新的描述环槽位与数据环槽位（原子提交点）。
        NxSuperblock nx = _container.Superblock;
        uint descSlot = (uint)(_descNext % nx.XpDescBlocks);
        uint dataSlot = (uint)(_dataNext % nx.XpDataBlocks);
        ulong descPaddr = nx.XpDescBase + descSlot;
        ulong dataPaddr = nx.XpDataBase + dataSlot;

        byte[] newNxsb = (byte[])_nxsbBlock.Clone();
        BinaryPrimitives.WriteUInt64LittleEndian(newNxsb.AsSpan(16), newXid);
        BinaryPrimitives.WriteUInt64LittleEndian(newNxsb.AsSpan(88), Math.Max(_nextOid, nx.NextOid));
        BinaryPrimitives.WriteUInt64LittleEndian(newNxsb.AsSpan(96), newXid + 1);
        BinaryPrimitives.WriteUInt64LittleEndian(newNxsb.AsSpan(160), newContainerOmapPaddr);
        uint newDescNext = (uint)((descSlot + 1) % nx.XpDescBlocks);
        uint newDataNext = (uint)((dataSlot + 1) % nx.XpDataBlocks);
        BinaryPrimitives.WriteUInt32LittleEndian(newNxsb.AsSpan(128), newDescNext);  // xp_desc_next
        BinaryPrimitives.WriteUInt32LittleEndian(newNxsb.AsSpan(132), newDataNext);  // xp_data_next
        BinaryPrimitives.WriteUInt32LittleEndian(newNxsb.AsSpan(136), descSlot);     // xp_desc_index
        BinaryPrimitives.WriteUInt32LittleEndian(newNxsb.AsSpan(140), 1);            // xp_desc_len
        BinaryPrimitives.WriteUInt32LittleEndian(newNxsb.AsSpan(144), dataSlot);     // xp_data_index
        BinaryPrimitives.WriteUInt32LittleEndian(newNxsb.AsSpan(148), 1);            // xp_data_len
        Fletcher64.Write(newNxsb);

        byte[] cpm = BuildCheckpointMapBlock(dataPaddr, newXid);
        OverwriteExistingBlock(descPaddr, cpm, journal);
        OverwriteExistingBlock(dataPaddr, newNxsb, journal);
        _device.Flush();
        // 块 0 同时也更新为最新 NXSB，便于只读取块 0 的工具识别（检查点仍是权威来源）。
        OverwriteExistingBlock(0, newNxsb, journal);

        // 8) 更新内存基线，支持同一挂载会话内多次提交。
        _nxsbBlock = newNxsb;
        _apsbBlock = newApsb;
        _descIndex = descSlot;
        _dataIndex = dataSlot;
        _descNext = newDescNext;
        _dataNext = newDataNext;
        _nextXid = newXid + 1;
        _volumeOmapEntries.Clear();
        _volumeOmapEntries.AddRange(omapEntries);
        _containerOmapEntries.Clear();
        _containerOmapEntries.AddRange(containerOmapEntries);
        _allocator.MarkUsed(newApsbPaddr);
    }

    private void RebuildExtentRecordsForNode(Node node)
    {
        RemoveRecordRange(node.Id, ApfsConstants.FsTypeFileExtent);
        node.Extents.Clear();
        Dictionary<long, ulong> map = node.Blocks ?? new Dictionary<long, ulong>();
        List<long> keys = map.Keys.OrderBy(k => k).ToList();
        int index = 0;
        while (index < keys.Count)
        {
            long start = keys[index];
            long count = 1;
            ulong startPaddr = map[start];
            while (index + (int)count < keys.Count &&
                   keys[index + (int)count] == start + count &&
                   map[keys[index + (int)count]] == startPaddr + (ulong)count)
            {
                count++;
            }

            FileExtent extent = new()
            {
                FileId = node.Id,
                LogicalOffset = (ulong)start * _blockSize,
                Length = (ulong)count * _blockSize,
                PhysicalBlock = startPaddr,
                CryptoId = 0,
            };
            node.Extents.Add(extent);
            _records[ApfsRecordCodec.ExtentKey(node.Id, extent.LogicalOffset)] =
                ApfsRecordCodec.ExtentValue(extent.Length, extent.PhysicalBlock);
            index += (int)count;
        }
    }

    private List<(byte[] Key, byte[] Value)> BuildExtentRefEntries()
    {
        Dictionary<ulong, (ulong Blocks, ulong Owner, uint RefCount)> extents = new();
        foreach (Node node in _nodes.Values)
        {
            if (node.Deleted)
            {
                continue;
            }

            foreach (FileExtent extent in node.Extents)
            {
                if (extent.IsHole)
                {
                    continue;
                }

                ulong blocks = (extent.Length + _blockSize - 1) / _blockSize;
                if (blocks == 0)
                {
                    continue;
                }

                if (extents.TryGetValue(extent.PhysicalBlock, out (ulong Blocks, ulong Owner, uint RefCount) existing))
                {
                    extents[extent.PhysicalBlock] = (
                        Math.Max(existing.Blocks, blocks),
                        existing.Owner,
                        existing.RefCount + 1);
                }
                else
                {
                    extents[extent.PhysicalBlock] = (blocks, node.Id, 1);
                }
            }
        }

        List<(byte[] Key, byte[] Value)> entries = new(extents.Count);
        foreach ((ulong paddr, (ulong blocks, ulong owner, uint refCount)) in extents)
        {
            byte[] key = FsKeyComparer.HeaderKey(paddr, ApfsConstants.FsTypeExtent);
            byte[] value = new byte[20];
            BinaryPrimitives.WriteUInt64LittleEndian(value, (ApfsConstants.PhysExtentKindNew << 60) | (blocks & 0x0FFFFFFFFFFFFFFFUL));
            BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), owner);
            BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(16), refCount);
            entries.Add((key, value));
        }

        return entries;
    }

    private BTreeBuildResult BuildFixedTree(
        List<(byte[] Key, byte[] Value)> entries,
        ulong newXid,
        int fixedKeySize,
        int fixedValueSize,
        bool physical,
        ApfsKeyComparer comparer)
    {
        ApfsBTreeBuilder builder = new(
            _blockSize,
            newXid,
            ApfsConstants.ObjectTypeFsTree,
            fixedKv: true,
            physical: physical,
            fixedKeySize: fixedKeySize,
            fixedValueSize: fixedValueSize,
            allocateBlock: _allocator.Allocate,
            writeBlock: (p, data) => WriteNewMetadataBlock(p, data),
            allocateOid: null);
        return builder.Build(entries, comparer);
    }

    private byte[] BuildOmapValue(ulong paddr)
    {
        byte[] value = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(value, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(4), _blockSize);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), paddr);
        return value;
    }

    private ulong BuildOmapPhysObject(ulong treeRootPaddr, ulong newXid, bool physicalTree)
    {
        ulong omapPaddr = _allocator.Allocate();
        byte[] block = new byte[_blockSize];
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(8), treeRootPaddr);
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(16), newXid);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(24), ApfsConstants.ObjectTypeOmap | 0x40000000u);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(28), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(32), 0); // flags
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(36), 0); // snapshot_count
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(40), 0x40000002u); // tree_type
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(48), treeRootPaddr);
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(56), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(64), 0);
        Fletcher64.Write(block);
        WriteNewMetadataBlock(omapPaddr, block);
        return omapPaddr;
    }

    private void PatchSuperblockCounts(
        byte[] apsb,
        ulong newXid,
        ulong newVolumeOmapPaddr,
        ulong newRootTreeOid,
        ulong newExtentRefRootPaddr)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(128), newVolumeOmapPaddr);
        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(136), newRootTreeOid);
        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(144), newExtentRefRootPaddr);
        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(176), _nextOid);

        ulong files = 0;
        ulong dirs = 0;
        ulong symlinks = 0;
        ulong other = 0;
        ulong allocatedBlocks = 0;
        foreach (Node node in _nodes.Values)
        {
            if (node.Deleted)
            {
                continue;
            }

            if (node.IsDirectory)
            {
                dirs++;
            }
            else if (node.IsRegularFile)
            {
                files++;
            }
            else if (node.IsSymlink)
            {
                symlinks++;
            }
            else
            {
                other++;
            }

            if (node.IsRegularFile)
            {
                allocatedBlocks += node.AllocatedSize / _blockSize;
            }
        }

        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(184), files);
        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(192), dirs);
        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(200), symlinks);
        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(208), other);
        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(224), allocatedBlocks);
        BinaryPrimitives.WriteUInt64LittleEndian(apsb.AsSpan(256), ApfsRecordCodec.NowNs());
    }

    private byte[] BuildCheckpointMapBlock(ulong targetPaddr, ulong newXid)
    {
        byte[] block = new byte[_blockSize];
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(16), newXid);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(24), ApfsConstants.ObjectTypeCheckpointMap | 0x40000000u);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(28), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(32), 1); // flags: last
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(36), 1); // count
        int offset = 40;
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(offset + 0), 0x40000001u); // mapping type
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(offset + 4), 1);           // subtype
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(offset + 8), _blockSize);
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(offset + 12), 0);          // fs_oid
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(offset + 20), 1);          // oid
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(offset + 28), targetPaddr);// paddr
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(offset + 36), 0);          // padding
        Fletcher64.Write(block);
        return block;
    }

    private void WriteNewMetadataBlock(ulong paddr, byte[] data)
    {
        if (paddr >= _blockCount)
        {
            throw new ApfsTransactionException($"元数据块号越界：{paddr}");
        }

        _device.Write((long)paddr * _blockSize, data);
        _container.Cache.Invalidate((long)paddr);
    }

    private void OverwriteExistingBlock(ulong paddr, byte[] data, UndoJournal journal)
    {
        byte[] original = _container.ReadBlockCopy(paddr);
        journal.BackupBlock(paddr, original);
        _device.Write((long)paddr * _blockSize, data);
        _container.Cache.Invalidate((long)paddr);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // 卸载/关闭时若有未提交修改，尝试提交；失败则保留原检查点（数据块为孤立块，不影响一致性）。
        try
        {
            if (_dirty)
            {
                Sync();
            }
        }
        catch
        {
            // 由调用方通过 Sync 显式捕获错误；Dispose 不抛出以免掩盖原始异常。
        }
    }
}
