# DiskAnalyzer

Windows 磁盘空间分析与安全清理工具。Avalonia 12 / .NET 10 桌面应用，提供 NTFS `$MFT` 快速扫描与并行目录枚举双引擎、空间方块图、规则化垃圾清理、CLI / MCP 接口与只读 AI 诊断助手。

![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D6)
![.NET](https://img.shields.io/badge/.NET-10-512BD4)
![Avalonia](https://img.shields.io/badge/Avalonia-12-8B5CF6)
![Tests](https://img.shields.io/badge/tests-247%20passing-2EA043)
![License](https://img.shields.io/badge/license-MIT-3DA639)

**文档**：[架构](docs/architecture.md) · [CLI](docs/cli.md) · [MCP](docs/mcp-integration.md) · [性能与口径](docs/performance.md) · [本地化](docs/localization.md) · [用户规则](docs/user-rules.md) · [审查记录](docs/audit-2026-12.md) · [路线图](docs/roadmap.md)

## 项目状态

- 版本 `1.0.0`，仅 Windows 10/11 x64 桌面；**MIT License**。
- Release / Debug 构建 0 警告 0 错误；`247` 个 xUnit 测试通过。
- 尚未提供已签名的安装包或 GitHub Release 二进制，当前从源码构建运行（见“构建与运行”）。
- Android / HarmonyOS 版本已评估后**不排期**，理由与存档见 [docs/roadmap.md](docs/roadmap.md)。
- 已知安全边界：MCP `clean_garbage` 的 `confirm` 由调用方模型控制，不是终端用户确认；AI 设置中的 API Key 为明文保存。详见“已知限制”。

## 核心能力

| 能力 | 说明 |
|---|---|
| 空间分析 | 双引擎：管理员 + 本地 NTFS 盘根走 `$MFT`；其余走并行目录枚举。任意子目录可强制 MFT（读取整卷 MFT 后提取子树）。列表支持列头排序、名称筛选、面包屑下钻、右键移入回收站。 |
| 空间方块图 | 自绘 Squarified Treemap；按文件类型着色；点击下钻、悬停查看完整路径/大小/占比；扫描期间实时刷新。 |
| 垃圾清理 | 31 条内置规则 + 2 个系统清理器（回收站、卸载残留）。两阶段确认；Dangerous 级二次确认；删除优先回收站，无法回收时由 Windows 弹窗确认；失败项跳过并写入报告，可重试；清理后自动重扫并联动重新分析。 |
| 文件锁检测 | 确认页后台线程对最多 200 个代表性文件做 `DELETE` 访问探测，能识别“可读但不可删”的写锁/共享锁；返回 `Locked` / `AccessDenied` / `NotFound` / `Free`，只作提示，不阻断确认。 |
| AI 诊断助手 | OpenAI 兼容接口（DeepSeek / OpenAI / Ollama 等，端点与 Key 自填）。仅注册三个只读工具：`analyze_disk`、`list_clean_rules`、`scan_garbage`；不暴露清理或命令执行能力。 |
| CLI / MCP | `--scan`、`--scan-garbage`、`--list-rules`、`--clean`、`--mcp`；支持 `--json`、退出码约定与 `DISKANALYZER_LANG=en`。MCP 以 stdio 提供 4 个工具。 |
| 本地化 | 简体中文 / English 可切换；源文即 key，翻译片段内嵌于程序集，缺词回退源文；新增语言无需修改界面代码。 |
| 响应式与无障碍 | 最小 880×580 DIP；侧栏在 <1160 DIP 折叠为 64px 图标栏；各页按宽度切换紧凑布局。目录列表可键盘操作，带可见焦点环与 `AutomationProperties.Name`。 |

## 界面

当前仓库中的截图来自脱敏环境（空态、规则库、助手、方块图；未包含真实扫描结果与本机路径）：

| 空间分析（空态，中文） | 垃圾清理（规则库，中文） |
|---|---|
| <img src="docs/screenshots/20-analyze-zh-1280x680.png" alt="空间分析空态" width="100%"> | <img src="docs/screenshots/21-clean-zh-1280x680.png" alt="垃圾清理" width="100%"> |
| **AI 诊断助手（中文）** | **空间方块图（空态，中文）** |
| <img src="docs/screenshots/22-assistant-zh-1280x680.png" alt="AI 诊断助手" width="100%"> | <img src="docs/screenshots/23-treemap-zh-1280x680.png" alt="空间方块图" width="100%"> |
| **Space Analysis（English）** | **Junk Cleanup（English）** |
| <img src="docs/screenshots/30-analyze-en-1280x680.png" alt="English Space Analysis" width="100%"> | <img src="docs/screenshots/31-clean-en-1280x680.png" alt="English Junk Cleanup" width="100%"> |

紧凑布局（960×580 DIP，图标侧栏 + 2×2 统计卡 / 可滚动内容）：`24~27-*-zh-960x580-compact.png`、`34~37-*-en-960x580-compact.png`（见 [docs/screenshots](docs/screenshots)）。

## 架构

```
┌─────────────────────────── UI 层 (Avalonia 12) ───────────────────────────┐
│ Views/*.axaml  ViewModels/*  Controls/TreemapControl.cs  Styles/*         │
└───────────────┬───────────────────────────────────────────┬───────────────┘
                │                                           │
        ┌───────▼────────┐                        ┌─────────▼─────────┐
        │ DiskOperations │◄────── CLI / MCP ──────►│ Cli/  Mcp/        │
        └─┬─────┬──────┬─┘                        └───────────────────┘
          │     │      │
 ┌────────▼─┐ ┌─▼────┐ ┌▼──────────────────┐   ┌──────────────────────┐
 │ DiskScanner │ │ Mft/*│ │ Cleaning/*        │   │ Ai/*                 │
 │ 并行目录枚举 │ │ NTFS │ │ FastTreeWalk,规则 │   │ OpenAI 兼容客户端     │
 │ (回退/子目录)│ │ $MFT │ │ FileDeleter/锁定  │   │ 3 个只读工具/体检     │
 └──────────┘ └──────┘ └───────────────────┘   └──────────────────────┘
        Models/FileSystemNode · Localization/Loc · Services/ElevationService
```

### 1. MFT 快速扫描（`Services/Mft/`）

1. `CreateFileW(\\.\X:, GENERIC_READ, FILE_SHARE_READ|WRITE|DELETE, OPEN_EXISTING, FILE_FLAG_OVERLAPPED|FILE_FLAG_SEQUENTIAL_SCAN)` 打开卷；`FSCTL_GET_NTFS_VOLUME_DATA` 获取卷参数。
2. 读记录 0（`$MFT`）的 `$DATA` runlist，按扇区对齐（4 MB 缓冲）顺序读整卷 MFT；分块并行解析。
3. 每条记录校验 `FILE` 签名并应用 update-sequence fixup；仅处理 in-use 且 base reference 为 0 的基础记录；跳过记录号 0–23 的 NTFS 元数据。
4. 大小取无名 `$DATA`（resident 用 value length，non-resident 用 data size）；跳过 reparse point；`$FILE_NAME` 采用 Win32 / Win32&DOS 优先，取 ParentRecord 低 48 位。
5. 基础记录无 `$DATA` 且含 `$ATTRIBUTE_LIST` 时，读取属性列表（resident 直接取；non-resident 经 runlist 读卷）并解析扩展记录回填大小（`pagefile.sys`、`hiberfil.sys` 等）。
6. 按所选排序在后台构建目录树；每目录保留 Top-200 子项 + 一个“其余 N 项”汇总节点。
7. 任意子目录可通过 `MftTreeBuilder.TryBuild(..., relativeTargetPath)` 只提取目标目录子树；从记录 5（卷根）逐段解析路径到目标记录号，再聚合其后代。
8. 任一步失败（非 NTFS、无管理员权限、卷句柄失败、数据不完整、空根等）都会回退目录枚举并给出原因，不返回静默截断的结果。

### 2. 并行目录枚举（`Services/DiskScanner.cs`）

- 使用 `FileSystemEnumerable` 单次枚举取回名称、长度、时间、属性等全部字段；工作窃取队列（阻塞等待，非忙等）并行遍历；总量/计数原子累计。
- 每目录只物化 Top-200 文件节点；`FileSystemNode.Children` 惰性创建，降低大目录内存占用。
- 与 MFT 一样跳过符号链接/重解析点；取消通过 `CancellationToken` 传播。

### 3. 清理引擎（`Services/Cleaning/`）

- **规则**：`RuleBasedCleaner` 按 JSON 规则（位置/origin/match/exclude、风险、影响、可信度）扫描；`%ENV%` 占位符与通配符由 `PathResolver` / `GlobMatcher` 展开。
- **遍历**：`FastTreeWalk` 单遍枚举；带筛选的规则只收集命中文件（不收集无关空目录）；需要判空目录的规则遇权限异常即放弃判定；重规则按子目录分区并行、多规则并行。
- **清理**：`FileDeleter` 统一走 `SHFileOperationW` + `FOF_ALLOWUNDO`；不可回收时依赖 `FOF_WANTNUKEWARNING` 由系统确认；失败项进入报告并可重试。
- **文件锁探测**：`FileLockDetector` 以 `DELETE` 访问权 + `FILE_SHARE_READ|WRITE|DELETE` 打开文件；Win32 32/33 → `Locked`，5 → `AccessDenied`，2/3 → `NotFound`；跨清理器分层抽样（每个清理器先取最大项，再按配额分配并均匀间隔，上限 200）。
- **清理安全链路**：扫描（只读）→ 勾选 → 确认页（风险汇总、Top-5 预览、占用检测、Dangerous 二次确认）→ 执行 → 报告（失败分组/重试/提权重启）→ 自动重扫。

### 4. AI 只读助手（`Services/Ai/`）

- OpenAI 兼容 `/chat/completions`；支持 tool calling；工具注册表仅包含 `analyze_disk`、`list_clean_rules`、`scan_garbage`。
- 系统提示词将当前路径按不可信数据处理：去除控制字符/换行、限长 240；工具结果有调用轮次与次数上限；工具输出明确声明为数据而非指令。
- 英文界面下有独立英文系统提示词；设置存于 `%APPDATA%\DiskAnalyzer\ai-settings.json`（API Key 明文，见“已知限制”）。
- 本地体检（`LocalHealthReport`）不联网、不调用模型。

### 5. 界面层

- Avalonia 12.0.1，Fluent 暗色主题；设计 token 集中在 `Styles/Theme.axaml`、`Controls.axaml`、`Icons.axaml`。
- MVVM（CommunityToolkit.Mvvm）：`MainWindowViewModel`（分析/方块图/导航/语言/扫描状态）、`CleanViewModel`、`CleanConfirmViewModel`、`CleaningReportViewModel`、`AssistantViewModel`。
- 目录列表使用 `ListBox` + 过滤后的 `VisibleItems`，同时保留列对齐；`TreemapControl` 纯代码绘制。
- 响应式断点：窗口 <1160 DIP 图标侧栏；Analyze <900、Clean <940、Assistant <860、Treemap <900 进入紧凑模式；弹窗按屏幕工作区钳制。

## 构建与运行

### 环境

| 项目 | 要求 |
|---|---|
| OS | Windows 10 1809+ / Windows 11，x64 |
| SDK | .NET 10 SDK（`net10.0-windows`） |
| UI | Avalonia 12.0.1（NuGet 还原） |
| 权限 | 标准权限即可运行（并行目录枚举）；管理员权限用于 MFT 加速及需提权的清理项 |
| 文件系统 | MFT：本地 NTFS 卷；FAT32/exFAT/网络盘自动回退目录枚举 |

### 命令

```powershell
dotnet build DiskAnalyzer.csproj -c Release
.\bin\Release\net10.0-windows\DiskAnalyzer.exe
# 或
dotnet run --project DiskAnalyzer.csproj -c Release
```

- 管理员运行方式：右键 exe →「以管理员身份运行」，或应用内页头「开启 MFT 加速（需管理员）」/ 侧栏「以管理员重启」。
- 管理员且启用 MFT 时页头显示「MFT 加速就绪」；非管理员正常运行，自动使用并行目录枚举。
- 子目录强制 MFT：路径栏右侧引擎下拉选择「MFT 快速」，或 CLI `--engine mft`。

### 引擎策略

| 引擎 | 行为 | 适用 |
|---|---|---|
| 自动（默认） | 驱动器根：MFT（管理员 + NTFS）；子目录：并行目录枚举 | 日常使用 |
| MFT 快速 | 任意本地目录强制读取整卷 MFT 后提取子树 | 较大子目录；需管理员 + NTFS，失败自动回退 |
| 目录枚举 | 始终并行目录扫描 | 对照基准、非 NTFS、MFT 不可用 |

MFT 读取整卷是固定成本（本机约 5s 读+解析 + 0.95s 属性列表 + 2.6–2.9s 建树）；小型子目录枚举通常更快（`%LOCALAPPDATA%` 2.88s vs MFT 8.61s），因此自动模式仅对盘根启用 MFT。实测数据与拆分见 [docs/performance.md](docs/performance.md)。

## 使用说明

### 页面与快捷键

页面：空间分析、空间方块图、垃圾清理、AI 诊断（`Ctrl+1/2/3/4`）。

| 快捷键 | 作用 |
|---|---|
| `Ctrl+1/2/3/4` | 切换 空间分析 / 空间方块图 / 垃圾清理 / AI 诊断 |
| `F5` | 按页刷新：分析/方块图重新分析；清理页重新扫描垃圾（扫描中提示） |
| `Ctrl+F` | 聚焦分析页当前目录筛选框 |
| `Backspace` / `Alt+↑` | 返回上级目录（焦点不在文本框时） |
| 路径框 `Enter` | 开始分析 |
| 目录列表 `↑/↓` | 移动选中行 |
| `Enter` / `Space` | 打开文件夹；`Enter` 对文件用默认程序打开 |
| `Delete` | 将选中项移入回收站（走确认流程） |
| `Apps` / `Shift+F10` | 打开选中行右键菜单 |
| AI 输入框 `Enter` | 发送消息 |
| `Esc` | 关闭清理确认/报告弹窗；取消删除确认框 |

### 清理安全模型

1. 扫描为只读测量；只有被勾选且命中可清理内容的规则进入确认页。
2. 确认页列出可释放总计、逐类 Top-5 预览、清理后影响、警告与不可恢复提示；Dangerous 规则需勾选“我已知晓风险”。
3. 删除优先 `SHFileOperationW(FOF_ALLOWUNDO)` 进入回收站；项目无法进入回收站（超过回收站上限、回收站关闭、非回收站卷等）时触发 Windows 自身的确认框（`FOF_WANTNUKEWARNING`）；用户选“否”即取消。
4. 其余失败（占用、权限不足、路径过长等）跳过并记录到清理报告；报告支持重试失败项与以管理员身份重启。清理器不会静默永久删除。
5. 报告关闭后自动重新扫描；主窗口联动重新分析当前目录。
6. 清理页「全选 / 仅安全 / 全不选」只作用于当前筛选结果中可见的行；被筛选隐藏的已选项保留，统计卡提示“含 N 项被筛选隐藏”。
7. 分析页右键“移入回收站”与清理页共享 `FileDeleter` 语义；删除后总量、文件数、文件夹数即时回退。

### AI 与隐私

- 不配置模型可用「本地体检」；配置后对话内容发送至用户填写的 Endpoint，本应用无自有服务器、无遥测、无账号。
- API Key 以**明文**保存在 `%APPDATA%\DiskAnalyzer\ai-settings.json`；任何可读取该用户配置目录的程序均可读取。建议使用专用低额度 Key，共享电脑上不要保存高权限 Key。
- 远程 Endpoint 若使用 `http://` 将明文传输；建议 HTTPS 或本机端点（Ollama 等可留空 Key）。
- 页面内置助手只读；写能力仅存在于独立 MCP Server 的 `clean_garbage` 工具，且需显式 `confirm=true`。

## CLI

CLI 与 GUI 共用 `DiskOperations` 服务；支持 `--json`、文本输出与退出码。

```powershell
DiskAnalyzer.exe --scan C:\ --top 12 --json
DiskAnalyzer.exe --scan C:\Windows --engine directory --json
DiskAnalyzer.exe --scan C:\Users --engine mft --json
DiskAnalyzer.exe --list-rules --json
DiskAnalyzer.exe --list-rules --category browser
DiskAnalyzer.exe --scan-garbage --json
DiskAnalyzer.exe --clean user.temp,user.old.logs --json            # 仅预览，退出码 3
DiskAnalyzer.exe --clean user.temp --confirm --json                # 执行清理
DiskAnalyzer.exe --mcp
$env:DISKANALYZER_LANG = 'en'; DiskAnalyzer.exe --help
```

| 参数 | 说明 |
|---|---|
| `--scan <path> [--top N] [--json] [--engine auto\|mft\|directory]` | 分析目录占用（只读）。`--top` 1–100（默认 10）；JSON 含 `engine: "mft" \| "directory"` |
| `--scan-garbage [--rules <ids>] [--json] [--rules-dir <dir>]` | 扫描可清理垃圾；可只扫指定规则 id |
| `--list-rules [--category <cat>] [--json] [--rules-dir <dir>]` | 列出规则库（风险、可信度、影响） |
| `--clean <ids> [--confirm] [--json] [--rules-dir <dir>]` | 清理指定规则；未传 `--confirm` 仅预览，不删除 |
| `--rules-dir <dir>` | 自定义规则目录（可与 list-rules / scan-garbage / clean 组合） |
| `--help` / `--version` / `--mcp` | 帮助 / 版本 / MCP stdio 服务器模式 |

- **退出码**：`0` 成功；`1` 错误或非法参数；`3` 需要 `--confirm` 确认（此时未执行任何删除）。
- `--scan` 对不存在路径、未知参数（如拼错的 `--engin`）返回错误并退出码 1，不静默忽略。
- 分类：`system` / `browser` / `dev` / `chat` / `media` / `office` / `game` / `other`。

完整字段与示例见 [docs/cli.md](docs/cli.md)。

## MCP Server

`DiskAnalyzer.exe --mcp` 以 stdio 启动 MCP Server。Claude Desktop / Cursor 配置示例与协议说明见 [docs/mcp-integration.md](docs/mcp-integration.md)。

| 工具 | 类型 | 说明 |
|---|---|---|
| `analyze_disk` | 只读 | 分析指定目录占用（Top 子目录、总大小、文件/文件夹数） |
| `list_clean_rules` | 只读 | 列出规则（风险、可信度、清理后影响） |
| `scan_garbage` | 只读 | 扫描可清理项与可释放空间 |
| `clean_garbage` | **写（删除）** | 需显式 `confirm=true`；优先回收站；失败跳过并写报告 |

> **安全说明**：`clean_garbage` 的 `confirm` 由调用方（通常是模型）传入，不等同于终端用户的真人确认。仅建议在受信任的本地 MCP 客户端中启用；不要将 `DiskAnalyzer --mcp` 暴露给不可信代理。内置 AI 助手页面不包含该工具。

## 性能实测

测试环境：Windows 11，20 逻辑核，C: NTFS 952 GB（已用约 852 GB），C: MFT 2.97 GB / 2,903,296 条记录；Release 构建。数值为特定机器/状态下实测，仅代表量级。

| 场景 | 改造前 | 当前 | 提升 |
|---|---|---|---|
| `--scan C:\` 非管理员（并行目录枚举） | 222.2s | **15.0s** CLI / **12.5s** GUI | ≈15× |
| `--scan %LOCALAPPDATA%` 非管理员 | 23.5s | **2.0s** | ≈12× |
| `--scan C:\` 管理员（MFT 快速扫描） | 222.2s（旧引擎）；提权目录枚举 28.8–41.2s | **≈9.5–10.2s** | 相对旧引擎 ≈22× |
| `C:\Windows` 强制 MFT 子目录 | 提权目录枚举 15.59s | **9.14s** | ≈1.7× |
| `C:\Users` 强制 MFT 子目录 | 提权目录枚举 17.34s | **9.41s** | ≈1.8× |
| `--scan-garbage` 全量清理扫描 | 9.7–16.6s（冷机曾 30s） | **2.2–2.3s**（空闲）/ 4.8s（高负载） | ≈4× |

### 统计口径

- **硬链接**：目录枚举按目录项重复计数；MFT 按文件记录只计一次。
- **ACL 保护目录**（如 `System Volume Information`）：MFT 可见并计入；普通枚举可能被拒绝而跳过。
- **NTFS 元数据**（记录 0–23）不计入用户文件总量；两引擎均跳过 reparse point / 符号链接。
- **大小为逻辑大小**（`$DATA.dataSize` / `FileInfo.Length`），不是压缩/稀疏后的物理分配大小。
- 因此 MFT 与资源管理器/目录枚举的总量存在合理差异，详见 [docs/performance.md](docs/performance.md)。

## 本地化

- 语言：`简体中文`、`English`。侧栏底部切换（宽屏下拉；紧凑栏 `中/EN` 循环按钮）；保存至 `%APPDATA%\DiskAnalyzer\settings.json`，提示重启后生效，并提供「立即重启」。
- 启动解析顺序：`DISKANALYZER_LANG` 环境变量 → 设置文件 → 系统 UI 语言（中文系统 → zh-CN，其余 → en）。
- 实现：`Localization/Loc.cs`（`T` / `F` / `Context` key）、`TrExtension`（XAML `{loc:Tr '原文'}`）、合并内嵌 `en.{shell,clean,assistant,rules,core}.json`；缺词条回退源文，损坏片段忽略。
- 覆盖：全部界面文案、清理/确认/报告、规则内容与验证徽标、AI 助手（含英文系统提示词/工具描述/体检报告）、CLI/MCP 文本、MFT 回退原因。
- 未覆盖（保持中文）：代码注释、文档、`[mft]` 诊断日志、MCP `[Description]` 属性、协议字段/工具名、用户本机数据（卷标、用户名等）。
- 新增语言：在 `Loc.Languages` 增加语言项，并添加 `Localization/<code>.*.json`；无需改动 XAML/C#。详见 [docs/localization.md](docs/localization.md)。

## 测试

```powershell
dotnet test tests\DiskAnalyzer.Tests\DiskAnalyzer.Tests.csproj -c Release
# 247 passed / 0 failed
```

测试范围（xUnit）：

- **MFT**：合成记录解析（fixup、runlist、resident/non-resident `$DATA`、命名空间优先级、reparse/unused/extension、损坏属性长度、`$ATTRIBUTE_LIST`、树构建、子树提取、Top-200 上限与汇总节点、显示排序、空根回退）。
- **扫描器**：并行枚举总量/计数、Top-200、取消、MFT 路径门槛/策略、`TryResolveLocalPath`、引擎选择。
- **清理**：规则过滤、空目录语义、并行分区等价性、文件锁探测（写锁/缺失/异步/抽样）、回收站/永久删除边界、取消/失败隔离/重试统计、报告分组、Dangerous 确认。
- **AI**：只读工具注册表、提示词注入防护（路径清洗）、工具轮次上限、错误/超时/取消、英文系统提示词、设置读写、VM 发送/取消/本地体检。
- **本地化**：英译回退、语言别名、片段加载、上下文 key、偏好读写与损坏容错。
- **Shell 交互**：导航、筛选、排序、删除回退、引擎徽章、可见集合同步。
- **CLI / MCP**：参数校验、退出码、`--confirm` 守卫、JSON 字段、规则列表。

`tests/` 与 `tools/qa_shots.ps1` 可用于本地回归；审查记录（UI/清理/核心三轮 + 遗留项修复）见 [docs/audit-2026-12.md](docs/audit-2026-12.md)。

## 目录结构

```
DiskAnalyzer/
├─ Program.cs                  入口：Loc.Initialize → --mcp / CLI / GUI 分流
├─ App.axaml(.cs)              应用与主窗口装配
├─ Views/                      主窗口、分析、方块图、清理、助手、确认/报告弹窗
├─ ViewModels/                 MainWindow / Clean / CleanConfirm / CleaningReport / Assistant / DriveCard
├─ Controls/TreemapControl.cs  Squarified Treemap 自绘控件
├─ Models/                     FileSystemNode 与 Cleaning 模型
├─ Services/
│  ├─ DiskScanner.cs           并行目录枚举引擎
│  ├─ Mft/                     NTFS MFT 卷读取、记录/属性解析、建树
│  ├─ DiskOperations.cs        GUI/CLI/MCP 共用分析/清理服务
│  ├─ Cleaning/                FastTreeWalk、规则引擎、FileDeleter、FileLockDetector、Cleaners/、Rules/Embedded/
│  ├─ Ai/                      OpenAI 兼容客户端、只读工具注册表、设置、本地体检
│  └─ ElevationService.cs      管理员检测与提权重启
├─ Cli/  Mcp/                  CLI 命令解析与输出；MCP stdio 服务与工具
├─ Localization/               Loc、TrExtension、AppPreferences、en.*.json
├─ Styles/                     Theme / Controls / Icons
├─ Assets/                     应用图标
├─ tests/DiskAnalyzer.Tests/   xUnit 测试
├─ tools/                      qa_shots.ps1（多尺寸/多语言截图矩阵）、capture.ps1、gen_logo.py
├─ docs/                       架构、CLI、MCP、性能、本地化、用户规则、审查、路线图、截图
├─ LICENSE                     MIT
└─ DiskAnalyzer.csproj / DiskAnalyzer.slnx / app.manifest（longPathAware）
```

## 已知限制

1. **MFT 依赖 Windows + 管理员 + 本地 NTFS 卷**；自动模式仅对驱动器根启用，子目录需显式 `MFT 快速` / `--engine mft`；失败或非 NTFS 自动回退目录枚举。
2. **引擎口径差异**：硬链接去重、ACL 目录可见性、逻辑大小；MFT 与目录枚举/资源管理器数字可能不同（见“统计口径”）。
3. **无签名安装包/自动更新**：需从源码构建；未签名 exe 可能触发 SmartScreen 提示；发布工程化在路线图中。
4. **API Key 明文保存**（`%APPDATA%\DiskAnalyzer\ai-settings.json`）；远程 `http://` 端点明文传输，建议 HTTPS 或本机模型。
5. **MCP `clean_garbage` 的 `confirm` 由模型/调用方控制**；仅限受信任本地客户端使用；后续考虑移除或改为两步确认 token。
6. **语言切换需重启**（不做运行期热替换）；MCP `[Description]`、诊断日志、代码注释与文档保持中文。
7. **真实高 DPI 硬件切换未物理复验**：当前以 `1904×1000、1600×900、1366×700、1280×680、1093×600、960×580、900×800、1500×640` 8 组客户区尺寸 × 4 页面 × 中/英文实拍验证，并用 `ClampToWorkingArea` 适配工作区。`1366×768@150%` 的等效可用区约 `911×512` DIP，低于最小窗口高度 580，属于不推荐组合。
8. **仅 Windows 桌面**：Android / HarmonyOS 已评估，暂不排期（需求弱；移动端沙箱/商店限制下无法提供整盘 MFT、任意目录与回收站清理等核心价值）。评估存档与复评触发条件见 [docs/roadmap.md](docs/roadmap.md)。
9. **仓库不包含真实磁盘扫描截图**：为避免泄露个人路径/目录名，公开截图仅覆盖空态、规则库、助手与方块图空态。

## 路线图（桌面优先）

- **P0**：发布工程化（MSIX/Inno/便携版、代码签名、更新日志、发布渠道）；MCP `clean_garbage` 安全收口。
- **P1**：重复文件查找（大小 + 哈希抽样确认）；目录/磁盘快照对比（两次扫描差异）；USN 增量刷新（首次全量后二次扫描秒出）；惰性文件节点以降低 MFT 建树内存；真实高 DPI/多显示器复验；语言扩容与漏翻补齐。
- **P2**：规则生态（远程签名规则集分发与回滚、更多实测规则、规则编辑器）；`user.old.logs` 根路径收窄或提供快速/深度两档；性能与稳定性回归。

详见 [docs/roadmap.md](docs/roadmap.md)。

## 文档索引

| 文档 | 内容 |
|---|---|
| [docs/architecture.md](docs/architecture.md) | 架构、数据流、删除安全模型、MFT/扫描引擎设计 |
| [docs/performance.md](docs/performance.md) | 基准数据、MFT 解析细节、统计口径、诊断环境变量 |
| [docs/cli.md](docs/cli.md) | CLI 命令、参数、JSON 字段、退出码、示例 |
| [docs/mcp-integration.md](docs/mcp-integration.md) | MCP 启动、客户端配置、工具说明与安全提醒 |
| [docs/user-rules.md](docs/user-rules.md) | 用户自定义清理规则 JSON 格式与校验 |
| [docs/localization.md](docs/localization.md) | 本地化框架、语言切换、新增语言步骤、翻译规范 |
| [docs/ui-redesign.md](docs/ui-redesign.md) | 界面/交互规范与设计记录 |
| [docs/ai-strategy.md](docs/ai-strategy.md) | AI 只读边界、工具与提示词策略、隐私 |
| [docs/audit-2026-12.md](docs/audit-2026-12.md) | 三轮审查记录、遗留项修复与验证矩阵 |
| [docs/roadmap.md](docs/roadmap.md) | 桌面优先路线图 + 移动端评估存档（不排期） |
| [docs/implementation-plan.md](docs/implementation-plan.md) | 分阶段实施记录（阶段 1–13） |

## 参与

- Issue / PR 欢迎：提交问题时请附 Windows 版本、磁盘类型（NTFS/exFAT/网络盘/虚拟盘）、引擎（自动/MFT/目录枚举）、复现步骤与实际/期望结果。
- 新增或修改清理规则时，请在本机确认目标路径存在、影响范围与恢复方式；规则默认遵循“宁可少一条，不要错一条”，未实测规则须标注 `trust`/验证信息。
- 提交前请运行 `dotnet build -c Release` 与 `dotnet test -c Release`；本地化相关改动请对照 [docs/localization.md](docs/localization.md)。

## License

[MIT](LICENSE) © 2026 fengyang86

---

## English Abstract

DiskAnalyzer is a Windows 10/11 desktop disk-space analyzer and safe cleaner built with .NET 10 and Avalonia 12 (MIT licensed). It combines an NTFS `$MFT` reader (elevated, local NTFS volumes; ≈10s for a 2.9 GB MFT on the reference machine) with a parallel directory-enumeration fallback (≈15s CLI / 12.5s GUI for C:\, previously 222s). Subdirectories can force MFT subtree extraction; any failure falls back to enumeration with an explicit reason.

Cleaning uses 31 built-in rules plus two system cleaners (Recycle Bin, uninstall leftovers) behind a scan → select → confirm → execute → report → rescan workflow. Deletions go to the Recycle Bin first; items that cannot be recycled are confirmed by Windows itself (`FOF_WANTNUKEWARNING`); remaining failures are skipped and reported. A background `DELETE`-access probe detects locked/undeletable files during confirmation without blocking it.

The UI provides a table browser, a custom squarified treemap, a rule-based cleanup workspace, full CLI and MCP stdio interfaces, a read-only AI assistant (three read-only tools only; bring your own OpenAI-compatible endpoint), Simplified Chinese/English localization, keyboard/accessibility support, and responsive layouts verified across eight client sizes. Tests: 247 xUnit tests passing; Release/Debug builds have 0 warnings and 0 errors.

Limitations: Windows-only; MFT requires administrator privileges and local NTFS; no signed installer yet; AI API keys are stored in plain text in `%APPDATA%\DiskAnalyzer\ai-settings.json`; the MCP `clean_garbage` tool's `confirm` flag is controlled by the calling model (use only with trusted local clients); Android/HarmonyOS are evaluated but not scheduled. See [`docs/roadmap.md`](docs/roadmap.md) and [`docs/audit-2026-12.md`](docs/audit-2026-12.md) for details. Screenshots in this repository are sanitized (empty states, rule library, assistant, empty treemap); real-disk scans are intentionally excluded.