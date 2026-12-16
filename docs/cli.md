# 命令行（CLI）使用指南

> DiskAnalyzer 同时提供 GUI、MCP Server 和 CLI 三种入口。
> CLI 面向 **shell / 脚本 / CI / 有 shell 的 AI agent**；MCP 面向没有 shell 的 AI 客户端。
> 两者共用 `Services/DiskOperations.cs` 层，行为与安全策略一致。

---

## 1. 快速上手

```powershell
# 分析目录占用（文本）
DiskAnalyzer.exe --scan D:\

# 分析目录占用（JSON，便于脚本/agent 解析）
DiskAnalyzer.exe --scan D:\ --json --top 20 | Out-String

# 查看清理规则库（含风险与实测可信度）
DiskAnalyzer.exe --list-rules --json

# 扫描垃圾（只读，不删除）
DiskAnalyzer.exe --scan-garbage --json

# 清理指定规则（先预览；确认后才真正删除）
DiskAnalyzer.exe --clean user.temp
DiskAnalyzer.exe --clean user.temp --confirm --json
```

> **WinExe 控制台说明**：本程序是 GUI 子系统程序。在 PowerShell 中请使用管道（`| Out-String`）或重定向，
> 这样会等待命令结束并捕获输出；直接调用可能不等待输出。在 CMD 中可用 `start /wait` 或先重定向到文件。

## 2. 命令参考

### --scan <path> [--top N] [--json] [--engine auto|mft|directory]

分析指定目录的空间占用（只读）。返回总大小、文件数、文件夹数、占用最大的 N 个子目录（默认 10，最大 100）。

```json
{
  "path": "D:\\",
  "totalBytes": 123456789,
  "totalText": "117.74 MB",
  "fileCount": 5000,
  "directoryCount": 300,
  "engine": "directory",
  "directories": [
    { "path": "D:\\big", "sizeBytes": 90000000, "sizeText": "85.83 MB", "percent": 72.9 }
  ]
}
```

> `engine` 取值：`directory`（并行目录枚举，默认）或 `mft`（管理员身份 + NTFS 磁盘根目录时直接读取 MFT 快速扫描）。
> 文本输出对应一行「引擎：目录枚举 / MFT 快速扫描」。详见 [性能优化记录](performance.md)。
>
> `--engine`：`auto`（默认，磁盘根目录用 MFT、子目录用并行枚举）、`mft`（对任意本地目录强制读取整卷 MFT 并提取目标子树，需管理员 + NTFS，失败自动回退目录枚举）、`directory`（始终并行目录枚举）。子目录强制 MFT 对大目录更快（如 `C:\Users`、`C:\Windows`），普通子目录请用 `auto`。

### --list-rules [--category <cat>] [--json] [--rules-dir <dir>]

列出清理规则库。每条规则包含风险等级、可信度徽标（✅ 已实测 / ⚠️ 未实测）、影响说明、来源。

- `category`：`system` / `browser` / `dev` / `chat` / `media` / `office` / `game` / `other`
- `--rules-dir`：指定自定义规则目录（默认 `%APPDATA%\\DiskAnalyzer\\rules`）

### --scan-garbage [--rules <ids>] [--json] [--rules-dir <dir>]

扫描可清理项并报告可释放空间（只读，不删除）。`--rules` 为逗号分隔的规则 id（如 `user.temp,browser.cache`）；留空扫描全部。

```json
{
  "totalBytes": 157240000,
  "totalText": "149.96 MB",
  "entries": [
    {
      "id": "user.temp",
      "name": "用户临时文件",
      "risk": "安全",
      "trustBadge": "✅ 已实测",
      "reclaimableBytes": 157240000,
      "reclaimableText": "149.96 MB",
      "itemCount": 294,
      "topItems": [
        { "path": "C:\\...\\a.tmp", "sizeBytes": 12000000, "sizeText": "11.44 MB", "isDirectory": false }
      ]
    }
  ]
}
```

### --clean <ids> [--confirm] [--json] [--rules-dir <dir>]

清理指定规则。**必须指定规则 id**（逗号分隔）；**未传 `--confirm` 时只输出预览，不删除任何文件，退出码 3**。

- 传 `--confirm` 才真正执行删除
- 删除优先进入回收站（可撤销）；无法回收时由 Windows 弹窗确认（用户同意才会永久删除，取消即不删）；其余失败项跳过并写入报告，清理器不自动永久删除
- 可用 `--rules <ids>` 替代位置参数

```json
// 未确认（退出码 3）
{
  "executed": false,
  "confirmationRequired": true,
  "totalBytes": 402,
  "entries": [ { "id": "test.cli", "name": "CLI 测试规则", "reclaimableBytes": 402 } ],
  "message": "未执行任何删除；确认后请追加 --confirm。"
}

// 已确认（退出码 0）
{
  "executed": true,
  "bytesFreed": 402,
  "freedText": "402 B",
  "itemsProcessed": 2,
  "itemsFailed": 0,
  "failedPaths": [],
  "errors": []
}
```

### --help / --version / --mcp

- `--help`：显示用法（退出码 0）
- `--version`：显示版本
- `--mcp`：以 MCP（stdio）服务器模式启动，配置见 `docs/mcp-integration.md`

## 3. 退出码

| 退出码 | 含义 |
|---|---|
| `0` | 成功 |
| `1` | 参数错误 / 路径不存在 / 没有匹配规则 等错误 |
| `3` | `--clean` 需要 `--confirm` 确认；**未删除任何文件** |

退出码 3 方便脚本/agent 识别「先预览、再确认」的两段式流程：

```powershell
DiskAnalyzer.exe --clean user.temp --json
if ($LASTEXITCODE -eq 3) {
    # 向用户确认后
    DiskAnalyzer.exe --clean user.temp --confirm --json
}
```

## 4. 与 AI agent 配合

有 shell 能力的 agent（如各类编码 agent、自动化脚本）可以直接调用：

1. `DiskAnalyzer.exe --scan <path> --json` → 获取结构化占用数据
2. `DiskAnalyzer.exe --list-rules --json` → 了解可用清理规则与可信度
3. `DiskAnalyzer.exe --scan-garbage --json` → 预览可释放空间
4. `DiskAnalyzer.exe --clean <ids> --confirm --json` → 在用户确认后执行

与 MCP 相比：CLI 不需要协议握手、适合可组合/可管道/可脚本化的场景；MCP 适合没有 shell 的 AI 客户端。

## 5. 自定义规则目录（--rules-dir）

`--rules-dir <dir>` 可覆盖默认的用户规则目录（`%APPDATA%\\DiskAnalyzer\\rules`），
适合自动化测试或隔离的规则集：

```powershell
DiskAnalyzer.exe --list-rules --category browser --rules-dir D:\my-rules --json
DiskAnalyzer.exe --scan-garbage --rules my.rule --rules-dir D:\my-rules
DiskAnalyzer.exe --clean my.rule --rules-dir D:\my-rules --confirm
```

## 6. 架构说明

```
GUI (Avalonia)        MCP (stdio)        CLI (--scan/--clean...)
       |                    |                      |
       |          Mcp/DiskTools.cs        Cli/CliCommands.cs
       |                    \           /
       |                     DiskOperations.cs  (共用：扫描/规则/清理/确认)
       |                           |
       +-------------- DiskScanner / DiskCleanerService / Rules
```

- 共用层：`Services/DiskOperations.cs`（MCP 与 CLI 都调用，避免行为分叉）
- 入口分流：`Program.Main` 先判断 `--mcp`，再判断 CLI 参数，否则启动 GUI
- CLI 输出全部为 UTF-8；`--json` 输出为结构化 JSON（无其他日志混入 stdout）
- 日志/错误输出到 stderr，不污染 `--json` 的 stdout
