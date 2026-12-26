namespace Apfs.Core;

/// <summary>
/// 基于 extent 映射的只读文件流。
///
/// 支持稀疏文件：extent 之间的空洞与 phys_block=0 的 extent 一律补零，
/// 不产生任何磁盘读取。这样即使文件逻辑大小远大于实际占用，读取也不会变慢或越界。
/// </summary>
public sealed class ApfsFileStream : Stream
{
    private readonly ApfsContainer _container;
    private readonly ApfsVolume _volume;
    private readonly InodeRecord _inode;
    private readonly IReadOnlyList<FileExtent> _extents;
    private readonly long _length;
    private long _position;

    internal ApfsFileStream(
        ApfsContainer container,
        ApfsVolume volume,
        InodeRecord inode,
        IReadOnlyList<FileExtent> extents)
    {
        _container = container;
        _volume = volume;
        _inode = inode;
        _extents = extents;

        ulong declared = inode.Size;
        long maxReadable = (long)Math.Min(declared, long.MaxValue);

        // 防御：如果元数据声明的长度超过容器可容纳的上限，按容器上限截断，
        // 否则一次 Read 请求可能触发巨大的零填充。
        long containerLimit = _container.ContainerBytes;
        _length = Math.Min(maxReadable, containerLimit);
    }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_position >= _length || buffer.Length == 0)
        {
            return 0;
        }

        int want = (int)Math.Min(buffer.Length, _length - _position);
        int done = 0;

        while (done < want)
        {
            long logical = _position + done;

            if (!TryFindExtent(logical, out FileExtent extent))
            {
                // 空洞：补零直到下一个 extent 起点。
                long holeEnd = NextExtentStart(logical);
                int chunk = (int)Math.Min(want - done, holeEnd - logical);
                buffer.Slice(done, chunk).Clear();
                done += chunk;
                continue;
            }

            long intra = logical - (long)extent.LogicalOffset;
            long availableInExtent = (long)extent.Length - intra;
            int chunkSize = (int)Math.Min(want - done, availableInExtent);

            if (extent.IsHole)
            {
                buffer.Slice(done, chunkSize).Clear();
            }
            else
            {
                if (extent.IsEncrypted)
                {
                    throw new NotSupportedException(
                        $"文件 inode {_inode.InodeId} 的 extent 使用加密密钥（crypto_id={extent.CryptoId}），当前版本不支持解密读取");
                }

                long physical = (long)extent.PhysicalBlock * _container.BlockSize + intra;
                _container.Device.Read(physical, buffer.Slice(done, chunkSize));
            }

            done += chunkSize;
        }

        _position += done;
        return done;
    }

    /// <summary>从指定逻辑偏移读取，不改变当前位置（用于预览与导出）。</summary>
    public int ReadAt(long logicalOffset, Span<byte> buffer)
    {
        long saved = _position;
        try
        {
            _position = logicalOffset;
            return Read(buffer);
        }
        finally
        {
            _position = saved;
        }
    }

    /// <summary>
    /// 把逻辑偏移映射为物理地址与在该 extent 内的连续可写字节数。
    /// 写引擎用它判断「等长覆盖写」是否可以安全完成（不跨越 extent 边界）。
    /// </summary>
    public bool TryMapLogical(long logicalOffset, out long physicalAddress, out int contiguousBytes)
    {
        physicalAddress = 0;
        contiguousBytes = 0;

        if (logicalOffset < 0 || logicalOffset >= _length)
        {
            return false;
        }

        if (!TryFindExtent(logicalOffset, out FileExtent extent) || extent.IsHole || extent.IsEncrypted)
        {
            return false;
        }

        long intra = logicalOffset - (long)extent.LogicalOffset;
        long remaining = (long)extent.Length - intra;
        physicalAddress = (long)extent.PhysicalBlock * _container.BlockSize + intra;
        contiguousBytes = (int)Math.Min(remaining, int.MaxValue);
        return true;
    }

    /// <summary>导出范围为流。</summary>
    public void CopyTo(Stream destination, IProgress<long>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] buffer = new byte[1024 * 1024];
        long total = 0;
        Position = 0;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            destination.Write(buffer, 0, read);
            total += read;
            progress?.Report(total);
        }
    }

    /// <summary>文件是否可安全用于等长覆盖写（存在 extent 且无加密块）。</summary>
    public bool SupportsInPlaceWrite
    {
        get
        {
            if (_extents.Count == 0)
            {
                return false;
            }

            foreach (FileExtent extent in _extents)
            {
                if (extent.IsEncrypted)
                {
                    return false;
                }
            }

            return true;
        }
    }

    private bool TryFindExtent(long logicalOffset, out FileExtent extent)
    {
        int low = 0;
        int high = _extents.Count - 1;
        int found = -1;

        while (low <= high)
        {
            int mid = (low + high) / 2;
            if ((long)_extents[mid].LogicalOffset <= logicalOffset)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found < 0)
        {
            extent = default;
            return false;
        }

        FileExtent candidate = _extents[found];
        if (logicalOffset < (long)candidate.LogicalOffset + (long)candidate.Length)
        {
            extent = candidate;
            return true;
        }

        extent = default;
        return false;
    }

    private long NextExtentStart(long logicalOffset)
    {
        foreach (FileExtent extent in _extents)
        {
            if ((long)extent.LogicalOffset > logicalOffset)
            {
                return (long)extent.LogicalOffset;
            }
        }

        return _length;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (target < 0)
        {
            throw new IOException("尝试定位到文件起始之前");
        }

        _position = target;
        return _position;
    }

    public override void SetLength(long value) =>
        throw new NotSupportedException("APFS 卷当前以只读方式挂载，不支持修改文件长度");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("APFS 卷当前以只读方式挂载，请通过写事务接口提交修改");
}
