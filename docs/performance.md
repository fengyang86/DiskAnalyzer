# 性能优化记录：并行目录扫描 + NTFS MFT 快速扫描

> 状态：已完成并真机验证（Release 0 警告 0 错误；208 个单测全绿）
> 目标：按用户要求「性能提升是第一位」，把空间分析、垃圾扫描、UI 刷新三条链路都拉起来。
> 关联文档：[UI / UX 重构](ui-redesign.md) · [AI 战略](ai-strategy.md) · [实施计划](implementation-plan.md)

---

## 1. 结果总览（本机实测，Release）

本机：Windows 11，20 逻辑核，C: NTFS 952 GB（852 GB 已用），D: NTFS 931 GB；C: 的 MFT 为 **2.97 GB / 2,903,296 条记录**。

| 场景 | 改造前 | 改造后 | 提升 |
|---|---|---|---|
| 空间分析 `--scan C:\`（非管理员，并行目录枚举） | **222.2s** | **15.0s**（CLI 含进程启动；GUI 实测 **12.5s**） | **≈ 15×** |
| 空间分析 `--scan %LOCALAPPDATA%`（非管理员） | **23.5s** | **2.0s** | **≈ 12×** |
| 空间分析小目录（`C:\Tools\DiskAnalyzer`，1301 文件） | — | **0.25s** | — |
| 空间分析 `--scan C:\`（**管理员**，MFT 快速扫描） | 旧引擎 222.2s；提权后目录枚举 28.8–41.2s | **≈ 9.5–10.2s**（CLI 含进程启动与完整目录树构建） | 相对旧引擎 **≈ 22×**；相对提权目录枚举 **≈ 3–4×** |
| 空间分析 `C:\Windows`（管理员，**强制 MFT 子目录**） | 提权目录枚举 15.59s | **9.14s**（MFT 子树 45.15 GiB / 141,118 文件 / 154,557 目录） | **≈ 1.7×** |
| 空间分析 `C:\Users`（管理员，**强制 MFT 子目录**） | 提权目录枚举 17.34s | **9.41s**（MFT 子树 251.73 GiB / 963,017 文件 / 152,844 目录） | **≈ 1.8×** |
| 空间分析 `%LOCALAPPDATA%`（管理员，强制 MFT 对照） | 目录枚举 **2.88s** | MFT 8.61s | 普通子目录 MFT 反而慢 → **自动模式不对子目录启用 MFT** |
| 垃圾清理全量扫描 `--scan-garbage` | 9.7–16.6s（冷机曾 30s） | **2.2–2.3s**（空闲）/ 4.8s（本机高负载时） | **≈ 4×**（冷机更明显） |
| 其中 `user.old.logs` 单规则（全 `%LOCALAPPDATA%` 递归） | 12.1–14.1s | **2.9–3.2s** | **≈ 4×** |
| 模型/扫描器的实时树刷新 | 每 200ms 对全部活动节点触发属性变更事件 | 仅对已绑定节点发通知 + 惰性 Children | UI 更稳，扫描期间可继续交互 |

> MFT 路径当前耗时拆分（C:\，`DISKANALYZER_MFT_DEBUG=1`）：顺序读取+解析 2.9M 条 MFT 记录 ≈ **5.0s**（读 2.97 GB + 解析），`$ATTRIBUTE_LIST` 扩展解析（29,691 个文件，并行）≈ **0.95s**，构建 135 万文件 / 35 万目录的完整节点树 ≈ **2.6–2.9s**，进程启动 ≈ 0.5s。主要瓶颈已转移到 **读 2.97 GB MFT + 构建完整 UI 树**，而不是文件元数据 syscall。

---

## 2. 空间分析：双引擎架构

```
MainWindowViewModel.ScanAsync / DiskOperations.AnalyzeDiskAsync
        │
        ├── 管理员 + NTFS 驱动器根 ──► MftDiskScanner.TryScanAsync（Services/Mft/）
        │        ├─ 打开 \\.\C:（只读、overlapped）→ FSCTL_GET_NTFS_VOLUME_DATA
        │        ├─ 记录 0 ($MFT) 的 $DATA runlist → 18 段 / 2.97 GB
        │        ├─ 顺序读取记录（4 MB 缓冲、扇区对齐、分块并行解析）
        │        ├─ 解析 $FILE_NAME / $STANDARD_INFORMATION / $DATA（resident + non-resident）
        │        ├─ $ATTRIBUTE_LIST 扩展解析（base 无 $DATA 的文件，如 pagefile/hiberfil/swapfile）
        │        └─ MftTreeBuilder：统计 + 每目录 Top-200 + 并行装配 FileSystemNode 树
        │        └─ 任一步失败（非 NTFS / 权限 / 解析异常）→ 返回 (null, reason) 透明回退
        │
        └── 其余情况 ──► DiskScanner（并行目录枚举，默认）
                 ├─ FileSystemEnumerable<T>：一次枚举拿全 name/attr/length/mtime
                 ├─ ConcurrentStack 工作窃取 + min(核数, 8) workers（可调）
                 ├─ 原子累计 Size / FileCount / DirectoryCount
                 └─ 每目录只保留 Top-200 文件节点；Finalize 仍按总数重建「… 其余 N 项」
```

### 2.1 为什么选 MFT 而不是 USN

`FSCTL_ENUM_USN_DATA`（USN 日志枚举）返回的 `USN_RECORD` 只有**文件名、父记录引用、文件属性、时间戳**，**没有文件大小**。要算「谁占了多少 GB」，USN 方案必须对每个文件再调用一次 stat，等于退回目录枚举的瓶颈。因此快速路径直接读取 NTFS 的 **$MFT 记录**（WizTree 同路线）；USN 日志留作未来「增量刷新」的候选方案（见 §6）。

### 2.1.1 任意子目录（子树提取）与引擎选择

MFT 读取器始终读完整个卷的 MFT，但 `MftTreeBuilder.TryBuild(..., relativeTargetPath, out result)` 可以只对**目标子目录的子树**做聚合与建树：从记录 5（卷根）开始按路径段（大小写不敏感）解析出目标目录记录号，再只遍历其后代记录。因此 **MFT 引擎支持卷内任意本地目录**，不局限于根目录。

是否使用 MFT 由「引擎偏好」决定（GUI 路径栏下拉 / CLI `--engine`）：

| 偏好 | 行为 | 适用 |
|---|---|---|
| **自动**（默认） | 驱动器根 → MFT（管理员 + NTFS）；子目录 → 并行目录枚举 | 日常使用：子目录枚举只触碰该子树，通常更快（本机 LocalAppData：2.88s vs MFT 8.61s） |
| **MFT 快速** | 任意本地目录强制 MFT；读整卷 MFT 后提取目标子树 | 巨大的子目录（本机 `C:\Users` 9.41s vs 17.34s、`C:\Windows` 9.14s vs 15.59s） |
| **目录枚举** | 始终并行目录扫描（含驱动器根） | 对照基准 / MFT 不可用（非 NTFS） |

强制 MFT 但目标无法从 MFT 解析（junction / 重解析点 / 保护目录等）时，会自动回退目录枚举并 Toast 提示「MFT 快速扫描不可用，已回退目录枚举：原因」；实测 `C:\Users\<user>\AppData\Local\Application Data`（junction）强制 MFT → `engine=directory` 成功回退。非管理员选择「MFT 快速」同样回退。子目录 MFT 的统计口径与根目录 MFT 一致（硬链接去重、包含 ACL 保护目录）。

### 2.2 MFT 解析要点（正确性优先）

- **卷句柄**：`CreateFileW(\\.\X:, GENERIC_READ, FILE_SHARE_READ|WRITE|DELETE, FILE_FLAG_OVERLAPPED|FILE_FLAG_SEQUENTIAL_SCAN)`；标准用户会得到 Win32 错误 5（拒绝访问），因此 MFT 需要管理员权限（页面会显示引导，见 §4）。
- **扇区对齐**：裸卷 `ReadFile` 的偏移与长度必须是扇区大小（本机 512）的整数倍，否则 `ERROR_INVALID_PARAMETER`。统一由 `ReadVolumeAligned` 处理（已对齐走快路径，未对齐按扇区补齐后切片）。这是调试中发现的真实坑。
- **记录格式**：校验 `FILE` 签名 + 应用 update-sequence 数组（USA fixup）；只处理 InUse 且 `base file reference == 0` 的基础记录；跳过记录号 0–23 的 NTFS 元数据（`$MFT` / `$Bitmap` / `$Extend` 等）。
- **大小**：仅统计**无名 `$DATA`**；resident 取 value length，non-resident 取 `data size`（attr+48）；命名数据流（Zone.Identifier 等）不计，和 `FileInfo.Length` 口径一致。跳过 reparse point（junction / 符号链接 / 云占位符），与目录枚举一致。
- **$FILE_NAME**：优先 Win32 / Win32&DOS 名，其次 POSIX，最后才用 DOS 8.3 别名；ParentRecord 取低 48 位掩码。
- **$ATTRIBUTE_LIST（关键修复）**：`pagefile.sys`、`hiberfil.sys`、`swapfile.sys` 以及大量「重属性」文件（本机 29,691 个）的 `$DATA` 不在基础记录里，而在 `$ATTRIBUTE_LIST` 指向的扩展记录中。只解析基础记录时这些文件大小被算成 0，总占用少算约 **85 GB**。现在：基础记录无 `$DATA` 且存在 `$ATTRIBUTE_LIST` 时，并行读取属性列表（resident 直接取；non-resident 经 runlist 读卷）+ 扩展记录，取真实大小并回填（29,688/29,691 成功）。修复后 `pagefile.sys` 20.43 GB、`hiberfil.sys` 13.63 GB、`swapfile.sys` 16 MB 均正确入账。
- **真实样本核对**：修复前总大小 317 GB / 135.2 万文件；修复后 **425.38 GiB / 1,352,110 文件 / 350,368 目录**。提权后用旧式目录枚举对同一卷扫描得 442.43 GiB / 1,514,782 文件 / 350,324 目录；差异来源见 §2.3（硬链接去重 + ACL 目录），**不是缺漏**。

### 2.3 统计口径差异（需要知道）

| 项目 | 目录枚举 | MFT 扫描 | 说明 |
|---|---|---|---|
| 硬链接 | 每个目录项各计一次（重复） | 每个 MFT 记录只计一次 | 本机 `C:\Windows`、`Program Files (x86)`、`Users` 等含 WinSxS / 包缓存硬链接，文件数差约 16 万、字节差约 17–26 GB；磁盘真实占用以 MFT 口径更接近事实 |
| ACL 保护目录（如 `System Volume Information`） | 枚举被拒 → 不计 | 直接读 MFT → 计入（9.30 GB） | 管理员也未必能枚举 SVI，但 MFT 里可见 |
| 符号链接 / Junction / 云占位符（reparse） | 跳过 | 跳过 | 两引擎一致，避免重复计数与循环 |
| NTFS 元数据文件（记录 0–23） | 看不到 | 跳过 | 两引擎一致（`$MFT` 自身约 2.97 GB 不计入用户文件总和） |
| 文件大小口径 | `FileInfo.Length`（逻辑大小） | `$DATA.dataSize`（逻辑大小） | 一致；压缩/稀疏文件的物理分配大小不在当前展示范围 |

> 因此界面上 C:\ 的「总占用」会略小于资源管理器「已用空间」：已用空间包含 `$MFT`/`$LogFile`/`$UsnJrnl` 等 NTFS 元数据与卷影副本；后续可在 UI 上给 MFT 结果加一个「硬链接去重 / 逻辑大小」提示。

### 2.4 并行目录枚举（非管理员默认引擎）

- **单次系统调用拿全字段**：`FileSystemEnumerable<T>` 的 `FileSystemEntry` 直接给出 `FileName / Attributes / Length / LastWriteTimeUtc / IsDirectory`，不再对每个条目做 `File.GetAttributes` + `new FileInfo`（旧实现每文件约 3–4 次额外 syscall）。隐藏/系统文件仍包含（`AttributesToSkip = ReparsePoint` 一个标志）。
- **并行 + 工作窃取**：`ConcurrentStack` 工作队列（`Interlocked` 计未完成节点），默认 `min(ProcessorCount, 8)` 个 worker（`DISKANALYZER_SCAN_WORKERS` 可覆盖，1–32）；`size/fileCount/directoryCount` 用 `Interlocked` 原子累计到祖先节点；`Pending` 队列保持不变，UI 仍每 200ms 增量挂载节点。
- **减少分配**：每目录只创建 **Top-200 大小的文件节点**（`FinalizeNode` 本来最多保留 200 项；「其余 N 项」由 `node.FileCount`（真实文件总数）+ `node.Size - keptSum` 精确重建）；`FileSystemNode.Children` 改为**惰性创建**（文件节点不再各分配一个 `ObservableCollection`）。
- **UI 刷新减负**：`PublishFromBackground` / `RefreshPercent` 只对 `PropertyChanged != null`（已绑定）的节点触发事件；深树未绑定节点只更新字段——扫描期间 UI 线程 5fps 的刷新成本大幅降低。

---

## 3. 垃圾清理扫描优化（并行 + 单遍枚举）

- **单遍 `FileSystemEnumerable`**：`FastTreeWalk` 取代 `FileInfo`/`DirectoryInfo` 递归（`SafeEnumeration` 已移除）。`RuleBasedCleaner.ScanContent`：先一层枚举目标目录，把文件与顶层子目录分开；每个子目录分区做一次递归遍历（span 内匹配扩展名/前缀/模式/年龄/大小）；空目录语义与原 `GetDirSize == 0` 等价（只含 0 字节文件的目录仍视为空，有测试锁定）。
- **空目录清理范围（审查后收紧）**：带文件筛选的规则（如 `user.old.logs`：`.log` + 7 天）**只清理命中的文件**，不再顺带收集空目录/只含 0 字节文件的目录——否则清“旧日志”会把 `%LOCALAPPDATA%` 全树的空目录乃至只剩空目录的应用目录都移入回收站，而确认页的 Top-N 预览看不到这些 0 字节项。无筛选规则与 `OnlyEmptyDirectories` 规则保留“空目录也可清理”的语义；需要判定空目录的枚举不忽略不可访问目录，遇异常即放弃本次空目录判定，避免把“没权限看到内容”的目录误判为空目录。
- **重规则分区并行**：顶层子目录 ≥ 4 时 `Parallel.For`，`PartitionConcurrency = 4`，按分区顺序确定性合并；分区内异常隔离、取消透传。
- **多规则并行**：`DiskCleanerService.ScanAsync` 用 4 个 worker 按索引取任务；单规则异常照旧隔离为 `ScanErrors`（稳定按规则索引排序）、`OperationCanceledException` 统一重抛、`progress` 的 `done` 为「已完成规则数」（1..N）；旧 2 参 / 3 参调用保持兼容。
- **清理页状态文案**：并行扫描下 `done` 是完成数而非规则下标，进度文案改为「正在并行扫描 x/y…」（避免显示一条并未在跑的规则名）。
- 结果：全量从 9.7–16.6s 降到 **2.2–2.3s**（空闲）/ 4.8s（高负载）；清理结果（条目、字节数）与改造前一致（`user.old.logs` 约 667.82 MB 不变，仅活日志文件数 ±2 漂移）。

---

## 4. UI 与入口变化

- **页头提示**（空间分析页，驱动芯片右侧）：
  - 非管理员：`⚡ 开启 MFT 加速（需管理员）` ghost 按钮 → 点击调用现有 `RestartElevatedCommand`（UAC 提权重启）；Tooltip 说明「NTFS 磁盘根目录将直接读取 MFT，速度提升一个数量级」。
  - 管理员：绿色胶囊 `⚡ MFT 加速就绪`。
- **结果引擎徽章**：扫描完成后在路径右侧显示 `MFT 快速扫描` 或 `目录枚举` 小徽章（Tooltip 说明）；状态栏文案：`完成（MFT 快速扫描）：…`。
- **引擎选择器**：路径输入框右侧新增下拉「引擎：自动 / 引擎：MFT 快速 / 引擎：目录枚举」（默认自动）。非管理员/非本地路径强制 MFT 时自动回退，并通过 Toast 说明原因。
- **CLI**：`--scan --json` 增加 `"engine": "mft" | "directory"`；文本输出增加 `引擎：MFT 快速扫描 / 目录枚举`；无其它字段变化（`DiskAnalysis` 新增带默认值的 `Engine`）。
- **MCP**：`analyze_disk` 共用 `DiskOperations`，管理员进程下自动走 MFT（返回字段不变）。
- **透明回退**：MFT 任何失败（非 NTFS、非驱动器根、解析异常、权限被拒）都返回原因并回到并行目录枚举，用户无感；`DiskOperations` 同样先试 MFT 再回退。

---

## 5. 验证

### 5.1 自动化（208 项全绿）

- 新增 `tests/DiskAnalyzer.Tests/Performance/MftParsingTests.cs`（11 项）：数据 run 解码（多字节、负偏移、稀疏、损坏）、resident/non-resident 文件大小、目录、Win32 名优先于 DOS 别名、reparse/unused/extension 记录跳过、USA fixup 损坏拒绝、`$MFT` record 0 runlist、**`$ATTRIBUTE_LIST`（resident / non-resident）与扩展记录大小读取**、树构建（大小/计数/孤儿丢弃/200 上限 + 精确「其余 N 项」/220 个子目录）。
- 新增 `tests/DiskAnalyzer.Tests/Performance/DiskScannerTests.cs`（5 项）：并行扫描总量/计数/目录树、每目录 Top-200 文件节点 + 真实 FileCount、取消、MFT 路径门槛（仅驱动器根）、非根路径返回原因而不抛异常。
- `ShellInteractionTests` 新增 `ApplyMftResult` 外壳状态测试（引擎徽章、统计卡、CurrentNode/TreemapRoot/CurrentItems）。
- 清理侧新增 `tests/DiskAnalyzer.Tests/Cleaning/CleanScanEngineTests.cs`（12 项）覆盖 Filter/空目录语义、分区并行一致性、junction 不跟随、并发上限、错误隔离/进度/取消。

### 5.2 真机实测记录

| 验证 | 命令 / 方式 | 结果 |
|---|---|---|
| 非管理员全盘 | `dotnet DiskAnalyzer.dll --scan C:\ --json` | 14.96s，`engine=directory`，456.8 GB / 1,408,955 文件 / 326,964 目录（与旧基线同量级；旧 222.2s） |
| 非管理员子目录 | `--scan %LOCALAPPDATA%` | 1.98s（旧 23.45s） |
| 提权 MFT | 管理员执行 `--scan C:\ --json` | **9.5–10.2s**，`engine=mft`，425.38 GiB / 1,352,110 文件 / 350,368 目录；`pagefile.sys` 20.43 GB、`hiberfil.sys` 13.63 GB 正确 |
| 提权目录对照 | `DISKANALYZER_DISABLE_MFT=1` 提权 `--scan C:\` | 28.8–41.2s，442.43 GiB / 1,514,782 文件 / 350,324 目录（硬链接重复计、ACL 目录缺失） |
| 非管理员 GUI | 真实窗口点击路径 → 开始分析（真实 C 盘扫描截图因含个人环境数据未随仓库发布） | 实时统计卡/进度/引擎徽章 `目录枚举` 正常；C:\ **12.5s** 完成 425.49 GB / 1,408,973 文件 / 326,968 目录 |
| 清理全量 | `dotnet DiskAnalyzer.dll --scan-garbage --json` | 2.2–2.3s（空闲）/ 4.8s（高负载）；结果与旧版一致 |
| 清理预览/规则 | `--list-rules`、`--clean <id> --json`（不带 --confirm） | 31 条规则；exit 3 且不删除 |

> 未完成项（如实记录）：**管理员 GUI** 的端到端截图验证被全屏游戏窗口遮挡（提权 GUI 已能启动，但屏幕捕获到的是前台游戏；非侵入原则下未继续注入输入）。该路径由「提权 CLI 使用同一 `MftDiskScanner`/`MftTreeBuilder` 实盘验证」+「`ApplyMftResult` VM 单测」+「非管理员 GUI 同构路径实测」覆盖。建议在无人占用桌面时手动点一次「以管理员重启 → C:」复核。

> 说明：早期真实环境截图（含本机路径/目录名）已从仓库与历史中移除；当前脱敏后的界面截图（空态、规则库、助手、方块图、中/英文、两种窗口尺寸）见 [docs/screenshots](screenshots/)。

---

## 6. 已知限制与下一步

1. **子目录与引擎选择**：MFT 现已支持卷内任意本地目录（子树提取）；自动模式仅在驱动器根目录用 MFT（子目录默认并行枚举，普通子目录更快），可在路径栏下拉或 CLI `--engine mft` 强制。强制 MFT 读整卷的固定成本约 6s；对 junction/不可解析路径会先读完整卷 MFT 再回退（实测 8.21s → `engine=directory`），自动模式不会触发这一浪费。
2. **管理员依赖**：标准用户无法打开卷句柄（Win32 5）。页头已提供一键提权入口；不强制、不自动弹 UAC。后续可考虑「首次点 C: 卡时询问是否以管理员重启」。
3. **统计口径**：MFT 结果对硬链接去重、包含 ACL 保护目录，与资源管理器/旧目录枚举不完全一致；建议在 UI 上补一个说明（Tooltip 或设置项「硬链接去重」开关）。
4. **MFT 路径仍占时**：读 2.97 GB MFT（本机约 5s，含解析）+ 构建完整 135 万文件节点树（约 2.6s）。下一步：① 惰性文件子节点（只为当前浏览的目录物化文件节点，可省 1–2s 与大量内存）；② `--scan`/MCP 仅需总大小+Top 目录时走「汇总模式」，跳过整树构建（预计 CLI ≈ 6s）；③ 读缓冲调优。
5. **USN 增量刷新**：首次全量后，可用 USN 日志只重扫变化目录，实现「再次扫描秒出」；当前未实现。
6. **`user.old.logs`** 仍扫描整个 `%LOCALAPPDATA%`（约 2–3s），可考虑收窄规则或提供快速/深度两档。
7. **诊断开关**（环境变量，正常使用无需设置）：
   - `DISKANALYZER_DISABLE_MFT=1`：强制目录枚举（对照基准）。
   - `DISKANALYZER_SCAN_WORKERS=N`：并行目录枚举 worker 数（1–32，默认 min(核数,8)）。
   - `DISKANALYZER_MFT_DEBUG=1`：向 stderr 输出阶段耗时与统计。
   - `DISKANALYZER_MFT_PROBE=1`：输出 pagefile/hiberfil/swapfile 解析追踪（很慢，仅排障）。
   - `DISKANALYZER_MFT_STAT=Users\...\Path`：打印指定子树在 MFT 树中的大小/计数（需配合 DEBUG）。

---

## 7. 文件地图

| 文件 | 职责 |
|---|---|
| `Services/Mft/MftDiskScanner.cs` | 卷句柄、NTFS 卷信息、MFT 读取循环、并行解析、属性列表解析、`$MFT` 定位、进度/诊断 |
| `Services/Mft/MftRecordParser.cs` | 纯解析：USA fixup、`$FILE_NAME`/`$STANDARD_INFORMATION`/`$DATA`/`$ATTRIBUTE_LIST`、扩展记录大小读取 |
| `Services/Mft/MftDataRuns.cs` | NTFS data run（mapping pairs）解码 |
| `Services/Mft/MftTreeBuilder.cs` | MFT 记录 → `FileSystemNode` 树（大小/计数/Top-200/汇总节点），并行装配 |
| `Services/Mft/MftNative.cs` | Win32 P/Invoke（`CreateFileW`、`DeviceIoControl`、`NTFS_VOLUME_DATA_BUFFER`） |
| `Services/DiskScanner.cs` | 重写：并行 + `FileSystemEnumerable` 的目录扫描回退引擎 |
| `Services/DiskOperations.cs` | `AnalyzeDiskAsync` 先试 MFT（管理员+驱动器根）再回退；`DiskAnalysis.Engine` |
| `Cli/CliCommands.cs` | `--scan` 输出 `engine` 字段与「引擎：」文本 |
| `ViewModels/MainWindowViewModel.cs` | 双引擎调度、MFT 进度/结果应用、引擎徽章、`IsMftAccelerationReady`/`ShowMftHint` |
| `Views/AnalyzeView.axaml` | 「开启 MFT 加速（需管理员）」按钮 / 「MFT 加速就绪」胶囊 / 引擎徽章 |
| `Services/Mft/MftTreeBuilder.cs`（补充） | `TryBuild(..., relativeTargetPath, …)`：按相对路径解析目标目录并只构建其子树 |
| `Models/FileSystemNode.cs` | 原子目录计数、惰性 `Children`、无绑定节点跳过事件 |
| `Services/Cleaning/FastTreeWalk.cs`、`Rules/RuleBasedCleaner.cs`、`CleanerBase.cs`、`Cleaners/UninstallResidueCleaner.cs`、`DiskCleanerService.cs` | 清理扫描单遍枚举 + 分区/规则并行 + 隔离 |
| `tests/DiskAnalyzer.Tests/Performance/*`、`Cleaning/CleanScanEngineTests.cs` | 离线单测 |

**复现**：
```powershell
dotnet build DiskAnalyzer.csproj -c Release
# 非管理员：并行目录枚举
dotnet bin\Release\net10.0-windows\DiskAnalyzer.dll --scan C:\ --json --top 12
# 管理员：MFT 快速扫描（PowerShell 以管理员身份运行）
dotnet bin\Release\net10.0-windows\DiskAnalyzer.dll --scan C:\ --json --top 12
# 垃圾清理扫描
dotnet bin\Release\net10.0-windows\DiskAnalyzer.dll --scan-garbage --json
```
