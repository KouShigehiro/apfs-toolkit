using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using Apfs.Core;
using DokanNet;

namespace Apfs.Mount;

/// <summary>
/// Dokan 文件系统适配器：把 <see cref="IApfsFileSystem"/> 暴露为 Windows 盘符，
/// 文件资源管理器可像普通本地磁盘一样浏览、新建、删除、改名、复制、粘贴与写入。
/// </summary>
public sealed class ApfsDokanFileSystem : IDokanOperations
{
    // DokanNet 未暴露的 NTSTATUS 常量。
    private const uint StatusFileIsADirectory = 0xC00000BA;
    private const uint StatusNotSupported = 0xC00000BB;
    private const uint StatusFileCorruptError = 0xC0000102;

    private readonly IApfsFileSystem _fs;
    private readonly bool _readOnly;
    private readonly object _gate = new();

    private sealed class HandleContext
    {
        public string Path = "/";
        public bool IsDirectory;
        public bool Deleted;
    }

    public ApfsDokanFileSystem(IApfsFileSystem fs, bool readOnly)
    {
        _fs = fs;
        _readOnly = readOnly;
    }

    /// <summary>由挂载会话的后台定时器调用，把未提交事务刷入磁盘。</summary>
    public void CommitFromHost()
    {
        lock (_gate)
        {
            if (!_readOnly)
            {
                _fs.Sync();
            }
        }
    }

    private static string ToFsPath(string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName == "\\")
        {
            return "/";
        }

        string path = fileName.Replace('\\', '/');
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        while (path.Length > 1 && path.EndsWith('/'))
        {
            path = path[..^1];
        }

        return path;
    }

    private static string ToDokanPath(string fileName) => ToFsPath(fileName).Replace('/', '\\');

    private static NtStatus MapException(Exception ex)
    {
        return ex switch
        {
            ApfsPermissionException => NtStatus.AccessDenied,
            UnauthorizedAccessException => NtStatus.AccessDenied,
            FileNotFoundException => NtStatus.ObjectNameNotFound,
            DirectoryNotFoundException => NtStatus.ObjectPathNotFound,
            ApfsAlreadyExistsException => NtStatus.ObjectNameCollision,
            ApfsDirectoryNotEmptyException => NtStatus.DirectoryNotEmpty,
            ApfsNotDirectoryException => NtStatus.NotADirectory,
            ApfsIsDirectoryException => (NtStatus)StatusFileIsADirectory,
            ApfsUnsupportedFeatureException => (NtStatus)StatusNotSupported,
            ApfsCorruptionException => (NtStatus)StatusFileCorruptError,
            ApfsTransactionException => NtStatus.DiskFull,
            IOException io when io.Message.Contains("空间不足", StringComparison.Ordinal) => NtStatus.DiskFull,
            _ => NtStatus.InternalError,
        };
    }

    public NtStatus CreateFile(
        string fileName,
        DokanNet.FileAccess access,
        FileShare share,
        FileMode mode,
        FileOptions options,
        FileAttributes attributes,
        IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                string path = ToFsPath(fileName);
                bool directoryRequest = (attributes & FileAttributes.Directory) != 0 ||
                                        (Convert.ToInt32(options) & 0x02000000) != 0 ||
                                        info.IsDirectory;
                bool exists = _fs.Exists(path);

                if (mode == FileMode.CreateNew && exists)
                {
                    return NtStatus.ObjectNameCollision;
                }

                bool wantsCreate = mode is FileMode.CreateNew or FileMode.Create or FileMode.OpenOrCreate;
                bool openExistingOnly = mode == FileMode.Open;
                bool truncate = mode is FileMode.Create or FileMode.Truncate;

                if (directoryRequest)
                {
                    if (!exists)
                    {
                        if (openExistingOnly || mode == FileMode.Truncate)
                        {
                            return NtStatus.ObjectPathNotFound;
                        }

                        if (!wantsCreate)
                        {
                            return NtStatus.ObjectPathNotFound;
                        }

                        if (_readOnly)
                        {
                            return NtStatus.AccessDenied;
                        }

                        _fs.CreateDirectory(path);
                    }
                    else
                    {
                        FsNodeInfo existingInfo = _fs.GetInfo(path);
                        if (!existingInfo.IsDirectory)
                        {
                            return NtStatus.NotADirectory;
                        }
                    }

                    info.IsDirectory = true;
                    info.Context = new HandleContext
                    {
                        Path = path,
                        IsDirectory = true,
                        Deleted = false,
                    };
                    return NtStatus.Success;
                }

                if (!exists)
                {
                    if (!wantsCreate)
                    {
                        return NtStatus.ObjectPathNotFound;
                    }

                    if (_readOnly)
                    {
                        return NtStatus.AccessDenied;
                    }

                    _fs.CreateFile(path);
                }
                else
                {
                    FsNodeInfo existingInfo = _fs.GetInfo(path);
                    if (existingInfo.IsDirectory)
                    {
                        info.IsDirectory = true;
                        info.Context = new HandleContext
                        {
                            Path = path,
                            IsDirectory = true,
                            Deleted = false,
                        };
                        return NtStatus.Success;
                    }

                    if (_readOnly && ((access & DokanNet.FileAccess.WriteData) != 0 ||
                                      (access & DokanNet.FileAccess.AppendData) != 0 ||
                                      truncate || mode == FileMode.Append))
                    {
                        return NtStatus.AccessDenied;
                    }

                    if (truncate)
                    {
                        _fs.SetFileLength(path, 0);
                    }
                }

                info.IsDirectory = false;
                info.Context = new HandleContext
                {
                    Path = path,
                    IsDirectory = false,
                    Deleted = false,
                };
                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public void Cleanup(string fileName, IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                if (info.DeletePending && info.Context is HandleContext { Deleted: false } context)
                {
                    try
                    {
                        if (context.IsDirectory)
                        {
                            _fs.DeleteDirectory(context.Path);
                        }
                        else
                        {
                            _fs.DeleteFile(context.Path);
                        }

                        context.Deleted = true;
                    }
                    catch
                    {
                        // 删除失败不影响 Cleanup 返回。
                    }
                }

                _fs.Flush();
            }
            catch
            {
            }
        }
    }

    public void CloseFile(string fileName, IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                _fs.Flush();
            }
            catch
            {
            }
        }

        info.Context = null;
    }

    public NtStatus ReadFile(string fileName, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
    {
        bytesRead = 0;
        lock (_gate)
        {
            try
            {
                if (info.IsDirectory)
                {
                    return (NtStatus)StatusFileIsADirectory;
                }

                string path = ToFsPath(fileName);
                int read = _fs.ReadFile(path, buffer.AsSpan(), offset);
                bytesRead = read;
                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus WriteFile(string fileName, byte[] buffer, out int bytesWritten, long offset, IDokanFileInfo info)
    {
        bytesWritten = 0;
        lock (_gate)
        {
            try
            {
                if (_readOnly)
                {
                    return NtStatus.AccessDenied;
                }

                if (info.IsDirectory)
                {
                    return (NtStatus)StatusFileIsADirectory;
                }

                string path = ToFsPath(fileName);
                if (info.WriteToEndOfFile)
                {
                    offset = _fs.GetInfo(path).Length;
                }

                _fs.WriteFile(path, buffer.AsSpan(), offset, writeToEnd: false);
                bytesWritten = buffer.Length;
                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus FlushFileBuffers(string fileName, IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                _fs.Flush();
                if (!_readOnly)
                {
                    _fs.Sync();
                }

                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
    {
        fileInfo = default;
        lock (_gate)
        {
            try
            {
                string path = ToFsPath(fileName);
                FsNodeInfo node = _fs.GetInfo(path);
                fileInfo = new FileInformation
                {
                    FileName = fileName,
                    Attributes = node.Attributes,
                    CreationTime = node.CreationTime,
                    LastAccessTime = node.LastAccessTime,
                    LastWriteTime = node.LastWriteTime,
                    Length = node.Length,
                };
                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info)
    {
        files = new List<FileInformation>();
        lock (_gate)
        {
            try
            {
                string path = ToFsPath(fileName);
                DateTime now = DateTime.Now;
                files.Add(new FileInformation
                {
                    FileName = ".",
                    Attributes = FileAttributes.Directory,
                    CreationTime = now,
                    LastAccessTime = now,
                    LastWriteTime = now,
                });
                files.Add(new FileInformation
                {
                    FileName = "..",
                    Attributes = FileAttributes.Directory,
                    CreationTime = now,
                    LastAccessTime = now,
                    LastWriteTime = now,
                });

                foreach (FsNodeInfo child in _fs.ListDirectory(path))
                {
                    files.Add(new FileInformation
                    {
                        FileName = child.Name,
                        Attributes = child.Attributes,
                        CreationTime = child.CreationTime,
                        LastAccessTime = child.LastAccessTime,
                        LastWriteTime = child.LastWriteTime,
                        Length = child.Length,
                    });
                }

                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus FindFilesWithPattern(
        string fileName,
        string searchPattern,
        out IList<FileInformation> files,
        IDokanFileInfo info)
    {
        NtStatus status = FindFiles(fileName, out IList<FileInformation> all, info);
        if (status != NtStatus.Success)
        {
            files = new List<FileInformation>();
            return status;
        }

        List<FileInformation> filtered = new();
        foreach (FileInformation item in all)
        {
            if (item.FileName is "." or ".." || WildcardMatch(item.FileName, searchPattern))
            {
                filtered.Add(item);
            }
        }

        files = filtered;
        return NtStatus.Success;
    }

    public NtStatus SetFileAttributes(string fileName, FileAttributes attributes, IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                if (_readOnly)
                {
                    return NtStatus.AccessDenied;
                }

                _fs.SetAttributes(ToFsPath(fileName), attributes & ~FileAttributes.Directory);
                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus SetFileTime(
        string fileName,
        DateTime? creationTime,
        DateTime? lastAccessTime,
        DateTime? lastWriteTime,
        IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                if (_readOnly)
                {
                    return NtStatus.AccessDenied;
                }

                _fs.SetTimes(ToFsPath(fileName), creationTime, lastAccessTime, lastWriteTime);
                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus DeleteFile(string fileName, IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                if (_readOnly)
                {
                    return NtStatus.AccessDenied;
                }

                string path = ToFsPath(fileName);
                _fs.DeleteFile(path);
                if (info.Context is HandleContext context)
                {
                    context.Deleted = true;
                }

                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus DeleteDirectory(string fileName, IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                if (_readOnly)
                {
                    return NtStatus.AccessDenied;
                }

                string path = ToFsPath(fileName);
                _fs.DeleteDirectory(path);
                if (info.Context is HandleContext context)
                {
                    context.Deleted = true;
                }

                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus MoveFile(string oldName, string newName, bool replace, IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                if (_readOnly)
                {
                    return NtStatus.AccessDenied;
                }

                _fs.Move(ToFsPath(oldName), ToFsPath(newName), replace);
                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus SetEndOfFile(string fileName, long length, IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                if (_readOnly)
                {
                    return NtStatus.AccessDenied;
                }

                _fs.SetFileLength(ToFsPath(fileName), length);
                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus SetAllocationSize(string fileName, long length, IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                if (_readOnly)
                {
                    return NtStatus.AccessDenied;
                }

                string path = ToFsPath(fileName);
                long current = _fs.GetInfo(path).Length;
                if (length < current)
                {
                    _fs.SetFileLength(path, length);
                }

                // 扩容预分配不做实际占用（保持稀疏语义），写入时再分配物理块。
                return NtStatus.Success;
            }
            catch (Exception ex)
            {
                return MapException(ex);
            }
        }
    }

    public NtStatus LockFile(string fileName, long offset, long length, IDokanFileInfo info) => NtStatus.Success;

    public NtStatus UnlockFile(string fileName, long offset, long length, IDokanFileInfo info) => NtStatus.Success;

    public NtStatus GetDiskFreeSpace(
        out long freeBytesAvailable,
        out long totalNumberOfBytes,
        out long totalNumberOfFreeBytes,
        IDokanFileInfo info)
    {
        lock (_gate)
        {
            try
            {
                totalNumberOfBytes = _fs.TotalBytes;
                long free = Math.Max(0, _fs.FreeBytes);
                freeBytesAvailable = free;
                totalNumberOfFreeBytes = free;
                return NtStatus.Success;
            }
            catch
            {
                freeBytesAvailable = 0;
                totalNumberOfBytes = 0;
                totalNumberOfFreeBytes = 0;
                return NtStatus.InternalError;
            }
        }
    }

    public NtStatus GetVolumeInformation(
        out string volumeLabel,
        out FileSystemFeatures features,
        out string fileSystemName,
        out uint maximumComponentLength,
        IDokanFileInfo info)
    {
        volumeLabel = _fs.Label;
        if (string.IsNullOrWhiteSpace(volumeLabel))
        {
            volumeLabel = "APFS";
        }

        if (volumeLabel.Length > 32)
        {
            volumeLabel = volumeLabel[..32];
        }

        features = FileSystemFeatures.CasePreservedNames |
                   FileSystemFeatures.UnicodeOnDisk |
                   FileSystemFeatures.SupportsSparseFiles;
        if (_readOnly)
        {
            features |= FileSystemFeatures.ReadOnlyVolume;
        }

        if (!_fs.CaseInsensitive)
        {
            features |= FileSystemFeatures.CaseSensitiveSearch;
        }

        fileSystemName = "APFS";
        maximumComponentLength = 255;
        return NtStatus.Success;
    }

    public NtStatus GetFileSecurity(
        string fileName,
        out FileSystemSecurity security,
        AccessControlSections sections,
        IDokanFileInfo info)
    {
        security = null!;
        return NtStatus.NotImplemented;
    }

    public NtStatus SetFileSecurity(
        string fileName,
        FileSystemSecurity security,
        AccessControlSections sections,
        IDokanFileInfo info) => NtStatus.NotImplemented;

    public NtStatus Mounted(string mountPoint, IDokanFileInfo info) => NtStatus.Success;

    public NtStatus Unmounted(IDokanFileInfo info)
    {
        try
        {
            lock (_gate)
            {
                if (!_readOnly)
                {
                    _fs.Sync();
                }
            }
        }
        catch
        {
        }

        return NtStatus.Success;
    }

    public NtStatus FindStreams(string fileName, out IList<FileInformation> streams, IDokanFileInfo info)
    {
        streams = new List<FileInformation>();
        return NtStatus.Success;
    }

    private static bool WildcardMatch(string name, string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return true;
        }

        return WildcardMatchCore(name, 0, pattern, 0);
    }

    private static bool WildcardMatchCore(string name, int ni, string pattern, int pi)
    {
        while (pi < pattern.Length)
        {
            char pc = pattern[pi];
            if (pc == '*')
            {
                pi++;
                if (pi >= pattern.Length)
                {
                    return true;
                }

                for (int k = ni; k <= name.Length; k++)
                {
                    if (WildcardMatchCore(name, k, pattern, pi))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (ni >= name.Length)
            {
                return false;
            }

            if (pc != '?' && char.ToUpperInvariant(pc) != char.ToUpperInvariant(name[ni]))
            {
                return false;
            }

            pi++;
            ni++;
        }

        return ni == name.Length;
    }
}
