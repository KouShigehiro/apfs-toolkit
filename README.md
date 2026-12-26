﻿# APFS Toolkit（Windows）

在 Windows 10/11 上直接**把 APFS 分区挂载到文件资源管理器**（「此电脑」与导航栏出现盘符），
支持在资源管理器内直接新建、删除、修改、复制、粘贴文件和文件夹；同时保留只读浏览、完整性校验与导出能力。

- 挂载层使用 Dokan 2.x 用户态文件系统驱动（随安装包附带 `Dokan_x64.msi`，可在程序内一键安装）；
- 写入采用「数据块写时分配 + 元数据整树重建 + 检查点原子切换 + 块级撤销日志」事务链路；
- 挂载打开/浏览阶段不写磁盘，只有实际修改并提交时才写入新检查点；
- 快照自动挂载为只读盘符，实时卷写入时快照引用的数据块全部避让不覆盖。

---

## 1. 快速开始

```powershell
# 编译（Release）
dotnet build ApfsToolkit.slnx -c Release

# 运行界面
dotnet run --project src/Apfs.App/Apfs.App.csproj

# 运行自动化测试（30 项，覆盖读写/批量/大文件/快照/挂载层契约/真实 Dokan 盘符端到端）
dotnet run --project tests/Apfs.Tests/Apfs.Tests.csproj

# 真实 APFS 磁盘只读验证（需管理员；把 3 换成实际磁盘号，见 Get-Disk）
dotnet run --project tests/Apfs.Tests/Apfs.Tests.csproj -- --verify-disk 3

# 发布为独立目录（依赖 .NET 8 Desktop Runtime，目标机无需 SDK）
dotnet publish src/Apfs.App/Apfs.App.csproj -c Release -r win-x64 --self-contained false -o publish

# 构建 MSI 安装包（WiX 5；需在 installer 目录下执行）
cd installer
wix build ApfsToolkit.wxs -arch x64 -o out\ApfsToolkit-1.1.1-x64.msi
```

### 挂载到资源管理器

1. 以管理员身份运行（访问物理磁盘必需；仅挂载镜像文件不需要管理员）；
2. 左侧选择 APFS 分区或「打开镜像…」；
3. 需要写入时打开左侧「写入模式」切换，然后点击「挂载到『此电脑』」；
4. 程序会自动分配 D–Z 中第一个可用盘符，并在「此电脑」/导航栏中出现该磁盘；
5. 在资源管理器中正常进行新建、删除、重命名、复制、粘贴与大文件写入；
6. 完成后点击「卸载全部挂载盘符」，程序会提交事务并解除挂载。

首次挂载若提示缺少驱动，可点击「安装/修复挂载驱动」（调用随附 `drivers\Dokan_x64.msi`，弹出 UAC）。

### 自动挂载（磁盘接入）

- 在左侧勾选「磁盘接入自动挂载（开机后台生效）」；
- 程序运行期间后台每 3 秒扫描新接入的物理磁盘，发现 APFS 分区自动分配盘符并挂载；
- 以管理员身份勾选时还会注册计划任务 `APFSToolkitAutoMount`，登录后以最高权限启动
  `Apfs.App.exe --automount` 无界面守护进程，无需手动执行命令即可自动挂载；
- 取消勾选会停止扫描并移除计划任务。

### 安装包（MSI）

`installer\out\ApfsToolkit-1.1.1-x64.msi`（约 9 MB，框架依赖 .NET 8 Desktop Runtime，内嵌 Dokan 驱动安装包）：

- 双击安装或 `msiexec /i ApfsToolkit-1.1.1-x64.msi`（需要管理员权限，安装到 `C:\Program Files\APFS Toolkit\`）；
- 创建开始菜单「APFS 设备」与桌面快捷方式「APFS 设备」；
- 可在「设置 → 应用」中卸载，或 `msiexec /x ApfsToolkit-1.1.1-x64.msi`；
- 静默安装：`msiexec /i ApfsToolkit-1.1.1-x64.msi /qn`。

---

## 2. 能力与边界（务必先读）

| 能力 | 状态 | 说明 |
|---|---|---|
| 盘符挂载到「此电脑」 | ✅ 支持 | Dokan `FixedDrive`，本地磁盘出现在「此电脑」和导航栏 |
| 资源管理器内新建/删除/改名/复制/粘贴/移动 | ✅ 支持 | 完整目录项、inode、extent 记录重建，多级 B 树，批量/大文件已测 |
| 修改文件内容 / 截断 / 稀疏扩展 | ✅ 支持（事务化） | 写时分配新块，旧数据不原地覆盖 |
| 挂载阶段不改原盘 | ✅ 保证 | 仅打开不写入；写操作走新检查点原子切换，失败自动回滚 |
| APFS 快照 | ✅ 只读挂载 | 自动把快照挂载为只读盘符；实时卷写入时保护快照数据不被覆盖；不支持创建/删除快照 |
| 加密卷（FileVault / 每文件密钥） | ⚠️ 识别并明确拒绝 | 挂载返回 `EncryptedLocked` 与清晰中文提示，不把密文当明文 |
| 标准 macOS spaceman 容器写入 | ⚠️ 安全拒绝 | 检测到 `nx_spaceman_oid≠0` 时拒绝写入以避免破坏空间管理器，可关闭写入模式只读挂载 |
| 透明压缩（decmpfs） | ⚠️ 识别并明确拒绝 | 读写该文件时返回「不支持」错误 |
| Fusion 融合容器 | ⚠️ 只读/拒绝写入 | 识别并禁止写入 |
| 异常处理 | ✅ 分类提示 | 损坏分区、非 APFS、加密卷、权限不足、缺少驱动、盘符占用、空间不足分别给出明确错误 |
| 等长覆盖写（旧界面功能） | ✅ 保留 | 与新的完整写事务并存 |

> 兼容布局说明：写入事务目前面向「不含 spaceman 的标准结构兼容 APFS 容器（NXSB/检查点/omap/fs-tree/extentref）」；
> 真实 macOS 磁盘若带 spaceman 会明确拒绝写入而不是冒险破坏空间管理器。详细支持矩阵见
> [APFS 特性支持矩阵](docs/APFS特性支持矩阵.md)。

---

---

## 3. 工程结构

```
src/
  Apfs.Core/                 APFS 解析与安全引擎（无 UI 依赖，可复用）
    IO/                      块设备抽象：镜像文件、物理磁盘裸访问、GPT 扫描
    ApfsConstants.cs         规范常量（对象类型、键类型、标志位）
    Fletcher64.cs            APFS 元数据校验算法
    ApfsStructures.cs        NXSB / APSB / omap / inode / drec / extent / xattr 解析
    ApfsBTree.cs             通用 B 树读取器 + 键比较规则
    ApfsContainer.cs         容器：检查点选择、对象映射、卷枚举
    ApfsVolume.cs            卷：目录遍历、inode、extent、扩展属性、快照列举
    ApfsFileStream.cs        基于 extent 的只读文件流（支持空洞补零）
    Safety/                  操作日志、撤销日志、完整性校验、写会话门禁
    Write/                   完整读写引擎：
      ApfsWritableVolume.cs   文件/目录模型、读写、事务提交与检查点切换
      ApfsBTreeBuilder.cs     多级变长/定长 B 树重建（fs-tree / omap / extentref）
      ApfsRecordCodec.cs      drec 哈希键、inode/dstream/extent 记录编解码
      ApfsBlockAllocator.cs   块位图分配 + 可达性扫描（避让原结构与快照）
      ApfsVolumeWriter.cs     旧的等长覆盖写 / 导出（保留）
      ApfsReadOnlyVolume.cs   只读卷/快照视图适配器
  Apfs.Mount/                Windows 盘符挂载层
    ApfsDokanFileSystem.cs    Dokan 文件系统回调 → IApfsFileSystem，错误码映射
    ApfsMountManager.cs       挂载/卸载、盘符分配、快照盘符、异常分类、自动挂载扫描
    DokanDriver.cs            Dokan 驱动检测与随附 MSI 安装
    AutoMountInstaller.cs     开机后台自动挂载计划任务
  Apfs.App/                  WPF 图形界面（挂载按钮、卸载、驱动安装、自动挂载、快照/读写视图）
    Assets/app.ico           应用与安装包图标
installer/
  ApfsToolkit.wxs            WiX 5 安装包定义（MSI）
  drivers/Dokan_x64.msi      随附的 Dokan 2.x 驱动安装包
tests/
  Apfs.Tests/                合成 APFS 镜像生成器 + 30 项自动化测试（含真实 Dokan 挂载端到端、--verify-disk 真实盘只读验证）
docs/                        使用说明、特性矩阵、故障排查、测试报告
```

---

## 4. 安全设计要点

1. **检查点优先**：打开容器时扫描检查点描述区，取 xid 最大的有效超级块，而不是直接读块 0（块 0 可能是旧状态）。
2. **挂载只读打开**：`ApfsWritableVolume.Open` 只加载内存模型与可达性位图，不写任何磁盘字节；测试 29 逐字节验证。
3. **写时分配（CoW）**：文件数据修改只写入空闲块，旧数据、旧元数据与快照数据永不原地覆盖。
4. **元数据整树重建 + 原子检查点**：提交时把 fs-tree、extentref、卷 omap、容器 omap、卷超级块写入新块，
   最后写入 checkpoint map 与新 NXSB 完成原子切换；崩溃在切换前则原检查点保持有效。
5. **撤销日志回滚**：检查点区域等既有块改写前先备份到撤销日志并 `fsync`，提交失败自动还原。
6. **失败关闭**：加密卷、Fusion、降级容器、完整性校验失败、标准 spaceman 容器写入 —— 均明确拒绝写并入提示。
7. **快照保护**：写入前扫描快照超级块、快照 extentref 树与快照 fs-tree，其引用块全部标记占用、永不复用。
8. **挂载层错误映射**：核心异常映射为 `AccessDenied / NotADirectory / DirectoryNotEmpty / ObjectNameCollision / DiskFull / NotSupported` 等 NTSTATUS，资源管理器给出可理解反馈。

---

## 5. 文档

- [使用说明](docs/使用说明.md)
- [APFS 特性支持矩阵](docs/APFS特性支持矩阵.md)
- [故障排查指南](docs/故障排查指南.md)
- [测试报告](docs/测试报告.md)

---

## 6. 法律与数据安全提示

APFS 是 Apple 的专有文件系统。本工具基于公开的 *Apple File System Reference* 与社区逆向成果实现，与 Apple 无关联。
**重要数据请先做完整镜像备份再使用写功能**；写入前程序会强制完整性校验，但不能替代备份。

