namespace Apfs.Core.IO;

/// <summary>
/// 子区域块设备视图：把底层设备的 [BaseOffset, BaseOffset + Length) 区间
/// 映射为一个独立的逻辑块设备，偏移 0 即分区起始。
///
/// 为什么需要它：现代 Windows（10 1703 起）不再向用户态暴露
/// \\.\HarddiskN\PartitionM 分区设备对象，访问 APFS 分区只能打开整盘
/// \\.\PhysicalDriveN 后按分区偏移重定向读取。这正是本包装器的用途——
/// 上层 ApfsContainer 无需感知分区表，看到的仍是一个"从 0 开始"的干净设备。
/// </summary>
public sealed class SubrangeDevice : IBlockDevice
{
    private readonly IBlockDevice _inner;
    private readonly long _baseOffset;
    private readonly long _length;
    private readonly bool _allowWrite;
    private readonly bool _ownsInner;

    public SubrangeDevice(IBlockDevice inner, long baseOffset, long length, bool allowWrite = false, bool ownsInner = false)
    {
        ArgumentNullException.ThrowIfNull(inner);

        if (baseOffset < 0 || length <= 0 || baseOffset + length > inner.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(length),
                $"子区域 [{baseOffset}, {baseOffset + length}) 超出底层设备长度 {inner.Length}");
        }

        if (allowWrite && inner.IsReadOnly)
        {
            throw new UnauthorizedAccessException("底层设备为只读，无法创建可写子区域视图");
        }

        _inner = inner;
        _baseOffset = baseOffset;
        _length = length;
        _allowWrite = allowWrite;
        _ownsInner = ownsInner;
    }

    public long Length => _length;

    public int SectorSize => _inner.SectorSize;

    public string DisplayName => $"{_inner.DisplayName} [分区视图 @{_baseOffset}]";

    public string DevicePath => _inner.DevicePath;

    /// <summary>可写性 = 底层可写 且 显式允许写。默认 false，防止误写分区外区域。</summary>
    public bool IsReadOnly => _inner.IsReadOnly || !_allowWrite;

    public bool IsRemovable => _inner.IsRemovable;

    public void Read(long offset, Span<byte> buffer)
    {
        ValidateRange(offset, buffer.Length);
        _inner.Read(_baseOffset + offset, buffer);
    }

    public void Write(long offset, ReadOnlySpan<byte> buffer)
    {
        if (IsReadOnly)
        {
            throw new UnauthorizedAccessException("分区视图以只读方式创建，禁止写入");
        }

        ValidateRange(offset, buffer.Length);
        _inner.Write(_baseOffset + offset, buffer);
    }

    public void Flush() => _inner.Flush();

    public void Eject() => _inner.Eject();

    private void ValidateRange(long offset, int length)
    {
        if (offset < 0 || offset + length > _length)
        {
            throw new BlockDeviceException(
                $"分区视图访问越界：请求 [{offset}, {offset + length})，视图长度 {_length}");
        }
    }

    public void Dispose()
    {
        // 仅在声明持有底层所有权时释放；否则由调用方管理底层句柄。
        if (_ownsInner)
        {
            _inner.Dispose();
        }
    }
}
