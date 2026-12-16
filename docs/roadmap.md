# DiskAnalyzer 路线图（含 Android / HarmonyOS 规划）

> 状态：规划文档（2026-12）。Windows 桌面版 v1.0 已交付；移动端仅完成可行性梳理与架构准备建议，**尚未开始实现**，具体排期以桌面版稳定与平台权限验证结果为准。

## 1. 产品定位

本地优先、隐私优先的**磁盘空间理解与安全清理**工具：
- 看清空间去哪了（空间分析 / 方块图 / 统计口径透明）；
- 安全地清理垃圾（先扫描、再勾选、确认后执行、优先回收站、报告与重试）；
- AI 只读诊断（不删除、不执行命令、不上传数据，模型端点由用户填写）。

移动端延续同一原则：**只做平台允许、用户可理解、可撤销/可确认的操作**，不追求“一键清空手机”的激进清理。

## 2. 当前状态（Windows 桌面，v1.0）

- 双引擎磁盘分析：管理员 NTFS MFT 快速扫描（≈10s for C:\）+ 并行目录枚举回退（GUI 12.5s / CLI 15s）；支持任意子目录 MFT 子树、引擎选择、准确处理 `$ATTRIBUTE_LIST`（pagefile/hiberfil 等）。
- 清理：31 条实测规则 + 2 个系统清理器；两阶段确认、Dangerous 二次确认、回收站优先 + 系统弹窗确认、失败报告与重试、清理后自动重扫。
- 空间方块图、目录浏览（键盘/无障碍可操作）、AI 诊断助手（只读三工具）、CLI、MCP（含清理写工具，文档已警示仅限受信任客户端）。
- 本地化：中/英双语可切换（`docs/localization.md`）；响应式自适应布局（`docs/audit-2026-12.md` §6 验证矩阵）。
- 质量：233+ 单元测试；`docs/audit-2026-12.md` 记录全面审查修复与未完成建议。

## 3. 桌面版近期计划（Windows，优先级从高到低）

| 优先级 | 事项 | 说明 |
|---|---|---|
| P0 | 发布工程化 | 打包（MSIX/Inno/便携版）、版本号与更新日志、代码签名（避免 SmartScreen 警告）、签名发布渠道 |
| P0 | 审查遗留安全项 | MCP `clean_garbage` 移除或改为两步确认 token；锁检测异步化/精度已修，剩余见 audit §3 |
| P1 | 可访问性与 i18n 收尾 | 行/按钮键盘操作与焦点环已补；继续补屏幕阅读器验证、更多语言（`ja`、`de`、`zh-TW` 等只需新增翻译片段）、AI 提示词与 CLI 翻译补漏 |
| P1 | 自适应打磨 | 已在 8 组窗口尺寸/宽高比实拍；继续验证 125%/150%/200% 实机缩放、多显示器 DPI 迁移、超宽屏与竖屏；记住窗口尺寸/位置 |
| P1 | 功能增强 | 重复文件查找（按大小+哈希抽样确认）、目录对比（两次扫描差异）、USN 增量刷新（“再次扫描秒出”）、惰性文件节点降低 MFT 建树内存 |
| P2 | 规则生态 | 远程签名规则集分发与回滚、更多实测规则、规则默认不勾选策略、用户规则编辑器 |

## 4. Android 版本规划（探索阶段）

### 4.1 可行性结论（先于实现确认）
- **不能照搬 Windows 的“整盘任意目录 + 回收站”模型**。Android 10+ 分区存储（Scoped Storage）下，普通应用无法遍历/清理其它应用的私有数据；清理其它应用缓存需要 `MANAGE_EXTERNAL_STORAGE`（Google Play 审核严格，通常需核心用途说明）或设备管理员/企业场景，不适合作为默认能力。
- **可做且合规的读取来源**：
  1. `StorageStatsManager` / `StorageManager` + `PACKAGE_USAGE_STATS`（用户需在系统设置授予“使用情况访问权限”）：按应用/UID 获取占用（App / Data / Cache 大小），生成“空间占用排行”与方块图；
  2. `MediaStore`（带 `READ_MEDIA_IMAGES/VIDEO/AUDIO` 权限）：按类型/文件夹统计照片、视频、音频、下载等；
  3. `StorageVolume` / `StatFs`：卷总量/可用空间（无需特殊权限）；
  4. SAF（`ACTION_OPEN_DOCUMENT_TREE`）：用户主动选择某个目录后，仅对该目录做只读分析（持久化 URI 权限）。
- **可做的清理仅限于**：
  - 本应用自己的缓存（`cacheDir`/`externalCacheDir`，`deleteRecursively`）；
  - 用户通过 SAF 明确选中的文件（`DocumentsContract.deleteDocument`，系统弹确认框）；
  - 通过 `MediaStore.createTrashRequest` 把媒体移到系统“回收站”（Android 11+，系统确认；30 天可恢复，视厂商实现）；
  - 跳转系统“存储设置/应用信息页”引导用户手动清理其它应用缓存（不代劳、不声称已清理）。
- **不做**：root、绕过权限、静默删除其它应用数据、伪造“一键清理 XX GB”。

### 4.2 技术路线（待 spike 验证）
- **首推 Avalonia for Android**（与桌面同栈，最大化复用）：
  - 复用：`Models`、`FileSystemNode` 语义、`Localization`（同一套 JSON 片段）、`SizeFormatter`、统计/排序/筛选 ViewModel 逻辑、Treemap 绘制思路、AI 只读客户端、规则库 JSON（需适配 Android 目标目录）。
  - 替换/抽象平台层：`Services/DiskScanner`、`Services/Mft/*`、`Services/Cleaning/FileDeleter`、`DiskCleanerService`、`ElevationService`、`Cli/Mcp` → 定义接口（见 §6），Android 实现基于 `StorageStatsManager`/`MediaStore`/SAF/MediaStore trash。
  - 备选：.NET MAUI（Avalonia 代码复用度更高，优先）或原生 Kotlin/Compose（若 Avalonia Android 体积/性能/上架体验不达预期）。
- **改造前置**：拆分 `DiskAnalyzer.Core`（netstandard2.1 / net10 类库，无 Windows P/Invoke）与 `DiskAnalyzer.Platform.Windows`；将 `#if WINDOWS` 的 P/Invoke 收敛到 `Services/Platform/`。
- **UI/UX 移动化**：
  - 导航：左侧栏 → 底部导航（分析 / 方块图 / 清理 / AI 4 项）或 NavigationRail；
  - 触控：行高 ≥ 48dp、上下文菜单改长按/滑动操作、按钮 ≥ 44dp；桌面 `MinWidth 880` 断点不适用，改为竖屏单列 + 横屏两列；
  - 分析结果：以“应用占用排行 → 类别 → 文件夹”替代 Windows 的盘符/目录树；
  - 权限引导：首启说明为何需要“使用情况访问权限”，拒绝时降级为仅卷容量 + SAF 目录分析；
  - 清理页：明确区分“可安全清理（本应用缓存/回收站媒体）”与“需前往系统设置手动处理”，不混淆。

### 4.3 Android 里程碑（粗估，非承诺）
| 阶段 | 目标 | 验收 |
|---|---|---|
| A0 技术验证 | Avalonia Android hello + Core 项目拆分可行性、真机/模拟器构建 | 真机启动，读取卷容量 + StorageStats 概览 |
| A1 只读分析 | StorageStats/MediaStore/SAF 数据源 + 应用占用列表 + 方块图 + 中英文 | 与系统“存储”页量级一致（口径差异有说明） |
| A2 安全清理 | 本应用缓存清理、MediaStore trash（系统确认）、SAF 删除、跳转系统设置 | 无权限绕过；删除均有系统/用户确认；有报告 |
| A3 发布准备 | 隐私政策、使用情况权限声明、Play 数据安全表单、体积/启动优化 | 通过内部测试轨道；无 MANAGE_EXTERNAL_STORAGE 默认依赖 |

## 5. HarmonyOS（HarmonyOS NEXT）版本规划（观察/预研阶段）

### 5.1 现实约束
- HarmonyOS NEXT 不再兼容 Android APK；应用以 **ArkTS / ArkUI** + 原生能力（C++ NDK 可选）开发。.NET / Avalonia 不能直接运行，**UI 与平台服务需要重写**。
- 存储权限模型与 Android 类似且更收紧：三方应用不能读取其它应用私有沙箱；可用的通常是：
  - 系统文件选择器/`PhotoAccessHelper` 等用户授权访问的媒体与文档；
  - 本应用沙箱缓存目录；
  - 系统提供的存储/应用信息入口（具体 API 以目标 API 版本 DevEco SDK 为准，需逐项验证可用性）。
- 因此移动端的“清理”能力会天然弱于桌面：产品定位是**空间分析 + 隐私安全的轻清理 + 引导**，不能宣传“深度清理其它应用缓存”。
- 发布需华为开发者账号、AppGallery 上架审核、隐私合规声明；需要 DevEco Studio + 真机/模拟器。

### 5.2 可复用资产
- **直接可复用（数据/规范）**：规则定义 JSON（改为移动端可用的目标路径/类别）、`docs/localization.md` 的中英文片段（键=中文源文，可直接作为 ArkTS 资源映射）、设计 token（颜色/圆角/间距）、UI 规范与截图、测试用例语义（统计口径、排序、筛选、空/错误状态）。
- **需移植/重写**：ArkUI 页面与导航、权限引导流、`StorageStats`/FilePicker 数据源、清理执行（系统确认）、AI 客户端（HTTP + 只读工具，ArkTS 可实现同协议）。
- **不适用**：MFT/USN（无原始卷访问）、Windows 回收站、CLI/MCP（移动端可作为未来远程诊断协议另议）。

### 5.3 预研清单（H0）
1. 安装 DevEco Studio，确认目标 API 版本下：卷容量、本应用沙箱、FilePicker/PhotoAccessHelper、是否有等价的“应用存储占用”公开 API；没有则把产品限定为“自选目录 + 媒体分析 + 本应用清理”。
2. 用 ArkTS 做 2 个只读页原型（容量概览 + 方块图/列表）并验证中英文资源加载。
3. 评估是否需要 C++ NDK 共享核心（大概率不需要：移动端没有 MFT 解析需求；统计/聚合逻辑用 ArkTS 重写更简单）。
4. 产出 go/no-go 结论与工作量评估。

## 6. 跨平台架构准备（桌面重构建议，供移动端复用）

建议把现有代码逐步拆为：
- `DiskAnalyzer.Core`：模型（`FileSystemNode` 语义、`CleanRule`/`ImpactInfo` 数据结构）、统计/排序/筛选纯逻辑、`Localization`、`SizeFormatter`、AI 对话协议、规则加载/校验、清理“计划”模型（只描述要做什么，不直接删）。
- `DiskAnalyzer.Platform.Windows`：MFT 读取、并行目录扫描、`SHFileOperation`/`FileDeleter`、提权、CLI、MCP、图标/回收站。
- `DiskAnalyzer.App`：Avalonia 视图 + ViewModels（移除 Windows 专属直接调用）。
- 关键接口（示例）：`IStorageAnalyzer`、`IStorageSource`、`IFileDeleter`、`IElevationService`、`IAppPreferences`、`IAiChatClient`；替换点集中在 `Services/DiskScanner`、`Services/Mft/*`、`Services/Cleaning/FileDeleter.cs`、`Services/ElevationService.cs` 与 `DiskOperations`。
- ViewModel 去平台化：`MainWindowViewModel`/`CleanViewModel` 通过接口注入平台服务（Android/HarmonyOS 各自实现），UI 仍可共享 Avalonia（Android）或重写（HarmonyOS）。

> 注：以上为规划/技术预研内容，不代表已承诺交付时间。移动端是否/何时立项，取决于：桌面版发布与稳定性、Android/HarmonyOS 存储 API 权限实测结论、商店合规成本与用户需求。