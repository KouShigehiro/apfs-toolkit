namespace Apfs.Core.IO;

/// <summary>
/// 块设备抽象。所有读写均以「字节偏移」为接口，由实现保证向下对齐到扇区。
/// 这样上层 APFS 解析代码不需要关心物理扇区大小（512/4096 都可能）。
/// </summary>
public interface IBlockDevice : IDisposable
{
    /// <summary>设备可访问的字节总长度。</summary>
    long Length { get; }

    /// <summary>物理扇区大小（字节）。用于读写对齐。</summary>
    int SectorSize { get; }

    /// <summary>面向用户的显示名称。</summary>
    string DisplayName { get; }

    /// <summary>设备路径（\\.\PhysicalDriveN 或镜像文件路径）。</summary>
    string DevicePath { get; }

    /// <summary>底层是否物理只读（驱动/介质层面）。</summary>
    bool IsReadOnly { get; }

    /// <summary>是否为移动/可热插拔介质。</summary>
    bool IsRemovable { get; }

    /// <summary>读取指定偏移的数据，必须填满 <paramref name="buffer"/>。</summary>
    void Read(long offset, Span<byte> buffer);

    /// <summary>写入数据到指定偏移。只读设备必须抛出 <see cref="UnauthorizedAccessException"/>。</summary>
    void Write(long offset, ReadOnlySpan<byte> buffer);

    /// <summary>强制刷新写缓存到物理介质。</summary>
    void Flush();

    /// <summary>安全弹出（仅移动介质有效）。</summary>
    void Eject();
}

/// <summary>块设备读取越界异常，用于把底层 IO 错误转成可读信息。</summary>
public sealed class BlockDeviceException : Exception
{
    public BlockDeviceException(string message) : base(message)
    {
    }

    public BlockDeviceException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// 带缓存的块读取器。APFS 的 B 树遍历会重复读取同一批内部节点，
/// 4096 字节块 × 128 条 LRU 足够覆盖绝大多数目录遍历场景。
/// </summary>
public sealed class BlockCache
{
    private readonly IBlockDevice _device;
    private readonly int _blockSize;
    private readonly int _capacity;
    private readonly Dictionary<long, LinkedListNode<(long Paddr, byte[] Data)>> _map = new();
    private readonly LinkedList<(long Paddr, byte[] Data)> _lru = new();
    private readonly object _gate = new();

    public BlockCache(IBlockDevice device, int blockSize, int capacity = 256)
    {
        if (blockSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockSize));
        }

        _device = device;
        _blockSize = blockSize;
        _capacity = Math.Max(8, capacity);
    }

    /// <summary>已缓存块命中次数（性能统计）。</summary>
    public long Hits { get; private set; }

    /// <summary>未命中次数。</summary>
    public long Misses { get; private set; }

    /// <summary>
    /// 是否在读取时校验每个块的 Fletcher64。仅在完整性校验期间开启，
    /// 常规浏览时关闭以避免每次读块多算一遍校验（4K 块约 0.3µs，量大时可观）。
    /// </summary>
    public bool VerifyChecksums { get; set; }

    /// <summary>校验失败回调（块号, 说明）。由完整性校验器收集问题。</summary>
    public Action<long, string>? ChecksumFailure { get; set; }

    /// <summary>已执行校验的块数量（仅在 <see cref="VerifyChecksums"/> 开启时累加）。</summary>
    public long VerifiedBlocks { get; private set; }

    /// <summary>重置命中/未命中/校验计数。开始新一轮完整性校验前调用。</summary>
    public void ResetCounters()
    {
        lock (_gate)
        {
            Hits = 0;
            Misses = 0;
            VerifiedBlocks = 0;
        }
    }

    /// <summary>
    /// 读取一个逻辑块。返回的数组是缓存内部副本，调用方**不得**修改。
    /// </summary>
    public ReadOnlySpan<byte> GetBlock(long paddr)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(paddr, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                Hits++;
                return node.Value.Data;
            }
        }

        byte[] buffer = new byte[_blockSize];
        try
        {
            _device.Read(paddr * _blockSize, buffer);
        }
        catch (Exception ex)
        {
            throw new BlockDeviceException($"读取块 {paddr} 失败（偏移 {paddr * (long)_blockSize}）", ex);
        }

        if (VerifyChecksums &&
            !Fletcher64.Verify(buffer, out ulong stored, out ulong computed, out string? warning))
        {
            ChecksumFailure?.Invoke(
                paddr,
                warning ?? $"校验失败：存储 0x{stored:X16}，计算 0x{computed:X16}");
            VerifiedBlocks++;
        }
        else if (VerifyChecksums)
        {
            VerifiedBlocks++;
        }

        lock (_gate)
        {
            Misses++;
            if (_map.TryGetValue(paddr, out var existing))
            {
                // 并发情况下别的线程已写入，复用已有副本保证一致性。
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return existing.Value.Data;
            }

            var node = _lru.AddFirst((paddr, buffer));
            _map[paddr] = node;

            while (_map.Count > _capacity)
            {
                var last = _lru.Last;
                if (last is null)
                {
                    break;
                }

                _lru.RemoveLast();
                _map.Remove(last.Value.Paddr);
            }

            return buffer;
        }
    }

    /// <summary>使指定块失效（写入后必须调用，避免读到脏数据）。</summary>
    public void Invalidate(long paddr)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(paddr, out var node))
            {
                _lru.Remove(node);
                _map.Remove(paddr);
            }
        }
    }

    /// <summary>清空全部缓存。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
    }
}
