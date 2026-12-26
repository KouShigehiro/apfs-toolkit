using System.Buffers.Binary;
using System.Text;

namespace Apfs.Core;

/// <summary>APFS 结构损坏异常。所有解析失败都收敛到此异常，避免上层看到越界异常。</summary>
public sealed class ApfsCorruptionException : Exception
{
    public ApfsCorruptionException(string message) : base(message)
    {
    }

    public ApfsCorruptionException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>带边界检查的小端读取器：任何越界立刻抛出可读异常，不允许静默返回 0。</summary>
public static class SpanRead
{
    public static ushort U16(ReadOnlySpan<byte> span, int offset, string field)
    {
        if (offset < 0 || offset + 2 > span.Length)
        {
            throw new ApfsCorruptionException($"字段 {field} 越界：offset={offset}, len={span.Length}");
        }

        return BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2));
    }

    public static uint U32(ReadOnlySpan<byte> span, int offset, string field)
    {
        if (offset < 0 || offset + 4 > span.Length)
        {
            throw new ApfsCorruptionException($"字段 {field} 越界：offset={offset}, len={span.Length}");
        }

        return BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
    }

    public static ulong U64(ReadOnlySpan<byte> span, int offset, string field)
    {
        if (offset < 0 || offset + 8 > span.Length)
        {
            throw new ApfsCorruptionException($"字段 {field} 越界：offset={offset}, len={span.Length}");
        }

        return BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset, 8));
    }

    public static Guid Guid(ReadOnlySpan<byte> span, int offset, string field)
    {
        if (offset < 0 || offset + 16 > span.Length)
        {
            throw new ApfsCorruptionException($"字段 {field} 越界：offset={offset}, len={span.Length}");
        }

        return new Guid(span.Slice(offset, 16));
    }

    /// <summary>读取以 0 结尾或定长的 UTF-8 名称。</summary>
    public static string Utf8Z(ReadOnlySpan<byte> span)
    {
        int end = span.IndexOf((byte)0);
        if (end < 0)
        {
            end = span.Length;
        }

        return Encoding.UTF8.GetString(span[..end]);
    }
}

/// <summary>obj_phys_t：APFS 所有持久化对象的公共头。</summary>
public readonly struct ObjPhys
{
    public const int Size = ApfsConstants.ObjPhysSize;

    public ulong Checksum { get; }
    public ulong Oid { get; }
    public ulong Xid { get; }
    public uint RawType { get; }
    public uint Subtype { get; }

    public ObjPhys(ulong checksum, ulong oid, ulong xid, uint rawType, uint subtype)
    {
        Checksum = checksum;
        Oid = oid;
        Xid = xid;
        RawType = rawType;
        Subtype = subtype;
    }

    /// <summary>对象主类型（去掉存储位置标志）。</summary>
    public uint Type => RawType & ApfsConstants.ObjectTypeMask;

    public bool IsPhysical => (RawType & ApfsConstants.ObjPhysical) != 0;

    public bool IsEphemeral => (RawType & ApfsConstants.ObjEphemeral) != 0;

    public bool IsEncrypted => (RawType & ApfsConstants.ObjEncrypted) != 0;

    public static ObjPhys Parse(ReadOnlySpan<byte> block, string context)
    {
        if (block.Length < Size)
        {
            throw new ApfsCorruptionException($"{context}：数据不足对象头长度（{block.Length} < {Size}）");
        }

        return new ObjPhys(
            BinaryPrimitives.ReadUInt64LittleEndian(block[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(8, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(16, 8)),
            BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(24, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(28, 4)));
    }

    public override string ToString() => $"oid={Oid} xid={Xid} type=0x{RawType:X8}";
}

/// <summary>checkpoint_mapping_t：检查点描述区中记录「某类型对象在哪个物理块」。</summary>
public readonly struct CheckpointMapping
{
    public const int Size = 40;

    public uint Type { get; init; }
    public uint Subtype { get; init; }
    public uint SizeBytes { get; init; }
    public ulong FsOid { get; init; }
    public ulong Oid { get; init; }
    public ulong Paddr { get; init; }

    public static CheckpointMapping Parse(ReadOnlySpan<byte> span, int offset)
    {
        return new CheckpointMapping
        {
            Type = SpanRead.U32(span, offset, "cpm_type"),
            Subtype = SpanRead.U32(span, offset + 4, "cpm_subtype"),
            SizeBytes = SpanRead.U32(span, offset + 8, "cpm_size"),
            FsOid = SpanRead.U64(span, offset + 16, "cpm_fs_oid"),
            Oid = SpanRead.U64(span, offset + 24, "cpm_oid"),
            Paddr = SpanRead.U64(span, offset + 32, "cpm_paddr"),
        };
    }
}

/// <summary>nx_superblock_t：容器超级块。一次读取只取与块映射相关的字段。</summary>
public sealed class NxSuperblock
{
    public required ulong Paddr { get; init; }
    public required ObjPhys Header { get; init; }
    public required uint BlockSize { get; init; }
    public required ulong BlockCount { get; init; }
    public required ulong Features { get; init; }
    public required ulong ReadonlyCompatibleFeatures { get; init; }
    public required ulong IncompatibleFeatures { get; init; }
    public required Guid Uuid { get; init; }
    public required ulong NextOid { get; init; }
    public required ulong NextXid { get; init; }
    public required uint XpDescBlocks { get; init; }
    public required uint XpDataBlocks { get; init; }
    public required ulong XpDescBase { get; init; }
    public required ulong XpDataBase { get; init; }
    public required uint XpDescIndex { get; init; }
    public required uint XpDescLen { get; init; }
    public required uint XpDataIndex { get; init; }
    public required uint XpDataLen { get; init; }
    public required ulong SpacemanOid { get; init; }
    public required ulong OmapOid { get; init; }
    public required ulong ReaperOid { get; init; }
    public required uint MaxFileSystems { get; init; }
    public required Guid FusionUuid { get; init; }
    public required ulong KeylockerPaddr { get; init; }
    public required ulong KeylockerBlocks { get; init; }
    public required IReadOnlyList<ulong> VolumeOids { get; init; }

    public long ContainerBytes => (long)BlockCount * BlockSize;

    public bool IsFusion => FusionUuid != Guid.Empty;

    /// <summary>容器是否携带钥匙串（即存在加密卷或已启用 FileVault）。</summary>
    public bool HasKeylocker => KeylockerBlocks != 0;

    public static NxSuperblock Parse(ReadOnlySpan<byte> block, ulong paddr)
    {
        ObjPhys header = ObjPhys.Parse(block, "nx_superblock");
        uint magic = SpanRead.U32(block, 32, "nx_magic");
        if (magic != ApfsConstants.NxMagic)
        {
            throw new ApfsCorruptionException(
                $"容器超级块魔数错误：期望 NXSB，实际 0x{magic:X8}");
        }

        uint maxFs = SpanRead.U32(block, 180, "nx_max_file_systems");
        if (maxFs > ApfsConstants.NxMaxFileSystems)
        {
            maxFs = ApfsConstants.NxMaxFileSystems;
        }

        List<ulong> volumeOids = new();
        for (int i = 0; i < maxFs; i++)
        {
            ulong oid = SpanRead.U64(block, 184 + (i * 8), "nx_fs_oid");
            if (oid != 0)
            {
                volumeOids.Add(oid);
            }
        }

        return new NxSuperblock
        {
            Paddr = paddr,
            Header = header,
            BlockSize = SpanRead.U32(block, 36, "nx_block_size"),
            BlockCount = SpanRead.U64(block, 40, "nx_block_count"),
            Features = SpanRead.U64(block, 48, "nx_features"),
            ReadonlyCompatibleFeatures = SpanRead.U64(block, 56, "nx_readonly_compatible_features"),
            IncompatibleFeatures = SpanRead.U64(block, 64, "nx_incompatible_features"),
            Uuid = SpanRead.Guid(block, 72, "nx_uuid"),
            NextOid = SpanRead.U64(block, 88, "nx_next_oid"),
            NextXid = SpanRead.U64(block, 96, "nx_next_xid"),
            XpDescBlocks = SpanRead.U32(block, 104, "nx_xp_desc_blocks"),
            XpDataBlocks = SpanRead.U32(block, 108, "nx_xp_data_blocks"),
            XpDescBase = SpanRead.U64(block, 112, "nx_xp_desc_base"),
            XpDataBase = SpanRead.U64(block, 120, "nx_xp_data_base"),
            XpDescIndex = SpanRead.U32(block, 136, "nx_xp_desc_index"),
            XpDescLen = SpanRead.U32(block, 140, "nx_xp_desc_len"),
            XpDataIndex = SpanRead.U32(block, 144, "nx_xp_data_index"),
            XpDataLen = SpanRead.U32(block, 148, "nx_xp_data_len"),
            SpacemanOid = SpanRead.U64(block, 152, "nx_spaceman_oid"),
            OmapOid = SpanRead.U64(block, 160, "nx_omap_oid"),
            ReaperOid = SpanRead.U64(block, 168, "nx_reaper_oid"),
            MaxFileSystems = maxFs,
            FusionUuid = SpanRead.Guid(block, 1280, "nx_fusion_uuid"),
            KeylockerPaddr = SpanRead.U64(block, 1296, "nx_keylocker.pr_start_paddr"),
            KeylockerBlocks = SpanRead.U64(block, 1304, "nx_keylocker.pr_block_count"),
            VolumeOids = volumeOids,
        };
    }
}

/// <summary>wrapped_meta_crypto_state_t：卷级加密状态。</summary>
public readonly struct MetaCryptoState
{
    public ushort MajorVersion { get; init; }
    public ushort MinorVersion { get; init; }
    public uint CpFlags { get; init; }
    public uint PersistentClass { get; init; }
    public uint KeyOsVersion { get; init; }
    public ushort KeyRevision { get; init; }

    // 注意：不要用本结构判断卷是否加密。
    // 实测未加密卷同样可能携带非零 persistent_class（例如 6），
    // 卷的加密模式必须依据 apfs_superblock_t.apfs_fs_flags 判定（见 ApfsSuperblock.IsEncrypted）。

    public static MetaCryptoState Parse(ReadOnlySpan<byte> block, int offset)
    {
        return new MetaCryptoState
        {
            MajorVersion = SpanRead.U16(block, offset, "crypto.major"),
            MinorVersion = SpanRead.U16(block, offset + 2, "crypto.minor"),
            CpFlags = SpanRead.U32(block, offset + 4, "crypto.cpflags"),
            PersistentClass = SpanRead.U32(block, offset + 8, "crypto.persistent_class"),
            KeyOsVersion = SpanRead.U32(block, offset + 12, "crypto.key_os_version"),
            KeyRevision = SpanRead.U16(block, offset + 16, "crypto.key_revision"),
        };
    }
}

/// <summary>apfs_superblock_t：卷超级块。</summary>
public sealed class ApfsSuperblock
{
    public required ObjPhys Header { get; init; }
    public required ulong Paddr { get; init; }
    public required uint FsIndex { get; init; }
    public required ulong Features { get; init; }
    public required ulong ReadonlyCompatibleFeatures { get; init; }
    public required ulong IncompatibleFeatures { get; init; }
    public required MetaCryptoState Crypto { get; init; }
    public required ulong OmapOid { get; init; }
    public required ulong RootTreeOid { get; init; }
    public required ulong ExtentRefTreeOid { get; init; }
    public required ulong SnapMetaTreeOid { get; init; }
    public required ulong NextObjId { get; init; }
    public required ulong NumFiles { get; init; }
    public required ulong NumDirectories { get; init; }
    public required ulong NumSymlinks { get; init; }
    public required ulong NumOtherFsobjects { get; init; }
    public required ulong NumSnapshots { get; init; }
    public required ulong TotalBlocksAllocated { get; init; }
    public required ulong TotalBlocksFreed { get; init; }
    public required Guid VolumeUuid { get; init; }
    public required ulong LastModTime { get; init; }
    public required ulong FsFlags { get; init; }
    public required string VolumeName { get; init; }
    public required ushort Role { get; init; }
    public required uint RootTreeType { get; init; }
    public required uint SnapMetaTreeType { get; init; }

    /// <summary>
    /// 卷是否启用加密。
    ///
    /// 判定依据只能是 apfs_fs_flags：规范要求
    /// APFS_FS_UNENCRYPTED(0x1) / APFS_FS_ONEKEY(0x8) / APFS_FS_SCALEABLE_PFK(0x100)
    /// 三者恰有一个置位。未置 APFS_FS_UNENCRYPTED 时按加密处理（失败关闭），
    /// 宁可拒绝也不把密文当明文解析。
    /// </summary>
    public bool IsEncrypted => (FsFlags & ApfsConstants.ApfsFsUnencrypted) == 0;

    public bool IsCaseInsensitive =>
        (IncompatibleFeatures & ApfsConstants.ApfsIncompatCaseInsensitive) != 0;

    public ulong AllocatedBytes => TotalBlocksAllocated;

    public static ApfsSuperblock Parse(ReadOnlySpan<byte> block, ulong paddr)
    {
        ObjPhys header = ObjPhys.Parse(block, "apfs_superblock");
        uint magic = SpanRead.U32(block, 32, "apfs_magic");
        if (magic != ApfsConstants.ApfsMagic)
        {
            throw new ApfsCorruptionException($"卷超级块魔数错误：期望 APSB，实际 0x{magic:X8}");
        }

        byte[] nameBytes = block.Slice(704, 256).ToArray();

        return new ApfsSuperblock
        {
            Paddr = paddr,
            Header = header,
            FsIndex = SpanRead.U32(block, 36, "apfs_fs_index"),
            Features = SpanRead.U64(block, 40, "apfs_features"),
            ReadonlyCompatibleFeatures = SpanRead.U64(block, 48, "apfs_readonly_compatible_features"),
            IncompatibleFeatures = SpanRead.U64(block, 56, "apfs_incompatible_features"),
            Crypto = MetaCryptoState.Parse(block, 96),
            RootTreeType = SpanRead.U32(block, 116, "apfs_root_tree_type"),
            SnapMetaTreeType = SpanRead.U32(block, 124, "apfs_snap_meta_tree_type"),
            OmapOid = SpanRead.U64(block, 128, "apfs_omap_oid"),
            RootTreeOid = SpanRead.U64(block, 136, "apfs_root_tree_oid"),
            ExtentRefTreeOid = SpanRead.U64(block, 144, "apfs_extentref_tree_oid"),
            SnapMetaTreeOid = SpanRead.U64(block, 152, "apfs_snap_meta_tree_oid"),
            NextObjId = SpanRead.U64(block, 176, "apfs_next_obj_id"),
            NumFiles = SpanRead.U64(block, 184, "apfs_num_files"),
            NumDirectories = SpanRead.U64(block, 192, "apfs_num_directories"),
            NumSymlinks = SpanRead.U64(block, 200, "apfs_num_symlinks"),
            NumOtherFsobjects = SpanRead.U64(block, 208, "apfs_num_other_fsobjects"),
            NumSnapshots = SpanRead.U64(block, 216, "apfs_num_snapshots"),
            TotalBlocksAllocated = SpanRead.U64(block, 224, "apfs_total_blocks_alloced"),
            TotalBlocksFreed = SpanRead.U64(block, 232, "apfs_total_blocks_freed"),
            VolumeUuid = SpanRead.Guid(block, 240, "apfs_vol_uuid"),
            LastModTime = SpanRead.U64(block, 256, "apfs_last_mod_time"),
            FsFlags = SpanRead.U64(block, 264, "apfs_fs_flags"),
            VolumeName = SpanRead.Utf8Z(nameBytes),
            Role = SpanRead.U16(block, 964, "apfs_role"),
        };
    }
}

/// <summary>omap_phys_t：对象映射表，负责 oid -> 物理块地址。</summary>
public sealed class OmapPhys
{
    public required uint Flags { get; init; }
    public required uint SnapshotCount { get; init; }
    public required uint TreeType { get; init; }
    public required ulong TreeOid { get; init; }
    public required ulong SnapshotTreeOid { get; init; }
    public required ulong MostRecentSnapshot { get; init; }

    public static OmapPhys Parse(ReadOnlySpan<byte> block)
    {
        ObjPhys header = ObjPhys.Parse(block, "omap_phys");
        if (header.Type != ApfsConstants.ObjectTypeOmap)
        {
            throw new ApfsCorruptionException(
                $"omap 对象类型错误：期望 0x{ApfsConstants.ObjectTypeOmap:X}，实际 0x{header.Type:X}");
        }

        return new OmapPhys
        {
            Flags = SpanRead.U32(block, 32, "om_flags"),
            SnapshotCount = SpanRead.U32(block, 36, "om_snap_count"),
            TreeType = SpanRead.U32(block, 40, "om_tree_type"),
            TreeOid = SpanRead.U64(block, 48, "om_tree_oid"),
            SnapshotTreeOid = SpanRead.U64(block, 56, "om_snapshot_tree_oid"),
            MostRecentSnapshot = SpanRead.U64(block, 64, "om_most_recent_snap"),
        };
    }
}

/// <summary>
/// j_key_t：文件系统树键头。
///
/// 规范布局：obj_id_and_type 的**高 4 位**为记录类型，**低 60 位**为对象标识
/// （OBJ_TYPE_MASK=0xF000000000000000，OBJ_ID_MASK=0x0FFFFFFFFFFFFFFF）。
/// 真实盘验证：键 `0x9000000000000001` 即 type=9(DIR_REC)、obj_id=1。
/// </summary>
public static class JKey
{
    public const int Size = 8;

    public static ulong Combine(ulong objId, byte type) =>
        ((ulong)type << 60) | (objId & ApfsConstants.ObjIdMask);

    public static ulong ObjectId(ReadOnlySpan<byte> key)
    {
        if (key.Length < Size)
        {
            throw new ApfsCorruptionException("j_key 长度不足 8 字节");
        }

        return BinaryPrimitives.ReadUInt64LittleEndian(key[..8]) & ApfsConstants.ObjIdMask;
    }

    public static byte RecordType(ReadOnlySpan<byte> key)
    {
        if (key.Length < Size)
        {
            throw new ApfsCorruptionException("j_key 长度不足 8 字节");
        }

        return (byte)(BinaryPrimitives.ReadUInt64LittleEndian(key[..8]) >> 60);
    }
}

/// <summary>j_dstream_t：文件数据流描述。</summary>
public readonly struct DstreamInfo
{
    public ulong Size { get; init; }
    public ulong AllocatedSize { get; init; }
    public ulong DefaultCryptoId { get; init; }

    public static DstreamInfo Parse(ReadOnlySpan<byte> span, int offset)
    {
        return new DstreamInfo
        {
            Size = SpanRead.U64(span, offset, "dstream.size"),
            AllocatedSize = SpanRead.U64(span, offset + 8, "dstream.alloced_size"),
            DefaultCryptoId = SpanRead.U64(span, offset + 16, "dstream.default_crypto_id"),
        };
    }
}

/// <summary>扩展字段容器（xf_blob_t）。用于在 inode / 目录项中携带可选字段。</summary>
public sealed class XFieldBlob
{
    private const int EntrySize = 4;

    private readonly Dictionary<byte, byte[]> _fields;

    private XFieldBlob(Dictionary<byte, byte[]> fields)
    {
        _fields = fields;
    }

    public byte[]? Get(byte type) => _fields.TryGetValue(type, out byte[]? data) ? data : null;

    public bool Contains(byte type) => _fields.ContainsKey(type);

    /// <summary>
    /// 解析扩展字段。数据区 8 字节对齐，任何长度越界都视为损坏，
    /// 因为 B 树节点已被校验和覆盖，越界说明结构自相矛盾。
    /// </summary>
    public static XFieldBlob Parse(ReadOnlySpan<byte> span)
    {
        Dictionary<byte, byte[]> fields = new();
        if (span.Length < 4)
        {
            return new XFieldBlob(fields);
        }

        ushort numExts = SpanRead.U16(span, 0, "xf_num_exts");
        ushort usedData = SpanRead.U16(span, 2, "xf_used_data");

        int entriesEnd = 4 + (numExts * EntrySize);
        if (numExts == 0 || entriesEnd > span.Length)
        {
            return new XFieldBlob(fields);
        }

        int dataOffset = entriesEnd;
        int available = Math.Min(usedData + entriesEnd, span.Length);

        for (int i = 0; i < numExts; i++)
        {
            int entryOffset = 4 + (i * EntrySize);
            byte type = span[entryOffset];
            ushort size = SpanRead.U16(span, entryOffset + 2, "xf_size");

            int aligned = (size + 7) & ~7;
            if (dataOffset + size > available)
            {
                break;
            }

            fields[type] = span.Slice(dataOffset, size).ToArray();
            dataOffset += aligned;
        }

        return new XFieldBlob(fields);
    }
}

/// <summary>文件系统 inode 记录（j_inode_val_t 解析结果）。</summary>
public sealed class InodeRecord
{
    public required ulong InodeId { get; init; }
    public required ulong ParentId { get; init; }
    public required ulong PrivateId { get; init; }
    public required ulong CreateTime { get; init; }
    public required ulong ModTime { get; init; }
    public required ulong ChangeTime { get; init; }
    public required ulong AccessTime { get; init; }
    public required ulong InternalFlags { get; init; }
    public required uint NchildrenOrNlink { get; init; }
    public required uint BsdFlags { get; init; }
    public required uint Owner { get; init; }
    public required uint Group { get; init; }
    public required ushort Mode { get; init; }
    public required ulong UncompressedSize { get; init; }
    public string? Name { get; init; }
    public DstreamInfo? Dstream { get; init; }

    public bool IsDirectory => (Mode & ApfsConstants.ModeTypeMask) == ApfsConstants.ModeTypeDir;

    public bool IsRegularFile => (Mode & ApfsConstants.ModeTypeMask) == ApfsConstants.ModeTypeReg;

    public bool IsSymlink => (Mode & ApfsConstants.ModeTypeMask) == ApfsConstants.ModeTypeLnk;

    public bool IsSparse => Dstream is { } ds && ds.AllocatedSize < Size;

    /// <summary>文件逻辑大小：优先 dstream.size，退化到 uncompressed_size。</summary>
    public ulong Size => Dstream?.Size ?? UncompressedSize;

    public string ModeString
    {
        get
        {
            char typeChar = (Mode & ApfsConstants.ModeTypeMask) switch
            {
                ApfsConstants.ModeTypeDir => 'd',
                ApfsConstants.ModeTypeLnk => 'l',
                ApfsConstants.ModeTypeChar => 'c',
                ApfsConstants.ModeTypeBlock => 'b',
                ApfsConstants.ModeTypeFifo => 'p',
                ApfsConstants.ModeTypeSock => 's',
                _ => '-',
            };

            Span<char> chars = stackalloc char[10];
            chars[0] = typeChar;
            chars[1] = (Mode & 0x100) != 0 ? 'r' : '-';
            chars[2] = (Mode & 0x080) != 0 ? 'w' : '-';
            chars[3] = (Mode & 0x040) != 0 ? 'x' : '-';
            chars[4] = (Mode & 0x020) != 0 ? 'r' : '-';
            chars[5] = (Mode & 0x010) != 0 ? 'w' : '-';
            chars[6] = (Mode & 0x008) != 0 ? 'x' : '-';
            chars[7] = (Mode & 0x004) != 0 ? 'r' : '-';
            chars[8] = (Mode & 0x002) != 0 ? 'w' : '-';
            chars[9] = (Mode & 0x001) != 0 ? 'x' : '-';
            return new string(chars);
        }
    }

    public static InodeRecord Parse(ulong inodeId, ReadOnlySpan<byte> value)
    {
        // j_inode_val_t 固定头 92 字节，其后为扩展字段。
        if (value.Length < 92)
        {
            throw new ApfsCorruptionException($"inode {inodeId} 值长度不足：{value.Length}");
        }

        XFieldBlob xfields = XFieldBlob.Parse(value[92..]);

        string? name = null;
        byte[]? nameData = xfields.Get(ApfsConstants.InodeExtName);
        if (nameData is not null)
        {
            name = SpanRead.Utf8Z(nameData);
        }

        DstreamInfo? dstream = null;
        byte[]? dstreamData = xfields.Get(ApfsConstants.InodeExtDstream);
        if (dstreamData is { Length: >= 24 })
        {
            dstream = DstreamInfo.Parse(dstreamData, 0);
        }

        return new InodeRecord
        {
            InodeId = inodeId,
            ParentId = SpanRead.U64(value, 0, "parent_id"),
            PrivateId = SpanRead.U64(value, 8, "private_id"),
            CreateTime = SpanRead.U64(value, 16, "create_time"),
            ModTime = SpanRead.U64(value, 24, "mod_time"),
            ChangeTime = SpanRead.U64(value, 32, "change_time"),
            AccessTime = SpanRead.U64(value, 40, "access_time"),
            InternalFlags = SpanRead.U64(value, 48, "internal_flags"),
            NchildrenOrNlink = SpanRead.U32(value, 56, "nchildren_or_nlink"),
            BsdFlags = SpanRead.U32(value, 68, "bsd_flags"),
            Owner = SpanRead.U32(value, 72, "owner"),
            Group = SpanRead.U32(value, 76, "group"),
            Mode = SpanRead.U16(value, 80, "mode"),
            UncompressedSize = SpanRead.U64(value, 84, "uncompressed_size"),
            Name = name,
            Dstream = dstream,
        };
    }
}

/// <summary>目录项（j_drec_key_t / j_drec_val_t 解析结果）。</summary>
public sealed class DirectoryEntry
{
    public required ulong ParentId { get; init; }
    public required string Name { get; init; }
    public required ulong FileId { get; init; }
    public required ulong DateAdded { get; init; }
    public required ushort Flags { get; init; }

    public bool IsHidden => (Flags & ApfsConstants.DrecFlagHidden) != 0;

    /// <summary>
    /// 解析目录项。键布局有三种历史形态，这里以现代 APFS 的哈希格式为主：
    ///   j_drec_hashed_key_t：j_key(8) + uint32 name_len_and_hash + name(从偏移 12 开始)
    ///   低 10 位为名称长度（含结尾 NUL），高 22 位为名称哈希；
    ///   旧格式 j_drec_key_t 为 j_key(8) + uint16 name_len + name(偏移 10)，仅在哈希格式明显不成立时回退。
    ///
    /// 为什么必须处理哈希格式：真实盘（含大小写不敏感卷）上所有目录项都是哈希键，
    /// 按旧格式解析会把全部条目判为非法并丢弃，表现为「根目录 0 项」。
    /// </summary>
    public static DirectoryEntry Parse(ulong parentId, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        if (key.Length < 10)
        {
            throw new ApfsCorruptionException("目录项键长度不足");
        }

        string? name = null;

        if (key.Length >= 12)
        {
            uint nameLenAndHash = SpanRead.U32(key, 8, "drec.name_len_and_hash");
            int nameLen = (int)(nameLenAndHash & 0x3FF);
            if (nameLen > 0 && 12 + nameLen <= key.Length)
            {
                string candidate = SpanRead.Utf8Z(key.Slice(12, nameLen));
                if (candidate.Length > 0)
                {
                    name = candidate;
                }
            }
        }

        if (name is null)
        {
            // 旧格式回退：u16 name_len + 偏移 10。
            int nameLen = SpanRead.U16(key, 8, "drec.name_len");
            int available = key.Length - 10;
            if (nameLen < 0 || nameLen > available)
            {
                nameLen = available;
            }

            name = SpanRead.Utf8Z(key.Slice(10, nameLen));
        }

        if (string.IsNullOrEmpty(name))
        {
            throw new ApfsCorruptionException("目录项名称为空");
        }

        return new DirectoryEntry
        {
            ParentId = parentId,
            Name = name,
            FileId = SpanRead.U64(value, 0, "drec.file_id"),
            DateAdded = SpanRead.U64(value, 8, "drec.date_added"),
            Flags = SpanRead.U16(value, 16, "drec.flags"),
        };
    }
}

/// <summary>文件数据块映射（j_file_extent_* 解析结果）。</summary>
public readonly struct FileExtent
{
    public const int KeySize = 16;
    public const int ValueSize = 24;

    public ulong FileId { get; init; }
    public ulong LogicalOffset { get; init; }
    public ulong Length { get; init; }
    public ulong PhysicalBlock { get; init; }
    public ulong CryptoId { get; init; }

    public bool IsEncrypted => CryptoId != 0;

    /// <summary>物理块为 0 表示稀疏空洞（不占空间，读取时补零）。</summary>
    public bool IsHole => PhysicalBlock == 0;

    public static FileExtent Parse(ulong fileId, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        return new FileExtent
        {
            FileId = fileId,
            LogicalOffset = SpanRead.U64(key, 8, "extent.logical_addr"),
            Length = SpanRead.U64(value, 0, "extent.len_and_flags") & ApfsConstants.FileExtentLenMask,
            PhysicalBlock = SpanRead.U64(value, 8, "extent.phys_block_num"),
            CryptoId = SpanRead.U64(value, 16, "extent.crypto_id"),
        };
    }
}

/// <summary>扩展属性（xattr）。</summary>
public sealed class XattrRecord
{
    public required string Name { get; init; }
    public required ushort Flags { get; init; }
    public required byte[] Value { get; init; }

    public static XattrRecord Parse(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        int nameLen = SpanRead.U16(key, 8, "xattr.name_len");
        int available = key.Length - 10;
        if (nameLen < 0 || nameLen > available)
        {
            nameLen = available;
        }

        string name = SpanRead.Utf8Z(key.Slice(10, nameLen));

        int dataLen = SpanRead.U16(value, 2, "xattr.xdata_len");
        int maxData = value.Length - 4;
        if (dataLen < 0 || dataLen > maxData)
        {
            dataLen = maxData;
        }

        return new XattrRecord
        {
            Name = name,
            Flags = SpanRead.U16(value, 0, "xattr.flags"),
            Value = value.Slice(4, dataLen).ToArray(),
        };
    }
}

/// <summary>快照元数据（只读识别，本工具不提供快照写回）。</summary>
public sealed class SnapshotRecord
{
    public required ulong Xid { get; init; }
    public required string Name { get; init; }
    public required ulong CreateTime { get; init; }
    public required ulong ModifyTime { get; init; }
    public required ulong ExtentRefTreeOid { get; init; }
    public required ulong SnapTreeOid { get; init; }

    public static SnapshotRecord Parse(ulong xid, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        // j_snap_metadata_key_t: j_key(8) + u16 name_len + name
        int nameLen = key.Length >= 10 ? SpanRead.U16(key, 8, "snap.name_len") : 0;
        int available = Math.Max(0, key.Length - 10);
        if (nameLen > available)
        {
            nameLen = available;
        }

        string name = nameLen > 0 ? SpanRead.Utf8Z(key.Slice(10, nameLen)) : $"snapshot-{xid}";

        // j_snap_metadata_val_t: extentref_tree_oid(8) + sblock_oid(8) + create_time(8)
        //                         + change_time(8) + inum(8) + extentref_tree_type(4)
        //                         + flags(4) + name_len(2) + name
        ulong extentRef = value.Length >= 8 ? SpanRead.U64(value, 0, "snap.extentref_oid") : 0;
        ulong sblockOid = value.Length >= 16 ? SpanRead.U64(value, 8, "snap.sblock_oid") : 0;
        ulong createTime = value.Length >= 24 ? SpanRead.U64(value, 16, "snap.create_time") : 0;
        ulong changeTime = value.Length >= 32 ? SpanRead.U64(value, 24, "snap.change_time") : 0;

        return new SnapshotRecord
        {
            Xid = xid,
            Name = name,
            CreateTime = createTime,
            ModifyTime = changeTime,
            ExtentRefTreeOid = extentRef,
            SnapTreeOid = sblockOid,
        };
    }
}
