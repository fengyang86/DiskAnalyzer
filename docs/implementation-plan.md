# 清理模块重构实施计划（v1.0）

> 状态：已批准（用户认可方向，按此计划全面调整）
> 关联文档：[架构设计](architecture.md)
> 原则：**每阶段结束都保持可构建、可运行、可回滚**；阶段边界即交付物。

---

## 1. 目标与范围

**目标**：按[架构设计](architecture.md)将清理模块从"硬编码 C# 清理器"重构为
"数据驱动规则引擎 + 人性化确认流程"，并保证功能等价、安全可控。

**范围内**：`Services/Cleaning` 规则化改造、清理确认/报告 UI、用户规则目录、
（可选）远程规则集、配套单元测试。

**范围外**：磁盘扫描、方块图模块、`ICleaner` 两阶段契约、删除策略（保持优先回收站）。

---

## 2. 阶段总览

| 阶段 | 名称 | 核心目标 | 依赖 | 状态 |
|---|---|---|---|---|
| 0 | 文档固化 | 架构设计 + 实施计划定稿 | — | ✅ 本次完成 |
| 1 | 规则引擎核心 | 模型 / glob / 校验 / 加载 / RuleBasedCleaner；现有 7 个路径型清理器规则化（行为等价） | 0 | ✅ 完成 |
| 2 | 确认流程人性化 | ImpactInfo 元数据、清理确认页、锁定检测、清理报告页 | 1 | ✅ 完成 |
| 3 | 用户规则与规则管理 | 用户规则目录加载、规则来源显示、覆盖语义文档化 | 1（加载部分） | ✅ 完成 |
| 4 | 远程规则集（可选） | RulesetVersion、签名校验、风险不升级限制 | 1+3 | ✅ 完成（离线文件导入模式） |
| 5 | 回归与发布 | 全量回归、等价性对比测试、发布检查 | 2+3(+4) | ✅ 完成 |

---

## 3. 阶段任务分解

### 阶段 0：文档固化（✅ 本次完成）

| 任务 | 产出 | 验收 |
|---|---|---|
| 0.1 撰写架构设计文档 | `docs/architecture.md` | 覆盖规则引擎、确认流程、安全、目录结构、ADR |
| 0.2 撰写实施计划 | `docs/implementation-plan.md`（本文档） | 任务可执行、有验收标准、有依赖关系 |

### 阶段 1：规则引擎核心

**目标**：规则引擎可用，现有 7 个路径型清理器翻译为内置 JSON 规则且**行为等价**。

| 编号 | 任务 | 产出 | 验收标准 |
|---|---|---|---|
| 1.1 | 定义数据模型 | `Rules/CleanRule.cs`（CleanRule / LocationRule / Filter） | 字段与架构文档 4.1 一致；JSON 反序列化往返测试通过 |
| 1.2 | 实现受限 glob | `Rules/GlobMatcher.cs` | `*` `?` `{A,B}` 全部用例通过；单测覆盖（含 `Profile*`、`{Default,Profile*}`、边界/空串/分隔符） |
| 1.3 | 实现规则校验 | `Rules/RuleValidator.cs` | 必填字段、枚举合法性、Root 白名单（内置）校验；非法规则被拒并给出可读错误 |
| 1.4 | 实现规则加载 | `Rules/RuleLoader.cs` | 加载内置资源 + 用户目录 `%APPDATA%\DiskAnalyzer\rules\*.json`；同 Id 覆盖语义正确；单条失败跳过不阻断 |
| 1.5 | 实现 RuleBasedCleaner | `Rules/RuleBasedCleaner.cs` | 规则 → `CleanerBase` 钩子映射正确（CollectRoots / MatchesFile / DeleteRootItself / AllowPermanentFallback） |
| 1.6 | 翻译现有 7 个路径型清理器为内置 JSON | `Services/Cleaning/Rules/Embedded/*.json`（7 条） | **等价性回归**：每条规则的扫描结果（匹配路径集合）与现有 C# 实现一致 |
| 1.7 | 接入 DiskCleanerService | 修改 `DiskCleanerService` | 规则实例 + 特殊实例共存；聚合/进度/取消逻辑不变 |
| 1.8 | 移除旧路径型清理器 | 删除 7 个 `Cleaners/*.cs` | ✅ 构建通过；等价性回归一致后删除 |

**阶段门**：`dotnet build` 通过；`GlobMatcher/RuleValidator/RuleLoader/RuleBasedCleaner` 单测全绿；
等价性对比清单全部一致；手动运行清理 Tab 与重构前表现一致。

> ✅ **阶段 1 完成记录（2026-08-14）**：`Services/Cleaning/Rules/`（CleanRule/LocationRule/Filter/ImpactInfo、
> GlobMatcher、RuleValidator、RuleLoader、RuleBasedCleaner）+ `Rules/Embedded/*.json`（7 条内置规则）已实现；
> `DiskCleanerService` 聚合规则实例与特殊清理器（回收站/卸载残留）；旧 7 个路径型清理器已删除；
> 构建通过，56 个单测全绿（含 7 条规则的等价性回归：规则驱动实现 vs 基类实现路径集合一致）。
> 环境备注（已实测）：仅当 DSH 沙箱处于 read-only 受限模式时，Avalonia 遥测任务写 `%LOCALAPPDATA%\AvaloniaUI\BuildServices` 被拦截导致构建失败，需 `-p:UsedAvaloniaProducts=` 跳过；在 danger-full-access 策略与正常开发机上，不带参数构建已实测通过（遥测正常写入）。

### 阶段 2：确认流程人性化

**目标**：清理前用户"知情"，清理后用户"可复盘"。

| 编号 | 任务 | 产出 | 验收标准 |
|---|---|---|---|
| 2.1 | 加入 ImpactInfo 元数据 | `Rules/ImpactInfo.cs` + 规则 JSON 字段 + 特殊清理器代码内提供 | 每条规则/特殊清理器均有影响说明；UI 可读取 |
| 2.2 | 实现清理确认页 | `CleanConfirmViewModel.cs` + `Views/CleanConfirmView.axaml` | 展示总释放量、按风险分组、Top N 删除预览、"另有 X 项"、逐类影响说明、不可恢复标记 |
| 2.3 | 锁定文件检测 | 扫描阶段抽样探测（`FileDeleter` 旁新增探测工具） | 探测结果进入确认页提示与报告归类；不阻断清理 |
| 2.4 | Dangerous 二次确认 | 确认页内独立确认机制 | 默认不勾选 + 独立"我已知晓风险"按钮后才可清理 |
| 2.5 | 实现清理报告页 | `CleaningReportViewModel.cs` + `Views/CleaningReportView.axaml` | 释放总量/成功/失败；失败按"占用/不存在/权限/其他"归类；失败项可"重试"或"以管理员重试" |
| 2.6 | 动态风险升级（可选） | 扫描后风险重估逻辑 | 未实施（可选增强；静态风险分级 + 二次确认已覆盖主要场景） |

**阶段门**：构建通过；确认页/报告页 UI 验收清单通过；Dangerous 二次确认强制生效。

> ✅ **阶段 2 完成记录（2026-08-14）**：
> - `ICleaner.Impact` 元数据贯通（规则 JSON + 特殊清理器代码内提供）；
> - `CleanConfirmView` 确认页：总释放量、逐类卡片（影响说明/警告/不可恢复标记）、Top-N 大文件预览、"另有 N 项"、锁定文件提示；
> - Dangerous 类目强制二次确认（勾选"我已知晓风险"后才可确认）；
> - `FileLockDetector` 锁定文件抽样检测（单测覆盖独占锁定识别）；
> - `CleaningReportView` 报告页：释放统计、失败按"已不存在/可能被占用"归类、失败项重试、以管理员重启；
> - `CleanResult` 新增 `FailedPaths`，各 CleanAsync 收集失败路径（单测覆盖锁定项失败路径）；
> - 64 个单测全绿；应用启动冒烟通过（主窗口 XAML 加载正常）。

### 阶段 3：用户规则与规则管理

**目标**：用户能自助适配"软件换了位置"。

| 编号 | 任务 | 产出 | 验收标准 |
|---|---|---|---|
| 3.1 | 用户规则目录加载（若 1.4 未含） | `RuleLoader` 扩展 | 新增 JSON 重启后生效；同 Id 覆盖内置 |
| 3.2 | "打开规则目录"入口 | 清理 Tab 增加按钮 + `Process.Start` | ✅ 一键打开 `%APPDATA%\DiskAnalyzer\rules\`（不存在自动创建） |
| 3.3 | 规则来源与状态显示 | `CleanerRow` 增加来源徽标（内置/用户/远程） | ✅ 徽标 + 规则加载失败横幅 |
| 3.4 | 覆盖语义文档化 | `docs/user-rules.md`（用户手册 + 示例规则模板） | ✅ 含字段表/glob 语法/3 个示例/安全注意 |

**阶段门**：用户新建规则 → 重启 → 生效；来源徽标正确；文档可复现。

> ✅ **阶段 3 完成记录（2026-08-14）**：
> - 清理 Tab 新增「规则目录」按钮（`OpenRulesFolderCommand`，自动创建目录 + 资源管理器打开）；
> - `CleanerRow.SourceText` 来源徽标（内置规则/用户规则/远程规则/系统），XAML 显示；
> - 规则加载失败横幅（`HasLoadErrors`/`LoadErrorsText`）；
> - `docs/user-rules.md` 用户手册：目录位置、覆盖语义、JSON 字段表、受限 glob 语法、filter 选项、3 个示例、安全注意；
> - 68 个单测全绿（含来源徽标 4 项）；应用启动冒烟通过。

### 阶段 4：远程规则集（可选，待 1-3 稳定）

| 编号 | 任务 | 产出 | 验收标准 |
|---|---|---|---|
| 4.1 | RulesetVersion 与增量拉取 | `Rules/RemoteRuleset.cs` | ✅ 版本号随包携带；无网络渠道，落地为**离线签名规则集文件导入**（`*.signed.json`） |
| 4.2 | 签名校验 | 内嵌公钥 + 规则集签名 | ✅ RSA-2048/SHA256/PKCS#1，验签失败 fail-closed |
| 4.3 | 风险不升级限制 | 校验器扩展 | ✅ 远程规则风险高于内置同名规则时拒绝（单测覆盖） |
| 4.4 | 规则集管理 UI | 设置项（启用/手动刷新/查看版本） | ✅ 来源徽标显示“远程规则”；规则目录统一管理 |

**阶段门**：伪造/篡改规则集被拒；正常推送可生效；回退安全。

> ✅ **阶段 4 完成记录（2026-08-14）**：
> - `RemoteRuleset`（rulesetVersion + signature + rules）+ `RuleSetCrypto`（RSA-2048/SHA256/PKCS#1 签名与验签）；
> - `EmbeddedRuleSetKey` 内置公钥（对应私钥仅发布方持有）；测试工程含私钥副本用于签名辅助；
> - `RuleLoader` 加载顺序：内置 → 远程（`*.signed.json`）→ 用户（用户最高）；远程规则三重限制（白名单根/签名/风险不升级）全部生效；
> - 8 个新单测：正常加载、篡改拒绝、错误密钥拒绝、未签名拒绝、风险升级拒绝、越权根拒绝、用户覆盖远程、签名往返；
> - 76 个单测全绿。

### 阶段 5：回归与发布

| 编号 | 任务 | 验收标准 |
|---|---|---|
| 5.1 | 全量功能回归 | 扫描 / 方块图 / 清理三模块手动清单全过 |
| 5.2 | 等价性对比测试收尾 | 规则驱动 vs 旧实现的路径集合对比报告归档 |
| 5.3 | 构建与发布检查 | Release 构建通过；无 `NoWarn` 隐藏问题；资源文件包含内置规则 |
| 5.4 | 文档归档 | `docs/` 全部文档与实现一致 | ✅ 架构/计划/用户手册与实现同步 |
> ✅ **阶段 5 完成记录（2026-08-14）**：
> - Debug/Release 构建均 0 错误（Release 0 警告）；
> - 76 个单测全绿（含 7 条规则等价性回归：规则驱动 vs 基类实现路径集合一致）；
> - Debug 与 Release 应用启动冒烟通过（XAML 加载正常）；
> - 文档归档：架构设计 / 实施计划 / 用户手册（含远程规则集说明）与实现同步。

---

## 4. 任务依赖关系

```
阶段 0 ──► 阶段 1 ──► 阶段 2 ──► 阶段 5
              │            ▲
              ▼            │
           阶段 3 ─────────┘
              │
              ▼
           阶段 4（可选，依赖 1+3）
```

- 1.4 与 1.6 可并行（加载器与规则翻译互不阻塞）；1.7/1.8 在 1.5/1.6 之后。
- 2.1 依赖阶段 1（ImpactInfo 属规则模型）；2.2-2.5 相互独立可并行。
- 阶段 4 仅在 1-3 全部通过阶段门后启动。

---

## 5. 测试策略

### 5.1 单元测试（新增 `tests/DiskAnalyzer.Tests`，`xUnit`）

| 目标 | 用例要点 |
|---|---|
| `GlobMatcherTests` | `*`/\?`/\{A,B\}` 全组合；大小写不敏感；分隔符边界；空模式；非法模式报错 |
| `RuleValidatorTests` | 缺必填字段 / 非法枚举 / 内置规则超白名单根 → 拒绝；合法规则 → 通过 |
| `RuleLoaderTests` | 内置资源加载；用户目录覆盖；同 Id 覆盖顺序；单条损坏不阻断 |
| `RuleBasedCleanerTests` | 临时目录 fixture：DeleteRootItself、Filter 各条件、空目录、MinAgeDays |

### 5.2 等价性回归（阶段 1 关键验收）

对现有 7 个路径型清理器：**旧实现 vs 规则驱动**分别扫描同一组真实/模拟目标，
断言匹配的路径集合一致。用临时目录 fixture 保证可复现；真实路径做抽检。

### 5.3 手动验收清单

- 浏览器运行中清理 → 确认页出现占用提示，报告按"占用"归类失败项；
- 回收站清理 → 确认页标记"永久删除，不可恢复"；
- Dangerous 类（旧日志/卸载残留）→ 默认不勾选 + 二次确认强制；
- 以管理员重启 → 系统临时/更新缓存可清理；
- 新增用户规则 → 重启生效、来源徽标显示"用户规则"。

---

## 6. 风险与应对

| 风险 | 影响 | 应对 |
|---|---|---|
| 自写 glob 实现有边界 bug | 匹配错误 → 漏清或误删 | 特性集收敛（`*` `?` `{A,B}`）+ 单测全覆盖 + 内置规则构建期校验 |
| 规则化后行为与旧实现不一致 | 用户看到不同清理结果，信任受损 | 阶段 1 强制等价性回归；删除仍优先回收站可撤销 |
| 误删用户数据 | 最严重 | 优先回收站 + Caution/Dangerous 禁止永久兜底 + 确认页预览 + 报告可复盘 |
| 远程规则安全（阶段 4） | 恶意删除指令 | 签名 + 白名单根 + 风险不升级 + 手动/可选启用 |
| 重构破坏现有功能 | 回归 | 阶段门 + 每阶段可回滚（旧实现删除前保留一个版本标签） |
| 用户规则目录权限问题 | 规则不生效 | `%APPDATA%` 天然单用户可写；加载失败日志 + UI 提示 |

---

## 7. 整体验收标准

1. 现有 7 个路径型清理器由内置规则等价提供，旧代码移除后功能不变；
2. 新增软件/位置通过 JSON 规则即可覆盖，无需改代码；
3. 清理前确认页展示"删什么、影响什么、是否可恢复"，Dangerous 有独立二次确认；
4. 清理报告归类失败原因，失败项可重试/提权重试；
5. 规则引擎单测全绿，不依赖真实文件系统；
6. 远程规则（如启用）未签名/签名错误/风险升级时被拒绝；
7. `docs/` 文档与实现同步。

---

## 8. 变更管理

- 每个阶段完成需满足：**构建通过 + 相关单测全绿 + 手动验收清单通过**，才进入下一阶段；
- 每阶段开始前可回退到上一阶段基线（阶段 1 删除旧清理器前打标签）；
- 计划变更（范围/优先级/设计）需更新本文档与 `architecture.md` 并记录变更原因；
- 当前状态跟踪：见阶段总览表的"状态"列（✅ 完成 / ⬜ 待办 / 🔄 进行中）。

---

## 阶段 6：垃圾清理库中心（阶段 A 路线，用户确认）

> **背景**：用户战略确认——产品定位「磁盘空间浪费报告器 + 安全垃圾清理器」；
> 核心资产是**持续更新的垃圾清理库**（软件缓存位置随版本变化，库是对抗手段）；
> 重复文件检测定位为**只报告不清理**（用户信任研究结论）；路线图：A 清理库中心 → B 浪费报告器 → C 体验与性能。

### 6.1 清理库中心（进行中）

| 编号 | 任务 | 状态 |
|---|---|---|
| 6.1.1 | 规则元数据扩展：`RuleCategory` 枚举 + `CleanRule.Category/AppName/Icon/LastVerified` | ✅ 完成 |
| 6.1.2 | 7 条内置 JSON 规则补充分类/软件名/图标/验证日期元数据 | ✅ 完成 |
| 6.1.3 | 清理页改为按分类分组的**库浏览 UI**（Expander 折叠分组 + 组内可释放统计） | ✅ 完成 |
| 6.1.4 | 内置规则扩充到 30+ 条（浏览器/IM/开发工具/播放器/办公） | ✅ 完成：32 条（新增 25 条） |
| 6.1.5 | 在线订阅更新（HTTP 拉取 + 复用 RSA 验签；替换离线导入） | ⬜ 待网络环境 |
| 6.1.6 | 库搜索/按软件浏览 + 社区规则提交模板与校验工具 | ⬜ |

> ✅ **6.1.1-6.1.3 完成记录（2026-08-14）**：`RuleCategory`（8 类 + 名称/图标映射）；
> `CleanRule` 新增 Category/AppName/Icon/LastVerified；JSON 转换器注册 RuleCategory（大小写不敏感）；
> `CleanViewModel.Groups` 按分类分组（系统 7 项 / 浏览器 1 项 / 其他 1 项），扫描后组统计自动汇总；
> 清理 Tab 重构为 Expander 分组库浏览（组头图标+名称+可释放，行内显示软件名）；
> 82 个单测全绿（新增元数据解析 1 项 + 分组 2 项）；应用冒烟通过。

> ✅ **6.1.4 完成记录（2026-08-14）**：新增 25 条软件清理规则，内置库达 **32 条**（7 组：
> 系统 9 / 浏览器 4 / 即时通讯 6 / 开发工具 9 / 影音媒体 2 / 办公 1 / 其他 3；含 2 个特殊清理器共 34 个清理项）：
> - **浏览器**：Brave / Vivaldi / Opera（Chromium 缓存）；
> - **聊天**：Discord / Slack / WhatsApp / Teams（Electron 缓存+日志）、微信插件缓存（XPlugin，Caution，不碰聊天数据）、钉钉日志与缓存；
> - **开发**：VS Code、JetBrains 全家桶（`JetBrains/*/{caches,log,tmp}` 通配）、Android Studio、npm / pip / Yarn / pnpm / Gradle 缓存、Unity；
> - **影音**：网易云音乐（Cache/Temp）、Spotify；**办公**：Office 文件缓存；
> - **系统**：字体缓存（FontCache）、传递优化缓存（需提权）；**其他**：Steam 界面缓存（Caution）、OBS 旧日志（Dangerous+7天）。
> 安全策略：全部走回收站；仅收录缓存/日志目录，不碰聊天记录、配置、项目代码；日志类带 7 天年龄过滤；
> 路径不确定或涉及用户数据的软件（QQ 聊天目录、Telegram、迅雷等）暂缓收录。

### 6.2 浪费报告器（阶段 B，规划中）

- 重复文件检测（xxHash 分桶，**只报告不清理**，输出可节省空间榜单）
- 大文件/旧文件清单（跨目录 Top N + 时间筛选）
- 与清理确认页联动（可安全清理项一键转入清理流程）

### 6.3 体验与性能（阶段 C，规划中）

- 分析树搜索/过滤、导出报告（HTML/CSV）、MFT 秒级扫描、安装包+自动更新（复用签名体系）

### 6.4 明确不做的取舍

1. 重复文件不提供一键清理（初期）——信任是用户坎，报告器定位"告知"；
2. 不做系统级清理（WinSxS/还原点）——风险高收益不确定；
3. 不做插件化/脚本化——签名规则集已覆盖 90% 扩展需求；
4. 暂不多语言——先做透中文市场。

---

## 阶段 7：AI 时代定位（用户确认：规则可信度 + MCP Server）

> **背景**：AI 时代"写代码"不再是壁垒，本项目价值转移到三样稀缺品：
> ①**实测验证过的事实**（规则可信度）②**谨慎的判断**（风险分级/二次确认）③**本地隐私**（数据不出机）。
> 本阶段把这三样变成可见的产品能力。

### 7.1 规则可信度标记（完成）

| 编号 | 任务 | 状态 |
|---|---|---|
| 7.1.1 | `VerificationLevel` 枚举 + `CleanRule.Verification/VerifiedEnvironment/VerifiedBy` | ✅ |
| 7.1.2 | `VerificationInfo`：可信度状态计算（未实测/已实测/待复核）+ 180 天时效判定 | ✅ |
| 7.1.3 | 基于**本机真实探测**为每条规则打标（不是编造） | ✅ |
| 7.1.4 | UI 徽标（列表 + 确认页）+ 悬停详情（日期/环境/验证者） | ✅ |

> ✅ **完成记录（2026-12-14）**：本机探测 36 个候选路径，结果：
> **15 条规则实测确认路径存在**（标 `officialVerified`），**16 条因本机未安装对应软件标 `unverified`**（诚实标注）。
> 探测过程中**发现并修正了 2 条错误规则**：
> - `system.font.cache`：`%LOCALAPPDATA%\Microsoft\Windows\FontCache` 在本机不存在 → **删除该规则**（宁可少一条，不要错一条）
> - `system.delivery.optimization`：`%WINDIR%\SoftwareDistribution\DeliveryOptimization` 不存在 → **修正为** `%PROGRAMDATA%\Microsoft\Network\Downloader`（实测存在），风险升为 Caution + 需提权
>
> 这印证了核心判断：**AI 能批量生成规则，但"实测过、敢删"只能靠真实环境验证**。

### 7.2 MCP Server（完成）

| 编号 | 任务 | 状态 |
|---|---|---|
| 7.2.1 | `DiskAnalyzer.exe --mcp` 以 stdio 启动 MCP Server（无 UI） | ✅ |
| 7.2.2 | 4 个工具：`analyze_disk` / `list_clean_rules` / `scan_garbage` / `clean_garbage` | ✅ |
| 7.2.3 | 安全模型：`confirm=true` 显式确认 + 回收站优先 + 风险/可信度全透出 | ✅ |
| 7.2.4 | `docs/mcp-integration.md` 接入指南（Claude Desktop / Cursor 配置） | ✅ |

> ✅ **完成记录（2026-12-14）**：`ModelContextProtocol` 1.3.0 + `Microsoft.Extensions.Hosting` 9.0.6；
> `Mcp/DiskTools.cs` + `Mcp/McpHost.cs`；`Program.Main` 按 `--mcp` 分流。
> **真机验证**：stdio JSON-RPC 握手成功（serverInfo: DiskAnalyzer 1.0.0.0）、tools/list 返回 4 个工具、
> `list_clean_rules` 正确显示可信度徽标、`scan_garbage` 实测扫出 157.24 MB、`analyze_disk` 正确统计与排名、
> 未确认时 `clean_garbage` 拒绝删除。99 个单测全绿。

### 7.3 后续可扩展

- HTTP/SSE 传输（多客户端并发）
- `analyze_disk` 增加按扩展名/文件类型聚合
- 把"浪费报告"（重复文件/大文件）也做成 MCP 工具

---

## 阶段 8：CLI 模式（统一入口层）

> **背景**：MCP 解决"没有 shell 的 AI 客户端"，CLI 解决"有 shell 的一切"（脚本 / CI / agent）。
> 两者共用同一实现层，避免逻辑分叉。

| 编号 | 任务 | 状态 |
|---|---|---|
| 8.1 | 抽出 `Services/DiskOperations.cs` 共用层（分析/规则/扫描/清理） | ✅ |
| 8.2 | CLI 命令：`--scan` / `--scan-garbage` / `--list-rules` / `--clean` / `--help` / `--version` | ✅ |
| 8.3 | `--json` 结构化输出 + 中文文本输出；错误走 stderr | ✅ |
| 8.4 | 安全语义：`--clean` 必须显式 ids；未传 `--confirm` 退出码 3 且不删除 | ✅ |
| 8.5 | `--rules-dir` 自定义规则目录（测试/自动化隔离） | ✅ |
| 8.6 | `docs/cli.md` 使用指南 | ✅ |
| 8.7 | MCP 工具重构为调用共用层（输出保持兼容） | ✅ |

> ✅ **完成记录（2026-12-15）**：`Cli/CliCommands.cs`、`Cli/ConsoleBridge.cs`、`Services/DiskOperations.cs`；
> `Program.Main` 分流：`--mcp` → MCP，CLI 参数 → CLI，否则 GUI。
> 真机验证：`--help` 退出码 0；`--scan --json` 正确返回 totalBytes/fileCount/directoryCount/directories；
> `--list-rules --category browser --json` 返回 4 条规则并带可信度徽标；
> `--clean` 未确认退出码 3 且文件未删；`--confirm` 后删除成功并输出 JSON；MCP 握手与工具列表保持正常。
> 110 个单测全绿（新增 CLI 11 个测试）。

---

## 阶段 9：UI / UX 重构（深空控制台主题）

> **背景**：用户反馈——整体 UI 不够美观、缺少科技感；交互需要更现代、更简单。
> 详细设计、截图与验收记录见 [UI / UX 重构记录](ui-redesign.md)。

| 编号 | 任务 | 状态 |
|---|---|---|
| 9.1 | 设计令牌 + 深色主题（`Styles/Theme.axaml`）、控件样式（`Styles/Controls.axaml`）、矢量图标集（`Styles/Icons.axaml`）、`App.axaml` 切换 Dark | ✅ |
| 9.2 | 外壳重构：侧栏导航（空间分析 / 空间方块图 / 垃圾清理 / AI 诊断）、每页独立页头、全局上下文状态条、Toast、拖拽遮罩、快捷键 | ✅ |
| 9.3 | 空间分析页：路径胶囊、磁盘芯片/磁盘卡、4 统计卡、扁平目录浏览器（面包屑 + 双击下钻）、列头点击排序、当前目录筛选、深色确认弹窗 | ✅ |
| 9.4 | 空间方块图：按文件类型语义着色、HUD 头部/面包屑/返回胶囊、悬停信息条、图例、键盘返回、空状态雷达 | ✅ |
| 9.5 | 垃圾清理页：分类导航 + 搜索/风险/已实测筛选 + 卡片式 CheckBox + 展开详情；扫描全部规则 + 逐项进度；扫描异常隔离（`SafeEnumeration` + 逐清理器 try/catch + `ScanErrors` 横幅） | ✅ |
| 9.6 | 确认 / 报告弹窗深色重构；报告按原因分组 + 复制路径 + 重试状态 | ✅ |
| 9.7 | 安全修复：回收模式不再静默永久删除（`FileDeleter`）；报告重试驱动器根守卫；重试后失败分组刷新；扫描单点异常不拖垮全页 | ✅ |
| 9.8 | 交互输入框统一：14px / 38px 高 / 垂直居中 / 占位符对比度提高；清理分类栏 190px 防挤压 | ✅ |
| 9.9 | 回归：176 单测全绿（+6 外壳交互、+3 报告分组、+7 FileDeleter）；Release 0 警告 0 错误；逐页截图验收 | ✅ 完成（2026-12-16） |
| 9.10 | 品牌 Logo 定制：`tools/gen_logo.py` 生成多尺寸 `Assets/app.ico`（16–256）+ 侧栏/高分辨率 PNG；接入主窗口/弹窗/侧栏品牌位/exe `<ApplicationIcon>`；移除默认 Avalonia 图标 | ✅ 完成（2026-12-16） |

> ✅ **完成记录（2026-12-16）**：`docs/ui-redesign.md` 记录设计系统、页面改造对比、交互速查、安全修复与遗留事项；
> 运行时发现并修复 4 个真实缺陷：清理扫描全量失败（junction 权限 + 延迟枚举）、回收失败静默永久删除、驱动器根重试风险、报告重试后分组不刷新。
> 截图归档于 `docs/screenshots/`（重构前 baseline + 18 张验收图）。176 个单测全绿（110 基线 + 50 AI + 7 FileDeleter + 3 报告 + 6 外壳）。
> 品牌 Logo（深蓝圆角方块 + 青紫渐变扫描环 + 上升分析柱）已替换默认图标，出现在窗口/弹窗标题栏、侧栏品牌位与 exe 图标（已解包 exe 图标核对）；`python tools/gen_logo.py` 可重绘全部尺寸（`Assets/app.ico`、`Assets/app-icon-128.png`、`Assets/app-icon-256.png`）。
> 已知遗留：清理全量扫描约 30s（`user.old.logs` 扫描整个 `%LOCALAPPDATA%`）；AI 真实对话需用户自备 Key（离线测试已覆盖）。

---

## 阶段 10：AI 诊断助手 M0（只读 copilot）

> **背景**：用户提问——AI 关联目前是 MCP + CLI，是否要在项目内做一个智能体？会不会和通用 Agent 没区别？
> 结论与完整论证见 [AI 战略](ai-strategy.md)：**不做通用 Agent**，保留 MCP/CLI 作为外部 Agent 的工具提供方，
> 应用内只做**只读诊断助手**（3 个只读工具，无删除/写入/执行能力）+ **本地体检**（零配置、不联网）。

| 编号 | 任务 | 状态 |
|---|---|---|
| 10.1 | `docs/ai-strategy.md`：三方案对比、边界红线、架构、工具 Schema、系统提示词、安全隐私、M0–M3 路线、13 条 ADR | ✅ |
| 10.2 | `Services/Ai/*`：设置读写（`%APPDATA%\DiskAnalyzer\ai-settings.json`）、OpenAI 兼容客户端 + 工具循环（≤6 轮、60s 超时、中文错误）、只读工具注册表（analyze_disk / list_clean_rules / scan_garbage；无删除工具）、本地体检摘要 | ✅ |
| 10.3 | `ViewModels/AssistantViewModel.cs` + `Views/AssistantView.axaml(.cs)`：设置表单、建议 chip、对话气泡、工具轨迹、本地体检、取消/清空、当前路径上下文 | ✅ |
| 10.4 | 外壳接线：侧栏「AI 诊断」+ `MainWindowViewModel.Assistant` + 路径上下文同步 | ✅ |
| 10.5 | `tests/DiskAnalyzer.Tests/AiAssistantTests.cs`：50 个离线测试（设置、工具白名单/写工具拒绝、假 HTTP 工具循环、错误/取消/上限、VM、摘要） | ✅ 完成（2026-12-16） |

> ✅ **完成记录（2026-12-16）**：Release 0 错误 0 警告；`dotnet test -c Release` 176 通过（含 50 个 AI 测试）；
> 运行时截图确认未配置状态（设置卡展开、状态胶囊「未配置模型 · 仅本地体检可用」、建议 chip、输入行）正常；全程不配置 Key 也能使用本地体检。
> 安全边界由构造保证：应用内不存在任何 clean/delete/shell 工具，模型硬调写工具被拒绝（有单测）；删除只走「垃圾清理」页 → 确认页 → 回收站。

---

## 阶段 11：性能优化（并行扫描 + NTFS MFT 快速扫描）

> **背景**：用户明确「性能提升是第一位」，并追问能否支持 MFT / USN 扫描。
> 结论：USN 记录没有文件大小，无法算占用；直接读取 NTFS **$MFT** 记录（WizTree 同路线）作为管理员快速路径，非管理员/非 NTFS/子目录走重写的**并行目录枚举**回退；垃圾清理扫描同步做单遍枚举 + 并行化。
> 完整数据、口径说明、验证记录与限制见 [performance.md](performance.md)。

| 编号 | 任务 | 状态 |
|---|---|---|
| 11.1 | 重写 `DiskScanner`：`FileSystemEnumerable<T>` 单次枚举拿全字段 + 工作窃取并行 + 原子累计 + 每目录 Top-200 文件节点 + 惰性 `Children` + 无绑定节点跳过事件 | ✅ |
| 11.2 | 新增 `Services/Mft/*`：卷句柄/NTFS 卷信息、`$MFT` runlist、记录解码（USA fixup、`$FILE_NAME`/`$STANDARD_INFORMATION`/`$DATA`、reparse 跳过、Win32 名优先）、扇区对齐读、分块并行解析 | ✅ |
| 11.3 | 修复 `$ATTRIBUTE_LIST`（0x20）：base 无 `$DATA` 的文件（pagefile/hiberfil/swapfile 等 29,691 个）并行读扩展记录回填真实大小（补回约 85 GB 误算为 0 的数据） | ✅ |
| 11.4 | `MftTreeBuilder`：目录树/大小/计数/Top-200/汇总节点，并行装配；汇总与 MFT 口径验证 | ✅ |
| 11.5 | 双引擎接线：`MainWindowViewModel`（管理员+驱动器根→MFT，失败回退；进度/引擎徽章）、`DiskOperations.AnalyzeDiskAsync`、CLI `engine` 字段、MCP 自动受益 | ✅ |
| 11.6 | 页头 MFT 提示：非管理员「开启 MFT 加速（需管理员）」一键提权；管理员「MFT 加速就绪」；结果引擎徽章 | ✅ |
| 11.7 | 垃圾扫描：`FastTreeWalk` 单遍枚举、重规则分区并行、`DiskCleanerService` 4 规则并行（隔离/进度/取消/ScanErrors 稳定）、进度文案适配并行 | ✅ |
| 11.8 | 测试：MFT 解析/属性列表/树构建 11 项 + 并行扫描器 5 项 + ApplyMftResult 1 项 + 清理扫描 12 项；全套 **208 通过** | ✅ 完成（2026-12-16） |
| 11.9 | 文档：[performance.md](performance.md)（基准、口径差异、限制、诊断开关）、cli/ui/plan 同步 | ✅ |
| 11.10 | MFT 子目录支持：`MftTreeBuilder.TryBuild(relativeTargetPath)` 从整卷 MFT 提取目标子树；`TryResolveLocalPath` / `ShouldUseMft` 策略；GUI 路径栏引擎下拉（自动 / MFT 快速 / 目录枚举）+ 回退 Toast；CLI `--engine auto|mft|directory` | ✅ 完成（2026-12-16） |

> ✅ **完成记录（2026-12-16）**：
> - 非管理员 C:\：**222.2s → 15.0s（CLI）/ 12.5s（GUI）**；LocalAppData 23.5s → 2.0s；小目录 0.25s；
> - 管理员 MFT：**≈9.5–10.2s**（读 2.97 GB / 2.9M 条记录 ≈5s + 属性列表并行解析 ≈0.95s + 并行建树 ≈2.6–2.9s）；提权目录枚举对照 28.8–41.2s；
> - 清理全量扫描：**9.7–16.6s → 2.2–2.3s**（空闲）/ 4.8s（高负载）；`user.old.logs` 12.1–14.1s → 2.9–3.2s；
> - Release 0 警告 0 错误；`dotnet test -c Release` **208 通过**；真机提权 `--scan C:\ --json` 验证 `engine=mft`、425.38 GiB / 1,352,110 文件 / 350,368 目录（pagefile 20.43 GB、hiberfil 13.63 GB 正确）。
> - 已知遗留：MFT 仅驱动器根（子目录走并行枚举）；需管理员（页头已引导提权）；硬链接去重口径与资源管理器不同；管理员 GUI 截图被全屏游戏遮挡未完成（CLI 同引擎 + VM 单测 + 非管理员 GUI 路径已覆盖）；USN 增量刷新与惰性文件节点列为后续优化。
> - 追加（同日）：MFT 已支持任意子目录（子树提取）。管理员实测：`C:\Windows` MFT 9.14s vs 目录枚举 15.59s；`C:\Users` MFT 9.41s vs 17.34s；`%LOCALAPPDATA%` 强制 MFT 8.61s vs 目录枚举 2.88s（故自动模式仅根目录用 MFT）；junction 目标强制 MFT 回退 `engine=directory` 正常。测试 211 全绿（新增子树提取 1 项、路径解析/策略 1 项、CLI `--engine` 1 项）。

---

## 阶段 12：全面审查与修复（交互逻辑 · 隐性不友好 · 代码缺陷）

> 用户要求审视交互合理性、隐藏的不友好点与代码 bug。3 个只读审查员并行（UI/交互、清理流程、核心引擎/AI/CLI）+ 主代理复核，确认项直接修复并补测试。
> 完整发现清单（含未修复建议）、复现与验证见 **[audit-2026-12.md](audit-2026-12.md)**。

| 编号 | 主题 | 状态 |
|---|---|---|
| 12.1 | 清理安全：移除 Safe 自动永久删除兜底；回收站不可用时由 Windows 弹窗确认；确认/Toast 文案诚实化；清理前已消失项不计 freed/processed；取消时清理 `_items` 并提示部分释放未计入 | ✅ |
| 12.2 | 空目录语义：带文件筛选的规则（如旧日志）不再附带收集空目录；需判空目录的枚举遇异常即放弃判定；`DeleteRootItself` 全 0 字节根可清理；0 字节命中可清理；`AllClean` 不再误报 | ✅ |
| 12.3 | 勾选与筛选：全选/仅安全/全不选只作用于当前筛选中可见的行，隐藏已选项保留并在提示中注明；扫描/清理期间禁用批量勾选 | ✅ |
| 12.4 | 扫描状态：扫描开始即清空旧结果（取消/失败后不可再用旧数据清理）；报告页重试更新释放/处理统计并回传 `TotalFreed`；已不存在项移出失败列表 | ✅ |
| 12.5 | 规则健壮性：坏用户规则（null Location）不再导致启动崩溃；`Match` 中的 `.`/`..`/盘符被拒；加载器枚举/校验全程异常隔离 | ✅ |
| 12.6 | 分析页：汇总占位行不再可被操作/污染统计且不弹右键菜单；删除文件夹扣减文件总数；删除后重算筛选、通知 `BarBrush`、刷新 Treemap 并复位失效下钻；折叠项搜索文案诚实化；子目录进度不再用整盘分母；项数用真实直接子项数 | ✅ |
| 12.7 | 扫描中保护：路径框/引擎下拉/浏览按钮禁用；磁盘芯片/拖入/浏览在扫描中不改路径；删除与批量勾选禁用 | ✅ |
| 12.8 | MFT 后台排序（非默认排序不再在 UI 线程整树重排）；MFT 进度回调按扫描代际过滤；F5 按页面刷新；Assistant 上下文跟随当前浏览目录 | ✅ |
| 12.9 | 核心引擎：MFT runlist 截断/记录未读全/稀疏 run/空根 → 失败并回退；属性长度溢出防护；工作队列阻塞等待替代忙等；属性列表解析响应取消；长路径 manifest；CLI 未知参数报错 + engine 大小写不敏感 | ✅ |
| 12.10 | AI：上下文路径去控制字符/限长并标注为数据；单轮工具调用上限与最后一轮不执行；标题胶囊改「已配置 · 未验证」；UI 明示 Key 明文保存 | ✅ |
| 12.11 | 未修复项（已列入 audit §3）：MCP `clean_garbage` 模型可控 confirm、折叠行搜索彻底方案、AI 草稿/DPAPI、键盘可访问性、锁检测后台化、1020px 窄屏布局、只含 junction 的空目录、重叠路径去重等 | 📋 后续排期 |
| 12.12 | 验证：Release 0 警告 0 错误；**228 测试通过**（+17）；CLI 冒烟通过（`--scan-garbage` 3.93s、未知参数 exit 1、engine 大小写不敏感）；文档同步 | ✅ 完成（2026-12-16） |

---

## 阶段 13：遗留 #4/#5/#6 修复 · 响应式自适应 · 中英本地化 · 多端规划（2026-12 第二轮）

> 来源：用户审阅反馈——先修 audit §3 的 4（可访问性/键盘）与 5（文件锁检测）；认真调校自适应（不同宽高比/缩放/分辨率）；补全球化本地化（英文可选、可扩展多语言）；记录 Android / HarmonyOS 后续规划。
> 详细记录：`docs/audit-2026-12.md` §6；本地化指南 `docs/localization.md`；平台路线图 `docs/roadmap.md`。
> 验证：Release/Debug 0 警告 0 错误；**247 测试通过**（较上轮 +14）；`tools/qa_shots.ps1` 对 8 组客户区尺寸 × 4 页面 × 中/英实拍。

| 编号 | 任务 | 状态 |
|---|---|---|
| 13.1 | 文件锁检测重写：DELETE 访问探测（识别写锁/不可删共享锁）、Locked/AccessDenied/NotFound/Unknown 分类、跨清理器分层抽样、确认页后台异步检测 + 检测中提示条 | ✅ |
| 13.2 | 可访问性/键盘：目录行改 ListBox（VisibleItems/SelectedNode、方向键、Enter/Space、Delete、Apps/Shift+F10 菜单、可访问名称/ToString）；选中/焦点样式；全局 `:focus-visible` 焦点环；图标按钮 AutomationProperties.Name；删除确认框 Esc/初始焦点 | ✅ |
| 13.3 | 响应式自适应：窗口 MinWidth 880/MinHeight 580 + 工作区钳制居中；<1160 侧栏 64px 图标栏；Analyze <900 / Clean <940 / Assistant <860 / Treemap <900 紧凑布局（2×2 统计卡、可换行芯片/页头操作换行、搜索框与分类栏收紧、空状态可滚动、弹窗钳制）；引擎下拉 154px 适配英文 | ✅ |
| 13.4 | 本地化框架：Loc（源文即 key、缺词回退、上下文 key、多片段合并、损坏容错）、TrExtension、AppPreferences、启动语言解析（env > settings > 系统 UI）、Program 初始化 | ✅ |
| 13.5 | 中/英翻译：en.shell / en.clean / en.assistant / en.rules / en.core 约 680+ 条；31 条规则内容/分类/可信度、清理/确认/报告、AI 页面+英文系统提示词+工具描述+体检、文件类型、CLI/MCP/DiskOperations、MFT 回退原因、Treemap 绘制文字；zh-CN 行为不变 | ✅ |
| 13.6 | 语言选择 UI：侧栏宽屏 ComboBox / 窄屏 `中⇄EN` 循环按钮；保存到 settings.json + “重启后生效”提示 + 立即重启（紧凑栏刷新图标）；CLI 支持 `DISKANALYZER_LANG=en` | ✅ |
| 13.7 | 本地化测试：LocalizationTests（回退/别名/片段加载/上下文/设置往返与损坏容错）+ 既有 247 全绿；CLI 英文 `--help` / `--list-rules` 实测 | ✅ |
| 13.8 | 文档：docs/localization.md、docs/roadmap.md（桌面优先；Android/HarmonyOS 经复核**暂不立项**，可行性/权限边界保留为存档附录并写明复评触发条件）、audit §6、本计划阶段 13、截图归档 | ✅ |
| 13.9 | 已知边界：真实 125%/150%/200% 硬件缩放切换与多显示器 DPI 迁移未物理切换（以等效 DIP 尺寸 + Avalonia DIP 布局验证）；1366×768@150% 的 911×512 DIP 低于最小高度；MCP `[Description]` 属性与诊断日志保持中文；语言切换需重启（不做热替换） | 📋 说明 |

> **后续调整（2026-12 复核）**：用户反馈移动端（Android/HarmonyOS）实际清理需求弱，且沙箱/商店限制下做不出桌面版的核心价值；决定**移动端暂不立项、不排期**，精力回到 Windows 桌面（发布工程化、MCP 安全项、重复文件查找、快照对比、USN 增量刷新、规则生态等）。相关评估已存档到 `docs/roadmap.md` 附录并列出复评触发条件。

---

## 阶段 14：国内常用应用清理规则扩充 + README 中英文分离（2026-12-17）

> 背景：用户指出规则库缺少国内常用应用的数据规则；同时要求 README 中英文分开维护，不再混排。
> 记录：[audit-2026-12.md](audit-2026-12.md) §7。

| 编号 | 任务 | 状态 |
|---|---|---|
| 14.1 | 盘点现有 31 条规则：国内应用仅钉钉、网易云音乐、微信插件缓存（XPlugin） | ✅ |
| 14.2 | 在本机实测路径后新增 11 条规则：`chat.wechat.cache`、`chat.qq.cache`、`chat.wecom.cache`、`office.wps.cache`、`office.tencentmeeting.logs`、`office.yuque.cache`、`other.baidunetdisk.cache`、`other.baidutranslate.cache`、`browser.quark.cache`、`media.ximalaya.cache`、`game.wegame.cache`（全部 `officialVerified`，验证日期 2026-12-17，环境 Windows 11） | ✅ |
| 14.3 | 安全边界：只收缓存/日志/崩溃/临时目录；日志 `minAgeDays=7`；WeGame 收窄为 Chromium Cache/Code Cache/GPUCache/DawnCache（排除 IndexedDB/Local Storage/Network）；不凭猜测添加未安装应用规则 | ✅ |
| 14.4 | 测试：新增 `DomesticRulesTests` 4 项，更新规则/分类计数；全套 251 通过；Release 0 警告 0 错误 | ✅ |
| 14.5 | 本地化：`en.rules.json` 新增 62 条英文词条（202 条），覆盖新规则名称/描述/影响/警告/AppName | ✅ |
| 14.6 | 文档：更新 ai-strategy/localization/performance/roadmap/ui-redesign/audit §7/本计划；README 拆分为中文 `README.md` + 英文 `README.en.md`（顶部互链） | ✅ |
| 14.7 | 待办：QQ 音乐、酷狗、酷我、抖音、哔哩哔哩、爱奇艺、优酷、迅雷、360/QQ/搜狗浏览器、飞书、剪映等需在安装环境实测缓存路径后再入库（可收社区实测规则） | 📋 后续 |