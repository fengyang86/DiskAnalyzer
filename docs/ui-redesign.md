# UI / UX 重构记录（v2.0 · 深空控制台）

> 状态：已完成并通过运行时验证（Release 构建 0 警告 / 0 错误；176 个单测全绿；逐页截图验收）
> 回答的用户反馈：
> 1. 整体 UI 不够满意，需要更美观 + 科技感；
> 2. 交互逻辑需要优化，希望更现代化、更简单；
> 3. （见 [AI 战略](ai-strategy.md)）AI 关联是否要在应用内做一个智能体？——不做通用 Agent，做只读「AI 诊断助手」。
> 关联文档：[AI 战略](ai-strategy.md) · [实施计划](implementation-plan.md) · [架构设计](architecture.md)

---

## 0. 一句话总结

把原来「浅色 Fluent + 顶部 Tab + 树形列表 + 折叠清理列表」的工具型界面，重构成一套**深空控制台（deep space console）**视觉与信息架构：
**左侧固定导航（4 个工作台）+ 每页独立页头/主操作 + 统一设计令牌 + 目录浏览器 + 方块图 HUD + 清理库卡片中心 + 只读 AI 诊断助手**；
交互上做减法：**点磁盘卡即扫、双击文件夹进入、列头点击排序、卡片整块可点、拖拽文件夹即分析、清理前扫描全部规则、危险确认/回收站安全链路保持不变**。

> 说明：重构前后对比图及早期真实环境截图（含本机路径/用户名/桌面内容）已移除；当前脱敏界面截图见 [docs/screenshots](screenshots/) 与 [README](../README.md)。

---

## 1. 设计系统（Design Tokens）

所有颜色、圆角、文字层级集中在 `Styles/Theme.axaml`、`Styles/Controls.axaml`、`Styles/Icons.axaml`，视图不再硬编码浅色/系统色。

### 1.1 视觉语言

- **主题**：固定深色（`RequestedThemeVariant="Dark"`）。背景为深空蓝黑渐变 `WindowBackdropBrush`，侧栏 `SidebarBrush`，卡片 `CardBrush`（上浅下深微渐变 + 1px 细边）。
- **主强调色**：青 `#22D3EE` → 靛紫 `#6C7CFF` 的 45° 渐变（主按钮、Logo、总面积数字、进度条）；文字上的强调色用 `#67E8F9`（`AccentTextBrush`）保证对比度。
- **语义色**：安全 `#34D399`、谨慎 `#F5B83D`、危险 `#F87171`，各配 soft 背景（`SuccessSoftBrush` 等）做胶囊/横幅。
- **层级**：`BgDeep #060A12` → `BgBase #0A101C` → `BgSurface #0E1626` → `BgRaised #142035` → `BgHover #1A2942`；边框 `BorderSubtle #16223A` / `Border #22304A` / `BorderStrong #31456A`。
- **文字**：Inter（`WithInterFont()` 默认字体）；标题 22 Bold / 16 SemiBold，正文 13，辅助 11.5，等宽数字与路径用 `Cascadia Mono, Consolas, monospace`（`TextBlock.mono`）。
- **形状**：卡片圆角 12–14，输入框/按钮 9–10，胶囊 5–16；选中态用 `AccentSoftGradientBrush` + 青色细边；主按钮渐变无边框、悬停轻微降透明度。
- **图标**：全部替换为 24×24 矢量 `StreamGeometry`（`Styles/Icons.axaml`，约 40 个 `Ico*` 键），通过 `<PathIcon Data="{StaticResource IcoXxx}"/>` 使用；不再用 emoji 作为主要功能图标。
- **动效**：按钮/行/卡片悬停背景与边框 120–150ms 过渡（`BrushTransition` / `DoubleTransition`）；其余尽量少动效，保证桌面工具的性能与可预期性。

### 1.2 控件规范（`Styles/Controls.axaml`）

| 类 / 控件 | 用途与规范 |
|---|---|
| `Button.primary` | 每页唯一主操作（开始分析 / 扫描垃圾 / 确认清理 / 发送），渐变背景 + 深色文字 |
| `Button.soft` | 次强调（清理选中、重试失败项、AI 建议 chip、提权重启） |
| `Button.ghost` | 低强调/工具栏动作（规则目录、取消、方块图快捷入口） |
| `Button.danger` | 扫描中的「取消扫描」，红 soft 背景 |
| `Button.icon` | 34×34 方形图标按钮（浏览、返回上级等） |
| `Button.nav` + `.active` | 侧栏导航项；未激活 70% 不透明度，悬停提亮，激活态渐变底 + 青边 |
| `Button.col` | 列头排序按钮（紧凑 ghost） |
| `Border.card` / `.cardHover` | 14px 圆角卡片（统计卡、列表容器、清理卡、对话区） |
| `TextBlock.h1 / .sub / .muted / .mono / .sectionLabel` | 统一文字层级 |
| `TextBox` / `TextBox.borderless` | 常规输入 14px / 最小高度 38 / 圆角 10 / 内边距 12,8 / 占位文字 `#8296BA`；无边框变体叠在自绘输入容器里时 `MinHeight=0`、`Padding=0` 并在容器内垂直居中；占位符对比度已提高 |
| `ProgressBar` | 4–6px 高、圆角、默认渐变前景 |
| `ToolTip` | 深色悬浮提示 |
| Fluent 资源覆写 | TextBox / ComboBox / ToolTip / ScrollBar 的背景、边框、悬停/聚焦/禁用色在 `Theme.axaml` 中统一覆盖为深色令牌，避免默认的浅灰/系统蓝 |

### 1.3 品牌 Logo

![品牌 Logo](screenshots/logo-512.png)

- **设计**：深空圆角方块底（`#0B1220` 系渐变 + 左上青、右下紫的环境辉光 + 玻璃高光边）；主体是一个青→蓝→紫渐变的**扫描环**（右下方留有窄缺口与圆形端帽，像仪表 / 雷达扫描，也呼应 "Disk"），环内是三根**上升的分析柱**（呼应 "Analyzer" / 柱状分析），带柔光晕与白色高光柱顶。16px 下仍能辨认"蓝色圆角块 + 环 + 三根柱"。
- **产物**：
  - `Assets/app.ico` — 多尺寸 Windows 图标（16 / 24 / 32 / 48 / 64 / 128 / 256，全部由 1024 母版 LANCZOS 缩放，PNG 帧），用于窗口图标、弹窗图标与 exe 嵌入图标（`<ApplicationIcon>`）；
  - `Assets/app-icon-128.png` — 侧栏品牌位（42px，`<Image>`）；
  - `Assets/app-icon-256.png` — 高清备用；
  - `docs/screenshots/logo-512.png` / `logo-sizes.png` — 文档预览与各尺寸对照。
- **接线**：`MainWindow.axaml`、`CleanConfirmView.axaml`、`CleaningReportView.axaml` 的 `Icon="/Assets/app.ico"`；`DiskAnalyzer.csproj` 的 `<ApplicationIcon>Assets\app.ico</ApplicationIcon>`；侧栏 `<Image Source="avares://DiskAnalyzer/Assets/app-icon-128.png"/>`。
- **可复现**：`python tools/gen_logo.py`（Pillow + numpy）可从零重绘所有产物；改配色/环缺口角度/柱高只需改脚本顶部参数后重跑。原 `Assets/avalonia-logo.ico` 已移除。
- 各尺寸效果：![Logo 尺寸对照](screenshots/logo-sizes.png)

---

## 2. 信息架构与外壳

```
┌──────────────┬──────────────────────────────────────────────────────────┐
│ 品牌 Logo    │  页面内容（每页自带页头、主操作、状态提示、内边距 22,18）    │
│ 工作台       │                                                          │
│  空间分析    │   空间分析：路径胶囊 / 空状态磁盘卡 / 统计卡 / 目录浏览表     │
│  空间方块图  │   空间方块图：HUD 标题 + 图例 + Treemap                   │
│  垃圾清理    │   垃圾清理：分类导航 + 搜索/风险/已实测筛选 + 规则卡片       │
│  AI 诊断     │   AI 诊断：只读体检 / 对话 / 设置（详见 ai-strategy.md）     │
│              │                                                          │
│ 权限卡片     │                                                          │
│ （提权入口）  │  ┌ 全局状态条：页面上下文提示 · 扫描进度 ─────────────────┐ │
└──────────────┴──────────────────────────────────────────────────────────┘
```

- 用**侧栏导航**替代顶部 Tab（`TabControl`）：每个页面都是独立 `UserControl`（`AnalyzeView` / `TreemapView` / `CleanView` / `AssistantView`），外壳只负责导航、全局状态条、拖拽遮罩、Toast 与弹窗注入。
- 顶部不再有跨页的全局工具条；每页页头展示自己的标题、说明与主操作，路径输入属于「空间分析」页，清理扫描属于「垃圾清理」页，概念不再混在一起。
- **全局状态条**（底部）：分析页显示实时扫描状态与进度；其他页显示该页的简短操作提示（避免把扫描状态带到不相关页面）。
- **Toast**：复制路径、移入回收站、提权失败等瞬时反馈在窗口底部居中浮出（2.6s），不打断操作。
- **拖拽遮罩**：把文件夹拖进窗口任意位置 → 全窗显示青色描边遮罩「松开鼠标，立即分析此文件夹」→ 松手后自动切到「空间分析」并开始扫描。
- **快捷键**：`F5` 按页面刷新（分析页 / 方块图页 = 重新分析，清理页 = 重新扫描垃圾；扫描进行中会提示，不会静默启动后台扫描）；`Ctrl+1/2/3/4` 切换四个工作台；`Ctrl+F` 聚焦当前目录筛选框；`Backspace` / `Alt+↑` 返回上级目录；路径框 `Enter` 开始分析；AI 输入框 `Enter` 发送；清理确认/报告弹窗 `Esc` 关闭。

---

## 3. 页面级改造

### 3.1 空间分析（`Views/AnalyzeView.axaml`）

| 维度 | 之前 | 现在 |
|---|---|---|
| 选择磁盘 | 路径栏左侧 ComboBox，与输入框重复显示 `C:\` | 页头右侧紧凑**磁盘芯片**（`C: 45%` `D: 72%`，点击即扫描）；空状态提供大型**磁盘卡**（容量条、已用/总量、可用空间，整卡可点），美观且信息更全 |
| 路径输入 | 34px 高、13px 小字，位置偏上 | 40px 高度自绘胶囊 + 16px 文件夹图标 + 14px 居中文本 + 占位提示（支持粘贴、拖入）；浏览按钮为 36px 图标按钮 |
| 开始/取消 | 并排按钮常驻 | 同一位置按状态切换：`开始分析`（渐变）↔ `取消扫描`（红 soft），扫描中路径胶囊下方出现 3px 进度条，页头出现「正在扫描」胶囊 |
| 总览 | 一行文字 `StatsText` | 4 张统计卡：总占用（青色等宽大字）/ 文件 / 文件夹 / 扫描用时；扫描过程中实时更新 |
| 目录结构 | `TreeView` 可展开树，列宽随缩进漂移；排序靠 ComboBox | **扁平目录浏览器**：当前目录内容以对齐的表格展示（名称、占比条、大小、修改时间、类型）；**双击文件夹进入**；面包屑条（可点任意层级返回）+ 返回上级按钮；右上显示当前目录条目数与总大小。去掉展开/收起的心智负担，列永远对齐 |
| 排序 | 顶部「排序：」下拉框 + SelectionChanged hack | **点击列头排序**（名称/大小/修改时间/类型），激活列显示 ↑/↓，再次点击反向；首次点大小/时间默认从大到小/新到旧，点文本列默认 A→Z |
| 筛选 | 无 | 工具栏搜索框（按名称筛选当前目录，160ms 防抖），显示「匹配 N 项」；无匹配时显示空状态引导；目录为空也有独立提示 |
| 行交互 | 右键菜单 | 悬停高亮行 + 右键菜单（打开所在文件夹 / 用默认程序打开 / 复制路径 / 移入回收站…）+ 双击进入 + 整行 ToolTip 显示完整路径 + 无权限徽标 |
| 删除 | 原生系统确认框（浅色） | 深色主题确认弹窗；删除只走回收站语义（`TryDelete(..., sendToRecycleBin: true)`）；无法回收（过大/回收站关闭/无回收站）时 Windows 会弹窗确认后才可能永久删除，取消即不删；其它失败明确提示；**不再静默永久删除**（见 §5 与 [审查修复记录](audit-2026-12.md)）；删除后总量/文件数/文件夹数即时回退，Toast 提示 |

> 取舍说明：用「扁平目录浏览器」替代「可展开树」。桌面磁盘分析器的核心任务是「快速向下钻取最大的目录」，面包屑 + 双击下钻 + 对齐列头比维护一棵巨大的展开树更快、更清晰；扫描仍会构建完整树模型（排序、方块图、清理联动共用）。

### 3.2 空间方块图（`Controls/TreemapControl.cs` + `Views/TreemapView.axaml`）

- **按文件类型语义着色**：目录（冷色蓝/青族，按名称稳定取色）、图像（紫）、视频（玫红）、音频（琥珀）、压缩包（橄榄）、代码（翠绿）、文档（冰蓝/深色文字）、其他（石板灰）；每族 5 个细微明度变体，2px 间隙，大块圆角 5px、小块 2.5px/0，顶部微高光 + 底部文字衬底。页面底部提供 8 色**图例**。
- **HUD 头部**（44px）：`← 返回上级` 胶囊（悬停高亮）+ 面包屑分段（超长前缀省略，末段加粗）+ 总大小 + 占根目录百分比 + 子项数。
- **悬停**：方块高亮描边 + 青色辉光；底部信息条显示 `名称 · 大小 · 占比% · 完整路径`；指针移出清除。
- **下钻/回退**：单击目录方块进入；点击头部任意处或返回胶囊回到上级；键盘 `Backspace` / `Esc` / `↑` 在控件获得焦点时回退；可下钻方块右上显示 `›` 提示。
- **空状态**：雷达扫描环 + 文字「分析完成后，空间方块图会显示在这里」+ 引导去空间分析页；无子项的文件根有独立提示。
- 渲染优化：squarify 低分配、双精度累加、零值/极小尺寸安全；沿用 `Root` / `Tick` 两个 StyledProperty，扫描期间 200ms 实时刷新。
- 截图：[空状态（中文）](screenshots/23-treemap-zh-1280x680.png) · [空状态（English）](screenshots/33-treemap-en-1280x680.png)；有数据/悬停/下钻截图因含本机数据未随仓库发布。

### 3.3 垃圾清理（`Views/CleanView.axaml` + `ViewModels/CleanViewModel.cs`）

- **页头**：标题「垃圾清理」+ 副标题「已实测的规则库定位缓存、临时文件与卸载残留，先扫描再勾选，确认后才会清理」；右侧：规则目录（ghost）、**清理选中 · N 项**（soft，未扫描或未选中可清理项时禁用）、**扫描垃圾**（primary，扫描中变为「扫描中…」并出现取消按钮）。
- **统计卡**：可释放（全部 44 项扫描结果，青色大字，未扫描显示 `—`）/ 已选（N 项 + 预计释放）/ 已释放累计 / 规则库（44 项 · 8 分类；42 规则 + 2 系统项）。
- **非管理员提示横幅**：琥珀色，带「以管理员重启」按钮（原来在工具条里的小按钮）。
- **分类导航栏**（190px）：全部 + 8 个分类（系统/浏览器/开发工具/即时通讯/影音媒体/办公软件/游戏/其他），显示名称与数量；扫描后显示每类可释放大小；当前分类高亮渐变 + 青边。
- **筛选工具条**：搜索框（规则名/软件名/说明，带清空按钮）、风险 chips（全部/安全/谨慎/危险）、「仅已实测」开关；有筛选时显示「筛选结果 X / 44 项」与「清除筛选」；`全选 / 仅安全 / 全不选` 收为一行紧凑文本按钮。
- **规则卡片 = CheckBox**：自定义 `RuleCardCheckBoxTheme`，整张卡片可点击勾选（键盘/无障碍可用）；左侧自绘 18px 勾选指示器（选中渐变 + 勾）；风险左侧色条 / 风险胶囊、名称、软件名、描述、可信度胶囊（已实测/待复核/未实测，悬停显示验证日期/环境/验证者）、来源徽标（内置/用户/远程/系统）、需提权徽标；右侧等宽可释放大小（未命中显示 `—`）。卡片右侧独立的展开按钮（不触发勾选）：显示清理影响、注意事项、扫描命中 Top 3 路径；扫描受限的规则显示「扫描受限」胶囊与原因。
- **扫描逻辑修正**：以前只扫描已勾选项，未勾选规则永远显示 `—`；现在**扫描全部清理器**（与勾选无关），用 `IProgress<(done,total)>` 逐条上报（状态栏「正在扫描 15/33 · npm 缓存」+ 页内进度条），扫描完成后勾选只决定清理哪些。清理完成 → 报告 → 自动重新扫描刷新结果。
- **健壮性修复（真实运行时发现）**：`user.old.logs` 规则匹配整个 `%LOCALAPPDATA%`，递归枚举遇到 junction（`Application Data`）或受限目录时，旧的延迟枚举异常会中断整次扫描。新增 `SafeEnumeration`（`EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = ReparsePoint }`，迭代内部捕获可预期 IO/权限异常），`CleanerBase`、`RuleBasedCleaner`、`UninstallResidueCleaner` 全部改用；`DiskCleanerService.ScanAsync` 增加**逐清理器异常隔离**：单个清理器失败只记入 `ScanErrors`，其余继续，UI 用琥珀色横幅提示「N 条规则扫描受限」并在对应卡片标注，不再整页空白。取消（`OperationCanceledException`）仍立即中止。
- 截图：[规则库（中文）](screenshots/21-clean-zh-1280x680.png) · [规则库（English）](screenshots/31-clean-en-1280x680.png) · [紧凑布局](screenshots/25-clean-zh-960x580-compact.png)；真实扫描结果/展开详情截图因含本机路径未随仓库发布。

> 注意：完整清理扫描本机约 **30 秒**，其中约 28 秒花在 `旧日志文件` 扫描整个 `%LOCALAPPDATA%`（规则数据本身的设计）；进度会长时间停在「正在扫描 16/33 · 旧日志文件」，属预期而非卡死。后续优化方向见 §7。

### 3.4 AI 诊断助手（`Views/AssistantView.axaml` 等）

详见 [docs/ai-strategy.md](ai-strategy.md)。UI 要点：页头「AI 诊断助手」+「只读 · 不删除」胶囊；右上「本地体检 / 设置 / 清空」；未配置时设置卡展开（Endpoint / Model / API Key + 保存 + 隐私说明），状态胶囊「未配置模型 · 仅本地体检可用」；空状态 hero + 3 个建议 chip；对话气泡、工具调用轨迹 chip、错误/系统样式；底部 46px 输入行 + 渐变发送按钮；全程只读，无删除/写入/执行类工具。
截图：[AI 诊断助手](screenshots/22-assistant-zh-1280x680.png)

### 3.5 弹窗（`CleanConfirmView` / `CleaningReportView`）

- **确认清理**：640px 宽深色弹窗；渐变图标徽标 + 标题 + 32px 等宽渐变「预计释放」；风险汇总胶囊（安全/谨慎/危险计数 + 共 N 类）；可滚动卡片：风险色条/胶囊、名称、需提权、可信度胶囊、描述、影响说明、警告列表、不可恢复警示、Top 5 预览（深色内嵌面板 + 项数 + 更多提示）；底部：锁定文件提示（琥珀）、Dangerous 二次确认（红色 + CheckBox「我已知晓风险，仍要清理这些项目」→ 未勾选时确认按钮禁用）、安全提示「删除优先进入回收站（可撤销）；失败项会跳过并写入报告」、取消/确认清理；`Esc` 取消。
- 确认清理弹窗截图因含真实扫描路径与文件名，未随仓库发布。
- **清理报告**：660×600 可缩放深色弹窗；成功/警告图标徽标 + 标题 + 副标题（随重试结果更新）+ 完成时间 + 状态胶囊（全部成功/部分失败）；3 个统计卡（释放空间/已处理/失败）；重试状态琥珀横幅；失败项**按原因分组**（可能被占用或权限不足 / 已不存在）卡片，路径等宽可换行，每条带「复制路径」按钮（复制成功 1.2s 反馈）；底部：重试失败项 / 以管理员重启 / 关闭；`Esc` 关闭。
- 清理报告截图（失败路径样例）未随仓库发布。

---

## 4. 交互逻辑变化速查

| 场景 | 之前 | 现在 |
|---|---|---|
| 开始分析 | 选磁盘 → 点「分析磁盘」 | 点磁盘卡/磁盘芯片即扫；或输入路径 `Enter`；或拖文件夹进窗口自动扫；`F5` 重扫（分析页/方块图页） |
| 看某个子目录 | 在树里点小箭头逐层展开 | 双击文件夹进入（面包屑可回任意层）；`Backspace` 返回上级 |
| 切换排序 | 下拉框选 8 个选项 | 点列头，方向自动切换并显示箭头 |
| 找文件 | 无 | 工具栏按名称筛选当前目录，实时显示匹配数 |
| 方块图 | 点击下钻，点头部返回 | HUD 面包屑 + 返回胶囊 + 悬停信息条 + 图例 + 键盘返回 |
| 清理扫描 | 只扫已勾选项，未勾选永远没数据 | 扫描全部 44 项，逐项进度；扫描完成后勾选决定清理范围 |
| 清理选择 | 勾选框 + 分开的「全部/仅安全/全不选」按钮 | 整张卡片点击勾选；分类/搜索/风险/已实测筛选；全选等收为紧凑按钮 |
| 规则详情 | 无 | 卡片右侧展开：影响、注意事项、命中路径预览、扫描受限原因 |
| 清理前确认 | 简单列表 + 风险色点 | 风险汇总 + 影响/预览/锁定/不可恢复 + Dangerous 二次确认 + 回收站说明 |
| 清理后 | 失败明细平铺，重试可能误删驱动器根 | 分组报告 + 复制路径 + 安全重试（驱动器根跳过并提示提权）|
| 目录删除 | 浅色确认框 | 深色确认框 + Toast + 不静默永久删除 |
| 状态反馈 | 底部一行文字 | 页头胶囊 + 进度条 + Toast + 每页上下文提示 |

---

## 5. 本轮顺带修复的安全问题（真实缺陷）

1. **`FileDeleter.TryDelete(..., sendToRecycleBin: true)` 回收失败会静默永久删除**：旧实现 `SHFileOperation` 失败后直接 `Directory.Delete/File.Delete`，导致 `CleanerBase.AllowPermanentFallback=false`（Caution/Dangerous 级"宁可不删"）以及报告页「重试仍走回收站」的注释全部失效。
   修复：回收模式只做回收，失败即返回 `false`；永久删除只能由显式 `sendToRecycleBin: false` 触发；`CleanerBase` 保持「先回收 → 仅当 `AllowPermanentFallback` 才显式永久删除」；`UninstallResidueCleaner` / 报告页重试 / 分析页右键删除全部只走回收站。新增 `tests/DiskAnalyzer.Tests/Cleaning/FileDeleterTests.cs`（7 个用例，含不可回收路径不落盘、Dangerous 清理器回收失败文件完好）。
2. **报告页重试驱动器根 `C:\`**：`RecycleBinCleaner` 失败时会把 `C:\` 写入 `FailedPaths`，旧 `RetryFailed` 会对 `Directory.Exists("C:\\")` 为真后递归删除。修复：`IsDriveRoot` 守卫（`C:\`、`c:/`、`C:` 一律跳过），保留在列表中并提示「需以管理员身份重启后重试」。新增测试 + 预览 harness 实测 `C:\` 存活。
3. **报告页重试后失败分组不刷新**：`FailureGroups` 原先返回被原地清空/重填的同一 `List` 实例，`PropertyChanged` 后 `ItemsControl` 判定引用未变不重绑，导致计数更新但列表仍显示旧路径。修复：每次 `RebuildGroups` 生成新列表实例并赋给属性；新增 `ReportFailureGroupTests`（3 个用例）与预览 harness 实测确认刷新。
4. **清理扫描单点异常拖垮全页**：见 §3.3 健壮性修复（逐清理器隔离 + 安全枚举）。
5. **分析页右键删除不再静默永久删除**：回收失败时明确提示失败（`删除失败：文件可能被占用或已不存在。`）。

---

## 6. 文件地图

| 区域 | 文件 |
|---|---|
| 设计令牌 / 主题 | `Styles/Theme.axaml`、`Styles/Controls.axaml`、`Styles/Icons.axaml`、`App.axaml` |
| 外壳 | `Views/MainWindow.axaml(.cs)`、`ViewModels/MainWindowViewModel.cs`、`ViewModels/DriveCard.cs`、`ViewModels/Crumb.cs`、`Models/FileSystemNode.cs` |
| 空间分析 | `Views/AnalyzeView.axaml(.cs)`、`ViewModels/MainWindowViewModel.cs`（目录浏览器/排序/筛选/拖拽）、`Models/FileSystemNode.cs`（`IsFilterMatch`/`TypeText`/`BarBrush` 配色） |
| 空间方块图 | `Controls/TreemapControl.cs`、`Views/TreemapView.axaml(.cs)` |
| 垃圾清理 | `Views/CleanView.axaml(.cs)`、`ViewModels/CleanViewModel.cs`、`Services/Cleaning/DiskCleanerService.cs`、`Services/Cleaning/CleanerBase.cs`、`Services/Cleaning/Rules/RuleBasedCleaner.cs`、`Services/Cleaning/Cleaners/UninstallResidueCleaner.cs` |
| 确认 / 报告弹窗 | `Views/CleanConfirmView.axaml(.cs)`、`ViewModels/CleanConfirmViewModel.cs`、`Views/CleaningReportView.axaml(.cs)`、`ViewModels/CleaningReportViewModel.cs`、`Services/Cleaning/FileDeleter.cs` |
| AI 诊断助手 | `Services/Ai/*`、`ViewModels/AssistantViewModel.cs`、`Views/AssistantView.axaml(.cs)`、`docs/ai-strategy.md` |
| 测试 | `tests/DiskAnalyzer.Tests/ShellInteractionTests.cs`、`Cleaning/ReportFailureGroupTests.cs`、`Cleaning/FileDeleterTests.cs`、`AiAssistantTests.cs` 等 |
| 品牌资源 | `Assets/app.ico`、`Assets/app-icon-128.png`、`Assets/app-icon-256.png`、`tools/gen_logo.py` |
| QA 工具 | `tools/capture.ps1`（按进程/标题截取窗口，供截图验收使用） |

---

## 7. 验证与遗留

### 7.1 自动化验证

- `dotnet build DiskAnalyzer.csproj -c Release` → **0 警告 / 0 错误**（Debug 同样通过）。
- `dotnet test tests/DiskAnalyzer.Tests/DiskAnalyzer.Tests.csproj -c Release` → **176 通过 / 0 失败**（110 基线 + 50 AI + 7 FileDeleter + 3 报告分组 + 6 外壳交互）。

### 7.2 运行时验收（Windows 真实桌面）

- 启动空状态、磁盘卡、路径输入（14px 居中、占位符更亮）、扫描结果、统计卡、目录双击下钻、面包屑返回、列头排序切换、名称筛选、方块图悬停/下钻/返回、清理扫描进度与结果、卡片展开详情、清理确认弹窗（真实扫描数据）、报告弹窗（临时预览 harness 注入失败项，不触碰用户数据）、重试（临时文件移入回收站、`C:\` 保留）、AI 助手设置页与空状态均已截图核对（见 `docs/screenshots/`）。
- 拖拽文件分析、右键菜单、Toast、`Ctrl+F`、`Backspace` 等辅助交互已通过代码路径检查与单测覆盖；拖拽与右键依赖真实鼠标手势，建议在最终版本手动过一遍。
- AI 真实模型对话未在本次验证（需要用户自备 API Key；离线测试用假 HTTP Handler 覆盖了工具循环、鉴权头、错误文案、取消与写工具拒绝）。

### 7.3 已知限制 / 后续建议

1. **性能已单独优化**（见 [performance.md](performance.md)）：空间分析非管理员路径 C:\ 222s → 15s（GUI 12.5s）；管理员走 NTFS MFT 快速扫描约 9.5–10s；清理全量扫描 9.7–16.6s → 2.2–2.3s（空闲）/ 4.8s（高负载）。`旧日志文件` 仍扫描整个 `%LOCALAPPDATA%`（占清理扫描约 2–3s），后续可收窄规则或提供快速/深度两档。
2. **品牌图标**已替换为定制 Logo（见 §1.3）：窗口/弹窗标题栏、侧栏品牌位与 exe 图标均已生效；如需微调配色或造型，改 `tools/gen_logo.py` 顶部参数后重跑即可。
3. **窗口标题栏**沿用系统深色 chrome，未做自绘标题栏（避免拖拽/贴靠/最大化兼容性问题）。
4. **失败分组中的复制按钮**与剪贴板交互已实现并截图；复制成功的图标反馈未在自动化中逐项点击验证。
5. **方块图颜色中的可执行文件**（exe/msi/dll）归在「其他」石板灰族；如需强调可增加第 9 个图例项。
6. **分类导航栏**在 190px 宽度下可容纳现有 8 个分类；未来分类名变长时需允许自动省略（已设置 `TextTrimming`）。
7. **报告页重试不重算已释放字节/成功数**（失败路径不携带大小，重试只更新失败列表）；如需精确统计需把失败项大小带入 `FailedPaths` 或 `CleanResult`。
8. **清理页展开详情里的命中路径**为等宽长路径，窄窗口下依赖裁剪；可加 `TextTrimming` 或横向滚动。
9. **AI 助手**：M0 为只读、非流式、无历史持久化、Key 明文存储（详见 ai-strategy.md §10）；M1/M2 路线已规划。
10. **桌面自动化**：本轮运行时 QA 中 CUA 的 `getApp` 在该 Avalonia 进程上超时，改用 `tools/capture.ps1` + Win32 模拟输入完成截图验收；不影响应用本身。

---

## 8. 后续计划（建议）

| 优先级 | 事项 |
|---|---|
| P1 | 清理扫描分档 / 收窄 `user.old.logs`，把总时长压到 5 秒内；给方块图增加「仅在分析后可用」的快捷入口与双击下钻 |
| P1 | 补充拖拽、右键、快捷键的真人验收清单 |
| P2 | 分析页搜索支持跨层（全树）与路径高亮；增加「Top 大文件」快捷视图（浪费报告器 B 阶段） |
| P2 | 报告页失败项携带大小并重算统计；清理完成后的页内自动重扫状态在 Toast/报告关闭后再确认一次 |
| P3 | AI M1（流式 + 更多只读报告工具 + 测试连接 + Key DPAPI 加密）；规则库在线订阅 |
