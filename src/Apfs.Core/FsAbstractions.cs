using System.IO;

namespace Apfs.Core;

/// <summary>挂载层使用的文件系统条目信息。</summary>
public sealed class FsNodeInfo
{
    public required string Name { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsSymlink { get; init; }
    public bool IsHidden { get; init; }
    public long Length { get; init; }
    public DateTime CreationTime { get; init; }
    public DateTime LastWriteTime { get; init; }
    public DateTime LastAccessTime { get; init; }
    public FileAttributes Attributes { get; init; }
    public ulong Inode { get; init; }
}

/// <summary>
/// 面向挂载层（Dokan/WinFsp）的只读或读写文件系统接口。
/// 所有路径以 '/' 开头、以 '/' 分隔；实现方负责大小写/归一化规则。
/// </summary>
public interface IApfsFileSystem : IDisposable
{
    string Label { get; }

    /// <summary>卷 UUID 的可读标识（用于挂载信息展示）。</summary>
    string VolumeId { get; }

    bool IsReadOnly { get; }

    bool CaseInsensitive { get; }

    long TotalBytes { get; }

    long FreeBytes { get; }

    /// <summary>快照名称列表（只读快照视图由挂载管理层另行挂载）。</summary>
    IReadOnlyList<SnapshotInfo> Snapshots { get; }

    bool Exists(string path);

    FsNodeInfo GetInfo(string path);

    IReadOnlyList<FsNodeInfo> ListDirectory(string path);

    int ReadFile(string path, Span<byte> buffer, long offset);

    void WriteFile(string path, ReadOnlySpan<byte> data, long offset, bool writeToEnd);

    void SetFileLength(string path, long length);

    void CreateFile(string path);

    void CreateDirectory(string path);

    void DeleteFile(string path);

    void DeleteDirectory(string path);

    void Move(string sourcePath, string destinationPath, bool replace);

    void CopyFile(string sourcePath, string destinationPath, bool replace);

    void SetTimes(string path, DateTime? creationTime, DateTime? accessTime, DateTime? writeTime);

    void SetAttributes(string path, FileAttributes attributes);

    /// <summary>把缓存/未提交修改刷入当前事务（不改变可读语义）。</summary>
    void Flush();

    /// <summary>提交事务并写入新的 APFS 检查点。</summary>
    void Sync();
}

/// <summary>快照的公开信息。</summary>
public sealed class SnapshotInfo
{
    public required string Name { get; init; }
    public ulong Xid { get; init; }
    public DateTime CreateTime { get; init; }
    public DateTime ModifyTime { get; init; }
}

/// <summary>不兼容的 APFS 特性（加密、Fusion、未知写布局等）。挂载层据此给出明确提示。</summary>
public sealed class ApfsUnsupportedFeatureException : NotSupportedException
{
    public ApfsUnsupportedFeatureException(string message) : base(message)
    {
    }

    public ApfsUnsupportedFeatureException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>卷处于锁定状态（加密卷等）。</summary>
public sealed class ApfsVolumeLockedException : UnauthorizedAccessException
{
    public ApfsVolumeLockedException(string message) : base(message)
    {
    }
}

/// <summary>权限/写保护不足。</summary>
public sealed class ApfsPermissionException : UnauthorizedAccessException
{
    public ApfsPermissionException(string message) : base(message)
    {
    }

    public ApfsPermissionException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>事务写入失败（写入/回读校验/提交失败）。</summary>
public sealed class ApfsTransactionException : IOException
{
    public ApfsTransactionException(string message) : base(message)
    {
    }

    public ApfsTransactionException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>目标已存在。</summary>
public sealed class ApfsAlreadyExistsException : IOException
{
    public ApfsAlreadyExistsException(string path) : base($"目标已存在：{path}")
    {
    }
}

/// <summary>目录非空，不能直接删除。</summary>
public sealed class ApfsDirectoryNotEmptyException : IOException
{
    public ApfsDirectoryNotEmptyException(string path) : base($"目录非空：{path}")
    {
    }
}

/// <summary>路径分量不是目录。</summary>
public sealed class ApfsNotDirectoryException : IOException
{
    public ApfsNotDirectoryException(string path) : base($"不是目录：{path}")
    {
    }
}

/// <summary>目标是目录而不是普通文件。</summary>
public sealed class ApfsIsDirectoryException : IOException
{
    public ApfsIsDirectoryException(string path) : base($"目标是目录：{path}")
    {
    }
}
