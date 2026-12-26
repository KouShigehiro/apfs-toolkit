using System.IO;

namespace Apfs.Core.Write;

/// <summary>
/// 只读 APFS 卷适配器：用于只读挂载实时卷，以及挂载快照只读视图。
/// 所有修改操作都会抛出 <see cref="ApfsPermissionException"/>，不会触碰磁盘。
/// </summary>
public sealed class ApfsReadOnlyVolume : IApfsFileSystem
{
    private readonly ApfsContainer _container;
    private readonly ApfsVolume _volume;
    private readonly ulong _rootId;
    private readonly StringComparer _nameComparer;
    private readonly List<SnapshotInfo> _snapshots = new();

    public ApfsReadOnlyVolume(ApfsContainer container, ApfsVolume volume)
    {
        _container = container;
        _volume = volume;
        _rootId = ApfsConstants.RootDirInode;
        _nameComparer = volume.Superblock.IsCaseInsensitive
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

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

    public string Label => _volume.IsSnapshotView
        ? $"{_volume.Name} @ {_volume.SnapshotName}"
        : _volume.Name;

    public string VolumeId => _volume.Superblock.VolumeUuid.ToString("D");

    public bool IsReadOnly => true;

    public bool CaseInsensitive => _volume.Superblock.IsCaseInsensitive;

    public long TotalBytes => checked((long)_container.BlockCount * _container.BlockSize);

    public long FreeBytes
    {
        get
        {
            try
            {
                ApfsBlockAllocator allocator = ApfsReachability.Build(_container);
                return checked((long)allocator.FreeCount * _container.BlockSize);
            }
            catch
            {
                return 0;
            }
        }
    }

    public IReadOnlyList<SnapshotInfo> Snapshots => _snapshots;

    private static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/" || path == "\\")
        {
            return "/";
        }

        string[] parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "/" + string.Join('/', parts);
    }

    private InodeRecord? TryResolve(string path)
    {
        string normalized = Normalize(path);
        if (normalized == "/")
        {
            return _volume.TryGetInode(_rootId);
        }

        // 复用卷自带解析（它按目录项大小写不敏感查找）；快照视图同样可用。
        return _volume.ResolvePath(normalized);
    }

    private InodeRecord Require(string path)
    {
        InodeRecord? inode = TryResolve(path);
        if (inode is null)
        {
            throw new FileNotFoundException($"路径不存在：{Normalize(path)}");
        }

        return inode;
    }

    public bool Exists(string path) => TryResolve(path) is not null;

    public FsNodeInfo GetInfo(string path)
    {
        InodeRecord inode = Require(path);
        string name = inode.Name ?? Path.GetFileName(Normalize(path));
        if (string.IsNullOrEmpty(name) || Normalize(path) == "/")
        {
            name = inode.Name ?? "root";
        }

        bool isDir = inode.IsDirectory;
        bool isLink = inode.IsSymlink;
        bool readOnly = isDir || (inode.Mode & 0x80) == 0;

        return new FsNodeInfo
        {
            Name = name,
            IsDirectory = isDir,
            IsSymlink = isLink,
            IsHidden = false,
            Length = isDir ? 0 : (long)Math.Min(inode.Size, long.MaxValue),
            CreationTime = ApfsVolume.ToDateTime(inode.CreateTime),
            LastWriteTime = ApfsVolume.ToDateTime(inode.ModTime),
            LastAccessTime = ApfsVolume.ToDateTime(inode.AccessTime),
            Attributes = (isDir ? FileAttributes.Directory : 0) |
                         (isLink ? FileAttributes.ReparsePoint : 0) |
                         (readOnly ? FileAttributes.ReadOnly : 0),
            Inode = inode.InodeId,
        };
    }

    public IReadOnlyList<FsNodeInfo> ListDirectory(string path)
    {
        InodeRecord dir = Require(path);
        if (!dir.IsDirectory)
        {
            throw new ApfsNotDirectoryException(Normalize(path));
        }

        List<FsNodeInfo> result = new();
        foreach (FsItem item in _volume.ListItems(dir.InodeId))
        {
            bool writableByOwner = item.Mode.Length >= 3 && item.Mode[2] == 'w';
            result.Add(new FsNodeInfo
            {
                Name = item.Name,
                IsDirectory = item.IsDirectory,
                IsSymlink = item.IsSymlink,
                IsHidden = item.IsHidden,
                Length = item.IsDirectory ? 0 : (long)Math.Min(item.Size, long.MaxValue),
                CreationTime = item.ModifiedTime,
                LastWriteTime = item.ModifiedTime,
                LastAccessTime = item.ModifiedTime,
                Attributes = (item.IsDirectory ? FileAttributes.Directory : 0) |
                             (item.IsSymlink ? FileAttributes.ReparsePoint : 0) |
                             (item.IsHidden ? FileAttributes.Hidden : 0) |
                             ((item.IsDirectory || !writableByOwner) ? FileAttributes.ReadOnly : 0),
                Inode = item.Inode,
            });
        }

        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    public int ReadFile(string path, Span<byte> buffer, long offset)
    {
        InodeRecord inode = Require(path);
        if (inode.IsDirectory)
        {
            throw new ApfsIsDirectoryException(Normalize(path));
        }

        if (IsCompressed(inode.InodeId))
        {
            throw new ApfsUnsupportedFeatureException(
                $"「{Normalize(path)}」使用了 APFS 透明压缩（com.apple.decmpfs），当前版本不支持解压读取");
        }

        if (buffer.Length == 0)
        {
            return 0;
        }

        long size = (long)Math.Min(inode.Size, long.MaxValue);
        if (offset < 0 || offset >= size)
        {
            return 0;
        }

        using ApfsFileStream stream = _volume.OpenFile(inode.InodeId);
        stream.Seek(offset, SeekOrigin.Begin);
        int want = (int)Math.Min(buffer.Length, size - offset);
        int total = 0;
        while (total < want)
        {
            int read = stream.Read(buffer.Slice(total, want - total));
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private bool IsCompressed(ulong inodeId)
    {
        try
        {
            return _volume.ListXattrs(inodeId).Any(x => x.Name == "com.apple.decmpfs");
        }
        catch
        {
            return false;
        }
    }

    private static ApfsPermissionException ReadOnlyError() =>
        new("当前卷以只读模式挂载（或为快照视图），不支持新建、删除、修改等写操作");

    public void WriteFile(string path, ReadOnlySpan<byte> data, long offset, bool writeToEnd) => throw ReadOnlyError();

    public void SetFileLength(string path, long length) => throw ReadOnlyError();

    public void CreateFile(string path) => throw ReadOnlyError();

    public void CreateDirectory(string path) => throw ReadOnlyError();

    public void DeleteFile(string path) => throw ReadOnlyError();

    public void DeleteDirectory(string path) => throw ReadOnlyError();

    public void Move(string sourcePath, string destinationPath, bool replace) => throw ReadOnlyError();

    public void CopyFile(string sourcePath, string destinationPath, bool replace) => throw ReadOnlyError();

    public void SetTimes(string path, DateTime? creationTime, DateTime? accessTime, DateTime? writeTime) => throw ReadOnlyError();

    public void SetAttributes(string path, FileAttributes attributes) => throw ReadOnlyError();

    public void Flush()
    {
    }

    public void Sync()
    {
    }

    public void Dispose()
    {
    }
}
