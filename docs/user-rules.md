# 用户规则手册（自定义清理规则）

> 适用于 DiskAnalyzer v2（规则引擎版）。软件缓存位置经常变化时，无需等待发版，
> 用户自己新增/修改一条 JSON 规则即可适配。

---

## 1. 规则目录

| 项 | 值 |
|---|---|
| 位置 | `%APPDATA%\DiskAnalyzer\rules\`（例如 `C:\Users\你\AppData\Roaming\DiskAnalyzer\rules`） |
| 文件 | 任意 `*.json`（每文件一条规则） |
| 生效时机 | **应用重启后**（启动时加载） |
| 打开方式 | 清理 Tab →「规则目录」按钮 |

> 规则目录不存在时会在点击按钮时自动创建。

## 2. 加载与覆盖语义

1. 先加载**内置规则**（随应用发布，`Rules/Embedded/*.json`）；
2. 再加载**用户规则**；**同 `id` 的用户规则覆盖内置规则**；
3. 单条规则解析/校验失败仅跳过该条并在清理页顶部横幅提示，不影响其他规则；
4. 内置规则不能删除，只能通过同 id 用户规则覆盖。

## 3. JSON 格式

```json
{
  "id": "browser.chromium.cache.brave",
  "name": "Brave 浏览器缓存",
  "description": "Brave（Chromium）的磁盘缓存。",
  "risk": "caution",                    // safe | caution | dangerous
  "requiresElevation": false,
  "allowPermanentFallback": false,      // 可选：回收站失败时是否允许永久删除（默认按风险：safe=true，其余=false）
  "impact": {
    "after": "删除后首次访问略慢；书签、密码、历史记录不受影响。",
    "warnings": ["建议先关闭 Brave。"],
    "irreversible": false,
    "affectsRunningApps": true
  },
  "locations": [
    {
      "root": "%LOCALAPPDATA%",                     // 环境变量占位符（用户规则也允许绝对路径，如 "D:\\Games\\Cache"）
      "match": "BraveSoftware/Brave-Browser/User Data/{Default,Profile*}/Cache",
      "deleteRootItself": false,                    // true=整目录删除；false=仅清理其中匹配文件/空目录
      "filter": null                                // 可选，见下节
    }
  ]
}
```

### 字段说明

| 字段 | 必填 | 说明 |
|---|---|---|
| `id` | ✅ | 稳定唯一标识（字母数字及 `._-`，1-64 位，不能以符号开头）；同 id 覆盖内置 |
| `name` / `description` | ✅ | 显示名与说明 |
| `risk` | 否 | 默认 `safe`；`dangerous` 类目默认不勾选且需二次确认 |
| `requiresElevation` | 否 | 是否需要管理员权限 |
| `locations` | ✅ | 至少一条；每条 = root + match（+ filter + deleteRootItself） |

### 受限 glob 语法（match 字段）

| 语法 | 含义 | 示例 |
|---|---|---|
| `*` | 单层内任意字符 | `Profile*` 匹配 `Profile 1`、`Profile 2` |
| `?` | 单层内单个字符 | `cache?` 匹配 `cache2` |
| `{A,B}` | 分组（可嵌套） | `{Default,Profile*}` |
| 空串 / `.` | 表示 root 自身（在其内递归筛选） | `match: ""` |

- 路径分隔符用 `/`（Windows 下 `\` 亦可）；
- **不支持 `**` 递归通配**——递归筛选用 `filter` 表达；
- 大小写不敏感。

### filter 选项（可选，全部满足才匹配）

| 字段 | 说明 |
|---|---|
| `extensions` | 扩展名数组（带点），如 `[".log"]` |
| `namePrefixes` | 文件名前缀数组，如 `["thumbcache_", "iconcache_"]` |
| `namePatterns` | 文件名 glob 数组，如 `["*.tmp"]` |
| `minAgeDays` | 只匹配早于 N 天前修改的文件 |
| `minSizeBytes` | 只匹配不小于该字节数的文件 |
| `onlyEmptyDirectories` | true=只收集空目录 |

## 4. 示例

### 例 1：新增一款 Chromium 浏览器（Brave）

```json
{
  "id": "browser.chromium.cache.brave",
  "name": "Brave 浏览器缓存",
  "description": "Brave 的磁盘缓存（不含 Cookie、历史记录、密码）。",
  "risk": "caution",
  "impact": {
    "after": "删除后首次访问略慢；书签、密码、历史记录不受影响。",
    "warnings": ["建议先关闭 Brave。"],
    "irreversible": false,
    "affectsRunningApps": true
  },
  "locations": [
    { "root": "%LOCALAPPDATA%", "match": "BraveSoftware/Brave-Browser/User Data/{Default,Profile*}/{Cache,Code Cache,GPUCache}" }
  ]
}
```

### 例 2：软件换了缓存位置（覆盖内置规则）

假设某软件把缓存移到 `D:\Data\AppCache`：

```json
{
  "id": "system.temp",                     // 覆盖内置"系统临时文件"
  "name": "系统临时文件（自定义位置）",
  "description": "覆盖内置规则：只清理 D:\Data\AppCache。",
  "risk": "safe",
  "locations": [
    { "root": "D:\\Data\\AppCache", "match": "" }
  ]
}
```

### 例 3：只清理大缓存文件

```json
{
  "id": "app.bigcache",
  "name": "大缓存文件",
  "description": "清理应用缓存中大于 10MB 的文件。",
  "risk": "caution",
  "locations": [
    { "root": "%LOCALAPPDATA%", "match": "MyApp/cache", "filter": { "minSizeBytes": 10485760 } }
  ]
}
```

## 5. 安全注意事项

1. **规则即删除指令**：请仔细核对 `root`/`match`，避免误删；
2. 默认删除走**回收站**（可撤销）；`risk: caution/dangerous` 且未显式设置 `allowPermanentFallback` 时，
   回收站失败**不会**永久删除；
3. `risk: dangerous` 类目默认不勾选，且清理前需勾选"我已知晓风险"二次确认；
4. 用户规则允许任意绝对路径（你自己的机器），远程规则（未来功能）将受白名单与签名限制；
5. 写完后重启应用查看清理页顶部是否有"加载失败"横幅。

## 5.5 远程规则集（`*.signed.json`）

可信发布方签名的规则集文件，放到规则目录后重启生效：

- 文件名以 `.signed.json` 结尾，格式：`{"rulesetVersion": 1, "signature": "base64...", "rules": [...]}`；
- 应用内置公钥验签（RSA-2048/SHA256/PKCS#1），**验签失败（篡改/错误签名/未签名）整个文件被拒绝加载**；
- 远程规则限制：根仅限白名单环境变量；**风险等级不得高于内置同名规则**；
- 优先级：用户普通规则 > 远程规则 > 内置规则。

> 当前为离线文件导入模式（无网络拉取渠道）。发布方使用与内置公钥配对的私钥对 `version + rules` 的规范化 JSON 签名；
> 私钥不应分发。生成工具可参考测试工程 `RemoteRulesetTests` 中的签名辅助。

## 6. 常见问题

- **规则没生效？** 检查 id 是否与内置冲突（冲突=覆盖，属预期）；确认 JSON 无语法错误（横幅提示）；重启应用。
- **如何临时停用一条规则？** 把文件扩展名改为 `.json.disabled` 或移出目录。
- **内置规则长什么样？** 参考应用内 `Rules/Embedded/`（随构建嵌入，不可直接编辑）。
