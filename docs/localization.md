# 本地化（i18n）指南：中 / 英双语与后续语言扩展

> 2026-12 引入。目标：界面可选择中/英文，并让后续增加语言（日、德、繁体中文…）只需要新增翻译文件，不改界面代码。

## 1. 如何切换语言

1. 打开应用 → 左侧栏底部的语言下拉框（宽屏：`简体中文 / English`；窄屏图标栏：点击 `中 / EN` 小按钮循环切换）。
2. 选择后语言偏好立即保存到 `%APPDATA%\DiskAnalyzer\settings.json` 的 `language` 字段；界面会提示“语言已保存，重启后生效。”并出现「立即重启」按钮（窄屏为刷新图标按钮）。点击后自动重启并以新语言显示。
3. 为什么需要重启：界面文本在启动时通过 `{loc:Tr ...}` 与 `Loc.T(...)` 解析为普通字符串，已经构建的绑定不会热替换；重启应用是最稳妥、零副作用的方式（避免半中半英的临时状态）。

### 启动时语言解析顺序
1. 环境变量 `DISKANALYZER_LANG`（如 `en`、`en-US`、`zh-CN`）——适合脚本/测试/CLI/CI；
2. `%APPDATA%\DiskAnalyzer\settings.json` → `language`；
3. 系统 UI 语言：中文系 → `zh-CN`，其余 → `en`；
4. 规范化别名：`zh`、`zh-Hans`、`zh_CN` → `zh-CN`；`en`、`en-US`、`EN_gb` → `en`；未知 → `zh-CN`。

CLI / MCP 同样在 `Program.Main` 最前面调用 `Loc.Initialize()`，因此 `DISKANALYZER_LANG=en` 会让 CLI 提示/帮助/MCP 返回文本切换为英文（翻译覆盖范围见 §4）。

## 2. 框架设计

| 组件 | 位置 | 作用 |
|---|---|---|
| `Loc` | `Localization/Loc.cs` | 静态入口：`Loc.T(source[, context])`、`Loc.F(template, args...)`、`Loc.Translate(source, lang)`（纯函数，测试用）、`Loc.LoadCatalog(lang)`、语言列表 `Languages`、`NormalizeLanguage`、`Initialize` |
| `TrExtension` | `Localization/TrExtension.cs` | XAML 标记扩展：`{loc:Tr '中文源文'}`、`{loc:Tr '文件夹', Context='plural'}` |
| `AppPreferences` | `Localization/Loc.cs` | `%APPDATA%\DiskAnalyzer\settings.json` 读写（原子写入、损坏/无权限时回退默认值不崩溃） |
| 翻译片段 | `Localization/en.<area>.json` | 内嵌资源（csproj `<EmbeddedResource Include="Localization\*.json" />`），启动时合并；当前分区：`en.shell`（主窗口/分析页/方块图）、`en.clean`（清理流程与视图）、`en.assistant`（AI 助手与 AI 服务）、`en.rules`（规则库内容：42 条规则 + 分类名 + 可信度徽标）、`en.core`（核心模型/CLI/MCP/DiskOperations/MFT 原因） |

### 设计取舍
- **源文即 key**：中文原文直接作为词典 key（`{"空间分析":"Space Analysis"}`）。优点：改界面时不用另外维护 key 表，漏翻时回退到中文源文而不是空白或 `missing.key`；翻译文件可读性高。
- **上下文 key**：同一个中文词在不同语境需要不同英文时（单复数、大小写），用 `source|context`：如 `"文件夹": "Folder"`（类型列）、`"文件夹|plural": "Folders"`（统计卡标签）、`"文件夹|lower": "folder"`（句子中）。XAML 用 `{loc:Tr '文件夹', Context='plural'}`，C# 用 `Loc.T("文件夹", "lower")`。
- **格式化模板**：`Loc.F("正在扫描 {0} …", path)`；key 是带 `{0}` 占位符的完整中文模板，英文可调整语序/占位符顺序，但占位符集合必须与中文一致（`{0:N0}` 这类格式说明也保留在 key 中）。`Loc.F` 用 `string.Format(CurrentCulture, ...)`，数字格式随语言 culture 一致；大小单位仍由 `SizeFormatter` 输出（B/KB/MB/GB/TB，通用）。
- **容错**：某个英文 JSON 片段格式错误时只忽略该片段，其余片段 + 中文回退继续工作；应用不会因翻译文件损坏启动失败。
- **测试稳定性**：单元测试不调用 `Loc.Initialize()`，默认语言是 `zh-CN`（`T` 返回源文），因此所有既有中文断言保持不变；英文覆盖通过 `Loc.Translate(...)` / `Loc.LoadCatalog("en")` 纯函数测试（见 `tests/DiskAnalyzer.Tests/LocalizationTests.cs`）。

## 3. 如何新增一种语言（例如日语 `ja`）

1. `Localization/Loc.cs` 的 `Languages` 添加：`new LanguageOption("ja", "日本語")`；`NormalizeLanguage` 增加 `ja` 前缀分支（如 `ja`, `ja-JP`）。
2. 新建翻译片段（建议按现有分区）：`Localization/ja.shell.json`、`ja.clean.json`、`ja.assistant.json`、`ja.rules.json`、`ja.core.json`；内容为 `{"中文源文":"日本語訳"}`。可从 `en.*.json` 复制键集合逐条翻译；缺的键自动回退中文。
3. 无需修改任何 XAML / ViewModel / 服务代码（因为 key 是中文源文）。启动时用 `DISKANALYZER_LANG=ja` 即可验证；选择的语言会保存到 settings.json。
4. 语言列表/下拉框自动显示新语言；窄屏循环按钮自动轮换 (`CycleLanguage` 用 `Languages.Count`)。若新语言名称很短，可扩展 `LanguageShortLabel`。
5. 构建后检查：`Loc.LoadCatalog("ja").Count`、嵌入资源存在（`LocalizationTests` 可参数化）、关键界面截图（`DISKANALYZER_LANG=ja tools/qa_shots.ps1` 可生成截图）。

## 4. 当前翻译覆盖范围（2026-12）

- **已覆盖**：主窗口/侧栏/语言切换/状态栏；空间分析页（标头、引擎选择、路径胶囊、空状态、统计卡、筛选条、表头、行菜单、删除确认、toast/状态/进度/MFT 进度）；方块图页（标题/图例/空态/HUD/无子项/占根比例）；清理页（标题、横幅、进度、统计卡、分类导航、搜索/筛选/快捷勾选、规则卡片标签：风险/可信度/来源/需提权、空筛选态、底部状态）；确认页（风险分组、影响、锁定检测提示、Dangerous 确认、按钮）；报告页（统计、失败分组、重试状态、按钮）；AI 助手页（标题/只读徽标/快捷操作/设置表单/明文 Key 提示/对话空态/建议 chip/工具活动/错误/输入框/忙碌条/按钮 + 建议/状态/错误/体检报告/系统提示英文分支 + 工具结果/工具说明）；42 条内置规则名称/描述/影响/警告/AppName/验证信息/分类名（含 2026-12-17 新增的 11 条国内常用应用规则）；文件类型列（Folder/File/No access/Folded 等）；MFT 回退原因、DiskOperations 错误与规则摘要、CLI 帮助/错误/正常输出、MCP 返回文本；语言设置与重启提示。
- **保持中文/无需翻译**：代码注释与文档（`docs/*.md` 以中文为主）、诊断日志（`[mft]` debug 前缀、`DISKANALYZER_MFT_DEBUG/PROBE` 输出）、产品专名与协议字段（DiskAnalyzer、MFT、NTFS、Windows、OpenAI、DeepSeek、Ollama、JSON 字段名、工具名 `analyze_disk` 等、CLI 参数、环境变量名）、用户本机名称（盘符卷标、用户名、规则 `verifiedEnvironment` 等系统数据）。
- **可能遗漏/后续补**：极少数仅异常路径才出现的字符串、MCP 工具 `[Description]` 属性（若保持中文，模型通常可理解；不影响界面）、AI 工具描述/工具输出中个别仍为中文的片段（若存在）。发现漏翻时：在对应 `en.<area>.json` 补 key 即可（如整段中文出现在英文界面，按源文 grep 找到调用处，改为 `Loc.T/Loc.F` 并补 key）。

## 5. 翻译规范

- 按钮/标签尽量短（英文比中文长 1.5–2 倍）；宽度受限处（按钮、表头、ComboBox）优先用短译法，并在 880×580 → 1904×1000 的窗口矩阵实拍复核。
- 保留产品/系统专名：DiskAnalyzer, MFT, NTFS, Windows, Recycle Bin, Registry, Edge, Chrome, Brave, Firefox, Opera, VS Code, JetBrains, Discord, WeChat, DingTalk, NetEase Cloud Music, Thunder, File Explorer, OpenAI, DeepSeek, Ollama, WebView 等。
- 语气：与现有中文界面一致（简洁、专业、友好）；确认/危险操作明确后果（如永久删除仅由 Windows 弹窗确认后发生）。
- 占位符：`{0}`、`{1:N0}` 等必须与源模板一致；`Loc.F` 的英文模板可以重排占位符顺序但不可增减/改格式说明（除非同步改代码）。
- 上下文：单复数/大小写冲突用 `|plural` / `|lower` 等 context key；不要把仅用于逻辑比较的字符串当作展示文案本地化（需要时保留独立 invariant 字段，或在两侧都用 `Loc.T` 比较）。
- JSON：UTF-8 无 BOM，扁平对象；不要重复 key（重复由后加载片段覆盖，但同一片段内应避免）；转义 `"` 与 `\`（例如 Windows 路径 `C:\\Windows\\Temp` 在 JSON 中写 `C:\\\\Windows\\\\Temp`）。

## 6. 工具与测试

- 截图矩阵：`tools/qa_shots.ps1` 使用 `DISKANALYZER_START_PAGE` 环境变量启动到指定页面、`MoveWindow` 到指定客户区尺寸、`PrintWindow` 后台抓取（不抢焦点、不注入键鼠），默认输出 `obj/shots/`；英文：先 `$env:DISKANALYZER_LANG='en'` 再运行，如 `powershell -File tools/qa_shots.ps1 -Pages Analyze,Clean,Assistant,Treemap -Sizes 1280x680,960x580 -OutDir obj/shots-en`。
- 单元测试：`tests/DiskAnalyzer.Tests/LocalizationTests.cs`（语言别名规范化、回退、上下文 key、各分区片段可加载且有英文、AppPreferences 往返/损坏容错）；`ShellInteractionTests` 等 UI 文案相关断言均在默认 `zh-CN` 下运行。
- 手工核对：切换语言 → 提示重启 → 立即重启 → 验证标题栏/侧栏/页头/状态栏/时间格式/数字千分位/卡片与弹窗；再切回中文复核。

## 7. 已知限制

- 切换语言需要重启（不做运行中热更新）；同一进程内 `Loc.CurrentLanguage` 不变。CLI 单次调用可用 `DISKANALYZER_LANG=en` 直接输出英文，无需改设置。
- 规则内容、AI 提示词等的英文由本仓库翻译；语义以中文原文为准，后续规则更新需同步补/改英文 key（缺 key 自动回退中文，不会崩溃）。
- `settings.json` 目前只保存语言偏好；窗口尺寸/位置、引擎选择等尚未持久化（列在 roadmap）。
