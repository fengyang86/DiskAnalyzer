# 清理模块架构设计文档（v1.0）

> 状态：已评审通过（用户认可方向）
> 适用范围：DiskAnalyzer 的磁盘清理模块（`Services/Cleaning`）及相关 UI
> 关联文档：[实施计划](implementation-plan.md)

---

## 1. 背景与现状

### 1.1 项目简介

DiskAnalyzer（磁盘空间分析器）是基于 Avalonia 12.0.1（.NET 10 / Windows）的桌面应用，
包含三大功能：**磁盘扫描（列表视图）**、**方块图（Treemap）**、**磁盘清理**。
技术栈：CommunityToolkit.Mvvm 8.4.1（源生成器 MVVM）、Fluent 主题、编译绑定（`x:DataType`）。

### 1.2 清理模块现状

| 项目 | 现状 |
|---|---|
| 清理器数量 | 9 个：7 个"路径型"（`CleanerBase` 子类）+ 2 个"特殊型"（回收站 P/Invoke、卸载残留读注册表） |
| 核心契约 | `ICleaner` 两阶段：`ScanAsync`（只测量不删除）→ `CleanAsync`（执行删除） |
| 风险分级 | `RiskLevel` 三级：Safe 🟢 / Caution 🟡 / Dangerous 🔴 |
| 删除策略 | **只走回收站语义**：`SHFileOperation(FOF_ALLOWUNDO)` 可撤销；无法回收（过大/回收站关闭/无回收站）时由 Windows 弹窗确认（`FOF_WANTNUKEWARNING`），用户明确同意才会永久删除，取消或其它失败都跳过并写入报告；清理器不再自动永久删除兜底 |
| 规则来源 | 全部硬编码在 C# 类中（`CollectRoots` / `MatchesFile` 覆写） |

### 1.3 痛点分析

1. **P1 规则硬编码**：缓存位置随软件版本频繁变化（Chrome/Edge 多 Profile、Firefox 配置目录、
   新软件出现），每变一次就要改 C# 代码、重编译、发版，用户无法自助适配。
2. **P2 提醒不人性化**：确认前只有一个风险色点和一行描述；Safe 与 Dangerous 的确认体验
   几乎没有区别；用户点击"清理"前不知道将要删除什么、删除后会有什么影响。
3. **P3 锁定文件静默失败**：浏览器等应用运行时缓存文件被锁定，删除失败仅计入 `ItemsFailed`，
   用户不知道原因、不知道如何解决。
4. **P4 扩展成本高**：新增一个软件的清理规则 = 新增一个类 + 维护枚举逻辑，社区贡献门槛高。

---

## 2. 设计目标与原则

### 2.1 设计目标

| 编号 | 目标 | 说明 |
|---|---|---|
| G1 | **规则数据化** | 把"清什么"从代码变为数据（JSON 规则），位置变更从"发版问题"降级为"数据更新问题" |
| G2 | **知情决策** | 清理前用户清楚"删什么、影响什么、是否可恢复"，确认强度与风险匹配 |
| G3 | **渐进迁移** | 不推翻现有 `ICleaner` 两阶段契约与删除策略，逐步替换实现 |
| G4 | **安全可控** | 规则即删除指令，必须可校验、可审计、有来源分级，杜绝恶意/误删 |

### 2.2 设计原则

1. **路径型清理走规则引擎**；P/Invoke（回收站）、注册表（卸载残留）类特殊清理器保留代码实现。
2. **删除策略（审查后收紧）**：优先回收站；无法回收时由 Windows 系统弹窗让用户确认是否永久删除（取消即不删）；其余失败（被占用/权限不足/路径过长）一律跳过并写入报告，清理器不自行永久删除。`allowPermanentFallback` 字段保留用于兼容已有规则 JSON，但当前不再触发自动永久删除。
3. **规则引擎可测试**：纯逻辑（glob 匹配、校验、加载）用临时目录单测，不依赖真实文件系统。
4. **UI 线程模型不变**：后台扫描、UI 线程发布，现有 `DispatcherTimer` 泵式更新继续沿用。
5. **v1 不做插件热加载、不做任意代码执行**，控制安全面与实现成本。

---

## 3. 总体架构

```
┌──────────────────────────────────────────────────────┐
│ View: MainWindow.axaml（清理 Tab）                     │
│   CleanViewModel（现有，列表/勾选/统计）                 │
│   + CleanConfirmViewModel（新增：清理前汇总确认页）        │
│   + CleaningReportViewModel（新增：清理后报告页）         │
├──────────────────────────────────────────────────────┤
│ DiskCleanerService（聚合器，逻辑不变）                   │
│   ├── RuleBasedCleaner × N   ← 规则引擎实例（每条规则一个）│
│   └── 特殊清理器：RecycleBinCleaner / UninstallResidue…  │
├──────────────────────────────────────────────────────┤
│ Rules 引擎（新增，纯逻辑、可测试）                        │
│   RuleLoader ──► RuleValidator ──► GlobMatcher          │
│   └── 内置资源 rules/*.json + 用户规则目录               │
└──────────────────────────────────────────────────────┘
```

**分层原则**：规则引擎不依赖 Avalonia、不依赖 UI；UI 只消费 `ICleaner` 接口与新增的
`ImpactInfo` 元数据。`DiskCleanerService` 的聚合、进度、取消逻辑原样保留。

---

## 4. 规则引擎设计

### 4.1 数据模型

```csharp
namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>一条完整清理规则（JSON 反序列化目标）。</summary>
public sealed class CleanRule
{
    public required string Id { get; init; }          // 稳定唯一标识，如 "browser.chromium.cache"
    public required string Name { get; init; }         // 显示名，如 "浏览器缓存 (Chromium)"
    public required string Description { get; init; }  // 一句话说明
    public RiskLevel Risk { get; init; }               // 静态风险分级
    public bool RequiresElevation { get; init; }       // 是否需要管理员
    public bool AllowPermanentFallback { get; init; }  // 回收失败时是否允许永久删除
    public ImpactInfo Impact { get; init; }            // 结构化影响说明（见第 6 节）
    public List<LocationRule> Locations { get; init; } // 目标位置（至少 1 条）
}

/// <summary>规则内的一个目标位置。</summary>
public sealed class LocationRule
{
    public required string Root { get; init; }   // 环境变量占位符（%LOCALAPPDATA% 等）或绝对路径
    public required string Match { get; init; }  // 相对路径 glob，如 Google/Chrome/User Data/{Default,Profile*}
    public Filter? Filter { get; init; }         // 可选：在匹配目录内按条件筛文件
    public bool DeleteRootItself { get; init; }  // true=删除整个匹配目录，false=仅清理其中匹配的文件
}

/// <summary>文件级筛选条件（均可选，多个条件同时满足才匹配）。</summary>
public sealed class Filter
{
    public string[]? Extensions { get; init; }        // 扩展名，如 [".log"]
    public string[]? NamePrefixes { get; init; }      // 文件名前缀，如 ["thumbcache_", "iconcache_"]
    public string[]? NamePatterns { get; init; }      // 文件名 glob，如 ["*.tmp"]
    public int MinAgeDays { get; init; }              // 最小修改年龄（天），0=不限制
    public long? MinSizeBytes { get; init; }          // 最小文件大小（用于只清大文件）
    public bool OnlyEmptyDirectories { get; init; }   // 仅删除空目录
}
```

### 4.2 JSON 规则示例

```json
{
  "id": "browser.chromium.cache",
  "name": "浏览器缓存 (Chromium)",
  "description": "Edge/Chrome/Brave/Vivaldi 等 Chromium 浏览器的磁盘缓存，不含 Cookie、历史记录、密码。",
  "risk": "caution",
  "requiresElevation": false,
  "allowPermanentFallback": false,
  "impact": {
    "after": "删除后浏览器需重新下载图片/脚本，首次访问略慢；书签、密码、历史记录不受影响。",
    "warnings": [
      "如果浏览器正在运行，部分缓存文件会被锁定而无法删除，建议先关闭浏览器。",
      "缓存会随使用自动重建，不会导致数据丢失。"
    ],
    "irreversible": false,
    "affectsRunningApps": true
  },
  "locations": [
    {
      "root": "%LOCALAPPDATA%",
      "match": "Google/Chrome/User Data/{Default,Profile*}/{Cache,Code Cache,GPUCache}",
      "deleteRootItself": true
    },
    {
      "root": "%LOCALAPPDATA%",
      "match": "Microsoft/Edge/User Data/{Default,Profile*}/{Cache,Code Cache,GPUCache}",
      "deleteRootItself": true
    },
    {
      "root": "%APPDATA%",
      "match": "Mozilla/Firefox/Profiles/*/cache2",
      "deleteRootItself": true
    }
  ]
}
```

> 对比现状：现有 `BrowserCacheCleaner` 用 C# 硬编码 Edge/Chrome/（旧版 Firefox 已不再维护），
> 且不含 Brave/Vivaldi。规则化后新增一款浏览器 = 追加一条 location，代码零改动。

### 4.3 Glob 匹配（受限特性集）

**v1 支持的语法**（大小写不敏感，Windows）：

| 语法 | 含义 | 示例 |
|---|---|---|
| `*` | 单段内任意字符（不含路径分隔符） | `Profile*` |
| `?` | 单段内单个任意字符 | `cache?` |
| `{A,B}` | 分组（可嵌套段内展开） | `{Default,Profile*}` |

**明确不支持**：`**` 递归匹配、字符类 `[a-z]`、反斜杠分隔的转义。

**设计理由**：递归匹配需求由 `Filter` 表达（`CleanerBase.ScanRoot` 本就按
`SearchOption.AllDirectories` 枚举）。即——**Match 定位目录（相对路径 glob，不含递归）；
Filter 在定位到的目录内递归筛选文件**。职责清晰，实现可控。

### 4.4 规则来源与优先级（应对"位置经常变"的核心）

| 来源 | 存放位置 | 优先级 | 能力边界 |
|---|---|---|---|
| 内置规则 | 嵌入资源 `rules/*.json` | 最低（可被用户覆盖） | 根仅限白名单环境变量 |
| 用户规则 | `%APPDATA%\DiskAnalyzer\rules\*.json` | 最高（同 Id 覆盖内置） | 允许任意绝对路径（用户自己的机器），UI 标注"用户规则" |
| 远程规则集（可选，阶段 4） | 拉取后缓存于用户规则目录 | 同用户规则，但受限制 | 仅白名单根、必须签名、风险等级不得高于内置 |

**加载合并语义**：同一 `Id` 后加载者覆盖先加载者（用户 > 内置）。不同 `Id` 并存。
内置规则本身不允许用户删除，只能覆盖。

### 4.5 安全设计（G4）

1. **Schema 校验**（`RuleValidator`）：加载即校验 JSON 结构、枚举合法性、必填字段、范围。
   单条规则校验失败 → 跳过该规则并在 UI 列出错误，不阻断其他规则加载。
2. **内置规则 fail-closed**：内置资源校验失败视为开发缺陷（构建期即校验，CI 拦截）。
3. **远程规则三重限制**：仅白名单根（`%LOCALAPPDATA%` 等环境变量展开目录）、
   必须携带签名（内嵌公钥验签）、风险等级不允许高于内置同名规则。
4. **审计**：清理动作记录来源规则 Id 与匹配路径前缀，便于排查误删。
5. **用户规则目录权限**：仅当前用户可写（`%APPDATA%` 天然满足），不加载同目录的符号链接目标。

### 4.6 RuleBasedCleaner：规则 → CleanerBase 行为映射

复用现有 `CleanerBase` 骨架，无需推翻：

| CleanerBase 成员 | 规则语义映射 |
|---|---|
| `CollectRoots()` | 展开每条 `LocationRule`：环境变量替换 Root + Match 用 `GlobMatcher` 枚举匹配目录 |
| `MatchesFile()` | 应用 `Filter`：扩展名 / 前缀 / 模式 / 最小年龄 / 最小大小 |
| `DeleteRootItself` | 直接来自 `LocationRule.DeleteRootItself` |
| `AllowPermanentFallback` | 来自 `CleanRule.AllowPermanentFallback`（默认：Safe=true，Caution/Dangerous=false）；**当前仅保留兼容，不再用于自动永久删除兜底** |
| `Risk / RequiresElevation / Name / Description` | 直接来自规则字段 |
| `Items / ReclaimableSize` | 继承基类实现，无需改动 |

**命名约定**：规则 Id 转为 cleaner 实例 Key（如 `browser.chromium.cache` → 显示"浏览器缓存 (Chromium)"）。
一条 JSON 规则 = 一个 `ICleaner` 实例，`DiskCleanerService` 的聚合逻辑不变。

---

## 5. 特殊清理器（保留代码实现）

| 清理器 | 保留原因 |
|---|---|
| `RecycleBinCleaner` | `SHEmptyRecycleBin` / `SHQueryRecycleBin` P/Invoke，非路径枚举可表达 |
| `UninstallResidueCleaner` | 读注册表 Uninstall 键比对 Program Files，是"跨位置推理"而非固定路径 |

两者继续实现 `ICleaner` 接口，与规则实例共存于 `DiskCleanerService.Cleaners`。
其 `ImpactInfo` 由代码提供（无法从规则数据获得）。

---

## 6. 影响元数据与确认流程（G2 人性化提醒）

### 6.1 ImpactInfo 模型

```csharp
public sealed class ImpactInfo
{
    public string After { get; init; }                  // 删除后会发生什么（一句话）
    public List<string> Warnings { get; init; }         // 警告列表（逐条展示）
    public bool Irreversible { get; init; }             // 是否不可恢复（回收站类=true）
    public bool AffectsRunningApps { get; init; }       // 是否受运行中进程影响（如浏览器）
}
```

`RiskLevel` 继续保留（驱动默认勾选与色彩），但**确认强度不再只看风险色点**。

### 6.2 确认强度分级

| 级别 | 默认勾选 | 确认强度 |
|---|---|---|
| Safe 🟢 | 勾选 | 普通确认（汇总页一屏） |
| Caution 🟡 | 勾选 | 确认页展开显示影响说明 + 预计删除项预览 |
| Dangerous 🔴 | **不勾选** | **单独二次确认**（默认不勾选 + 独立"我已知晓风险，仍要清理"按钮） |

### 6.3 清理确认页（CleanConfirmViewModel，替代现有"点了就删"）

点击"清理选中项"后先进入确认页，展示：

1. **总释放量 + 按风险分组的统计**（复用 `CleanerRow` 数据）；
2. **逐类展开的"将删除"预览**：`CleanerBase.Items` 已在内存，直接展示 Top N 大文件路径
   + "另有 X 项"，让用户对"清的是什么"有实感；超过阈值时给出总量提示；
3. **逐类影响说明**：`ImpactInfo.After` + `Warnings` 逐条渲染；
4. **运行中进程提示**：扫描阶段对目标目录抽样探测锁定文件（见 6.4），
   命中 `AffectsRunningApps` 或检测到锁定时提示"检测到占用，建议先关闭相关应用"；
5. **不可恢复标记**：`Irreversible=true` 的类目以醒目标识（如回收站：永久删除）。

### 6.4 锁定文件检测

- **实现方式**：扫描阶段对目标目录**抽样探测**（打开文件句柄测试独占访问），
  不枚举进程名（避免依赖 Process 枚举的性能与权限问题）。
- **输出**：探测结果作为确认页提示（"部分文件可能被占用"）+ 清理报告中的失败原因归类。
- **不阻断**：仅提示，不阻止清理；被锁文件由现有 `FileDeleter` 逻辑跳过并计入失败。

### 6.5 清理报告页（CleaningReportViewModel）

清理完成后展示：

- 释放总量 / 处理成功数 / 失败数；
- **失败明细**：按"被占用 / 不存在 / 权限不足 / 其他"归类，展示路径；
- **重试按钮**：对失败项"重试"或"以管理员重试"（复用 `ElevationService` 提权重启）。

### 6.6 动态风险升级（可选，阶段 2 尾期）

规则声明静态风险，引擎可在扫描后**动态升级确认强度**，规则数据无需改动：
- Caution 规则匹配到 >10 GB 数据 → 自动升级为二次确认；
- 匹配到 1 小时内修改过的文件（可能正在被使用）→ 追加"近期修改"警告。

---

## 7. 目标目录结构

```
DiskAnalyzer/
├─ Services/Cleaning/
│  ├─ ICleaner.cs                      (不变)
│  ├─ CleanerBase.cs                   (不变)
│  ├─ DiskCleanerService.cs            (聚合规则实例 + 特殊实例，逻辑不变)
│  ├─ FileDeleter.cs                   (不变)
│  ├─ Rules/                           ★ 新增
│  │  ├─ CleanRule.cs                  (数据模型：CleanRule/LocationRule/Filter)
│  │  ├─ ImpactInfo.cs                 (影响元数据模型)
│  │  ├─ GlobMatcher.cs                (受限 glob 实现，纯逻辑)
│  │  ├─ RuleValidator.cs              (schema + 语义校验)
│  │  ├─ RuleLoader.cs                 (内置资源 + 用户目录 + 合并/覆盖语义)
│  │  └─ RuleBasedCleaner.cs           (规则 → CleanerBase 行为)
│  ├─ Cleaners/                        (精简为特殊清理器)
│  │  ├─ RecycleBinCleaner.cs          (保留)
│  │  └─ UninstallResidueCleaner.cs    (保留)
│  └─ Rules/Embedded/                  ★ 新增：内置规则资源
│     └─ *.json                        (7 条路径型规则)
├─ ViewModels/
│  ├─ CleanViewModel.cs                (改造：接入确认页/报告页流程)
│  ├─ CleanConfirmViewModel.cs         ★ 新增
│  └─ CleaningReportViewModel.cs       ★ 新增
├─ Views/
│  ├─ MainWindow.axaml                 (改造：清理 Tab 增加确认/报告视图)
│  └─ CleanConfirmView.axaml           ★ 新增
│  └─ CleaningReportView.axaml         ★ 新增
└─ tests/
   └─ DiskAnalyzer.Tests/              ★ 新增（.NET 单测工程）
      └─ Rules/GlobMatcherTests.cs
      └─ Rules/RuleValidatorTests.cs
      └─ Rules/RuleLoaderTests.cs
      └─ Cleaning/RuleBasedCleanerTests.cs
``'

---

## 8. 非目标（明确不做）

1. 不引入插件/热加载程序集（避免 ABI 兼容与任意代码执行安全面）；
2. 不做远程规则自动执行（阶段 4 仅做规则数据推送）；
3. 不改变删除策略（保持优先回收站）；
4. 不重构磁盘扫描与方块图模块（除非回归测试需要）；
5. 不引入第三方 glob 库（自写受限实现，控制依赖）。

---

## 9. 关键决策记录（ADR 摘要）

| # | 决策 | 理由 | 备选 |
|---|---|---|---|
| 1 | 路径型清理规则数据化，特殊清理器保留代码 | 位置变更频繁，数据更新成本远低于代码发版；P/Invoke/注册表逻辑无法用路径规则表达 | 全部代码实现（现状）；插件化 |
| 2 | 规则来源三层：内置 / 用户 / 远程(可选) | 内置保底 + 用户自助适配 + 远程免发版，逐层递进 | 仅内置 + 发版 |
| 3 | 受限 glob（`*` `?` `{A,B}`），递归用 Filter 表达 | 职责清晰、实现可控、可充分单测 | 完整 glob 库（`**`），复杂度高 |
| 4 | 确认强度 = 静态风险 × 动态扫描结果 | 风险分级与影响信息解耦，规则数据不改也能升级提醒 | 仅静态分级（现状） |
| 5 | 远程规则三重限制（白名单根 + 签名 + 风险不升级） | 规则即删除指令，安全是红线 | 无条件信任远程规则（不可接受） |
| 6 | 锁定检测用抽样探测而非进程枚举 | 避免 Process 枚举的性能与权限问题 | 进程名映射（脆弱、需维护） |
| 7 | 内置规则构建期校验（fail-closed），用户/远程加载期校验（fail-open 跳过） | 内置错误是开发缺陷应及早暴露；外部错误不应阻断整体可用 | 全部 fail-open / 全部 fail-closed |

---

## 10. 验收标准（架构级）

1. 现有 7 个路径型清理器全部由内置 JSON 规则等价提供（扫描结果与现有一致）；
2. 新增清理目标（软件/位置）无需改代码，用户规则或远程规则即可覆盖；
3. 清理前确认页展示"删什么、影响什么、是否可恢复"，Dangerous 级有独立二次确认；
4. 清理报告可归类失败原因并提供重试/提权重试；
5. 规则引擎全部单测通过，不依赖真实文件系统；
6. 远程规则未签名/签名错误/风险升级时被拒绝加载。
