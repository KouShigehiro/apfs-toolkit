namespace Apfs.Core;

/// <summary>
/// APFS 规范常量。取值来源：Apple File System Reference (公开文档) 与
/// libfsapfs / apfs-fuse 的结构定义交叉校验。
/// 说明：APFS 磁盘结构全部为小端序（little-endian），字段名为规范原始名称。
/// </summary>
public static class ApfsConstants
{
    // ---------------------------------------------------------------------
    // 魔数（以 uint32 小端读取时的数值）
    // ---------------------------------------------------------------------
    /// <summary>"NXSB"（容器超级块）。</summary>
    public const uint NxMagic = 0x4253584E;

    /// <summary>"APSB"（卷超级块）。</summary>
    public const uint ApfsMagic = 0x42535041;

    /// <summary>"BSB" 前缀用于空间管理器对象，这里只做识别。</summary>
    public const uint SpacemanMagic = 0x424D5053;

    // ---------------------------------------------------------------------
    // 对象头固定长度
    // ---------------------------------------------------------------------
    /// <summary>obj_phys_t：cksum(8) + oid(8) + xid(8) + type(4) + subtype(4)。</summary>
    public const int ObjPhysSize = 32;

    /// <summary>容器超级块内 nx_fs_oid 数组容量。</summary>
    public const int NxMaxFileSystems = 100;

    /// <summary>btree_node_phys_t 头部长度（不含 obj_phys）。</summary>
    public const int BTreeNodeHeaderSize = 56;

    // ---------------------------------------------------------------------
    // 对象类型（o_type 低 16 位）
    // ---------------------------------------------------------------------
    public const uint ObjectTypeMask = 0x0000FFFF;
    public const uint ObjectTypeFlagsMask = 0xFFFF0000;

    public const uint ObjectTypeNone = 0x00000000;
    public const uint ObjectTypeNxSuperblock = 0x00000001;
    public const uint ObjectTypeBTree = 0x00000002;
    public const uint ObjectTypeBTreeNode = 0x00000003;
    public const uint ObjectTypeSpaceman = 0x00000005;
    public const uint ObjectTypeSpacemanCab = 0x00000006;
    public const uint ObjectTypeSpacemanCib = 0x00000007;
    public const uint ObjectTypeSpacemanBitmap = 0x00000008;
    public const uint ObjectTypeSpacemanFreeQueue = 0x00000009;
    public const uint ObjectTypeExtentListTree = 0x0000000A;
    public const uint ObjectTypeOmap = 0x0000000B;
    public const uint ObjectTypeCheckpointMap = 0x0000000C;
    public const uint ObjectTypeFs = 0x0000000D;
    public const uint ObjectTypeFsTree = 0x0000000E;
    public const uint ObjectTypeBlockRefTree = 0x0000000F;
    public const uint ObjectTypeSnapMetaTree = 0x00000010;
    public const uint ObjectTypeNxReaper = 0x00000011;
    public const uint ObjectTypeNxReapList = 0x00000012;
    public const uint ObjectTypeOmapSnapshot = 0x00000013;
    public const uint ObjectTypeEfiJumpstart = 0x00000014;
    public const uint ObjectTypeFusionMiddleTree = 0x00000015;
    public const uint ObjectTypeNxFusionWbc = 0x00000016;
    public const uint ObjectTypeNxFusionWbcList = 0x00000017;
    public const uint ObjectTypeErState = 0x00000018;
    public const uint ObjectTypeGBitmap = 0x00000019;
    public const uint ObjectTypeGBitmapTree = 0x0000001A;
    public const uint ObjectTypeGBitmapBlock = 0x0000001B;
    public const uint ObjectTypeErRecoveryBlock = 0x0000001C;
    public const uint ObjectTypeSnapMetaExt = 0x0000001D;
    public const uint ObjectTypeIntegrityMeta = 0x0000001E;
    public const uint ObjectTypeFcRecovery = 0x0000001F;
    public const uint ObjectTypeFcKeyheader = 0x00000020;
    public const uint ObjectTypeFcVe = 0x00000021;
    public const uint ObjectTypeFcCandidate = 0x00000022;
    public const uint ObjectTypeKeybag = 0x00000023;
    public const uint ObjectTypeMediaKeybag = 0x00000024;

    // 对象存储位置标志
    public const uint ObjVirtual = 0x00000000;
    public const uint ObjEphemeral = 0x80000000;
    public const uint ObjPhysical = 0x40000000;
    public const uint ObjNoheader = 0x20000000;
    public const uint ObjEncrypted = 0x10000000;
    public const uint ObjNonpersistent = 0x08000000;

    // ---------------------------------------------------------------------
    // B 树节点标志
    // ---------------------------------------------------------------------
    public const ushort BtnodeRoot = 0x0001;
    public const ushort BtnodeLeaf = 0x0002;
    public const ushort BtnodeFixedKvSize = 0x0004;
    public const ushort BtnodeHashed = 0x0008;
    public const ushort BtnodeNoheader = 0x0010;

    // ---------------------------------------------------------------------
    // 文件系统记录类型（j_key_t.obj_id_and_type 低 4 位）
    // ---------------------------------------------------------------------
    public const ulong ObjIdMask = 0x0FFFFFFFFFFFFFFF;
    public const ulong ObjTypeMaskKey = 0x000000000000000F;

    public const byte FsTypeAny = 0;
    public const byte FsTypeSnapMetadata = 1;
    public const byte FsTypeExtent = 2;
    public const byte FsTypeInode = 3;
    public const byte FsTypeXattr = 4;
    public const byte FsTypeSiblingLink = 5;
    public const byte FsTypeDstreamId = 6;
    public const byte FsTypeCryptoState = 7;
    public const byte FsTypeFileExtent = 8;
    public const byte FsTypeDirRec = 9;
    public const byte FsTypeDirStats = 10;
    public const byte FsTypeSnapName = 11;
    public const byte FsTypeSiblingMap = 12;
    public const byte FsTypeFileInfo = 13;

    /// <summary>根目录固定 inode 号。</summary>
    public const ulong RootDirInode = 2;

    /// <summary>私有目录（隐藏元数据目录）。</summary>
    public const ulong PrivateDirInode = 3;

    // ---------------------------------------------------------------------
    // 卷/容器特性位
    // ---------------------------------------------------------------------
    /// <summary>卷不兼容特性：大小写不敏感。</summary>
    public const ulong ApfsIncompatCaseInsensitive = 0x0000000000000001;
    /// <summary>卷不兼容特性：存在无数据快照。</summary>
    public const ulong ApfsIncompatDatalessSnaps = 0x0000000000000002;
    /// <summary>卷不兼容特性：加密密钥已滚动。</summary>
    public const ulong ApfsIncompatEncRolled = 0x0000000000000004;
    /// <summary>卷不兼容特性：Unicode 归一化不敏感。</summary>
    public const ulong ApfsIncompatNormalizationInsensitive = 0x0000000000000008;

    /// <summary>容器不兼容特性：Fusion 融合盘（本工具不支持写）。</summary>
    public const ulong NxIncompatFusion = 0x0000000000000001;

    // ---------------------------------------------------------------------
    // B 树信息标志（btree_info_t.bt_flags）
    // ---------------------------------------------------------------------
    public const uint BtreeUint64Keys = 0x00000001;
    public const uint BtreeSequentialInsert = 0x00000002;
    public const uint BtreeAllowGhosts = 0x00000004;
    public const uint BtreeEphemeral = 0x00000008;
    public const uint BtreePhysical = 0x00000010;
    public const uint BtreeKvNonAligned = 0x00000040;

    /// <summary>目录项哈希：name_len_and_hash 高 22 位为哈希。</summary>
    public const uint DrecHashMask = 0xFFFFFC00;
    public const int DrecHashShift = 10;

    /// <summary>检查点映射块尾标志。</summary>
    public const uint CheckpointMapLast = 0x00000001;

    /// <summary>物理 extent 类型：独占新建。</summary>
    public const ulong PhysExtentKindNew = 1;

    // ---------------------------------------------------------------------
    // 卷加密模式（apfs_fs_flags）。规范要求下列三个标志中恰有一个置位：
    // APFS_FS_UNENCRYPTED(0x1) / APFS_FS_ONEKEY(0x8) / APFS_FS_SCALEABLE_PFK(0x100)。
    // ---------------------------------------------------------------------
    /// <summary>卷未加密。</summary>
    public const ulong ApfsFsUnencrypted = 0x0000000000000001;
    /// <summary>单卷密钥（软件加密，FileVault）。</summary>
    public const ulong ApfsFsOneKey = 0x0000000000000008;
    /// <summary>按文件密钥（可扩展 PFK）。</summary>
    public const ulong ApfsFsScaleablePfk = 0x0000000000000100;

    // ---------------------------------------------------------------------
    // 文件模式（POSIX mode 高 4 位）
    // ---------------------------------------------------------------------
    public const ushort ModeTypeMask = 0xF000;
    public const ushort ModeTypeFifo = 0x1000;
    public const ushort ModeTypeChar = 0x2000;
    public const ushort ModeTypeDir = 0x4000;
    public const ushort ModeTypeBlock = 0x6000;
    public const ushort ModeTypeReg = 0x8000;
    public const ushort ModeTypeLnk = 0xA000;
    public const ushort ModeTypeSock = 0xC000;
    public const ushort ModeTypeWht = 0xE000;

    /// <summary>inode 扩展字段类型：文件名。</summary>
    public const byte InodeExtName = 4;
    /// <summary>inode 扩展字段类型：数据流（含文件大小）。</summary>
    public const byte InodeExtDstream = 8;

    /// <summary>文件 extent 长度字段掩码（低 56 位为字节数）。</summary>
    public const ulong FileExtentLenMask = 0x00FFFFFFFFFFFFFF;

    /// <summary>目录项标志：隐藏。</summary>
    public const ushort DrecFlagHidden = 0x0001;

    /// <summary>APFS 默认逻辑块大小。</summary>
    public const uint DefaultBlockSize = 4096;

    /// <summary>extent 使用的最小对齐单位。</summary>
    public const int Alignment = 8;
}
