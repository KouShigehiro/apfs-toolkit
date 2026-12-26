using System.Buffers.Binary;
using System.Text;
using Apfs.Core;

namespace Apfs.Tests;

/// <summary>镜像构建选项。</summary>
internal sealed class ImageOptions
{
    /// <summary>添加一个克隆文件，使其与该文件共享同一数据块（引用计数 2）。</summary>
    public bool WithClone { get; init; }

    /// <summary>把卷标记为加密（用于验证加密卷只读检测）。</summary>
    public bool Encrypted { get; init; }

    /// <summary>容器块数量（默认 256 块 = 1MB；大文件/批量测试可调大）。</summary>
    public ulong BlockCount { get; init; } = 256;

    /// <summary>添加一个只读快照（快照超级块副本 + 快照元数据树）。</summary>
    public bool WithSnapshot { get; init; }
}

/// <summary>
/// 合成 APFS 容器镜像生成器。
///
/// 目的：在没有 macOS 的 Windows 环境中，构造一个结构合法（每种对象都带正确
/// Fletcher64 校验和、B 树 TOC 偏移、omap 映射）的最小 APFS 容器，用于验证
/// 解析器、完整性校验器、写引擎与回滚逻辑。它同时是回归基线：
/// 任何解析偏移写错，这里会立刻暴露。
///
/// 布局（块大小 4096）：
///   0        ：NXSB（主）
///   1..8     ：检查点描述区（1 = checkpoint_map）
///   9..16    ：检查点数据区（9 = 检查点 NXSB，xid 更大）
///   20/21    ：容器 omap 对象 / 其 B 树根
///   30       ：卷超级块 APSB（oid=100）
///   31       ：fs-tree 根（内部节点）
///   32/33    ：fs-tree 叶子
///   40/41    ：卷 omap 对象 / 其 B 树根
///   50       ：extentref 树根
///   60..64   ：文件数据块
/// </summary>
internal static class ApfsImageBuilder
{
    private const uint BlockSize = 4096;
    private const ulong DefaultBlockCount = 256;

    private const ulong BlkCheckpointMap = 1;
    private const ulong BlkCheckpointNxsb = 9;
    private const ulong BlkContainerOmap = 20;
    private const ulong BlkContainerOmapTree = 21;
    private const ulong BlkVolumeSuperblock = 30;
    private const ulong BlkFsTreeRoot = 31;
    private const ulong BlkFsTreeLeafA = 32;
    private const ulong BlkFsTreeLeafB = 33;
    private const ulong BlkVolumeOmap = 40;
    private const ulong BlkVolumeOmapTree = 41;
    private const ulong BlkExtentRefTree = 50;
    private const ulong BlkSnapshotSuperblock = 70;
    private const ulong BlkSnapshotMetaTree = 71;
    private const ulong SnapshotXid = 6;
    private const ulong SnapMetaTreeOid = 210;

    private const ulong DataBlockHelloA = 60;
    private const ulong DataBlockHelloB = 61;
    private const ulong DataBlockSparseA = 62;
    private const ulong DataBlockSparseC = 63;
    private const ulong DataBlockInner = 64;

    private const ulong VolumeOid = 100;
    private const ulong FsTreeRootOid = 200;
    private const ulong FsTreeLeafAOid = 201;
    private const ulong FsTreeLeafBOid = 202;
    private const ulong ExtentRefTreeOid = 300;

    /// <summary>核心测试数据：文件名到 inode 的映射，供测试断言引用。</summary>
    public const ulong HelloInode = 5;
    public const ulong SubDirInode = 6;
    public const ulong SparseInode = 7;
    public const ulong InnerInode = 8;

    public static string BuildImage(string path, ImageOptions options)
    {
        ulong blockCount = options.BlockCount;
        if (blockCount < DefaultBlockCount)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "BlockCount 不能小于 256");
        }

        byte[] image = new byte[blockCount * BlockSize];
        Guid containerUuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Guid volumeUuid = Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");

        // ---------- 块 0：主 NXSB（xid 5，落后于检查点） ----------
        WriteBlock(image, 0, BuildNxsb(containerUuid, xid: 5, volumeOid: VolumeOid, blockCount: blockCount));

        // ---------- 块 1：检查点描述（映射到块 9 的 NXSB） ----------
        WriteBlock(image, BlkCheckpointMap, BuildCheckpointMap(xid: 6, nxsbPaddr: BlkCheckpointNxsb));

        // ---------- 块 9：最新检查点 NXSB（xid 6） ----------
        WriteBlock(image, BlkCheckpointNxsb, BuildNxsb(containerUuid, xid: 6, volumeOid: VolumeOid, blockCount: blockCount));

        // ---------- 块 20/21：容器 omap ----------
        WriteBlock(image, BlkContainerOmap, BuildOmapPhys(xid: 6, treeOid: BlkContainerOmapTree));

        List<(byte[] Key, byte[] Value)> containerMappings = new()
        {
            (OmapKey(VolumeOid, 6), OmapValue(BlkVolumeSuperblock)),
        };
        WriteBlock(image, BlkContainerOmapTree, BuildNode(
            xid: 6,
            oid: BlkContainerOmapTree,
            flags: ApfsConstantsFlags.Leaf | ApfsConstantsFlags.Root | ApfsConstantsFlags.FixedKv,
            level: 0,
            entries: containerMappings,
            isFixed: true));

        // ---------- 块 30：卷超级块 ----------
        byte[] volumeSuperblock = BuildVolumeSuperblock(volumeUuid, options.Encrypted);
        if (options.WithSnapshot)
        {
            // 快照超级块副本：物理块 70，内容为当前卷超级块的拷贝（快照时刻的根树/omap）。
            byte[] snapshotSuperblock = (byte[])volumeSuperblock.Clone();
            WriteBlock(image, BlkSnapshotSuperblock, snapshotSuperblock);

            // 当前卷超级块指向快照元数据树并记录快照数量。
            U64(volumeSuperblock, 152, SnapMetaTreeOid);
            U64(volumeSuperblock, 216, 1);
            Fletcher64.Write(volumeSuperblock);
        }

        WriteBlock(image, BlkVolumeSuperblock, volumeSuperblock);

        // ---------- 块 40/41：卷 omap ----------
        WriteBlock(image, BlkVolumeOmap, BuildOmapPhys(xid: 6, treeOid: BlkVolumeOmapTree));

        List<(byte[] Key, byte[] Value)> volumeMappings = new()
        {
            (OmapKey(FsTreeRootOid, 6), OmapValue(BlkFsTreeRoot)),
            (OmapKey(FsTreeLeafAOid, 6), OmapValue(BlkFsTreeLeafA)),
            (OmapKey(FsTreeLeafBOid, 6), OmapValue(BlkFsTreeLeafB)),
        };
        if (options.WithSnapshot)
        {
            volumeMappings.Add((OmapKey(SnapMetaTreeOid, 6), OmapValue(BlkSnapshotMetaTree)));
            volumeMappings.Sort(static (a, b) =>
            {
                int c = BinaryPrimitives.ReadUInt64LittleEndian(a.Key).CompareTo(
                    BinaryPrimitives.ReadUInt64LittleEndian(b.Key));
                return c != 0
                    ? c
                    : BinaryPrimitives.ReadUInt64LittleEndian(a.Key.AsSpan(8)).CompareTo(
                        BinaryPrimitives.ReadUInt64LittleEndian(b.Key.AsSpan(8)));
            });
        }
        WriteBlock(image, BlkVolumeOmapTree, BuildNode(
            xid: 6,
            oid: BlkVolumeOmapTree,
            flags: ApfsConstantsFlags.Leaf | ApfsConstantsFlags.Root | ApfsConstantsFlags.FixedKv,
            level: 0,
            entries: volumeMappings,
            isFixed: true));

        // ---------- 块 32/33：fs-tree 叶子 ----------
        List<(byte[] Key, byte[] Value)> leafA = new()
        {
            // 根目录 inode
            (JKey(2, 3), InodeValue(2, 2, 0x41ED, 0, 0, "root", nchildren: 2, isDirectory: true)),
            // 根目录下的目录项
            (DrecKey(2, "hello.txt"), DrecValue(HelloInode)),
            (DrecKey(2, "sub"), DrecValue(SubDirInode)),
        };

        // 注意：所有条目必须按 (obj_id, type) 的数值顺序排列，否则内部节点键会不单调，
        // 二分下探会走错分支。
        List<(byte[] Key, byte[] Value)> leafB = new()
        {
            (JKey(HelloInode, 3), InodeValue(2, HelloInode, 0x81A4, 6000, 8192, "hello.txt")),
            (XattrKey(HelloInode, "user.test"), XattrValue(Encoding.UTF8.GetBytes("abc"))),
            (ExtentKey(HelloInode, 0), ExtentValue(4096, DataBlockHelloA)),
            (ExtentKey(HelloInode, 4096), ExtentValue(4096, DataBlockHelloB)),
            (JKey(SubDirInode, 3), InodeValue(2, SubDirInode, 0x41ED, 0, 0, "sub", nchildren: 1, isDirectory: true)),
            (DrecKey(SubDirInode, "inner.txt"), DrecValue(InnerInode)),
            (JKey(SparseInode, 3), InodeValue(2, SparseInode, 0x81A4, 12288, 8192, "sparse.bin")),
            (ExtentKey(SparseInode, 0), ExtentValue(4096, DataBlockSparseA)),
            (ExtentKey(SparseInode, 8192), ExtentValue(4096, DataBlockSparseC)),
            (JKey(InnerInode, 3), InodeValue(SubDirInode, InnerInode, 0x81A4, 4096, 4096, "inner.txt")),
            (ExtentKey(InnerInode, 0), ExtentValue(4096, DataBlockInner)),
        };

        leafB.Sort(static (a, b) => CompareKeys(a.Key, b.Key));

        if (options.WithClone)
        {
            // 克隆文件：与 hello.txt 共享第一个数据块，extentref 引用计数为 2。
            // 目录项必须放回叶子 A（其键 (2,9) 小于叶子 B 的最小键），
            // 否则会破坏 B 树的键单调性，导致内部节点索引失真。
            leafA.Add((DrecKey(2, "clone.txt"), DrecValue(9)));
            leafA.Sort(static (a, b) => CompareKeys(a.Key, b.Key));

            leafB.Add((JKey(9, 3), InodeValue(2, 9, 0x81A4, 4096, 4096, "clone.txt")));
            leafB.Add((ExtentKey(9, 0), ExtentValue(4096, DataBlockHelloA)));
            leafB.Sort(static (a, b) => CompareKeys(a.Key, b.Key));
        }

        WriteBlock(image, BlkFsTreeLeafA, BuildNode(
            xid: 6, oid: FsTreeLeafAOid,
            flags: ApfsConstantsFlags.Leaf | ApfsConstantsFlags.None,
            level: 0, entries: leafA, isFixed: false));

        WriteBlock(image, BlkFsTreeLeafB, BuildNode(
            xid: 6, oid: FsTreeLeafBOid,
            flags: ApfsConstantsFlags.Leaf | ApfsConstantsFlags.None,
            level: 0, entries: leafB, isFixed: false));

        // ---------- 块 31：fs-tree 内部根 ----------
        List<(byte[] Key, byte[] Value)> rootEntries = new()
        {
            (leafA[0].Key, U64(FsTreeLeafAOid)),
            (leafB[0].Key, U64(FsTreeLeafBOid)),
        };
        WriteBlock(image, BlkFsTreeRoot, BuildNode(
            xid: 6, oid: FsTreeRootOid,
            flags: ApfsConstantsFlags.Root | ApfsConstantsFlags.None,
            level: 1, entries: rootEntries, isFixed: false));

        // ---------- 块 50：extentref（物理 extent 引用计数）树 ----------
        // 真实格式：键 8 字节 j_key（type=2，obj_id=起始物理块号），
        // 值 20 字节 j_phys_ext_val_t { len_and_kind, owning_obj_id, refcnt }。
        List<(byte[] Key, byte[] Value)> extentRefs = new()
        {
            (ExtentRefKey(DataBlockHelloA), PhysExtValue(1, HelloInode, options.WithClone ? 2u : 1u)),
            (ExtentRefKey(DataBlockHelloB), PhysExtValue(1, HelloInode, 1u)),
            (ExtentRefKey(DataBlockSparseA), PhysExtValue(1, SparseInode, 1u)),
            (ExtentRefKey(DataBlockSparseC), PhysExtValue(1, SparseInode, 1u)),
            (ExtentRefKey(DataBlockInner), PhysExtValue(1, InnerInode, 1u)),
        };
        WriteBlock(image, BlkExtentRefTree, BuildNode(
            xid: 6, oid: BlkExtentRefTree,
            flags: ApfsConstantsFlags.Leaf | ApfsConstantsFlags.Root | ApfsConstantsFlags.FixedKv,
            level: 0, entries: extentRefs, isFixed: true));

        // ---------- 数据块 ----------
        FillBlock(image, DataBlockHelloA, (byte)'A');
        FillBlock(image, DataBlockHelloB, (byte)'B');
        FillBlock(image, DataBlockSparseA, (byte)'C');
        FillBlock(image, DataBlockSparseC, (byte)'D');
        FillBlock(image, DataBlockInner, (byte)'E');

        if (options.WithSnapshot)
        {
            List<(byte[] Key, byte[] Value)> snapEntries = new()
            {
                (SnapshotKey(SnapshotXid, "snap1"), SnapshotValue(BlkExtentRefTree, BlkSnapshotSuperblock, "snap1")),
            };
            WriteBlock(image, BlkSnapshotMetaTree, BuildNode(
                xid: SnapshotXid,
                oid: SnapMetaTreeOid,
                flags: ApfsConstantsFlags.Leaf | ApfsConstantsFlags.Root,
                level: 0,
                entries: snapEntries,
                isFixed: false));
        }

        File.WriteAllBytes(path, image);
        return path;
    }

    /// <summary>
    /// 计算参考键顺序，仅用于测试数据排序（与生产代码独立的实现）。
    /// j_key 布局：高 4 位类型、低 60 位 obj_id；排序先 obj_id 再类型再子键字节。
    /// </summary>
    private static int CompareKeys(byte[] left, byte[] right)
    {
        ulong l = BinaryPrimitives.ReadUInt64LittleEndian(left);
        ulong r = BinaryPrimitives.ReadUInt64LittleEndian(right);
        ulong lo = l & 0x0FFFFFFFFFFFFFFFUL;
        ulong ro = r & 0x0FFFFFFFFFFFFFFFUL;
        if (lo != ro)
        {
            return lo < ro ? -1 : 1;
        }

        ulong lt = l >> 60;
        ulong rt = r >> 60;
        if (lt != rt)
        {
            return lt < rt ? -1 : 1;
        }

        for (int i = 8; i < Math.Min(left.Length, right.Length); i++)
        {
            if (left[i] != right[i])
            {
                return left[i] < right[i] ? -1 : 1;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    private static void FillBlock(byte[] image, ulong paddr, byte value)
    {
        Array.Fill(image, value, (int)(paddr * BlockSize), (int)BlockSize);
    }

    private static void WriteBlock(byte[] image, ulong paddr, byte[] content)
    {
        if (content.Length != BlockSize)
        {
            throw new InvalidOperationException($"块内容长度必须为 {BlockSize}，实际 {content.Length}");
        }

        Buffer.BlockCopy(content, 0, image, (int)(paddr * BlockSize), (int)BlockSize);
    }

    // ------------------------------------------------------------------
    // 结构构造
    // ------------------------------------------------------------------

    private static byte[] BuildNxsb(Guid uuid, ulong xid, ulong volumeOid, ulong blockCount)
    {
        byte[] block = new byte[BlockSize];
        WriteObjHeader(block, oid: 1, xid: xid, type: 0x40000001, subtype: 0x00000001);

        U32(block, 32, 0x4253584E);            // nx_magic "NXSB"
        U32(block, 36, BlockSize);
        U64(block, 40, blockCount);
        U64(block, 48, 0);                     // nx_features
        U64(block, 56, 0);                     // nx_readonly_compatible_features
        U64(block, 64, 0);                     // nx_incompatible_features
        uuid.TryWriteBytes(block.AsSpan(72, 16));
        U64(block, 88, 1000);                  // nx_next_oid
        U64(block, 96, 7);                     // nx_next_xid
        U32(block, 104, 8);                    // nx_xp_desc_blocks
        U32(block, 108, 8);                    // nx_xp_data_blocks
        U64(block, 112, 1);                    // nx_xp_desc_base
        U64(block, 120, 9);                    // nx_xp_data_base
        U32(block, 128, 0);                    // nx_xp_desc_next
        U32(block, 132, 0);                    // nx_xp_data_next
        U32(block, 136, 0);                    // nx_xp_desc_index
        U32(block, 140, 1);                    // nx_xp_desc_len
        U32(block, 144, 0);                    // nx_xp_data_index
        U32(block, 148, 1);                    // nx_xp_data_len
        U64(block, 152, 0);                    // nx_spaceman_oid（本镜像不构造 spaceman）
        U64(block, 160, BlkContainerOmap);     // nx_omap_oid
        U64(block, 168, 0);                    // nx_reaper_oid
        U32(block, 176, 0);                    // nx_test_type
        U32(block, 180, 100);                  // nx_max_file_systems
        U64(block, 184, volumeOid);            // nx_fs_oid[0]
        U64(block, 1272, 1);                   // nx_flags
        // nx_fusion_uuid 保持全 0（非 Fusion）
        U64(block, 1296, 0);                   // nx_keylocker.pr_start_paddr
        U64(block, 1304, 0);                   // nx_keylocker.pr_block_count

        Fletcher64.Write(block);
        return block;
    }

    private static byte[] BuildCheckpointMap(ulong xid, ulong nxsbPaddr)
    {
        byte[] block = new byte[BlockSize];
        WriteObjHeader(block, oid: 0, xid: xid, type: 0x4000000C, subtype: 0x00000000);

        U32(block, 32, 1);   // cpm_flags: CHECKPOINT_MAP_LAST
        U32(block, 36, 1);   // cpm_count

        int off = 40;
        U32(block, off, 0x40000001);       // cpm_type: NX_SUPERBLOCK | PHYSICAL
        U32(block, off + 4, 0x00000001);   // cpm_subtype
        U32(block, off + 8, BlockSize);    // cpm_size
        U32(block, off + 12, 0);           // cpm_pad
        U64(block, off + 16, 0);           // cpm_fs_oid
        U64(block, off + 24, 1);           // cpm_oid
        U64(block, off + 32, nxsbPaddr);   // cpm_paddr

        Fletcher64.Write(block);
        return block;
    }

    private static byte[] BuildOmapPhys(ulong xid, ulong treeOid)
    {
        byte[] block = new byte[BlockSize];
        WriteObjHeader(block, oid: treeOid, xid: xid, type: 0x4000000B, subtype: 0x00000000);

        U32(block, 32, 0);                 // om_flags
        U32(block, 36, 0);                 // om_snap_count
        U32(block, 40, 0x40000002);        // om_tree_type: BTREE | PHYSICAL
        U32(block, 44, 0);                 // om_snapshot_tree_type
        U64(block, 48, treeOid);           // om_tree_oid
        U64(block, 56, 0);                 // om_snapshot_tree_oid
        U64(block, 64, 0);                 // om_most_recent_snap

        Fletcher64.Write(block);
        return block;
    }

    private static byte[] BuildVolumeSuperblock(Guid volumeUuid, bool encrypted)
    {
        byte[] block = new byte[BlockSize];
        WriteObjHeader(block, oid: VolumeOid, xid: 6, type: 0x4000000D, subtype: 0x00000000);

        U32(block, 32, 0x42535041);        // apfs_magic "APSB"
        U32(block, 36, 0);                 // apfs_fs_index
        U64(block, 40, 0);                 // apfs_features
        U64(block, 48, 0);                 // apfs_readonly_compatible_features
        // 与真实 APFS 默认卷一致：大小写不敏感(0x1) + Unicode 归一化不敏感(0x8)，
        // 目录项使用哈希键格式（见 DrecKey）。
        U64(block, 56, 0x9);               // apfs_incompatible_features

        // meta_crypto（96..116）：加密测试时置标识位
        if (encrypted)
        {
            U32(block, 96 + 4, 1);         // cpflags
            U32(block, 96 + 8, 4);         // persistent_class（AES-XTS 类）
        }

        U32(block, 116, 0x0000000E);       // apfs_root_tree_type: FSTREE（虚拟）
        U32(block, 120, 0x40000002);       // apfs_extentref_tree_type
        U32(block, 124, 0x00000010);       // apfs_snap_meta_tree_type
        U64(block, 128, BlkVolumeOmap);    // apfs_omap_oid
        U64(block, 136, FsTreeRootOid);    // apfs_root_tree_oid
        U64(block, 144, BlkExtentRefTree); // apfs_extentref_tree_oid（物理块地址）
        U64(block, 152, 0);                // apfs_snap_meta_tree_oid（无快照）
        U64(block, 176, 500);              // apfs_next_obj_id
        U64(block, 184, 4);                // apfs_num_files
        U64(block, 192, 2);                // apfs_num_directories
        U64(block, 216, 0);                // apfs_num_snapshots
        U64(block, 224, 14);               // apfs_total_blocks_alloced
        volumeUuid.TryWriteBytes(block.AsSpan(240, 16));
        U64(block, 256, 1600000000000000000); // last_mod_time
        // apfs_fs_flags：加密模式由该字段判定（0x1=UNENCRYPTED，0x8=ONEKEY）。
        U64(block, 264, encrypted ? 0x8UL : 0x1UL);

        byte[] name = Encoding.UTF8.GetBytes("TestVol");
        name.CopyTo(block.AsSpan(704));
        U16(block, 964, 0);                // apfs_role

        Fletcher64.Write(block);
        return block;
    }

    private static byte[] BuildNode(
        ulong xid,
        ulong oid,
        ApfsConstantsFlags flags,
        ushort level,
        IReadOnlyList<(byte[] Key, byte[] Value)> entries,
        bool isFixed)
    {
        byte[] block = new byte[BlockSize];
        // 根节点对象类型为 BTREE(0x02)，非根节点为 BTNODE(0x03)；与真实盘保持一致。
        bool isRoot = (flags & ApfsConstantsFlags.Root) != 0;
        WriteObjHeader(block, oid: oid, xid: xid, type: isRoot ? 0x40000002u : 0x40000003u, subtype: 0x0000000Eu);

        ushort btnFlags = (ushort)flags;
        U16(block, 32, btnFlags);
        U16(block, 34, level);
        U32(block, 36, (uint)entries.Count);

        int tocStart = 56;
        int entrySize = isFixed ? 4 : 8;
        int tableLen = entries.Count * entrySize;
        int keyAreaStart = tocStart + tableLen;
        int valueAreaBase = isRoot ? (int)BlockSize - 40 : (int)BlockSize;

        U16(block, 40, 0);                      // btn_table_space.off
        U16(block, 42, (ushort)tableLen);       // btn_table_space.len
        U16(block, 44, 0);
        U16(block, 46, 0);
        U16(block, 48, 0);
        U16(block, 50, 0);
        U16(block, 52, 0);
        U16(block, 54, 0);

        // 键区从 table space 之后向高地址顺序存放；
        // 值区从 valueAreaBase 向低地址反向存放（TOC 的 v 为负偏移）。
        int keyCursor = keyAreaStart;
        int valCursor = valueAreaBase;
        int maxKeyLen = 0;
        int maxValLen = 0;

        for (int i = 0; i < entries.Count; i++)
        {
            byte[] key = entries[i].Key;
            byte[] value = entries[i].Value;
            maxKeyLen = Math.Max(maxKeyLen, key.Length);
            maxValLen = Math.Max(maxValLen, value.Length);

            int keyStart = keyCursor;
            keyCursor = Align8(keyCursor + key.Length);

            // 值反向分配：位置 = valCursor - len，并向下对齐到 8 字节边界。
            valCursor -= value.Length;
            valCursor &= ~7;
            int valueStart = valCursor;

            if (keyCursor > valueStart)
            {
                throw new InvalidOperationException("节点条目超出块容量（键区与值区重叠）");
            }

            Buffer.BlockCopy(key, 0, block, keyStart, key.Length);
            Buffer.BlockCopy(value, 0, block, valueStart, value.Length);

            int toc = tocStart + (i * entrySize);
            int kOff = keyStart - keyAreaStart;
            int vOff = valueAreaBase - valueStart;

            if (isFixed)
            {
                // kvoff_t { k, v }
                U16(block, toc, (ushort)kOff);
                U16(block, toc + 2, (ushort)vOff);
            }
            else
            {
                // kvloc_t { k.off, k.len, v.off, v.len } —— 注意字段顺序！
                U16(block, toc, (ushort)kOff);
                U16(block, toc + 2, (ushort)key.Length);
                U16(block, toc + 4, (ushort)vOff);
                U16(block, toc + 6, (ushort)value.Length);
            }
        }

        // 根节点末尾 40 字节为 btree_info_t。
        if (isRoot)
        {
            int info = (int)BlockSize - 40;
            int keySize = isFixed && entries.Count > 0 ? entries[0].Key.Length : 0;
            int valSize = isFixed && entries.Count > 0 ? entries[0].Value.Length : 0;
            U32(block, info + 0, 0x12u);
            U32(block, info + 4, (uint)BlockSize);
            U32(block, info + 8, (uint)keySize);
            U32(block, info + 12, (uint)valSize);
            U32(block, info + 16, (uint)maxKeyLen);
            U32(block, info + 20, (uint)maxValLen);
            U64(block, info + 24, (ulong)entries.Count);
            U64(block, info + 32, 1);
        }

        Fletcher64.Write(block);
        return block;
    }

    // ------------------------------------------------------------------
    // 记录构造
    // ------------------------------------------------------------------

    // j_key 位布局：高 4 位类型、低 60 位 obj_id（与真盘一致）。
    private static byte[] JKey(ulong objId, byte type) => U64(((ulong)type << 60) | (objId & 0x0FFFFFFFFFFFFFFFUL));

    private static byte[] DrecKey(ulong parentId, string name)
    {
        // 与真实 APFS 一致：j_drec_hashed_key_t = j_key(8) + u32 name_len_and_hash + name(含结尾 NUL)。
        // 低 10 位为名称长度（含 NUL），高 22 位为哈希；测试镜像哈希置 0，仅保证结构与真盘一致。
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        uint nameLenWithNul = (uint)(nameBytes.Length + 1);
        byte[] key = new byte[12 + (int)nameLenWithNul];
        BinaryPrimitives.WriteUInt64LittleEndian(key, (9UL << 60) | (parentId & 0x0FFFFFFFFFFFFFFFUL));
        BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(8), nameLenWithNul & 0x3FFu);
        nameBytes.CopyTo(key.AsSpan(12));
        return key;
    }

    private static byte[] DrecValue(ulong fileId)
    {
        byte[] value = new byte[22];
        BinaryPrimitives.WriteUInt64LittleEndian(value, fileId);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), 1700000000000000000);
        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(16), 0);
        return value;
    }

    private static byte[] XattrKey(ulong inodeId, string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] key = new byte[8 + 2 + nameBytes.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(key, (4UL << 60) | (inodeId & 0x0FFFFFFFFFFFFFFFUL));
        BinaryPrimitives.WriteUInt16LittleEndian(key.AsSpan(8), (ushort)nameBytes.Length);
        nameBytes.CopyTo(key.AsSpan(10));
        return key;
    }

    private static byte[] XattrValue(byte[] data)
    {
        byte[] value = new byte[4 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(value, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(2), (ushort)data.Length);
        data.CopyTo(value.AsSpan(4));
        return value;
    }

    private static byte[] ExtentKey(ulong fileId, ulong logicalOffset)
    {
        byte[] key = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(key, (8UL << 60) | (fileId & 0x0FFFFFFFFFFFFFFFUL));
        BinaryPrimitives.WriteUInt64LittleEndian(key.AsSpan(8), logicalOffset);
        return key;
    }

    private static byte[] ExtentValue(ulong length, ulong paddr)
    {
        byte[] value = new byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(value, length & ApfsConstants.FileExtentLenMask);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), paddr);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(16), 0);
        return value;
    }

    private static byte[] ExtentRefKey(ulong paddr)
    {
        // j_phys_ext_key_t = j_key（8 字节）：type=APFS_TYPE_EXTENT(2)，obj_id=起始物理块号。
        byte[] key = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(key, (2UL << 60) | (paddr & 0x0FFFFFFFFFFFFFFFUL));
        return key;
    }

    private static byte[] PhysExtValue(ulong lenBlocks, ulong owningObjId, uint refCount)
    {
        // j_phys_ext_val_t（20 字节）：len_and_kind(kind=NEW=1，低 60 位块数)、owning_obj_id、refcnt。
        byte[] value = new byte[20];
        BinaryPrimitives.WriteUInt64LittleEndian(value, (1UL << 60) | (lenBlocks & 0x0FFFFFFFFFFFFFFFUL));
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), owningObjId);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(16), refCount);
        return value;
    }

    private static byte[] SnapshotKey(ulong xid, string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] key = new byte[10 + nameBytes.Length + 1];
        BinaryPrimitives.WriteUInt64LittleEndian(key, (1UL << 60) | (xid & 0x0FFFFFFFFFFFFFFFUL));
        BinaryPrimitives.WriteUInt16LittleEndian(key.AsSpan(8), (ushort)(nameBytes.Length + 1));
        nameBytes.CopyTo(key.AsSpan(10));
        return key;
    }

    private static byte[] SnapshotValue(ulong extentRefTreeOid, ulong sblockOid, string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] value = new byte[50 + nameBytes.Length + 1];
        BinaryPrimitives.WriteUInt64LittleEndian(value, extentRefTreeOid);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), sblockOid);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(16), 1600000000000000000);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(24), 1600000000000000000);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(40), 0x40000002);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(44), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(48), (ushort)(nameBytes.Length + 1));
        nameBytes.CopyTo(value.AsSpan(50));
        return value;
    }

    private static byte[] OmapKey(ulong oid, ulong xid)
    {
        byte[] key = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(key, oid);
        BinaryPrimitives.WriteUInt64LittleEndian(key.AsSpan(8), xid);
        return key;
    }

    private static byte[] OmapValue(ulong paddr)
    {
        byte[] value = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(value, 0);      // flags
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(4), BlockSize);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), paddr);
        return value;
    }

    /// <summary>构造 j_inode_val_t（92 字节固定头 + xfields）。</summary>
    private static byte[] InodeValue(
        ulong parentId,
        ulong privateId,
        ushort mode,
        ulong size,
        ulong allocSize,
        string name,
        uint nchildren = 1,
        bool isDirectory = false)
    {
        List<(byte type, byte[] data)> fields = new();
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        fields.Add((4, nameBytes));

        if (!isDirectory)
        {
            byte[] dstream = new byte[40];
            BinaryPrimitives.WriteUInt64LittleEndian(dstream, size);
            BinaryPrimitives.WriteUInt64LittleEndian(dstream.AsSpan(8), allocSize);
            fields.Add((8, dstream));
        }

        int entriesEnd = 4 + (fields.Count * 4);
        int used = 0;
        foreach (var field in fields)
        {
            used += Align8(field.data.Length);
        }

        byte[] value = new byte[92 + entriesEnd + used];
        BinaryPrimitives.WriteUInt64LittleEndian(value, parentId);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(8), privateId);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(16), 1600000000000000000);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(24), 1600000000000000000);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(32), 1600000000000000000);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(40), 1600000000000000000);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(48), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(56), nchildren);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(60), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(64), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(68), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(72), 501);
        BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(76), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(80), mode);
        BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(84), size);

        // xfields 区
        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(92), (ushort)fields.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(94), (ushort)used);

        int dataCursor = 92 + entriesEnd;
        for (int i = 0; i < fields.Count; i++)
        {
            int entryOffset = 92 + 4 + (i * 4);
            value[entryOffset] = fields[i].type;
            value[entryOffset + 1] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(entryOffset + 2), (ushort)fields[i].data.Length);
            fields[i].data.CopyTo(value.AsSpan(dataCursor));
            dataCursor = Align8(dataCursor + fields[i].data.Length);
        }

        return value;
    }

    // ------------------------------------------------------------------
    // 基础写入辅助
    // ------------------------------------------------------------------

    private static void WriteObjHeader(byte[] block, ulong oid, ulong xid, uint type, uint subtype)
    {
        // 校验和字段（0..8）由 Fletcher64.Write 在末尾回填。
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(8), oid);
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(16), xid);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(24), type);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(28), subtype);
    }

    private static void U16(byte[] block, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(offset), value);

    private static void U32(byte[] block, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(offset), value);

    private static void U64(byte[] block, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(offset), value);

    private static byte[] U64(ulong value)
    {
        byte[] buffer = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        return buffer;
    }

    private static int Align8(int value) => (value + 7) & ~7;

    /// <summary>节点标志常量（与生产代码解耦，避免测试直接依赖被测枚举）。</summary>
    [Flags]
    internal enum ApfsConstantsFlags : ushort
    {
        None = 0,
        Root = 0x0001,
        Leaf = 0x0002,
        FixedKv = 0x0004,
    }
}
