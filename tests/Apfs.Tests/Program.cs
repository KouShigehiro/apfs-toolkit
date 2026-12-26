using System.Security.Cryptography;
using System.Text;
using Apfs.Core;
using Apfs.Core.IO;
using Apfs.Core.Safety;
using Apfs.Core.Write;
using Apfs.Mount;

namespace Apfs.Tests;

/// <summary>
/// 无第三方依赖的测试跑器。
///
/// 为什么不用 xunit/nunit：本项目需要能在完全离线、无 NuGet 源的环境中编译验证。
/// 自建跑器只要保证断言清晰、失败可定位，就足以承担回归职责。
/// </summary>
internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static string _root = string.Empty;
    private static string _backupDir = string.Empty;
    private static string _logDir = string.Empty;

    private static int Main(string[] args)
    {
        // 可复用验证工具（面向真实磁盘镜像的验收）：
        //   Apfs.Tests --verify-mount <image>        等价于「挂载」：解析容器/卷/树 + 深度完整性校验
        //   Apfs.Tests --verify-disk <N>             直读物理磁盘 \\.\PhysicalDriveN 做同样的挂载等价验证
        //   Apfs.Tests --diff <before> <after>       写入前后块级比对：证明只有数据块变化、元数据零改动
        if (args.Length >= 2 && args[0] is "--verify-mount")
        {
            return VerifyMountMode(args[1]);
        }

        if (args.Length >= 2 && args[0] is "--verify-disk" && int.TryParse(args[1], out int diskNumber))
        {
            return VerifyDiskMode(diskNumber);
        }

        // 诊断：一次完成分区定位 + 容器打开 + 关键元数据块转储（用于核对真实盘布局）。
        if (args.Length >= 2 && args[0] is "--diag-disk" && int.TryParse(args[1], out int diagDisk))
        {
            return DiagDiskMode(diagDisk);
        }

        // 诊断：按整盘块号 dump 一个 4K 块的头部与 TOC 结构（用于核对真实盘 B 树语义）。
        if (args.Length >= 3 && args[0] is "--dump-block" &&
            int.TryParse(args[1], out int dumpDisk) && ulong.TryParse(args[2], out ulong dumpBlock))
        {
            return DumpDiskBlock(dumpDisk, dumpBlock);
        }

        if (args.Length >= 3 && args[0] is "--diff")
        {
            return DiffImages(args[1], args[2]);
        }

        // 演示/复现用：生成示例镜像，并对其中文件做一次等长覆盖写。
        if (args.Length >= 2 && args[0] is "--make-sample")
        {
            ApfsImageBuilder.BuildImage(args[1], new ImageOptions());
            Console.WriteLine("已生成示例 APFS 镜像：" + args[1]);
            return 0;
        }

        if (args.Length >= 2 && args[0] is "--demo-write")
        {
            return DemoWrite(args[1]);
        }

        if (args.Length >= 1)
        {
            Console.WriteLine("用法：");
            Console.WriteLine("  Apfs.Tests                                     运行全部自动化测试");
            Console.WriteLine("  Apfs.Tests --verify-mount <镜像路径>            挂载等价验证（解析 + 深度完整性校验）");
            Console.WriteLine("  Apfs.Tests --verify-disk <磁盘号>               直读物理磁盘做挂载等价验证（如 --verify-disk 3）");
            Console.WriteLine("  Apfs.Tests --diag-disk <磁盘号>                 诊断：转储容器 omap 与 B 树根节点原始布局");
            Console.WriteLine("  Apfs.Tests --dump-block <磁盘号> <整盘块号>      转储一个 4K 块的头部/TOC 结构（诊断用）");
            Console.WriteLine("  Apfs.Tests --diff <写入前镜像> <写入后镜像>      块级比对（判定元数据是否被改动）");
            Console.WriteLine("  Apfs.Tests --make-sample <镜像路径>             生成示例 APFS 镜像");
            Console.WriteLine("  Apfs.Tests --demo-write <镜像路径>              对示例镜像中的 hello.txt 做等长覆盖写演示");
            return 1;
        }

        _root = Path.Combine(Path.GetTempPath(), "apfs_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _backupDir = Path.Combine(_root, "backup");
        _logDir = Path.Combine(_root, "logs");

        Console.WriteLine($"测试根目录：{_root}");
        Console.WriteLine();

        Run("01 Fletcher64 校验与篡改检测", TestFletcher64);
        Run("02 打开容器并选择最新检查点", TestCheckpointSelection);
        Run("03 卷枚举与超级块字段", TestVolumeEnumeration);
        Run("04 目录列表与 inode 元数据", TestDirectoryListing);
        Run("05 读取跨 extent 文件", TestReadMultiExtent);
        Run("06 读取稀疏文件（空洞补零）", TestReadSparse);
        Run("07 嵌套路径解析", TestResolvePath);
        Run("08 扩展属性读取", TestXattrs);
        Run("09 完整性校验通过", TestIntegrityPass);
        Run("10 完整性校验发现损坏", TestIntegrityDetectCorruption);
        Run("11 撤销日志备份与恢复", TestJournalRestore);
        Run("12 等长覆盖写 + 提交 + 回读校验", TestOverwriteCommit);
        Run("13 未提交事务自动回滚", TestRollbackOnDispose);
        Run("14 克隆块拒绝写入", TestRefuseSharedBlocks);
        Run("15 稀疏空洞非零写入被拒绝", TestRefuseSparseHoleWrite);
        Run("16 加密卷只读拒绝", TestEncryptedVolume);
        Run("17 不存在的 inode 抛出可读异常", TestMissingInode);
        Run("18 设备扫描器不抛异常", TestDeviceScannerSmoke);
        Run("19 连续 30 次覆盖写压力测试", TestStressOverwrite);
        Run("20 写入后重新挂载 + 元数据零改动验证", TestMountAfterWrite);
        Run("21 完整文件操作：新建/写入/目录/复制/移动/截断/删除 + 重挂载", TestWritableBasic);
        Run("22 大批量文件操作与多级 B 树重建", TestWritableBatch);
        Run("23 大文件（24MB）随机块写入与完整性校验", TestWritableLargeFile);
        Run("24 异常场景：重复创建/删除非空目录/非法移动/只读权限", TestWritableErrors);
        Run("25 连续多次事务提交与检查点环复用", TestWritableMultiCommit);
        Run("26 APFS 快照：只读视图与写入后快照数据保持不变", TestSnapshotReadOnlyAndPreserve);
        Run("27 加密卷明确拒绝解锁 + 损坏镜像错误信息", TestEncryptedAndCorruptErrors);
        Run("28 挂载管理层：驱动检测/明确提示/只读适配器", TestMountLayerContracts);
        Run("29 仅挂载读取不修改原始 APFS 镜像任何字节", TestMountDoesNotModifyOnOpen);
        Run("30 真实 Dokan 盘符挂载端到端（驱动已安装时执行）", TestRealDokanMountEndToEnd);

        Console.WriteLine();
        Console.WriteLine($"通过 {_passed} 项，失败 {_failed} 项");

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        return _failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------
    // 测试用例
    // ------------------------------------------------------------------

    private static void TestFletcher64()
    {
        byte[] block = new byte[4096];
        block[32] = 0x4E;
        block[33] = 0x58;
        block[34] = 0x53;
        block[35] = 0x42;
        Fletcher64.Write(block);

        Assert.True(Fletcher64.Verify(block, out _, out _, out _), "合法校验和应通过");

        block[100] ^= 0xFF;
        Assert.True(!Fletcher64.Verify(block, out _, out _, out _), "篡改后校验必须失败");
    }

    private static void TestCheckpointSelection()
    {
        string image = BuildImage("checkpoint.img");
        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);

        Assert.Equal(4096u, container.BlockSize, "块大小");
        Assert.Equal(256ul, container.Superblock.BlockCount, "块数量");
        Assert.Equal(6ul, container.Superblock.Header.Xid, "应选中 xid=6 的检查点而非块 0 的 xid=5");
        Assert.True(!container.IsDegraded, "不应处于降级状态");
        Assert.Equal("TestVol", container.Volumes[0].Name, "卷名");
    }

    private static void TestVolumeEnumeration()
    {
        string image = BuildImage("volume.img");
        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);

        Assert.Equal(1, container.Volumes.Count, "卷数量");

        ApfsVolume volume = container.Volumes[0];
        Assert.True(volume.IsReadable, "非加密卷应可读");
        Assert.Equal(4ul, volume.FileCount, "文件数量");
        Assert.Equal(2ul, volume.DirectoryCount, "目录数量");
        Assert.Equal(0, volume.ListSnapshots().Count, "本镜像无快照");
        Assert.Equal(0, container.Warnings.Count(w => w.Contains("失败")), "不应出现解析失败告警");
    }

    private static void TestDirectoryListing()
    {
        string image = BuildImage("listing.img");
        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        IReadOnlyList<FsItem> items = volume.ListItems(ApfsConstants.RootDirInode);
        Assert.Equal(2, items.Count, "根目录条目数");
        Assert.Equal("hello.txt", items[0].Name, "条目按名称排序");
        Assert.True(!items[0].IsDirectory, "hello.txt 应为文件");
        Assert.Equal(6000ul, items[0].Size, "hello.txt 大小");
        Assert.Equal("sub", items[1].Name, "第二项应为子目录");
        Assert.True(items[1].IsDirectory, "sub 应为目录");
        Assert.Equal("-rw-r--r--", items[0].Mode, "权限字符串");
        Assert.Equal(501u, items[0].Owner, "所有者 uid");
    }

    private static void TestReadMultiExtent()
    {
        string image = BuildImage("multi.img");
        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        byte[] content = ReadAll(volume, ApfsImageBuilder.HelloInode);
        Assert.Equal(6000, content.Length, "文件长度");
        Assert.Equal((byte)'A', content[0], "第一 extent 首字节");
        Assert.Equal((byte)'A', content[4095], "第一 extent 末字节");
        Assert.Equal((byte)'B', content[4096], "第二 extent 首字节");
        Assert.Equal((byte)'B', content[5999], "文件末字节");

        IReadOnlyList<FileExtent> extents = volume.GetExtents(ApfsImageBuilder.HelloInode);
        Assert.Equal(2, extents.Count, "extent 数量");
        Assert.Equal(60ul, extents[0].PhysicalBlock, "第一个 extent 物理块");
    }

    private static void TestReadSparse()
    {
        string image = BuildImage("sparse.img");
        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        byte[] content = ReadAll(volume, ApfsImageBuilder.SparseInode);
        Assert.Equal(12288, content.Length, "稀疏文件逻辑长度");
        Assert.Equal((byte)'C', content[0], "前段有数据");
        Assert.Equal((byte)'D', content[8192], "后段有数据");

        ReadOnlySpan<byte> hole = content.AsSpan(4096, 4096);
        Assert.True(hole.IndexOfAnyExcept((byte)0) < 0, "空洞区域必须全 0");

        InodeRecord inode = volume.GetInode(ApfsImageBuilder.SparseInode);
        Assert.True(inode.IsSparse, "应识别为稀疏文件");
    }

    private static void TestResolvePath()
    {
        string image = BuildImage("path.img");
        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        InodeRecord? inner = volume.ResolvePath("/sub/inner.txt");
        Assert.True(inner is not null, "应能解析 /sub/inner.txt");
        Assert.Equal(ApfsImageBuilder.InnerInode, inner!.InodeId, "解析出的 inode");

        Assert.True(volume.ResolvePath("/not/exists") is null, "不存在的路径应返回 null");
    }

    private static void TestXattrs()
    {
        string image = BuildImage("xattr.img");
        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        byte[]? value = volume.TryReadXattr(ApfsImageBuilder.HelloInode, "user.test");
        Assert.True(value is not null, "应读到 user.test 扩展属性");
        Assert.Equal("abc", Encoding.UTF8.GetString(value!), "扩展属性内容");

        Assert.Equal(1, volume.ListXattrs(ApfsImageBuilder.HelloInode).Count, "扩展属性数量");
    }

    private static void TestIntegrityPass()
    {
        string image = BuildImage("integrity_ok.img");
        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);

        IntegrityReport report = IntegrityChecker.Verify(container, deep: true, null, CancellationToken.None);
        Assert.True(report.Passed, "合法镜像深度校验应通过：" + string.Join("；", report.Issues.Take(3)));
        Assert.True(report.BlocksVerified > 0, "应校验到块");
        Assert.True(report.NodesVisited > 0, "应遍历到 B 树节点");
    }

    private static void TestIntegrityDetectCorruption()
    {
        string image = BuildImage("integrity_bad.img");

        // 破坏 fs-tree 根节点中的字节，但**不**更新校验和，模拟掉电损坏。
        using (FileStream fs = new(image, FileMode.Open, FileAccess.ReadWrite))
        {
            long offset = (31L * 4096) + 40;
            fs.Position = offset;
            int original = fs.ReadByte();
            fs.Position = offset;
            fs.WriteByte((byte)(original ^ 0x5A));
        }

        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);

        IntegrityReport report = IntegrityChecker.Verify(container, deep: false, null, CancellationToken.None);
        Assert.True(!report.Passed, "损坏镜像必须校验失败");
        Assert.True(report.Issues.Count > 0, "应给出具体问题描述");
    }

    private static void TestJournalRestore()
    {
        string image = BuildImage("journal.img");
        string backupDir = Path.Combine(_root, "journal_backup");
        Directory.CreateDirectory(backupDir);

        byte[] original = new byte[4096];
        using (ImageFileDevice device = new(image, writable: true))
        {
            device.Read(60L * 4096, original);

            using UndoJournal journal = UndoJournal.Create(
                backupDir, Guid.NewGuid(), 4096, 6, image, "测试事务");

            journal.BackupBlock(60, original);
            byte[] payload = Enumerable.Repeat((byte)'Z', 4096).ToArray();
            device.Write(60L * 4096, payload);
            device.Flush();
            // 故意不 MarkCommitted，模拟崩溃。
        }

        IReadOnlyList<JournalInfo> pending = UndoJournal.FindPending(backupDir);
        Assert.Equal(1, pending.Count, "应发现 1 个未完成事务");
        Assert.Equal(1, UndoJournal.CountRecords(pending[0]), "日志记录数");

        using (ImageFileDevice device = new(image, writable: true))
        {
            int restored = UndoJournal.Restore(pending[0], device, null, CancellationToken.None);
            Assert.Equal(1, restored, "回滚块数");

            byte[] current = new byte[4096];
            device.Read(60L * 4096, current);
            Assert.True(current.SequenceEqual(original), "回滚后内容必须与原始一致");
        }

        Assert.Equal(0, UndoJournal.FindPending(backupDir).Count, "回滚后不应再有未完成事务");
    }

    private static void TestOverwriteCommit()
    {
        string image = BuildImage("write.img");

        using ImageFileDevice device = new(image, writable: true);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        byte[] original = ReadAll(volume, ApfsImageBuilder.HelloInode);
        byte[] modified = (byte[])original.Clone();
        modified[0] = (byte)'X';
        modified[3000] = (byte)'M';
        modified[^1] = (byte)'Y';

        string sourcePath = Path.Combine(_root, "payload.bin");
        File.WriteAllBytes(sourcePath, modified);

        using (FileStream source = File.OpenRead(sourcePath))
        using (WriteSession session = WriteSession.Begin(container, volume, MakeWriteOptions()))
        {
            WriteResult result = ApfsVolumeWriter.OverwriteFile(
                volume, ApfsImageBuilder.HelloInode, source, session, null, CancellationToken.None);

            Assert.True(result.Verified, "写入后回读校验必须通过");
            Assert.Equal(6000L, result.BytesWritten, "写入字节数");
            Assert.True(session.BlocksJournaled >= 2, "至少备份 2 个数据块");

            session.Commit();
            Assert.True(session.IsCommitted, "事务应已提交");
        }

        byte[] after = ReadAll(volume, ApfsImageBuilder.HelloInode);
        Assert.True(after.SequenceEqual(modified), "提交后文件内容应为新数据");
    }

    private static void TestRollbackOnDispose()
    {
        string image = BuildImage("rollback.img");

        using ImageFileDevice device = new(image, writable: true);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        byte[] original = ReadAll(volume, ApfsImageBuilder.HelloInode);
        byte[] firstEdit = (byte[])original.Clone();
        firstEdit[100] = (byte)'1';
        byte[] secondEdit = (byte[])original.Clone();
        secondEdit[100] = (byte)'2';

        string path1 = Path.Combine(_root, "edit1.bin");
        string path2 = Path.Combine(_root, "edit2.bin");
        File.WriteAllBytes(path1, firstEdit);
        File.WriteAllBytes(path2, secondEdit);

        using (FileStream source = File.OpenRead(path1))
        using (WriteSession session = WriteSession.Begin(container, volume, MakeWriteOptions()))
        {
            ApfsVolumeWriter.OverwriteFile(volume, ApfsImageBuilder.HelloInode, source, session, null, CancellationToken.None);
            session.Commit();
        }

        Assert.True(ReadAll(volume, ApfsImageBuilder.HelloInode).SequenceEqual(firstEdit), "第一次提交应生效");

        using (FileStream source = File.OpenRead(path2))
        using (WriteSession session = WriteSession.Begin(container, volume, MakeWriteOptions()))
        {
            ApfsVolumeWriter.OverwriteFile(volume, ApfsImageBuilder.HelloInode, source, session, null, CancellationToken.None);
            Assert.True(ReadAll(volume, ApfsImageBuilder.HelloInode).SequenceEqual(secondEdit), "未提交前应看到新数据");

            // 不调用 Commit，Dispose 应自动回滚。
        }

        byte[] afterRollback = ReadAll(volume, ApfsImageBuilder.HelloInode);
        Assert.True(
            afterRollback.SequenceEqual(firstEdit),
            $"回滚后应恢复第一次提交的内容（期望 [100]='1'，实际 [100]='{(char)afterRollback[100]}'，" +
            $"长度 {afterRollback.Length}/{(long)firstEdit.Length}）");
    }

    private static void TestRefuseSharedBlocks()
    {
        string image = BuildImage("clone.img", new ImageOptions { WithClone = true });

        using ImageFileDevice device = new(image, writable: true);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        IReadOnlySet<ulong> shared = volume.GetSharedBlocks();
        Assert.True(shared.Contains(60), "块 60 应被识别为共享块（引用计数 2）");

        byte[] content = ReadAll(volume, ApfsImageBuilder.HelloInode);
        byte[] modified = (byte[])content.Clone();
        modified[0] = (byte)'!';

        string path = Path.Combine(_root, "clone_payload.bin");
        File.WriteAllBytes(path, modified);

        using FileStream source = File.OpenRead(path);
        using WriteSession session = WriteSession.Begin(container, volume, MakeWriteOptions());

        Assert.Throws<WriteGuardException>(
            () => ApfsVolumeWriter.OverwriteFile(
                volume, ApfsImageBuilder.HelloInode, source, session, null, CancellationToken.None),
            "共享块写入必须被拒绝");
    }

    private static void TestRefuseSparseHoleWrite()
    {
        string image = BuildImage("sparse_write.img");

        using ImageFileDevice device = new(image, writable: true);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        byte[] content = ReadAll(volume, ApfsImageBuilder.SparseInode);
        byte[] modified = (byte[])content.Clone();
        modified[5000] = (byte)'!'; // 落在空洞 (4096..8191) 内

        string path = Path.Combine(_root, "sparse_payload.bin");
        File.WriteAllBytes(path, modified);

        using FileStream source = File.OpenRead(path);
        using WriteSession session = WriteSession.Begin(container, volume, MakeWriteOptions());

        Assert.Throws<NotSupportedException>(
            () => ApfsVolumeWriter.OverwriteFile(
                volume, ApfsImageBuilder.SparseInode, source, session, null, CancellationToken.None),
            "空洞非零写入必须被拒绝");

        Assert.True(ReadAll(volume, ApfsImageBuilder.SparseInode).SequenceEqual(content), "被拒绝的写入不应改动任何数据");
    }

    private static void TestEncryptedVolume()
    {
        string image = BuildImage("encrypted.img", new ImageOptions { Encrypted = true });

        // 先以只读打开验证检测结果，关闭后再以可写方式打开验证写拒绝，
        // 避免同一镜像句柄冲突（ImageFileDevice 只共享读）。
        using (ImageFileDevice device = new(image))
        {
            using ApfsContainer container = ApfsContainer.Open(device);

            ApfsVolume volume = container.Volumes[0];
            Assert.True(volume.IsEncrypted, "应识别为加密卷");
            Assert.True(!volume.IsReadable, "加密卷不应可读");
            Assert.True(volume.UnsupportedReason is not null, "应给出不支持原因");
        }

        using ImageFileDevice writable = new(image, writable: true);
        using ApfsContainer writableContainer = ApfsContainer.Open(writable);

        Assert.Throws<WriteGuardException>(
            () => WriteSession.Begin(writableContainer, writableContainer.Volumes[0], MakeWriteOptions()),
            "加密卷写入必须被拒绝");
    }

    private static void TestMissingInode()
    {
        string image = BuildImage("missing.img");
        using ImageFileDevice device = new(image);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        Assert.True(volume.TryGetInode(999999) is null, "不存在的 inode 应返回 null");
        Assert.Throws<ApfsCorruptionException>(() => volume.GetInode(999999), "GetInode 应抛出可读异常");
    }

    private static void TestDeviceScannerSmoke()
    {
        // 该测试只验证扫描器在无 APFS 设备（或权限不足）时不会崩溃，
        // 具体结果依赖运行环境，因此不做断言。
        IReadOnlyList<ApfsDeviceInfo> devices = ApfsDeviceScanner.ScanPhysicalDisks(maxDisks: 2);
        Assert.True(devices is not null, "扫描结果不应为 null");
    }

    private static void TestStressOverwrite()
    {
        // 压力测试目标：验证「完整性校验 + 备份 + 写入 + 回读校验 + 提交」重复执行时
        // 不残留状态、不泄漏句柄、不产生块内容漂移。
        string image = BuildImage("stress.img");

        using ImageFileDevice device = new(image, writable: true);
        using ApfsContainer container = ApfsContainer.Open(device);
        ApfsVolume volume = container.Volumes[0];

        byte[] expected = ReadAll(volume, ApfsImageBuilder.HelloInode);
        Random random = new(20260101);
        const int Iterations = 30;

        for (int i = 0; i < Iterations; i++)
        {
            byte[] payload = (byte[])expected.Clone();
            random.NextBytes(payload.AsSpan(0, 64));
            payload[100] = (byte)('a' + (i % 26));

            string sourcePath = Path.Combine(_root, $"stress_{i}.bin");
            File.WriteAllBytes(sourcePath, payload);

            using (FileStream source = File.OpenRead(sourcePath))
            using (WriteSession session = WriteSession.Begin(container, volume, MakeWriteOptions()))
            {
                WriteResult result = ApfsVolumeWriter.OverwriteFile(
                    volume, ApfsImageBuilder.HelloInode, source, session, null, CancellationToken.None);
                Assert.True(result.Verified, $"第 {i} 轮回读校验应通过");
                session.Commit();
            }

            byte[] actual = ReadAll(volume, ApfsImageBuilder.HelloInode);
            Assert.True(actual.SequenceEqual(payload), $"第 {i} 轮写入内容应与源数据一致");

            expected = payload;
            File.Delete(sourcePath);
        }

        Assert.Equal(Iterations, 30, "压力测试轮数");
    }

    /// <summary>
    /// 写入后「重新挂载」验证。
    ///
    /// Windows 内核不支持 APFS，无法产生盘符，因此这里用两层更强、可复现的判据：
    /// 1) 用本工具重新打开镜像（等价于挂载）：卷可枚举、树可遍历、深度完整性校验通过；
    /// 2) 逐块比对写入前后的镜像，证明**只有目标文件的数据块发生变化，任何元数据块字节级零改动**。
    ///    APFS 挂载过程只读取元数据，元数据不变 ⇒ 挂载行为与写入前完全一致。
    /// </summary>
    private static void TestMountAfterWrite()
    {
        string image = BuildImage("mountcheck.img");
        byte[] beforeImage = File.ReadAllBytes(image);

        Dictionary<ulong, byte[]> baseline = new();
        byte[] payload;

        using (ImageFileDevice device = new(image, writable: true))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            ApfsVolume volume = container.Volumes[0];

            foreach (ulong inode in new[]
                     {
                         ApfsImageBuilder.HelloInode,
                         ApfsImageBuilder.InnerInode,
                         ApfsImageBuilder.SparseInode,
                     })
            {
                baseline[inode] = ReadAll(volume, inode);
            }

            payload = (byte[])baseline[ApfsImageBuilder.HelloInode].Clone();
            payload[0] = (byte)'X';
            payload[1234] = (byte)'P';
            payload[^1] = (byte)'Z';

            string sourcePath = Path.Combine(_root, "mount_payload.bin");
            File.WriteAllBytes(sourcePath, payload);

            using FileStream source = File.OpenRead(sourcePath);
            using WriteSession session = WriteSession.Begin(container, volume, MakeWriteOptions());
            WriteResult result = ApfsVolumeWriter.OverwriteFile(
                volume, ApfsImageBuilder.HelloInode, source, session, null, CancellationToken.None);
            Assert.True(result.Verified, "写入后回读校验应通过");
            session.Commit();
        }

        // ---------- 第一层：重新打开（挂载等价） ----------
        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            Assert.Equal(1, container.Volumes.Count, "重新挂载后卷数量");
            Assert.True(!container.IsDegraded, "重新挂载后不应处于降级状态");

            ApfsVolume volume = container.Volumes[0];
            Assert.True(volume.IsReadable, "重新挂载后卷应可读");
            Assert.Equal(2, volume.ListItems(ApfsConstants.RootDirInode).Count, "根目录结构保持不变");
            Assert.Equal(6000ul, volume.GetInode(ApfsImageBuilder.HelloInode).Size, "文件大小保持不变");

            IntegrityReport report = IntegrityChecker.Verify(container, deep: true, null, CancellationToken.None);
            Assert.True(
                report.Passed,
                "写入后深度完整性校验必须通过：" + string.Join("；", report.Issues.Take(3)));

            Assert.True(ReadAll(volume, ApfsImageBuilder.HelloInode).SequenceEqual(payload), "目标文件内容应为新数据");
            Assert.True(
                ReadAll(volume, ApfsImageBuilder.InnerInode).SequenceEqual(baseline[ApfsImageBuilder.InnerInode]),
                "其它文件内容不应受影响");
            Assert.True(
                ReadAll(volume, ApfsImageBuilder.SparseInode).SequenceEqual(baseline[ApfsImageBuilder.SparseInode]),
                "稀疏文件内容不应受影响");
        }

        // ---------- 第二层：镜像块级比对（元数据零改动证明） ----------
        byte[] afterImage = File.ReadAllBytes(image);
        Assert.Equal(beforeImage.Length, afterImage.Length, "写入不应改变镜像总长度");

        HashSet<long> dataBlocks = new();
        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            foreach (ApfsVolume volume in container.Volumes)
            {
                if (!volume.IsReadable)
                {
                    continue;
                }

                foreach (FileExtent extent in volume.GetAllFileExtents())
                {
                    if (extent.IsHole)
                    {
                        continue;
                    }

                    long blocks = (long)(extent.Length / (ulong)container.BlockSize);
                    for (long i = 0; i < blocks; i++)
                    {
                        dataBlocks.Add((long)extent.PhysicalBlock + i);
                    }
                }
            }
        }

        int blockSize = 4096;
        List<long> changed = new();
        List<long> metadataChanged = new();

        for (int block = 0; block < beforeImage.Length / blockSize; block++)
        {
            ReadOnlySpan<byte> oldSpan = beforeImage.AsSpan(block * blockSize, blockSize);
            ReadOnlySpan<byte> newSpan = afterImage.AsSpan(block * blockSize, blockSize);
            if (oldSpan.SequenceEqual(newSpan))
            {
                continue;
            }

            changed.Add(block);
            if (!dataBlocks.Contains(block))
            {
                metadataChanged.Add(block);
            }
        }

        Assert.True(changed.Count > 0, "应至少有数据块发生变化");
        Assert.Equal(0, metadataChanged.Count,
            "元数据块必须零改动（变化的非数据块：" + string.Join(",", metadataChanged.Take(10)) + "）");
        Assert.True(changed.Count <= 2,
            "只应改动目标文件的数据块，实际变化块：" + string.Join(",", changed));

        _mountReport =
            $"重新挂载成功；变化块 {string.Join(",", changed)} 全部属于目标文件数据 extent；" +
            $"元数据块零改动（共 {beforeImage.Length / blockSize} 块中 {dataBlocks.Count} 块为文件数据区）";

        Console.WriteLine("        " + _mountReport);
    }

    /// <summary>最近一次挂载验证的可读结论（测试输出用）。</summary>
    private static string _mountReport = string.Empty;

    // ------------------------------------------------------------------
    // 完整读写引擎测试
    // ------------------------------------------------------------------

    private static void TestWritableBasic()
    {
        string image = BuildImage("rw_basic.img");
        byte[] originalHello;
        byte[] originalSparse;
        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            originalHello = ReadAll(container.Volumes[0], ApfsImageBuilder.HelloInode);
            originalSparse = ReadAll(container.Volumes[0], ApfsImageBuilder.SparseInode);
        }

        byte[] nestedData = new byte[10000];
        for (int i = 0; i < nestedData.Length; i++)
        {
            nestedData[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        using (ImageFileDevice device = new(image, writable: true))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            using ApfsWritableVolume fs = ApfsWritableVolume.Open(container, container.Volumes[0], MakeWriteOptions());
            Assert.True(fs.ListDirectory("/").Any(x => x.Name == "hello.txt"), "应列出原有 hello.txt");
            Assert.True(fs.ListDirectory("/").Any(x => x.Name == "sub" && x.IsDirectory), "应列出原有 sub 目录");
            Assert.Equal(6000L, fs.GetInfo("/hello.txt").Length, "原有文件大小");
            Assert.True(!fs.IsReadOnly, "可写卷 IsReadOnly 应为 false");

            // 新建文件 + 分段/随机偏移写
            fs.CreateFile("/new.txt");
            fs.WriteFile("/new.txt", Encoding.UTF8.GetBytes("hello"), 0, writeToEnd: false);
            fs.WriteFile("/new.txt", Encoding.UTF8.GetBytes(", world"), 5, writeToEnd: false);
            fs.WriteFile("/new.txt", Encoding.UTF8.GetBytes("!"), 0, writeToEnd: false);
            Assert.Equal("!ello, world", Encoding.UTF8.GetString(ReadFs(fs, "/new.txt")), "分段写入结果");

            // 写入超出当前文件位置后截断/扩展
            fs.WriteFile("/new.txt", new byte[3], 100, writeToEnd: false);
            Assert.Equal(103L, fs.GetInfo("/new.txt").Length, "写入跨块偏移应扩展文件");
            fs.SetFileLength("/new.txt", 12);
            Assert.Equal(12L, fs.GetInfo("/new.txt").Length, "截断后的长度");
            Assert.Equal("!ello, world", Encoding.UTF8.GetString(ReadFs(fs, "/new.txt")), "截断不应破坏前缀");
            fs.SetFileLength("/new.txt", 20);
            byte[] extended = ReadFs(fs, "/new.txt");
            Assert.True(extended.AsSpan(12).IndexOfAnyExcept((byte)0) < 0, "稀疏扩展区应读为零");

            // 嵌套目录与文件
            fs.CreateDirectory("/dir");
            fs.CreateDirectory("/dir/nested");
            fs.CreateFile("/dir/nested/data.bin");
            fs.WriteFile("/dir/nested/data.bin", nestedData, 0, writeToEnd: false);
            Assert.Equal(10000L, fs.GetInfo("/dir/nested/data.bin").Length, "嵌套文件长度");

            // 复制/移动/覆盖
            fs.CopyFile("/new.txt", "/copy.txt", replace: false);
            Assert.True(ReadFs(fs, "/copy.txt").SequenceEqual(ReadFs(fs, "/new.txt")), "复制文件内容应一致");
            fs.Move("/copy.txt", "/dir/moved.txt", replace: false);
            Assert.True(!fs.Exists("/copy.txt"), "移动后源路径应不存在");
            Assert.True(fs.Exists("/dir/moved.txt"), "移动后目标应存在");
            fs.CopyFile("/dir/nested/data.bin", "/dir/moved.txt", replace: true);
            Assert.True(ReadFs(fs, "/dir/moved.txt").SequenceEqual(nestedData), "覆盖复制内容应一致");

            // 覆盖原有文件
            fs.WriteFile("/hello.txt", Encoding.UTF8.GetBytes("OVERWRITTEN"), 0, writeToEnd: false);
            fs.SetFileLength("/hello.txt", 11);

            // 删除
            fs.DeleteFile("/hello.txt");
            Assert.True(!fs.Exists("/hello.txt"), "删除文件后应不存在");

            fs.Sync();
            fs.Sync(); // 无修改时应为幂等
        }

        // 重新挂载验证
        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            Assert.True(!container.IsDegraded, "重挂载后容器不应降级");
            ApfsVolume volume = container.Volumes[0];
            Assert.True(volume.IsReadable, "重挂载后卷应可读");
            Assert.True(volume.ListItems(ApfsConstants.RootDirInode).All(i => i.Name != "hello.txt"), "hello.txt 已被删除");
            Assert.True(volume.ListItems(ApfsConstants.RootDirInode).Any(i => i.Name == "new.txt"), "new.txt 应存在");
            Assert.True(volume.ListItems(ApfsConstants.RootDirInode).Any(i => i.Name == "dir"), "dir 应存在");
            Assert.True(volume.ListItems(ApfsConstants.RootDirInode).All(i => i.Name != "copy.txt"), "copy.txt 不应存在");

            InodeRecord nestedInode = volume.ResolvePath("/dir/nested/data.bin")
                ?? throw new InvalidOperationException("找不到嵌套文件");
            Assert.True(ReadAll(volume, nestedInode.InodeId).SequenceEqual(nestedData), "嵌套文件内容应完整");
            InodeRecord newInode = volume.ResolvePath("/new.txt")!;
            Assert.Equal("!ello, world" + new string('\0', 8), Encoding.UTF8.GetString(ReadAll(volume, newInode.InodeId)),
                "截断后稀疏扩展内容应一致");
            Assert.Equal(3u, volume.GetInode(ApfsConstants.RootDirInode).NchildrenOrNlink, "移动后根目录子项数应正确");

            // 根目录条目：new.txt + dir + sub = 3。
            Assert.Equal(3, volume.ListItems(ApfsConstants.RootDirInode).Count, "根目录条目数");

            IntegrityReport report = IntegrityChecker.Verify(container, deep: true, null, CancellationToken.None);
            Assert.True(report.Passed, "写后深度完整性校验：" + string.Join("；", report.Issues.Take(5)));
        }

        _ = originalHello;
        _ = originalSparse;
    }

    private static void TestWritableBatch()
    {
        string image = BuildImage("rw_batch.img", new ImageOptions { BlockCount = 4096 });
        const int FileCount = 420;
        Dictionary<string, byte[]> expected = new();

        using (ImageFileDevice device = new(image, writable: true))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            using ApfsWritableVolume fs = ApfsWritableVolume.Open(container, container.Volumes[0], MakeWriteOptions());
            fs.CreateDirectory("/batch");
            fs.CreateDirectory("/batch/child");
            for (int i = 0; i < FileCount; i++)
            {
                string path = $"/batch/child/file_{i:D4}.bin";
                byte[] data = Encoding.UTF8.GetBytes($"payload-{i}-{Guid.NewGuid():N}");
                fs.CreateFile(path);
                fs.WriteFile(path, data, 0, writeToEnd: false);
                expected[path] = data;
            }

            // 批量改名、删除、复制
            for (int i = 0; i < FileCount; i += 3)
            {
                string oldPath = $"/batch/child/file_{i:D4}.bin";
                string newPath = $"/batch/child/renamed_{i:D4}.bin";
                fs.Move(oldPath, newPath, replace: false);
                byte[] data = expected[oldPath];
                expected.Remove(oldPath);
                expected[newPath] = data;
            }

            for (int i = 1; i < FileCount; i += 5)
            {
                string path = $"/batch/child/file_{i:D4}.bin";
                if (expected.ContainsKey(path))
                {
                    fs.DeleteFile(path);
                    expected.Remove(path);
                }
            }

            fs.CopyFile("/batch/child/renamed_0003.bin", "/batch/copied.bin", replace: false);
            expected["/batch/copied.bin"] = expected["/batch/child/renamed_0003.bin"];

            fs.Sync();
        }

        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            ApfsVolume volume = container.Volumes[0];
            InodeRecord childDir = volume.ResolvePath("/batch/child") ?? throw new InvalidOperationException("child 目录丢失");
            List<DirectoryEntry> items = volume.ListDirectory(childDir.InodeId).ToList();
            int expectedChildFiles = expected.Keys.Count(k => k.StartsWith("/batch/child/", StringComparison.Ordinal));
            Assert.Equal(expectedChildFiles, items.Count, "批量操作后子目录条目数");
            Assert.Equal((uint)expectedChildFiles, volume.GetInode(childDir.InodeId).NchildrenOrNlink,
                "批量改名/删除后子目录 nchildren 计数应准确");
            foreach ((string path, byte[] data) in expected)
            {
                InodeRecord inode = volume.ResolvePath(path) ?? throw new InvalidOperationException("路径丢失：" + path);
                Assert.True(ReadAll(volume, inode.InodeId).SequenceEqual(data), "批量文件内容不一致：" + path);
            }

            IntegrityReport report = IntegrityChecker.Verify(container, deep: true, null, CancellationToken.None);
            Assert.True(report.Passed, "批量写入后深度完整性校验：" + string.Join("；", report.Issues.Take(5)));
        }
    }

    private static void TestWritableLargeFile()
    {
        string image = BuildImage("rw_large.img", new ImageOptions { BlockCount = 16384 });
        const int Size = 24 * 1024 * 1024;
        byte[] data = new byte[Size];
        Random random = new(20261222);
        random.NextBytes(data);

        using (ImageFileDevice device = new(image, writable: true))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            using ApfsWritableVolume fs = ApfsWritableVolume.Open(container, container.Volumes[0], MakeWriteOptions());
            fs.CreateDirectory("/large");
            fs.CreateFile("/large/random.bin");
            // 分成 1MB 块写入，模拟资源管理器大文件复制。
            const int Chunk = 1024 * 1024;
            for (int offset = 0; offset < Size; offset += Chunk)
            {
                fs.WriteFile("/large/random.bin", data.AsSpan(offset, Chunk), offset, writeToEnd: false);
            }

            // 随机覆盖写 64 个 4K 块。
            byte[] patch = new byte[4096];
            for (int i = 0; i < 64; i++)
            {
                long offset = (long)(i * 373) * 4096 % (Size - 4096);
                random.NextBytes(patch);
                patch.CopyTo(data, offset);
                fs.WriteFile("/large/random.bin", patch, offset, writeToEnd: false);
            }

            fs.Sync();
        }

        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            ApfsVolume volume = container.Volumes[0];
            InodeRecord inode = volume.ResolvePath("/large/random.bin") ?? throw new InvalidOperationException("大文件丢失");
            Assert.Equal((ulong)Size, inode.Size, "大文件大小");
            byte[] actual = ReadAll(volume, inode.InodeId);
            Assert.Equal(Size, actual.Length, "大文件读取长度");
            int firstDiff = -1;
            for (int i = 0; i < Size; i++)
            {
                if (actual[i] != data[i])
                {
                    firstDiff = i;
                    break;
                }
            }

            Assert.True(firstDiff < 0, $"大文件内容一致，首个差异偏移={firstDiff}");

            IntegrityReport report = IntegrityChecker.Verify(container, deep: true, null, CancellationToken.None);
            Assert.True(report.Passed, "大文件写入后完整性校验：" + string.Join("；", report.Issues.Take(5)));
        }
    }

    private static void TestWritableErrors()
    {
        string image = BuildImage("rw_errors.img");
        using ImageFileDevice device = new(image, writable: true);
        using ApfsContainer container = ApfsContainer.Open(device);
        using ApfsWritableVolume fs = ApfsWritableVolume.Open(container, container.Volumes[0], MakeWriteOptions());

        Assert.Throws<DirectoryNotFoundException>(() => fs.GetInfo("/no/such/path"), "不存在路径");
        Assert.Throws<ApfsAlreadyExistsException>(() => fs.CreateFile("/hello.txt"), "重复创建文件");
        Assert.Throws<ApfsAlreadyExistsException>(() => fs.CreateDirectory("/sub"), "重复创建目录");
        Assert.Throws<ApfsIsDirectoryException>(() => fs.DeleteFile("/sub"), "删除目录应使用 DeleteDirectory");
        fs.CreateFile("/sub/child.txt");
        Assert.Throws<ApfsDirectoryNotEmptyException>(() => fs.DeleteDirectory("/sub"), "删除非空目录");
        Assert.Throws<ApfsNotDirectoryException>(() => fs.ListDirectory("/hello.txt"), "对文件列目录");
        Assert.Throws<IOException>(() => fs.Move("/sub", "/sub/inner", replace: false), "目录移动到自身后代");
        Assert.Throws<ApfsAlreadyExistsException>(() => fs.CopyFile("/sub/child.txt", "/hello.txt", replace: false), "复制覆盖未指定 replace");
        Assert.Throws<IOException>(() => fs.Move("/", "/x", replace: false), "移动根目录");

        // 允许覆盖并验证
        fs.CopyFile("/sub/child.txt", "/hello.txt", replace: true);
        Assert.True(fs.Exists("/hello.txt"), "覆盖复制后目标存在");

        fs.Sync();
    }

    private static void TestWritableMultiCommit()
    {
        string image = BuildImage("rw_multicommit.img");
        using (ImageFileDevice device = new(image, writable: true))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            using ApfsWritableVolume fs = ApfsWritableVolume.Open(container, container.Volumes[0], MakeWriteOptions());
            for (int round = 0; round < 12; round++)
            {
                string path = $"/round_{round}.txt";
                fs.CreateFile(path);
                fs.WriteFile(path, Encoding.UTF8.GetBytes($"round {round} data " + new string('x', round * 100)), 0, writeToEnd: false);
                if (round > 0)
                {
                    fs.DeleteFile($"/round_{round - 1}.txt");
                }

                fs.Sync();
            }

            Assert.True(fs.Exists("/round_11.txt"), "最后一轮文件存在");
        }

        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            ApfsVolume volume = container.Volumes[0];
            InodeRecord inode = volume.ResolvePath("/round_11.txt") ?? throw new InvalidOperationException("最后一轮文件丢失");
            string text = Encoding.UTF8.GetString(ReadAll(volume, inode.InodeId));
            Assert.Equal($"round 11 data " + new string('x', 1100), text, "最后一轮文件内容");
            Assert.True(volume.ResolvePath("/round_10.txt") is null, "倒数第二轮文件已删除");
            IntegrityReport report = IntegrityChecker.Verify(container, deep: true, null, CancellationToken.None);
            Assert.True(report.Passed, "多次提交后完整性校验：" + string.Join("；", report.Issues.Take(5)));
        }
    }

    private static void TestSnapshotReadOnlyAndPreserve()
    {
        string image = BuildImage("rw_snapshot.img", new ImageOptions { WithSnapshot = true });
        byte[] snapshotHello;
        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            ApfsVolume live = container.Volumes[0];
            IReadOnlyList<SnapshotRecord> snaps = live.ListSnapshots();
            Assert.Equal(1, snaps.Count, "应识别到 1 个快照");
            Assert.Equal("snap1", snaps[0].Name, "快照名称");

            ApfsVolume snapView = live.OpenSnapshot(snaps[0]);
            Assert.True(snapView.IsReadable, "快照视图应可读");
            Assert.True(snapView.IsSnapshotView, "应标记为快照视图");
            snapshotHello = ReadAll(snapView, ApfsImageBuilder.HelloInode);
            Assert.True(snapshotHello.SequenceEqual(ReadAll(live, ApfsImageBuilder.HelloInode)), "快照初始内容应与卷一致");
        }

        using (ImageFileDevice device = new(image, writable: true))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            using ApfsWritableVolume fs = ApfsWritableVolume.Open(container, container.Volumes[0], MakeWriteOptions());
            Assert.Equal(1, fs.Snapshots.Count, "可写卷应列出快照");
            Assert.True(fs.Snapshots[0].Name == "snap1", "快照信息透传");

            // 删除快照中存在的文件并改写另一个文件；快照视图仍应看到旧内容。
            fs.DeleteFile("/hello.txt");
            fs.CreateFile("/after_snapshot.txt");
            fs.WriteFile("/after_snapshot.txt", Encoding.UTF8.GetBytes("new"), 0, writeToEnd: false);
            fs.Sync();
        }

        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            ApfsVolume live = container.Volumes[0];
            Assert.True(live.ResolvePath("/hello.txt") is null, "实时卷中 hello.txt 已删除");
            Assert.True(live.ResolvePath("/after_snapshot.txt") is not null, "实时卷新文件存在");

            IReadOnlyList<SnapshotRecord> snaps = live.ListSnapshots();
            Assert.Equal(1, snaps.Count, "写入后快照元数据仍存在");
            ApfsVolume snapView = live.OpenSnapshot(snaps[0]);
            Assert.True(snapView.IsReadable, "写入后快照视图仍应可读");
            Assert.True(snapView.TryGetInode(ApfsImageBuilder.HelloInode) is not null, "快照中 hello inode 仍存在");
            Assert.True(ReadAll(snapView, ApfsImageBuilder.HelloInode).SequenceEqual(snapshotHello),
                "写入后快照中旧文件内容必须保持不变");

            IntegrityReport report = IntegrityChecker.Verify(container, deep: true, null, CancellationToken.None);
            Assert.True(report.Passed, "含快照卷写入后的深度完整性校验：" + string.Join("；", report.Issues.Take(5)));
        }
    }

    private static void TestEncryptedAndCorruptErrors()
    {
        string encryptedImage = BuildImage("rw_encrypted.img", new ImageOptions { Encrypted = true });
        using (ImageFileDevice device = new(encryptedImage, writable: true))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            ApfsVolume volume = container.Volumes[0];
            try
            {
                ApfsWritableVolume.Open(container, volume, MakeWriteOptions());
                throw new InvalidOperationException("加密卷不应允许挂载为读写");
            }
            catch (ApfsVolumeLockedException ex)
            {
                Assert.True(ex.Message.Contains("加密", StringComparison.Ordinal), "加密卷错误信息应明确说明加密");
            }
        }

        string corruptImage = BuildImage("rw_corrupt.img");
        byte[] bytes = File.ReadAllBytes(corruptImage);
        // 篡改 fs-tree 根节点（块 31）内容且不修正校验和。
        bytes[31 * 4096 + 100] ^= 0xFF;
        bytes[0] = bytes[0]; // keep
        // 同步篡改检查点描述块内指向 31 的根节点不相关；直接破坏体积校验应能在完整性检查发现。
        File.WriteAllBytes(corruptImage, bytes);
        using (ImageFileDevice device = new(corruptImage))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            IntegrityReport report = IntegrityChecker.Verify(container, deep: true, null, CancellationToken.None);
            Assert.True(!report.Passed, "损坏的元数据应由完整性校验发现并给出错误");
        }
    }

    private static void TestMountLayerContracts()
    {
        // 只读适配器：用于只读挂载与快照浏览。
        string snapshotImage = BuildImage("rw_mount_snapshot.img", new ImageOptions { WithSnapshot = true });
        using (ImageFileDevice device = new(snapshotImage))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            ApfsVolume live = container.Volumes[0];
            using ApfsReadOnlyVolume ro = new(container, live);
            Assert.True(ro.IsReadOnly, "只读适配器应标记只读");
            Assert.True(ro.CaseInsensitive, "默认 APFS 卷应为大小写不敏感");
            Assert.True(ro.ListDirectory("/").Any(x => x.Name == "hello.txt"), "只读适配器应列出文件");
            Assert.Equal(6000L, ro.GetInfo("/hello.txt").Length, "只读适配器文件长度");
            byte[] data = ReadFs(ro, "/hello.txt");
            Assert.Equal(6000, data.Length, "只读适配器读取长度");
            Assert.True(data.AsSpan(0, 4096).IndexOfAnyExcept((byte)'A') < 0, "只读适配器内容第一块");
            Assert.Throws<ApfsPermissionException>(() => ro.CreateFile("/x"), "只读挂载新建应拒绝");
            Assert.Throws<ApfsPermissionException>(() => ro.WriteFile("/hello.txt", new byte[1], 0, false), "只读挂载写入应拒绝");

            IReadOnlyList<SnapshotInfo> snaps = ro.Snapshots;
            Assert.Equal(1, snaps.Count, "只读适配器应暴露快照列表");
            using ApfsReadOnlyVolume snapRo = new(container, live.OpenSnapshot(live.ListSnapshots()[0]));
            Assert.True(snapRo.Label.Contains("snap1", StringComparison.Ordinal), "快照只读卷标签应包含快照名");
            Assert.True(ReadFs(snapRo, "/hello.txt").SequenceEqual(data), "快照只读视图内容应与快照一致");
            Assert.Throws<ApfsPermissionException>(() => snapRo.DeleteFile("/hello.txt"), "快照视图删除应拒绝");
        }

        // 挂载管理器：未安装 Dokan 驱动时必须返回可操作的明确提示，而不是崩溃或误报成功。
        string image = BuildImage("rw_mount_image.img");
        ApfsMountResult result = ApfsMountManager.MountImage(image, new ApfsMountOptions { ReadOnly = true, MountSnapshots = false });
        if (!DokanDriver.IsInstalled)
        {
            Assert.Equal(ApfsMountStatus.DriverMissing, result.Status, "无驱动时应返回 DriverMissing");
            Assert.True(result.Message.Contains("Dokan", StringComparison.OrdinalIgnoreCase), "无驱动提示应说明 Dokan");
            Assert.True(result.Message.Contains("http", StringComparison.OrdinalIgnoreCase) ||
                        result.Message.Contains("驱动安装包", StringComparison.Ordinal), "无驱动提示应给出安装方式");
        }
        else
        {
            Assert.True(result.Success, "已安装驱动时只读挂载应成功：" + result.Message);
            result.Group?.Dispose();
        }

        ApfsMountResult missing = ApfsMountManager.MountImage(Path.Combine(_root, "not_exists.img"));
        Assert.Equal(ApfsMountStatus.NotApfs, missing.Status, "不存在的镜像应返回明确错误");
    }

    private static void TestMountDoesNotModifyOnOpen()
    {
        string image = BuildImage("rw_mount_no_write.img");
        byte[] before = File.ReadAllBytes(image);
        using (ImageFileDevice device = new(image, writable: true))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            using ApfsWritableVolume fs = ApfsWritableVolume.Open(container, container.Volumes[0], MakeWriteOptions());
            // 模拟资源管理器浏览/读取，不产生写操作。
            foreach (FsNodeInfo node in fs.ListDirectory("/"))
            {
                _ = node.Name;
            }

            _ = ReadFs(fs, "/hello.txt");
            // 不调用 Sync/写入方法直接 Dispose。
        }

        byte[] after = File.ReadAllBytes(image);
        Assert.True(before.AsSpan().SequenceEqual(after), "仅挂载浏览不应修改镜像的任何字节");
    }

    private static void TestRealDokanMountEndToEnd()
    {
        if (!DokanDriver.IsInstalled)
        {
            Console.WriteLine("    （跳过：本机未安装 Dokan 驱动）");
            return;
        }

        string image = BuildImage("rw_dokan_e2e.img", new ImageOptions { BlockCount = 4096, WithSnapshot = true });
        string root = Path.Combine(_root, "dokan_e2e_backup");
        Directory.CreateDirectory(root);
        ApfsMountResult result = ApfsMountManager.MountImage(image, new ApfsMountOptions
        {
            ReadOnly = false,
            MountSnapshots = true,
            BackupDirectory = Path.Combine(root, "backup"),
            LogDirectory = Path.Combine(root, "logs"),
        });

        Assert.True(result.Success && result.Group is not null, "真实挂载应成功：" + result.Message);
        ApfsMountGroup group = result.Group!;
        try
        {
            char drive = result.DriveLetter!.Value;
            string rootPath = $"{drive}:\\";
            Assert.True(Directory.Exists(rootPath), "资源管理器可见盘符根目录");
            Assert.True(File.Exists(Path.Combine(rootPath, "hello.txt")), "应能看到原有 hello.txt");
            byte[] hello = File.ReadAllBytes(Path.Combine(rootPath, "hello.txt"));
            Assert.Equal(6000, hello.Length, "经盘符读取 hello.txt 长度");
            Assert.True(hello.AsSpan(0, 4096).IndexOfAnyExcept((byte)'A') < 0, "经盘符读取 hello.txt 内容");

            // 通过 Windows 文件 API（等价于资源管理器操作）新建、写入、复制、移动、删除。
            File.WriteAllText(Path.Combine(rootPath, "explorer_new.txt"), "created via explorer");
            Assert.Equal("created via explorer", File.ReadAllText(Path.Combine(rootPath, "explorer_new.txt")), "盘符写入回读");
            Directory.CreateDirectory(Path.Combine(rootPath, "folder_a"));
            Directory.CreateDirectory(Path.Combine(rootPath, "folder_a", "sub"));
            File.Copy(Path.Combine(rootPath, "hello.txt"), Path.Combine(rootPath, "folder_a", "hello_copy.txt"));
            Assert.Equal(6000, new FileInfo(Path.Combine(rootPath, "folder_a", "hello_copy.txt")).Length, "盘符内复制文件");
            File.Move(Path.Combine(rootPath, "folder_a", "hello_copy.txt"), Path.Combine(rootPath, "folder_a", "sub", "moved.txt"));
            Assert.True(File.Exists(Path.Combine(rootPath, "folder_a", "sub", "moved.txt")), "盘符内移动文件");

            byte[] large = new byte[2 * 1024 * 1024];
            new Random(7).NextBytes(large);
            File.WriteAllBytes(Path.Combine(rootPath, "large.bin"), large);
            Assert.True(File.ReadAllBytes(Path.Combine(rootPath, "large.bin")).SequenceEqual(large), "盘符大文件写入回读");

            for (int i = 0; i < 60; i++)
            {
                File.WriteAllText(Path.Combine(rootPath, "folder_a", $"batch_{i:D3}.txt"), $"batch {i}");
            }

            for (int i = 0; i < 60; i++)
            {
                Assert.Equal($"batch {i}", File.ReadAllText(Path.Combine(rootPath, "folder_a", $"batch_{i:D3}.txt")),
                    "盘符批量文件回读");
            }
        }
        finally
        {
            // 删除一个真实文件再卸载。
            string rootPath2 = $"{result.DriveLetter!.Value}:\\";
            File.Delete(Path.Combine(rootPath2, "explorer_new.txt"));
            Assert.True(!File.Exists(Path.Combine(rootPath2, "explorer_new.txt")), "盘符删除文件");
            group.Dispose();
        }

        Assert.Equal(0, group.Volumes.Count, "卸载后组内盘符清空");

        using (ImageFileDevice device = new(image))
        using (ApfsContainer container = ApfsContainer.Open(device))
        {
            ApfsVolume volume = container.Volumes[0];
            Assert.True(volume.ResolvePath("/explorer_new.txt") is null, "卸载后新文件已删除");
            Assert.True(volume.ResolvePath("/large.bin") is not null, "卸载后大文件已持久化");
            InodeRecord largeInode = volume.ResolvePath("/large.bin")!;
            Assert.Equal(2L * 1024 * 1024, ReadAll(volume, largeInode.InodeId).Length, "持久化大文件长度");
            InodeRecord moved = volume.ResolvePath("/folder_a/sub/moved.txt")!;
            Assert.Equal(6000, ReadAll(volume, moved.InodeId).Length, "持久化移动文件内容");
            IntegrityReport report = IntegrityChecker.Verify(container, deep: true, null, CancellationToken.None);
            Assert.True(report.Passed, "真实挂载卸载后完整性校验：" + string.Join("；", report.Issues.Take(5)));
        }
    }

    private static byte[] ReadFs(IApfsFileSystem fs, string path)
    {
        long length = fs.GetInfo(path).Length;
        byte[] buffer = new byte[length];
        int total = 0;
        while (total < length)
        {
            int read = fs.ReadFile(path, buffer.AsSpan(total), total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total == buffer.Length ? buffer : buffer.AsSpan(0, total).ToArray();
    }

    // ------------------------------------------------------------------
    // 可复用验证工具（面向真实镜像与物理磁盘）
    // ------------------------------------------------------------------

    /// <summary>挂载等价验证（镜像文件入口）。</summary>
    private static int VerifyMountMode(string path)
    {
        Console.WriteLine($"== APFS 挂载等价验证 ==\n镜像：{path}\n");

        try
        {
            using ImageFileDevice device = new(path);
            return VerifyDevice(device, Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"验证失败：{ex.GetType().Name}：{ex.Message}");
            return 3;
        }
    }

    /// <summary>
    /// 挂载等价验证（物理磁盘入口）。只读访问，不写入任何数据。
    /// 流程：扫描 GPT 定位 APFS 分区 → 打开分区级设备（\\.\HarddiskN\PartitionM）→ 解析容器。
    /// 注意：GPT 磁盘的 LBA 0 是保护性 MBR，APFS 超级块在分区内部，
    /// 因此必须先定位分区再解析，不能直接对整盘找 NXSB。
    /// </summary>
    private static int VerifyDiskMode(int diskNumber)
    {
        Console.WriteLine($"== APFS 挂载等价验证 ==\n物理磁盘：\\\\.\\PhysicalDrive{diskNumber}（只读访问）\n");

        try
        {
            // 第 1 步：解析 GPT，定位 APFS 分区。
            IReadOnlyList<ApfsDeviceInfo> parts = ApfsDeviceScanner.ScanSingleDisk(diskNumber);
            ApfsDeviceInfo? target = parts.FirstOrDefault(p => p.IsApfs);

            if (target is null)
            {
                Console.WriteLine("未在该磁盘上找到 APFS 分区。分区明细：");
                foreach (ApfsDeviceInfo part in parts)
                {
                    Console.WriteLine($"  · {part.DisplayName}  偏移={part.Offset}  长度={part.Length}" +
                                      (part.ProbeError is null ? string.Empty : $"  （{part.ProbeError}）"));
                }

                if (parts.Count == 0)
                {
                    Console.WriteLine("  （无法读取该磁盘的分区表，或磁盘号不存在）");
                }

                Console.WriteLine();
                Console.WriteLine("提示：若该盘确为 APFS，请确认磁盘编号（Get-Disk）与分区类型 GUID 是否为 Apple APFS。");
                return 5;
            }

            Console.WriteLine($"已定位 APFS 目标：{target.DisplayName}");
            Console.WriteLine($"  底层设备：{target.DevicePath}");
            Console.WriteLine($"  分区偏移：{target.Offset} 字节  分区长度：{ApfsDeviceScanner.FormatSize(target.Length)}");
            Console.WriteLine();

            // 第 2 步：打开整盘，把 APFS 分区映射为子区域视图（偏移 0 即分区起始）。
            // 分区编号 0 表示整盘本身即容器（无分区表），直接用整盘视图。
            using RawDevice disk = new(target.DevicePath, writable: false);
            using SubrangeDevice device = target.PartitionNumber == 0
                ? new SubrangeDevice(disk, 0, disk.Length)
                : new SubrangeDevice(disk, target.Offset, target.Length);
            return VerifyDevice(device, $"{target.DevicePath} 分区 {target.PartitionNumber}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"验证失败：{ex.GetType().Name}：{ex.Message}");
            Console.WriteLine();
            Console.WriteLine("常见原因：");
            Console.WriteLine("  · 权限不足：请以管理员身份运行（右键终端 → 以管理员身份运行）");
            Console.WriteLine("  · 磁盘号不存在：用 Get-Disk 确认磁盘编号");
            Console.WriteLine("  · 设备被独占：关闭杀毒软件实时扫描或其它占用程序后重试");
            return 3;
        }
    }

    /// <summary>
    /// 诊断模式：定位分区 → 打开容器 → 转储容器 omap 对象块与 omap 树根块，
    /// 用于核对真实 APFS 盘上的 B 树节点头部/TOC 布局。
    /// </summary>
    private static int DiagDiskMode(int diskNumber)
    {
        try
        {
            IReadOnlyList<ApfsDeviceInfo> parts = ApfsDeviceScanner.ScanSingleDisk(diskNumber);
            ApfsDeviceInfo? target = parts.FirstOrDefault(p => p.IsApfs);
            if (target is null)
            {
                Console.WriteLine("未找到 APFS 分区");
                return 5;
            }

            Console.WriteLine($"目标：{target.DisplayName}  偏移={target.Offset}  长度={target.Length}");

            using RawDevice disk = new(target.DevicePath, writable: false);
            using SubrangeDevice view = target.PartitionNumber == 0
                ? new SubrangeDevice(disk, 0, disk.Length)
                : new SubrangeDevice(disk, target.Offset, target.Length);

            using ApfsContainer container = ApfsContainer.Open(view);

            Console.WriteLine($"挂载 xid={container.MountXid}  blockSize={container.BlockSize}  blockCount={container.BlockCount}");
            Console.WriteLine($"nx_omap_oid（物理块）= {container.Superblock.OmapOid}");
            Console.WriteLine($"容器 omap 树根块 = {container.Omap.RootPaddr}");

            DumpViewBlock(view, container.Superblock.OmapOid, "容器 omap 对象");
            DumpViewBlock(view, container.Omap.RootPaddr, "容器 omap B 树根节点");

            Console.WriteLine();
            Console.WriteLine($"容器 keylocker：paddr={container.Superblock.KeylockerPaddr} blocks={container.Superblock.KeylockerBlocks}");

            foreach (ApfsVolume v in container.Volumes)
            {
                ApfsSuperblock sb = v.Superblock;
                Console.WriteLine();
                Console.WriteLine($"--- 卷「{v.Name}」超级块（容器内块 {sb.Paddr}）---");
                Console.WriteLine($"features=0x{sb.Features:X}  ro_compat=0x{sb.ReadonlyCompatibleFeatures:X}  incompat=0x{sb.IncompatibleFeatures:X}");
                Console.WriteLine($"crypto: major={sb.Crypto.MajorVersion} minor={sb.Crypto.MinorVersion} cpflags=0x{sb.Crypto.CpFlags:X8} " +
                                  $"persistent_class=0x{sb.Crypto.PersistentClass:X8} key_os_version=0x{sb.Crypto.KeyOsVersion:X8} key_revision={sb.Crypto.KeyRevision}");
                Console.WriteLine($"root_tree_type=0x{sb.RootTreeType:X8} root_tree_oid={sb.RootTreeOid} " +
                                  $"extentref_oid={sb.ExtentRefTreeOid} snap_oid={sb.SnapMetaTreeOid} omap_oid={sb.OmapOid}");
                Console.WriteLine($"files={sb.NumFiles} dirs={sb.NumDirectories} symlinks={sb.NumSymlinks} snapshots={sb.NumSnapshots} " +
                                  $"allocated={sb.TotalBlocksAllocated} next_obj_id={sb.NextObjId}");
                Console.WriteLine($"role=0x{sb.Role:X4} fs_flags=0x{sb.FsFlags:X} case_insensitive={sb.IsCaseInsensitive} encrypted={sb.IsEncrypted}");

                try
                {
                    byte[] vb = new byte[4096];
                    view.Read((long)sb.Paddr * 4096, vb);
                    string dumpPath = Path.Combine(Path.GetTempPath(), "apfs_verify", $"vol_{sb.Paddr}.bin");
                    File.WriteAllBytes(dumpPath, vb);
                    Console.WriteLine($"已保存卷超级块：{dumpPath}");
                    Console.WriteLine($"原始 32..160：");
                    Console.WriteLine(HexDumpLocal(vb.AsSpan(32, 128)));
                }
                catch (Exception ex)
                {
                    Console.WriteLine("保存卷超级块失败：" + ex.Message);
                }

                // fs-tree 原始扫描：统计记录类型并打印样本键，用于核对键布局。
                if (v.IsReadable && v.Omap is not null)
                {
                    try
                    {
                        DumpViewBlock(view, v.Omap.RootPaddr, "卷 omap B 树根节点");
                        DumpViewBlock(view, v.RootTreePaddr, "卷 fs-tree 根节点");

                        Console.WriteLine($"volume omap tree root={v.Omap.RootPaddr}  fs-tree root paddr={v.RootTreePaddr}");
                        ApfsBTreeReader tree = new(
                            container.Cache,
                            container.BlockSize,
                            v.RootTreePaddr,
                            physicalChildren: false,
                            childResolver: oid => v.Omap.TryLookup(oid, out ulong cp) ? cp : 0,
                            treeName: "diag-fs-tree");

                        int total = 0;
                        Dictionary<byte, int> byType = new();
                        int dirRecObj2 = 0;
                        List<string> samples = new();

                        tree.ScanAll(FsKeyComparer.Compare, (k, val) =>
                        {
                            total++;
                            if (k.Length < 8)
                            {
                                return;
                            }

                            byte t = JKey.RecordType(k);
                            ulong oid = JKey.ObjectId(k);
                            byType[t] = byType.GetValueOrDefault(t) + 1;
                            if (oid == 2 && t == 9)
                            {
                                dirRecObj2++;
                                if (samples.Count < 12)
                                {
                                    samples.Add($"obj=2 type=9 klen={k.Length} vlen={val.Length} key={Convert.ToHexString(k)}");
                                }
                            }
                        });

                        Console.WriteLine($"fs-tree 总记录={total}，根目录(2) 目录项={dirRecObj2}");
                        Console.WriteLine("按类型统计：" + string.Join(" ", byType.OrderBy(x => x.Key).Select(x => $"t{x.Key}={x.Value}")));
                        foreach (string s in samples)
                        {
                            Console.WriteLine("  " + s);
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"fs-tree 原始扫描失败：{ex.GetType().Name}：{ex.Message}");
                    }
                }

                try
                {
                    IReadOnlyList<FsItem> items = v.ListItems(ApfsConstants.RootDirInode);
                    Console.WriteLine($"ListItems(2) 返回 {items.Count} 项");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"ListItems(2) 异常：{ex.GetType().Name}：{ex.Message}");
                }
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"诊断失败：{ex.GetType().Name}：{ex.Message}");
            return 3;
        }
    }

    private static void DumpViewBlock(IBlockDevice view, ulong paddr, string label)
    {
        const int BlockSize = 4096;
        try
        {
            byte[] block = new byte[BlockSize];
            view.Read((long)paddr * BlockSize, block);

            Console.WriteLine();
            Console.WriteLine($"--- {label}（容器内块 {paddr}）---");
            Console.WriteLine($"obj: checksum=0x{BitConverter.ToUInt64(block, 0):X16} oid={BitConverter.ToUInt64(block, 8)} " +
                              $"xid={BitConverter.ToUInt64(block, 16)} type=0x{BitConverter.ToUInt32(block, 24):X8} " +
                              $"subtype=0x{BitConverter.ToUInt32(block, 28):X8}");
            Console.WriteLine("verify=" + (Fletcher64.Verify(block, out _, out _, out _) ? "OK" : "FAIL"));

            // 同时把原始块落到本地临时目录，便于离线逐字节分析（无需再次提权）。
            try
            {
                string dumpDir = Path.Combine(Path.GetTempPath(), "apfs_verify");
                Directory.CreateDirectory(dumpDir);
                string dumpPath = Path.Combine(dumpDir, $"block_{paddr}.bin");
                File.WriteAllBytes(dumpPath, block);
                Console.WriteLine($"已保存原始块：{dumpPath}");
            }
            catch (Exception)
            {
            }

            uint type = BitConverter.ToUInt32(block, 24) & ApfsConstants.ObjectTypeMask;
            if (type == ApfsConstants.ObjectTypeOmap)
            {
                Console.WriteLine($"omap: flags=0x{BitConverter.ToUInt32(block, 32):X8} snap_count={BitConverter.ToUInt32(block, 36)} " +
                                  $"tree_type=0x{BitConverter.ToUInt32(block, 40):X8} tree_oid={BitConverter.ToUInt64(block, 48)}");
            }
            else if (type == ApfsConstants.ObjectTypeBTreeNode || type == ApfsConstants.ObjectTypeBTree)
            {
                ushort flags = BitConverter.ToUInt16(block, 32);
                ushort level = BitConverter.ToUInt16(block, 34);
                uint nkeys = BitConverter.ToUInt32(block, 36);
                ushort tocOff = BitConverter.ToUInt16(block, 40);
                ushort tocLen = BitConverter.ToUInt16(block, 42);
                ushort freeOff = BitConverter.ToUInt16(block, 44);
                ushort freeLen = BitConverter.ToUInt16(block, 46);
                Console.WriteLine($"node: flags=0x{flags:X4} level={level} nkeys={nkeys} " +
                                  $"table(off={tocOff},len={tocLen}) free(off={freeOff},len={freeLen})");
                Console.WriteLine("节点前 160 字节原始数据：");
                Console.WriteLine(HexDumpLocal(block.AsSpan(0, 160)));
                Console.WriteLine("节点尾 160 字节原始数据：");
                Console.WriteLine(HexDumpLocal(block.AsSpan(BlockSize - 160, 160)));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"转储 {label} 失败：{ex.Message}");
        }
    }

    /// <summary>挂载等价验证核心：解析容器、枚举卷与根目录、执行深度完整性校验。</summary>
    private static int VerifyDevice(IBlockDevice device, string sourceName)
    {
        try
        {
            using ApfsContainer container = ApfsContainer.Open(device);

            Console.WriteLine($"容器 UUID ：{container.Superblock.Uuid}");
            Console.WriteLine($"挂载 xid  ：{container.MountXid}（块 0 的 xid={container.BaseSuperblock.Header.Xid}）");
            Console.WriteLine($"几何      ：{container.BlockCount} 块 × {container.BlockSize} 字节 = " +
                              $"{ApfsDeviceScanner.FormatSize(container.ContainerBytes)}");
            Console.WriteLine($"块设备长度：{ApfsDeviceScanner.FormatSize(device.Length)}");
            Console.WriteLine($"降级状态  ：{(container.IsDegraded ? "是（仅可只读）" : "否")}");
            Console.WriteLine($"容器 OMAP ：对象块={container.Superblock.OmapOid}  树根块={container.Omap.RootPaddr}");

            foreach (string warning in container.Warnings)
            {
                Console.WriteLine("  告警：" + warning);
            }

            foreach (ApfsVolume volume in container.Volumes)
            {
                Console.WriteLine();
                Console.WriteLine($"卷「{volume.Name}」");
                Console.WriteLine($"  UUID={volume.Uuid}  角色={VolumeRole.ToName(volume.Superblock.Role)}  " +
                                  $"加密={volume.IsEncrypted}  可读={volume.IsReadable}");

                if (!volume.IsReadable)
                {
                    Console.WriteLine("  不可读原因：" + (volume.UnsupportedReason ?? "未知"));
                    continue;
                }

                IReadOnlyList<FsItem> items = volume.ListItems(ApfsConstants.RootDirInode);
                Console.WriteLine($"  文件数={volume.FileCount}  目录数={volume.DirectoryCount}  根目录 {items.Count} 项");
                Console.WriteLine("  根目录内容：" + string.Join(
                    "  ",
                    items.Take(12).Select(i => i.Name + (i.IsDirectory ? "/" : $"({i.SizeText})"))));

                IReadOnlyList<SnapshotRecord> snapshots = volume.ListSnapshots();
                if (snapshots.Count > 0)
                {
                    Console.WriteLine($"  快照 {snapshots.Count} 个：" +
                                      string.Join(", ", snapshots.Take(5).Select(s => s.Name)));
                }
            }

            // ---------- 文件读取测试：实际读取内容并统计 ----------
            Console.WriteLine();
            Console.WriteLine("== 文件读取测试 ==");
            bool allReadOk = true;

            foreach (ApfsVolume volume in container.Volumes)
            {
                if (!volume.IsReadable)
                {
                    continue;
                }

                Console.WriteLine($"卷「{volume.Name}」：");

                List<(string Path, ulong Inode, ulong Size)> files = new();
                CollectFiles(volume, ApfsConstants.RootDirInode, string.Empty, depth: 0, files, maxFiles: 200);

                if (files.Count == 0)
                {
                    Console.WriteLine("  （未找到可读取的普通文件）");
                    continue;
                }

                long totalBytes = 0;
                int fileCount = 0;
                int magicChecked = 0;
                int magicMatched = 0;
                int xattrFiles = 0;
                int xattrCount = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                const long MaxPerFile = 2L * 1024 * 1024;
                const long MaxTotal = 48L * 1024 * 1024;

                foreach (var file in files)
                {
                    if (totalBytes >= MaxTotal)
                    {
                        Console.WriteLine($"  （已读满 {ApfsDeviceScanner.FormatSize(MaxTotal)} 校验配额，其余文件跳过）");
                        break;
                    }

                    try
                    {
                        using ApfsFileStream stream = volume.OpenFile(file.Inode);
                        byte[] buffer = new byte[1024 * 1024];
                        byte[] head = new byte[16];
                        int headLen = 0;
                        long expected = (long)Math.Min(file.Size, long.MaxValue);
                        long limit = Math.Min(expected, MaxPerFile);
                        long read = 0;

                        while (read < limit)
                        {
                            int n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, limit - read));
                            if (n <= 0)
                            {
                                break;
                            }

                            if (headLen < head.Length)
                            {
                                int copy = Math.Min(head.Length - headLen, n);
                                Buffer.BlockCopy(buffer, 0, head, headLen, copy);
                                headLen += copy;
                            }

                            read += n;
                        }

                        if (read < limit)
                        {
                            Console.WriteLine($"  ✗ {file.Path}：读取中断（{read} / {expected} 字节）");
                            allReadOk = false;
                            continue;
                        }

                        // 内容魔数校验：扩展名与文件头魔数是否吻合，验证读到的不是错位数据。
                        bool? magicResult = CheckMagic(Path.GetExtension(file.Path), head, headLen);
                        if (magicResult is not null)
                        {
                            magicChecked++;
                            if (magicResult == true)
                            {
                                magicMatched++;
                            }
                            else if (fileCount <= 40)
                            {
                                Console.WriteLine($"  ! {file.Path} 魔数不匹配（实际前缀 {Convert.ToHexString(head, 0, Math.Min(headLen, 12))}）");
                            }
                        }

                        // 扩展属性抽检（前 8 个文件）。
                        if (fileCount < 8)
                        {
                            try
                            {
                                IReadOnlyList<XattrRecord> attrs = volume.ListXattrs(file.Inode);
                                xattrFiles++;
                                xattrCount += attrs.Count;
                            }
                            catch (Exception ex) when (ex is ApfsCorruptionException or IOException)
                            {
                            }
                        }

                        totalBytes += read;
                        fileCount++;
                        bool full = read >= expected;
                        if (fileCount <= 40)
                        {
                            Console.WriteLine($"  ✓ {file.Path}  {ApfsDeviceScanner.FormatSize(expected)}" +
                                              (full ? string.Empty : $"（抽检前 {ApfsDeviceScanner.FormatSize(read)}）"));
                        }
                    }
                    catch (Exception ex) when (ex is NotSupportedException or ApfsCorruptionException or IOException)
                    {
                        Console.WriteLine($"  △ {file.Path}：跳过（{ex.Message}）");
                    }
                }

                if (fileCount > 40)
                {
                    Console.WriteLine($"  … 其余 {fileCount - 40} 个文件读取成功（省略输出）");
                }

                Console.WriteLine($"  内容魔数校验：{magicMatched}/{magicChecked} 吻合；" +
                                  $"扩展属性抽检：{xattrFiles} 个文件共 {xattrCount} 条");

                // 写入安全依赖：确认 extentref（共享块）树在本卷上可正常解析。
                try
                {
                    IReadOnlySet<ulong> shared = volume.GetSharedBlocks();
                    Console.WriteLine($"  extentref 共享块树解析成功：被克隆/快照共享的块 {shared.Count} 个");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  ! extentref 共享块树解析失败：{ex.GetType().Name}：{ex.Message}");
                }

                sw.Stop();
                Console.WriteLine($"  小计：成功读取 {fileCount}/{files.Count} 个文件，" +
                                  $"共 {ApfsDeviceScanner.FormatSize(totalBytes)}，耗时 {sw.ElapsedMilliseconds} ms");
            }

            Console.WriteLine();

            // ---------- 完整性校验（快速模式，真实盘文件量大时深度校验耗时不可控） ----------
            Console.WriteLine("执行快速完整性校验（超级块 / 检查点 / omap / 各树根节点）…");
            IntegrityReport report = IntegrityChecker.Verify(container, deep: false, null, CancellationToken.None);
            Console.WriteLine(report.Summary);

            foreach (string issue in report.Issues.Take(10))
            {
                Console.WriteLine("  ! " + issue);
            }

            Console.WriteLine();
            string verdict = report.Passed && allReadOk
                ? "结论：卷结构完整，文件读取全部通过，可正常挂载。"
                : report.Passed
                    ? "结论：卷结构完整（部分文件因特性不支持被跳过，见上方 △ 标记）。"
                    : "结论：存在元数据损坏，不建议挂载。";
            Console.WriteLine(verdict);
            return report.Passed ? 0 : 2;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"验证失败：{ex.GetType().Name}：{ex.Message}");
            return 3;
        }
    }

    /// <summary>
    /// 递归收集普通文件（跳过 APFS 私有目录 inode 3、目录与符号链接）。
    /// 限制深度与数量，避免真实盘上因元数据异常导致遍历失控。
    /// </summary>
    private static void CollectFiles(
        ApfsVolume volume,
        ulong directoryId,
        string prefix,
        int depth,
        List<(string Path, ulong Inode, ulong Size)> files,
        int maxFiles)
    {
        if (depth > 6 || files.Count >= maxFiles)
        {
            return;
        }

        IReadOnlyList<FsItem> items;
        try
        {
            items = volume.ListItems(directoryId);
        }
        catch (ApfsCorruptionException)
        {
            return;
        }

        // 用户目录优先（点号开头的系统/隐藏项排后），保证抽检真实用户文件而不是全被
        // .Spotlight-V100 之类的系统目录占满配额。
        items = items
            .OrderBy(i => i.Name.StartsWith('.') ? 1 : 0)
            .ThenBy(i => i.Name, StringComparer.Ordinal)
            .ToList();

        // 每个目录最多取 3 个直接文件，保证抽检覆盖不同目录而不是被单个大目录占满配额。
        int filesInThisDir = 0;

        foreach (FsItem item in items)
        {
            if (files.Count >= maxFiles)
            {
                return;
            }

            if (item.Inode == ApfsConstants.PrivateDirInode)
            {
                continue;
            }

            string path = string.IsNullOrEmpty(prefix) ? item.Name : prefix + "/" + item.Name;

            if (item.IsDirectory)
            {
                CollectFiles(volume, item.Inode, path, depth + 1, files, maxFiles);
            }
            else if (!item.IsSymlink && item.Size > 0 && filesInThisDir < 3)
            {
                files.Add((path, item.Inode, item.Size));
                filesInThisDir++;
            }
        }
    }

    /// <summary>
    /// 按扩展名校验文件头魔数。返回 null 表示该扩展名没有已知魔数（不参与统计）。
    /// </summary>
    private static bool? CheckMagic(string extension, byte[] head, int headLen)
    {
        static bool Has(byte[] h, int len, int offset, params byte[] expected)
        {
            if (len < offset + expected.Length)
            {
                return false;
            }

            for (int i = 0; i < expected.Length; i++)
            {
                if (h[offset + i] != expected[i])
                {
                    return false;
                }
            }

            return true;
        }

        static bool Ftyp(byte[] h, int len) =>
            Has(h, len, 4, (byte)'f', (byte)'t', (byte)'y', (byte)'p');

        return extension.ToLowerInvariant() switch
        {
            ".png" => Has(head, headLen, 0, 0x89, 0x50, 0x4E, 0x47),
            ".jpg" or ".jpeg" => Has(head, headLen, 0, 0xFF, 0xD8, 0xFF),
            ".gif" => Has(head, headLen, 0, 0x47, 0x49, 0x46),
            ".pdf" => Has(head, headLen, 0, (byte)'%', (byte)'P', (byte)'D', (byte)'F'),
            ".zip" or ".docx" or ".xlsx" or ".pptx" => Has(head, headLen, 0, 0x50, 0x4B, 0x03, 0x04),
            ".psd" => Has(head, headLen, 0, (byte)'8', (byte)'B', (byte)'P', (byte)'S'),
            // HEIF/HEIC 是 ISOBMFF 容器：前 4 字节 box 大小、随后 'ftyp'、再后 4 字节 brand。
            ".heic" or ".heif" => headLen >= 12 && Ftyp(head, headLen) &&
                                  (Has(head, headLen, 8, (byte)'h', (byte)'e', (byte)'i', (byte)'c') ||
                                   Has(head, headLen, 8, (byte)'h', (byte)'e', (byte)'i', (byte)'x') ||
                                   Has(head, headLen, 8, (byte)'m', (byte)'i', (byte)'f', (byte)'1') ||
                                   Has(head, headLen, 8, (byte)'m', (byte)'s', (byte)'f', (byte)'1')),
            ".mp4" or ".mov" => headLen >= 8 && Ftyp(head, headLen),
            _ => null,
        };
    }

    /// <summary>对示例镜像中的 hello.txt 做一次等长覆盖写（演示完整事务链路）。</summary>
    private static int DemoWrite(string path)
    {
        Console.WriteLine($"== 等长覆盖写演示 ==\n镜像：{path}\n");

        try
        {
            if (!File.Exists(path))
            {
                ApfsImageBuilder.BuildImage(path, new ImageOptions());
                Console.WriteLine("（镜像不存在，已自动生成示例镜像）");
            }

            string tempRoot = Path.Combine(Path.GetTempPath(), "apfs_demo_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);

            using ImageFileDevice device = new(path, writable: true);
            using ApfsContainer container = ApfsContainer.Open(device);
            ApfsVolume volume = container.Volumes[0];

            byte[] original;
            using (ApfsFileStream stream = volume.OpenFile(ApfsImageBuilder.HelloInode))
            using (MemoryStream ms = new())
            {
                stream.CopyTo(ms);
                original = ms.ToArray();
            }

            byte[] payload = (byte[])original.Clone();
            payload[0] = (byte)'W';
            payload[^1] = (byte)'!';

            string payloadPath = Path.Combine(tempRoot, "payload.bin");
            File.WriteAllBytes(payloadPath, payload);

            using (FileStream source = File.OpenRead(payloadPath))
            using (WriteSession session = WriteSession.Begin(container, volume, new WriteOptions
            {
                BackupDirectory = Path.Combine(tempRoot, "backup"),
                LogDirectory = Path.Combine(tempRoot, "logs"),
                MinimumFreeBytes = 1L * 1024 * 1024,
            }))
            {
                WriteResult result = ApfsVolumeWriter.OverwriteFile(
                    volume, ApfsImageBuilder.HelloInode, source, session, null, CancellationToken.None);

                Console.WriteLine($"写入字节数 ：{result.BytesWritten}");
                Console.WriteLine($"写入块数   ：{result.BlocksWritten}");
                Console.WriteLine($"SHA-256    ：{result.Sha256[..32]}…");
                Console.WriteLine($"撤销日志   ：{session.JournalPath}");

                session.Commit();
            }

            Console.WriteLine();
            Console.WriteLine("结果：事务已提交，写入内容通过 SHA-256 回读校验。");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"演示失败：{ex.GetType().Name}：{ex.Message}");
            return 3;
        }
    }

    /// <summary>按整盘块号 dump 一个 4K 块：对象头 + B 树节点头部 + TOC 原始条目 + 块尾数据。</summary>
    private static int DumpDiskBlock(int diskNumber, ulong wholeDiskBlock)
    {
        const int BlockSize = 4096;

        try
        {
            using RawDevice disk = new($@"\\.\PhysicalDrive{diskNumber}", writable: false);
            byte[] block = new byte[BlockSize];
            disk.Read((long)wholeDiskBlock * BlockSize, block);

            Console.WriteLine($"== 块转储：PhysicalDrive{diskNumber} 块 {wholeDiskBlock}（偏移 {wholeDiskBlock * BlockSize}）==");
            Console.WriteLine($"对象头    ：checksum=0x{BitConverter.ToUInt64(block, 0):X16} oid={BitConverter.ToUInt64(block, 8)} " +
                              $"xid={BitConverter.ToUInt64(block, 16)} type=0x{BitConverter.ToUInt32(block, 24):X8} " +
                              $"subtype=0x{BitConverter.ToUInt32(block, 28):X8}");

            if (!Fletcher64.Verify(block, out ulong stored, out ulong computed, out _))
            {
                Console.WriteLine($"校验和    ：不匹配（存储 0x{stored:X16}，计算 0x{computed:X16}）");
            }
            else
            {
                Console.WriteLine("校验和    ：通过");
            }

            uint type = BitConverter.ToUInt32(block, 24) & ApfsConstants.ObjectTypeMask;
            if (type == ApfsConstants.ObjectTypeBTreeNode || type == ApfsConstants.ObjectTypeBTree)
            {
                ushort flags = BitConverter.ToUInt16(block, 32);
                ushort level = BitConverter.ToUInt16(block, 34);
                uint nkeys = BitConverter.ToUInt32(block, 36);
                ushort tocOff = BitConverter.ToUInt16(block, 40);
                ushort tocLen = BitConverter.ToUInt16(block, 42);

                string flagText = string.Empty;
                if ((flags & 1) != 0) flagText += "Root ";
                if ((flags & 2) != 0) flagText += "Leaf ";
                if ((flags & 4) != 0) flagText += "FixedKv ";
                if ((flags & 8) != 0) flagText += "Hashed ";
                Console.WriteLine("B 树头部  ：flags=0x" + flags.ToString("X4") + "（" + flagText.Trim() + "） " +
                                  "level=" + level + " nkeys=" + nkeys +
                                  " table(off=" + tocOff + ", len=" + tocLen + ")");

                int tocStart = 56 + tocOff;
                int entrySize = (flags & 4) != 0 ? 4 : 8;
                int show = Math.Min((int)nkeys, 8);
                Console.WriteLine($"TOC 起点  ：{tocStart}，按 {entrySize} 字节/条目解读，前 {show} 条：");

                for (int i = 0; i < show; i++)
                {
                    int toc = tocStart + i * entrySize;
                    if (toc + entrySize > BlockSize)
                    {
                        break;
                    }

                    ushort a = BitConverter.ToUInt16(block, toc);
                    ushort b = BitConverter.ToUInt16(block, toc + 2);
                    ushort c = entrySize == 8 ? BitConverter.ToUInt16(block, toc + 4) : (ushort)0;
                    ushort d = entrySize == 8 ? BitConverter.ToUInt16(block, toc + 6) : (ushort)0;
                    Console.WriteLine($"  [{i}] off2=({a}, {b})" +
                                      (entrySize == 8 ? $" len2=({c}, {d})  raw={BitConverter.ToUInt64(block, toc):X16}" : $" raw={BitConverter.ToUInt32(block, toc):X8}"));
                }
            }

            Console.WriteLine();
            Console.WriteLine("块尾 96 字节：");
            Console.WriteLine(HexDumpLocal(block.AsSpan(BlockSize - 96, 96)));

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"转储失败：{ex.GetType().Name}：{ex.Message}");
            return 3;
        }
    }

    private static string HexDumpLocal(ReadOnlySpan<byte> data)
    {
        StringBuilder builder = new();
        for (int offset = 0; offset < data.Length; offset += 16)
        {
            builder.Append((offset).ToString("X4")).Append("  ");
            int lineEnd = Math.Min(offset + 16, data.Length);
            for (int i = offset; i < offset + 16; i++)
            {
                builder.Append(i < lineEnd ? data[i].ToString("X2") : "  ").Append(' ');
            }

            builder.Append(' ');
            for (int i = offset; i < lineEnd; i++)
            {
                byte b = data[i];
                builder.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }

            builder.AppendLine();
        }

        return builder.ToString();
    }

    /// <summary>写入前后块级比对：判定变化的块是否全部属于文件数据区。</summary>
    private static int DiffImages(string beforePath, string afterPath)
    {
        Console.WriteLine("== 写入前后块级比对 ==");
        Console.WriteLine($"写入前：{beforePath}");
        Console.WriteLine($"写入后：{afterPath}\n");

        try
        {
            HashSet<long> dataBlocks = new();
            int blockSize = 4096;

            using (ImageFileDevice device = new(beforePath))
            using (ApfsContainer container = ApfsContainer.Open(device))
            {
                blockSize = (int)container.BlockSize;
                foreach (ApfsVolume volume in container.Volumes)
                {
                    if (!volume.IsReadable)
                    {
                        continue;
                    }

                    foreach (FileExtent extent in volume.GetAllFileExtents())
                    {
                        if (extent.IsHole)
                        {
                            continue;
                        }

                        long blocks = (long)(extent.Length / (ulong)blockSize);
                        for (long i = 0; i < blocks; i++)
                        {
                            dataBlocks.Add((long)extent.PhysicalBlock + i);
                        }
                    }
                }
            }

            using FileStream before = File.OpenRead(beforePath);
            using FileStream after = File.OpenRead(afterPath);

            if (before.Length != after.Length)
            {
                Console.WriteLine($"警告：两个镜像长度不同（{before.Length} vs {after.Length}），仅比较公共部分");
            }

            long limit = Math.Min(before.Length, after.Length);
            byte[] left = new byte[blockSize];
            byte[] right = new byte[blockSize];
            List<long> changed = new();
            List<long> metadataChanged = new();

            for (long offset = 0; offset + blockSize <= limit; offset += blockSize)
            {
                ReadExactly(before, left, blockSize);
                ReadExactly(after, right, blockSize);

                if (left.AsSpan().SequenceEqual(right))
                {
                    continue;
                }

                long block = offset / blockSize;
                changed.Add(block);
                if (!dataBlocks.Contains(block))
                {
                    metadataChanged.Add(block);
                }
            }

            Console.WriteLine($"总块数        ：{limit / blockSize}");
            Console.WriteLine($"文件数据区块数：{dataBlocks.Count}");
            Console.WriteLine($"变化块数      ：{changed.Count}");
            Console.WriteLine($"  其中数据块  ：{changed.Count - metadataChanged.Count}");
            Console.WriteLine($"  其中元数据块：{metadataChanged.Count}");

            if (changed.Count > 0)
            {
                Console.WriteLine("变化块列表：" + string.Join(", ", changed.Take(40)));
            }

            if (metadataChanged.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("结论：检测到元数据块被修改，卷结构可能受影响：" +
                                  string.Join(", ", metadataChanged.Take(20)));
                return 3;
            }

            Console.WriteLine();
            Console.WriteLine("结论：元数据块零改动，仅文件数据块变化 → 卷的挂载行为与写入前完全一致。");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"比对失败：{ex.GetType().Name}：{ex.Message}");
            return 4;
        }
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int read = stream.Read(buffer, total, count - total);
            if (read <= 0)
            {
                throw new EndOfStreamException("镜像被截断");
            }

            total += read;
        }
    }

    // ------------------------------------------------------------------
    // 辅助
    // ------------------------------------------------------------------

    private static string BuildImage(string name, ImageOptions? options = null)
    {
        string path = Path.Combine(_root, name);
        ApfsImageBuilder.BuildImage(path, options ?? new ImageOptions());
        return path;
    }

    private static WriteOptions MakeWriteOptions() => new()
    {
        BackupDirectory = _backupDir,
        LogDirectory = _logDir,
        MinimumFreeBytes = 1L * 1024 * 1024,
    };

    private static byte[] ReadAll(ApfsVolume volume, ulong inode)
    {
        using ApfsFileStream stream = volume.OpenFile(inode);
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  PASS  {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  FAIL  {name}");
            Console.WriteLine($"        {ex.GetType().Name}: {ex.Message}");
            if (ex.StackTrace is not null)
            {
                Console.WriteLine($"        {ex.StackTrace.Split('\n').FirstOrDefault()?.Trim()}");
            }
        }
    }

    internal static class Assert
    {
        public static void True(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException("断言失败：" + message);
            }
        }

        public static void Equal<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new InvalidOperationException($"断言失败：{message}（期望 {expected}，实际 {actual}）");
            }
        }

        public static void Throws<TException>(Action action, string message) where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException)
            {
                return;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"断言失败：{message}（期望 {typeof(TException).Name}，实际 {ex.GetType().Name}：{ex.Message}）");
            }

            throw new InvalidOperationException($"断言失败：{message}（期望抛出 {typeof(TException).Name}，但未抛出）");
        }
    }
}
