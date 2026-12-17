# MCP Server 接入指南

> 把 DiskAnalyzer 的磁盘分析 / 垃圾清理能力，以 MCP（Model Context Protocol）暴露给 AI 客户端。
> AI 负责"理解与解释"，本工具负责"真实执行与安全兜底"。

---

## 1. 为什么这么做

AI 能读懂几百个文件名和大小，但拿不到你的本地磁盘数据；本工具能拿到，但不会解释。
MCP 让两者结合：

- **AI 侧**：用自然语言回答「C 盘为什么满了」「这些能删吗」，并转述风险
- **工具侧**：真实的扫描、规则判断、回收站删除、失败处理

关键设计：**AI 无法绕过安全策略**——删除必须显式确认，且永远走回收站。

## 2. 启动方式

```bash
DiskAnalyzer.exe --mcp
```

以 stdio 传输启动 MCP Server（无 UI）。不传 `--mcp` 则正常启动图形界面。

## 3. 客户端配置

### Claude Desktop

配置文件位置（Windows）：`%APPDATA%\Claude\claude_desktop_config.json`

```json
{
  "mcpServers": {
    "diskanalyzer": {
      "command": "C:\\Tools\\DiskAnalyzer\\bin\\Release\\net10.0-windows\\DiskAnalyzer.exe",
      "args": ["--mcp"]
    }
  }
}
```

### Cursor

`.cursor/mcp.json`（项目级）或全局配置：

```json
{
  "mcpServers": {
    "diskanalyzer": {
      "command": "C:\\Tools\\DiskAnalyzer\\bin\\Release\\net10.0-windows\\DiskAnalyzer.exe",
      "args": ["--mcp"]
    }
  }
}
```

> 改成你的实际 exe 路径。配置后重启客户端，工具列表里应出现 4 个工具。

## 4. 可用工具

| 工具 | 类型 | 作用 |
|---|---|---|
| `analyze_disk` | 只读 | 分析目录占用：总大小、文件数、占用最大的 N 个子目录 |
| `list_clean_rules` | 只读 | 列出清理规则库（含风险等级、可信度徽标、影响说明） |
| `scan_garbage` | 只读 | 扫描可清理项并报告可释放空间（**不删除**） |
| `clean_garbage` | **写** | 执行清理；**必须显式 `confirm=true`**，默认进回收站 |

### analyze_disk

```json
{ "path": "D:/", "topDirectories": 10 }
```

返回：总大小、文件数、文件夹数、占用最大的子目录排行（含占比）。

### list_clean_rules

```json
{ "category": "browser" }   // 可选：system/browser/dev/chat/media/office/game/other
```

返回每条规则的风险等级、**可信度（✅ 已实测 / ⚠️ 未实测）**、软件名、清理后影响。

### scan_garbage

```json
{ "ruleIds": "browser.cache,user.temp" }   // 留空扫描全部
```

返回可按类释放的空间，以及每类最大的几项文件路径。**不删除任何文件。**

### clean_garbage

```json
{ "ruleIds": "user.temp", "confirm": true }
```

- 不传 `confirm` 或传 `false` → 只返回预览与警告，不删除
- `confirm: true` → 执行清理，删除优先**进入回收站**（可撤销）；无法回收时由 Windows 弹窗让用户确认是否永久删除（取消即不删）；`confirm` 是调用方（通常是模型）的参数，不是终端用户的交互确认——不要把 `clean_garbage` 暴露给不可信的自动代理
- 其它回收失败项一律**跳过并写入报告**，清理器不自动永久删除

## 5. 安全设计

1. **两段式确认**：AI 必须先 `scan_garbage` 预览，再经用户同意后 `clean_garbage(confirm=true)`
2. **回收站优先**：所有删除优先 `SHFileOperation` 进回收站；无法回收时由 Windows 系统弹窗确认后才可能永久删除（不再有清理器层级的自动永久删除兜底）
3. **风险透明**：`list_clean_rules` 完整透出风险等级与影响说明，AI 无法"隐藏"危险性
4. **可信度可见**：AI 能看到哪些规则是实测验证过的，避免把未验证规则当权威
5. **日志不污染协议**：MCP 模式下清空所有日志提供者，stdout 只走 JSON-RPC

## 6. 它可以回答什么问题

接好之后，在 AI 客户端里可以直接问：

- 「帮我看看 C 盘为什么满了」→ `analyze_disk("C:/")`
- 「D 盘哪个文件夹最占地方」→ `analyze_disk("D:/", 20)`
- 「有哪些垃圾可以清理」→ `list_clean_rules()`
- 「浏览器缓存能清多少」→ `scan_garbage("browser.cache")`
- 「帮我把用户临时文件清了」→ 先 `scan_garbage` 给用户看，同意后 `clean_garbage(confirm=true)`

## 7. 限制与注意

- 当前为 **stdio 传输**，一个客户端一个进程；不支持并发多客户端共用实例
- 扫描大磁盘（整个 C 盘）可能需要数十秒，客户端需设置合理的超时
- 清理操作**不会**弹出应用内确认框（不可回收项目的 Windows 系统确认框除外）——`confirm` 由调用方/模型控制，**不是真人确认**；请只在受信任的本地 MCP 客户端中启用 `clean_garbage`，或改用 CLI 人工确认流程
- 规则库与 GUI 版共用同一份 `%APPDATA%\DiskAnalyzer\rules\` 用户规则目录
