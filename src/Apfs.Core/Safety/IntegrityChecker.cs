using System.Diagnostics;
using Apfs.Core.IO;

namespace Apfs.Core.Safety;

/// <summary>完整性校验报告。</summary>
public sealed class IntegrityReport
{
    private readonly List<string> _issues = new();
    private readonly List<string> _warnings = new();

    public required string Mode { get; init; }
    public bool Passed => _issues.Count == 0;
    public int BlocksVerified { get; internal set; }
    public int ObjectsFailed { get; internal set; }
    public int NodesVisited { get; internal set; }
    public TimeSpan Duration { get; internal set; }
    public IReadOnlyList<string> Issues => _issues;
    public IReadOnlyList<string> Warnings => _warnings;

    internal void AddIssue(string issue) => _issues.Add(issue);

    internal void AddWarning(string warning) => _warnings.Add(warning);

    public string Summary
    {
        get
        {
            string head = Passed
                ? $"通过（{Mode}校验：{BlocksVerified} 块 / {NodesVisited} 个元数据节点）"
                : $"失败（{Mode}校验：{ObjectsFailed} 处异常，共校验 {BlocksVerified} 块）";
            return Duration == TimeSpan.Zero ? head : $"{head}，耗时 {Duration.TotalSeconds:0.00}s";
        }
    }
}

/// <summary>
/// 写入前完整性校验。
///
/// 检查分两级：
/// - **快速**（默认，写操作前置门禁）：验证块 0、当前检查点、容器 omap、每个卷超级块与
///   卷 omap，以及 fs-tree 根节点。这些对象覆盖了所有「结构入口」，能拦住
///   掉电损坏、分区截断等会让写入直接迷路的情况。
/// - **深度**（用户手动触发 / 大版本升级后建议执行）：额外全量遍历 fs-tree 与
///   快照树，逐块校验 Fletcher64，可发现历史遗留的局部元数据损坏。
///
/// 关键取舍：校验不通过时**一律拒绝写入**。因为在结构已损坏的卷上做原位写，
/// 会让恢复工具失去最后的还原点。
/// </summary>
public static class IntegrityChecker
{
    public static IntegrityReport Verify(
        ApfsContainer container,
        bool deep,
        IProgress<string>? progress,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(container);

        Stopwatch stopwatch = Stopwatch.StartNew();
        IntegrityReport report = new() { Mode = deep ? "深度" : "快速" };

        BlockCache cache = container.Cache;
        int failures = 0;
        cache.ChecksumFailure = (block, reason) =>
        {
            Interlocked.Increment(ref failures);
            if (report.Issues.Count < 200)
            {
                report.AddIssue($"块 {block} 校验失败：{reason}");
            }
        };

        bool previousVerify = cache.VerifyChecksums;
        cache.VerifyChecksums = true;

        // 清空缓存强制全部重新读盘，否则已缓存的块会被直接命中而漏校验。
        cache.Clear();
        cache.ResetCounters();

        try
        {
            token.ThrowIfCancellationRequested();
            progress?.Report("校验容器超级块…");

            VerifyObject(container, 0, "容器超级块（块 0）", report, ref failures, token);
            if (container.Superblock.Paddr != 0)
            {
                VerifyObject(container, container.Superblock.Paddr, "最新检查点超级块", report, ref failures, token);
            }

            progress?.Report("校验容器对象映射树…");
            VerifyTree(container, container.Omap.TreeReader, report, ref failures, token);

            foreach (ApfsVolume volume in container.Volumes)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report($"校验卷「{volume.Name}」…");

                VerifyObject(container, volume.Superblock.Paddr, $"卷「{volume.Name}」超级块", report, ref failures, token);

                if (volume.Omap is null)
                {
                    report.AddWarning($"卷「{volume.Name}」未建立对象映射表（{volume.UnsupportedReason}），跳过树遍历");
                    continue;
                }

                VerifyTree(container, volume.Omap.TreeReader, report, ref failures, token);

                if (volume.FsTreeReader is null)
                {
                    report.AddWarning($"卷「{volume.Name}」文件系统树不可用，跳过");
                    continue;
                }

                if (deep)
                {
                    VerifyTree(container, volume.FsTreeReader, report, ref failures, token);
                }
                else
                {
                    VerifyObject(container, volume.RootTreePaddr, $"卷「{volume.Name}」fs-tree 根节点", report, ref failures, token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            report.AddWarning("校验被用户取消，结果不完整");
        }
        finally
        {
            cache.VerifyChecksums = previousVerify;
            cache.ChecksumFailure = null;
            report.ObjectsFailed = failures;
            report.BlocksVerified = (int)Math.Min(cache.VerifiedBlocks, int.MaxValue);
            stopwatch.Stop();
            report.Duration = stopwatch.Elapsed;
        }

        return report;
    }

    private static void VerifyObject(
        ApfsContainer container,
        ulong paddr,
        string context,
        IntegrityReport report,
        ref int failures,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            container.ReadVerifiedObject(paddr, context);
        }
        catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException)
        {
            failures++;
            report.AddIssue($"{context}：{ex.Message}");
        }
    }

    /// <summary>遍历整棵树（含全部叶子），逐块校验校验和。</summary>
    private static void VerifyTree(
        ApfsContainer container,
        ApfsBTreeReader tree,
        IntegrityReport report,
        ref int failures,
        CancellationToken token)
    {
        long visitedBefore = tree.VisitedNodes;

        try
        {
            tree.ScanAll(FsKeyComparer.Compare, (key, value) =>
            {
                // 遍历本身只是驱动节点读取；校验由 BlockCache 在读取时完成。
                _ = key;
                _ = value;
                if ((report.NodesVisited & 0x3FF) == 0)
                {
                    token.ThrowIfCancellationRequested();
                }
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ApfsCorruptionException or BlockDeviceException or IOException)
        {
            failures++;
            report.AddIssue($"树 {tree.TreeName} 遍历失败：{ex.Message}");
        }

        report.NodesVisited += (int)Math.Min(tree.VisitedNodes - visitedBefore, int.MaxValue);
    }
}
