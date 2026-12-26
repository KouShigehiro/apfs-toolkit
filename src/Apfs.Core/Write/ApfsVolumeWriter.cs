using System.Security.Cryptography;
using Apfs.Core.Safety;

namespace Apfs.Core.Write;

/// <summary>写入结果。</summary>
public sealed class WriteResult
{
    public required long BytesWritten { get; init; }
    public required int BlocksWritten { get; init; }
    public required bool Verified { get; init; }
    public required string Sha256 { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
}

/// <summary>
/// 文件级读写操作。
///
/// 写入能力边界（有意为之的设计约束）：
/// - 只支持**等长覆盖写**：不改变 inode 的 size，因此不需要修改任何 B 树元数据；
/// - 写入前检查 extent 是否被克隆/快照共享（引用计数 &gt; 1 一律拒绝）；
/// - 稀疏空洞不分配新块：若源数据在空洞处非零，直接拒绝并提示改用导出重建；
/// - 写入后强制 sha256 回读比对，不一致即回滚。
///
/// 为什么不做「新建/删除/改名」：这些操作必须修改 fs-tree、omap、spaceman 与检查点，
/// 属于多对象原子事务。在缺少 Apple 私有文档校验的条件下实现它，风险与收益不成比例。
/// 本工具因此把写能力限定在可证明安全的子集，并在界面上明确提示。
/// </summary>
public static class ApfsVolumeWriter
{
    /// <summary>判断文件是否满足原位覆盖写的前置条件。</summary>
    public static bool CanOverwrite(ApfsVolume volume, ulong fileId, out string reason)
    {
        try
        {
            InodeRecord inode = volume.GetInode(fileId);
            if (!inode.IsRegularFile)
            {
                reason = "目标不是普通文件";
                return false;
            }

            if (inode.IsSymlink)
            {
                reason = "符号链接不支持写入";
                return false;
            }

            if (volume.IsCompressed(fileId))
            {
                reason = "该文件使用 decmpfs 透明压缩，原位覆盖会破坏压缩流";
                return false;
            }

            IReadOnlyList<FileExtent> extents = volume.GetExtents(fileId);
            if (extents.Count == 0)
            {
                reason = "文件没有可写的数据块（空文件或全部为空洞）";
                return false;
            }

            foreach (FileExtent extent in extents)
            {
                if (extent.IsEncrypted)
                {
                    reason = "文件数据块已加密，无法原位写入";
                    return false;
                }
            }

            reason = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is ApfsCorruptionException or NotSupportedException or IOException)
        {
            reason = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 等长覆盖写。成功返回前会完成回读校验，但**不会**提交事务 —— 由调用方决定提交时机。
    /// </summary>
    public static WriteResult OverwriteFile(
        ApfsVolume volume,
        ulong fileId,
        Stream source,
        WriteSession session,
        IProgress<double>? progress,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(session);

        if (session.Volume.VolumeOid != volume.VolumeOid)
        {
            throw new WriteGuardException("写会话与目标卷不匹配");
        }

        if (!source.CanSeek)
        {
            throw new NotSupportedException("源数据流必须支持定位（CanSeek），否则无法做空洞预检与长度校验");
        }

        InodeRecord inode = volume.GetInode(fileId);
        if (!inode.IsRegularFile)
        {
            throw new NotSupportedException($"inode {fileId} 不是普通文件");
        }

        if (volume.IsCompressed(fileId))
        {
            throw new NotSupportedException("该文件使用 decmpfs 透明压缩，本版本不支持原位覆盖");
        }

        long fileSize = (long)Math.Min(inode.Size, long.MaxValue);
        if (source.Length != fileSize)
        {
            throw new NotSupportedException(
                $"当前仅支持等长覆盖写：目标文件 {fileSize} 字节，源数据 {source.Length} 字节。" +
                "改变长度需要修改 B 树元数据，本版本不支持");
        }

        int blockSize = (int)session.Container.BlockSize;
        IReadOnlyList<FileExtent> extents = volume.GetExtents(fileId);
        List<Segment> segments = BuildSegments(extents, fileSize);
        List<string> warnings = new();

        session.Log.Info("Write", "开始等长覆盖写", new
        {
            inode = fileId,
            size = fileSize,
            extents = extents.Count,
            segments = segments.Count,
            journal = session.JournalPath,
        });

        // 步骤 1：共享块检查（克隆/快照）。
        IReadOnlySet<ulong> shared = volume.GetSharedBlocks();
        foreach (Segment segment in segments)
        {
            if (segment.IsHole)
            {
                continue;
            }

            ulong blocks = (ulong)((segment.Length + blockSize - 1) / blockSize);
            for (ulong i = 0; i < blocks; i++)
            {
                ulong paddr = segment.PhysicalBlock + i;
                if (shared.Contains(paddr))
                {
                    throw new WriteGuardException(
                        $"块 {paddr} 的引用计数大于 1（被克隆文件或快照共享），原位写入会破坏其它文件，已拒绝");
                }
            }
        }

        // 步骤 2：空洞预检。空洞无法分配新块，因此源数据必须为全零。
        foreach (Segment segment in segments)
        {
            if (!segment.IsHole)
            {
                continue;
            }

            if (!IsSourceRangeZero(source, segment.LogicalOffset, segment.Length))
            {
                throw new NotSupportedException(
                    $"文件在逻辑偏移 {segment.LogicalOffset} 处存在 {segment.Length} 字节稀疏空洞，" +
                    "但源数据非零。写入空洞需要分配新块并修改元数据，请改用「导出后重建卷」流程");
            }
        }

        // 步骤 3：逐块写入（每块都经过撤销日志）。
        long totalWritten = 0;
        long blocksWritten = 0;
        using IncrementalHash sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[blockSize];

        foreach (Segment segment in segments)
        {
            token.ThrowIfCancellationRequested();

            long remaining = segment.Length;
            long position = segment.LogicalOffset;

            foreach (CrcChunk chunk in EnumerateChunks(position, remaining, blockSize))
            {
                token.ThrowIfCancellationRequested();

                if (segment.IsHole)
                {
                    // 已确认全零，无需写盘，只需把数据计入哈希以保持与回读校验一致。
                    FillAndHash(source, sourceHash, buffer, chunk, zeroFill: true);
                    continue;
                }

                FillAndHash(source, sourceHash, buffer, chunk, zeroFill: false);

                // 部分块（文件尾部）必须保留块内原有字节，避免改动 EOF 之后的残留数据。
                if (chunk.Length < blockSize)
                {
                    byte[] existing = session.Container.ReadBlockCopy(segment.PhysicalBlock + (ulong)(chunk.OffsetInSegment / blockSize));
                    Buffer.BlockCopy(existing, 0, buffer, chunk.Length, blockSize - chunk.Length);
                }

                ulong paddr = segment.PhysicalBlock + (ulong)(chunk.OffsetInSegment / blockSize);
                session.WriteBlock(paddr, buffer, $"覆盖 inode {fileId} 数据块");

                totalWritten += chunk.Length;
                blocksWritten++;

                progress?.Report(fileSize == 0 ? 1.0 : (double)chunk.OffsetInLogical / fileSize);
            }
        }

        byte[] expectedHash = sourceHash.GetHashAndReset();

        // 步骤 4：flush + 回读校验。
        session.Flush();

        using ApfsFileStream stream = volume.OpenFile(fileId);
        using IncrementalHash actualHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] verifyBuffer = new byte[1024 * 1024];
        long verifiedBytes = 0;

        while (verifiedBytes < fileSize)
        {
            int read = stream.Read(verifyBuffer, 0, (int)Math.Min(verifyBuffer.Length, fileSize - verifiedBytes));
            if (read <= 0)
            {
                break;
            }

            actualHash.AppendData(verifyBuffer, 0, read);
            verifiedBytes += read;
        }

        byte[] actual = actualHash.GetHashAndReset();
        bool verified = CryptographicOperations.FixedTimeEquals(expectedHash, actual);

        if (!verified)
        {
            session.Log.Error("Write", "回读校验失败，将回滚", new { inode = fileId, verifiedBytes });
            throw new WriteGuardException(
                "回读校验失败：写入内容与源数据不一致，已中止并回滚（撤销日志：" + session.JournalPath + "）");
        }

        string hashText = Convert.ToHexString(expectedHash);
        session.Log.Info("Write", "等长覆盖写完成并通过回读校验", new
        {
            inode = fileId,
            bytes = totalWritten,
            blocks = blocksWritten,
            sha256 = hashText,
        });

        return new WriteResult
        {
            BytesWritten = totalWritten,
            BlocksWritten = (int)blocksWritten,
            Verified = true,
            Sha256 = hashText,
            Warnings = warnings,
        };
    }

    /// <summary>导出文件到本地路径。</summary>
    public static long ExportFile(
        ApfsVolume volume,
        ulong fileId,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(volume);

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new ArgumentException("目标路径为空", nameof(destinationPath));
        }

        InodeRecord inode = volume.GetInode(fileId);
        if (!inode.IsRegularFile)
        {
            throw new NotSupportedException($"inode {fileId} 不是普通文件，无法导出为文件");
        }

        if (volume.IsCompressed(fileId))
        {
            throw new NotSupportedException(
                "该文件使用 decmpfs 透明压缩，当前版本不支持解压导出（可用 macOS 端解压后拷贝）");
        }

        string? directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using ApfsFileStream stream = volume.OpenFile(fileId);
        using FileStream output = new(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);

        long length = stream.Length;
        byte[] buffer = new byte[1024 * 1024];
        long total = 0;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            output.Write(buffer, 0, read);
            total += read;
            progress?.Report(length == 0 ? 1.0 : (double)total / length);
        }

        output.Flush(flushToDisk: true);
        return total;
    }

    private static List<Segment> BuildSegments(IReadOnlyList<FileExtent> extents, long fileSize)
    {
        List<Segment> segments = new();
        long cursor = 0;

        foreach (FileExtent extent in extents)
        {
            long start = (long)extent.LogicalOffset;
            if (start < 0)
            {
                continue;
            }

            if (start > cursor)
            {
                segments.Add(new Segment { LogicalOffset = cursor, Length = start - cursor, IsHole = true });
            }

            long length = (long)extent.Length;
            if (start + length > fileSize)
            {
                length = fileSize - start;
            }

            if (length <= 0)
            {
                cursor = Math.Max(cursor, start + (long)extent.Length);
                continue;
            }

            segments.Add(new Segment
            {
                LogicalOffset = start,
                Length = length,
                PhysicalBlock = extent.PhysicalBlock,
                IsHole = extent.IsHole,
            });

            cursor = Math.Max(cursor, start + length);
        }

        if (cursor < fileSize)
        {
            segments.Add(new Segment { LogicalOffset = cursor, Length = fileSize - cursor, IsHole = true });
        }

        return segments;
    }

    private static bool IsSourceRangeZero(Stream source, long offset, long length)
    {
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        source.Position = offset;

        while (remaining > 0)
        {
            int want = (int)Math.Min(buffer.Length, remaining);
            int read = source.Read(buffer, 0, want);
            if (read <= 0)
            {
                break;
            }

            if (buffer.AsSpan(0, read).IndexOfAnyExcept((byte)0) >= 0)
            {
                source.Position = offset;
                return false;
            }

            remaining -= read;
        }

        source.Position = offset;
        return remaining == 0;
    }

    private readonly record struct CrcChunk(
        long OffsetInSegment,
        long OffsetInLogical,
        int Length);

    private static IEnumerable<CrcChunk> EnumerateChunks(long start, long length, int blockSize)
    {
        long done = 0;
        while (done < length)
        {
            int chunk = (int)Math.Min(blockSize, length - done);
            yield return new CrcChunk(done, start + done, chunk);
            done += chunk;
        }
    }

    private static void FillAndHash(
        Stream source,
        IncrementalHash hash,
        byte[] buffer,
        CrcChunk chunk,
        bool zeroFill)
    {
        if (zeroFill)
        {
            buffer.AsSpan(0, chunk.Length).Clear();
            hash.AppendData(buffer, 0, chunk.Length);
            return;
        }

        source.Position = chunk.OffsetInLogical;
        int totalRead = 0;
        while (totalRead < chunk.Length)
        {
            int read = source.Read(buffer, totalRead, chunk.Length - totalRead);
            if (read <= 0)
            {
                throw new EndOfStreamException(
                    $"读取源数据失败：期望 {chunk.Length} 字节，偏移 {chunk.OffsetInLogical} 处仅读到 {totalRead}");
            }

            totalRead += read;
        }

        hash.AppendData(buffer, 0, chunk.Length);
    }

    private sealed class Segment
    {
        public long LogicalOffset { get; init; }
        public long Length { get; init; }
        public ulong PhysicalBlock { get; init; }
        public bool IsHole { get; init; }
    }
}
