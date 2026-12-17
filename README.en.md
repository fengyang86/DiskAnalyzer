# DiskAnalyzer

[简体中文](README.md) | English

A Windows disk-space analyzer and safe cleanup tool. Avalonia 12 / .NET 10 desktop application with a dual-engine analyzer (NTFS `$MFT` fast scan + parallel directory enumeration), squarified treemap, rule-based junk cleanup, CLI / MCP interfaces and a read-only AI diagnostic assistant.

![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D6)
![.NET](https://img.shields.io/badge/.NET-10-512BD4)
![Avalonia](https://img.shields.io/badge/Avalonia-12-8B5CF6)
![Tests](https://img.shields.io/badge/tests-251%20passing-2EA043)
![License](https://img.shields.io/badge/license-MIT-3DA639)

**Docs** (Chinese): [Architecture](docs/architecture.md) · [CLI](docs/cli.md) · [MCP](docs/mcp-integration.md) · [Performance & semantics](docs/performance.md) · [Localization](docs/localization.md) · [User rules](docs/user-rules.md) · [Audit log](docs/audit-2026-12.md) · [Roadmap](docs/roadmap.md)

## Project Status

- Version `1.0.0`; Windows 10/11 x64 desktop only; **MIT License**.
- Release / Debug builds: 0 warnings, 0 errors; `251` xUnit tests passing.
- No signed installer or GitHub Release binary yet — build from source (see "Build & Run").
- Android / HarmonyOS versions were evaluated and are **not scheduled**; rationale and archived assessment: [docs/roadmap.md](docs/roadmap.md).
- Known security boundaries: the MCP `clean_garbage` `confirm` flag is controlled by the calling model, not by an end user; API keys in AI settings are stored in plain text. See "Known Limitations".

## Core Capabilities

| Capability | Details |
|---|---|
| Space analysis | Dual engine: elevated scans of local NTFS drive roots read `$MFT` directly; everything else uses parallel directory enumeration. Any subdirectory can force MFT (reads the full volume MFT and extracts the target subtree). Table supports column sorting, name filter, breadcrumb drill-down and right-click "Move to Recycle Bin". |
| Treemap | Custom squarified treemap; colored by file category; click to drill down, hover for full path/size/share; live updates during scans. |
| Junk cleanup | 42 built-in rules + 2 system cleaners (Recycle Bin, uninstall leftovers). 11 rules added on 2026-12-17 cover popular Chinese desktop apps with paths verified on a real machine: WeChat, QQ, WeCom, WPS Office, Tencent Meeting, Yuque, Baidu Netdisk, Baidu Translate, Quark, Ximalaya, WeGame — together with the existing DingTalk, NetEase Cloud Music and WeChat plugin-cache rules, 13 domestic apps in total. Two-phase confirmation; secondary confirmation for Dangerous rules; Recycle Bin first, Windows' own confirmation when an item cannot be recycled; failures are skipped and reported with retry; automatic rescan after cleanup, linked to re-analysis of the current folder. |
| File lock probe | On the confirmation page a background thread probes up to 200 representative files with `DELETE` access, detecting write/shared locks that allow reading but deny deletion; returns `Locked` / `AccessDenied` / `NotFound` / `Free` as hints only and never blocks confirmation. |
| AI assistant | OpenAI-compatible endpoint (DeepSeek / OpenAI / Ollama, etc.; user-supplied endpoint and key). Only three read-only tools are registered: `analyze_disk`, `list_clean_rules`, `scan_garbage`; no cleanup or command-execution capability. |
| CLI / MCP | `--scan`, `--scan-garbage`, `--list-rules`, `--clean`, `--mcp`; `--json`, defined exit codes and `DISKANALYZER_LANG=en`. MCP exposes 4 tools over stdio. |
| Localization | Simplified Chinese / English switchable; source text is the key, translation fragments are embedded in the assembly with source-text fallback; adding a language requires no UI code changes. |
| Responsive & accessibility | Minimum 880×580 DIP; sidebar collapses to a 64 px icon rail below 1160 DIP; each page switches to a compact layout by width. Folder list is keyboard-operable with visible focus rings and `AutomationProperties.Name`. |

## Screenshots

All screenshots in this repository were captured in a sanitized environment (empty states, rule library, assistant, empty treemap; no real-disk scan results or local paths):

| Space Analysis (empty state, English) | Junk Cleanup (rule library, English) |
|---|---|
| <img src="docs/screenshots/30-analyze-en-1280x680.png" alt="Space Analysis empty state" width="100%"> | <img src="docs/screenshots/31-clean-en-1280x680.png" alt="Junk Cleanup" width="100%"> |
| **AI Diagnostic Assistant (English)** | **Treemap (empty state, English)** |
| <img src="docs/screenshots/32-assistant-en-1280x680.png" alt="AI Diagnostic Assistant" width="100%"> | <img src="docs/screenshots/33-treemap-en-1280x680.png" alt="Treemap" width="100%"> |
| **Space Analysis (empty state, Chinese UI)** | **Junk Cleanup (rule library, Chinese UI)** |
| <img src="docs/screenshots/20-analyze-zh-1280x680.png" alt="Space Analysis (Chinese)" width="100%"> | <img src="docs/screenshots/21-clean-zh-1280x680.png" alt="Junk Cleanup (Chinese)" width="100%"> |

Compact layout (960×580 DIP, icon rail + 2×2 stats / scrollable content): `34~37-*-en-960x580-compact.png`, `24~27-*-zh-960x580-compact.png` (see [docs/screenshots](docs/screenshots)).

## Architecture

```
┌─────────────────────────── UI layer (Avalonia 12) ────────────────────────┐
│ Views/*.axaml  ViewModels/*  Controls/TreemapControl.cs  Styles/*         │
└───────────────┬───────────────────────────────────────────┬───────────────┘
                │                                           │
        ┌───────▼────────┐                        ┌─────────▼─────────┐
        │ DiskOperations │◄────── CLI / MCP ──────►│ Cli/  Mcp/        │
        └─┬─────┬──────┬─┘                        └───────────────────┘
          │     │      │
 ┌────────▼─┐ ┌─▼────┐ ┌▼──────────────────┐   ┌──────────────────────┐
 │ DiskScanner │ │ Mft/*│ │ Cleaning/*        │   │ Ai/*                 │
 │ parallel dir │ │ NTFS │ │ FastTreeWalk,rules│   │ OpenAI-compatible    │
 │ enum (fallb.)│ │ $MFT │ │ FileDeleter/locks │   │ 3 read-only tools    │
 └──────────┘ └──────┘ └───────────────────┘   └──────────────────────┘
        Models/FileSystemNode · Localization/Loc · Services/ElevationService
```

### 1. MFT fast scan (`Services/Mft/`)

1. Open the volume with `CreateFileW(\\.\X:, GENERIC_READ, FILE_SHARE_READ|WRITE|DELETE, OPEN_EXISTING, FILE_FLAG_OVERLAPPED|FILE_FLAG_SEQUENTIAL_SCAN)`; query parameters with `FSCTL_GET_NTFS_VOLUME_DATA`.
2. Read the `$DATA` runlist of record 0 (`$MFT`); read the whole volume MFT sequentially in sector-aligned 4 MB buffers; parse chunks in parallel.
3. Validate the `FILE` signature and apply update-sequence fixups; process only in-use base records (base reference 0); skip NTFS metadata records 0–23.
4. Size comes from the unnamed `$DATA` attribute (resident: value length; non-resident: data size); skip reparse points; `$FILE_NAME` prefers Win32 / Win32&DOS, then POSIX, then DOS 8.3; parent record is the low 48 bits.
5. If a base record has no `$DATA` but has `$ATTRIBUTE_LIST`, read the attribute list (resident directly, non-resident via runlist) and resolve extension records to backfill sizes (`pagefile.sys`, `hiberfil.sys`, etc.).
6. Build the directory tree on a background thread using the active sort; keep Top-200 children per directory plus one “… and N more items” summary node.
7. Any subdirectory can be scanned through `MftTreeBuilder.TryBuild(..., relativeTargetPath)`: resolve path segments from record 5 (volume root) to the target record number, then aggregate only its descendants.
8. Any failure (non-NTFS, not elevated, volume handle error, incomplete data, empty root, etc.) falls back to directory enumeration with a reason — never a silently truncated result.

### 2. Parallel directory enumeration (`Services/DiskScanner.cs`)

- One `FileSystemEnumerable` pass retrieves name, length, timestamps and attributes; work-stealing queue (blocking wait, not busy-spin) walks in parallel; totals/counts are accumulated atomically.
- Only Top-200 file nodes are materialized per directory; `FileSystemNode.Children` is created lazily to keep large directories memory-efficient.
- Skips symlinks/reparse points like the MFT engine; cancellation flows through `CancellationToken`.

### 3. Cleanup engine (`Services/Cleaning/`)

- **Rules**: `RuleBasedCleaner` scans JSON rules (locations/origin/match/exclude, risk, impact, trust level); `%ENV%` placeholders and wildcards are expanded by `PathResolver` / `GlobMatcher`.
- **Traversal**: `FastTreeWalk` single-pass enumeration; filtered rules only collect matching files (no unrelated empty directories); rules that need empty-directory detection abandon the check on access errors; heavy rules are partitioned per subdirectory and run in parallel, multiple rules in parallel.
- **Deletion**: `FileDeleter` consistently uses `SHFileOperationW` + `FOF_ALLOWUNDO`; when recycling is impossible it relies on `FOF_WANTNUKEWARNING` for Windows' own confirmation; failures enter the report and can be retried.
- **File lock probe**: `FileLockDetector` opens files with `DELETE` access and `FILE_SHARE_READ|WRITE|DELETE`; Win32 32/33 → `Locked`, 5 → `AccessDenied`, 2/3 → `NotFound`; stratified sampling across cleaners (largest item per cleaner first, quotas by candidate count, evenly spaced, cap 200).
- **Safety pipeline**: read-only scan → selection → confirmation page (risk summary, Top-5 preview, lock hints, Dangerous secondary confirmation) → execute → report (failure groups / retry / elevated restart) → automatic rescan.
- **Built-in rule library**: 42 rules + 2 system cleaners in 8 categories (System, Browser, Developer Tools, Chat, Media, Office, Game, Other). 26 are `officialVerified` (paths verified on a real machine, with verification date/environment); 16 unverified rules are explicitly marked `unverified`. Domestic-app rules only match caches, logs (`minAgeDays=7`), crash reports and temp directories — never chat history/received files, `Local Storage`/`IndexedDB`/`Network`, WPS document backups (`office6/backup`, `kccsdkbak`), synced cloud/Netdisk files, or WeGame IndexedDB/Local Storage.

### 4. Read-only AI assistant (`Services/Ai/`)

- OpenAI-compatible `/chat/completions`; tool calling supported; the tool registry contains only `analyze_disk`, `list_clean_rules`, `scan_garbage`.
- The current path is treated as untrusted data in the system prompt: control characters/newlines stripped, capped at 240 chars; tool results have turn/round limits; tool output is explicitly declared as data, not instructions.
- English UI uses a dedicated English system prompt; settings are stored in `%APPDATA%\DiskAnalyzer\ai-settings.json` (API key plain text — see "Known Limitations").
- Local health check (`LocalHealthReport`) makes no network calls and does not use a model.

### 5. UI layer

- Avalonia 12.0.1, Fluent dark theme; design tokens in `Styles/Theme.axaml`, `Controls.axaml`, `Icons.axaml`.
- MVVM (CommunityToolkit.Mvvm): `MainWindowViewModel` (analysis/treemap/navigation/language/scan state), `CleanViewModel`, `CleanConfirmViewModel`, `CleaningReportViewModel`, `AssistantViewModel`.
- Folder list uses a `ListBox` with filtered `VisibleItems` while preserving column alignment; `TreemapControl` is drawn entirely in code.
- Responsive breakpoints: window <1160 DIP → icon rail; Analyze <900, Clean <940, Assistant <860, Treemap <900 → compact layout; dialogs are clamped to the screen working area.

## Build & Run

### Requirements

| Item | Requirement |
|---|---|
| OS | Windows 10 1809+ / Windows 11, x64 |
| SDK | .NET 10 SDK (`net10.0-windows`) |
| UI | Avalonia 12.0.1 (NuGet restore) |
| Privileges | Standard user is sufficient (parallel enumeration); administrator enables MFT acceleration and elevated cleanup items |
| File system | MFT: local NTFS volumes; FAT32/exFAT/network drives fall back to directory enumeration |

### Commands

```powershell
dotnet build DiskAnalyzer.csproj -c Release
.\bin\Release\net10.0-windows\DiskAnalyzer.exe
# or
dotnet run --project DiskAnalyzer.csproj -c Release
```

- Run elevated: right-click the exe → "Run as administrator", or use the in-app "Enable MFT acceleration (admin)" header action / "Restart as administrator" in the sidebar.
- When elevated with MFT enabled the header shows "MFT acceleration ready"; non-elevated runs normally with parallel directory enumeration.
- Force MFT for a subdirectory: select "Engine: MFT" in the engine dropdown next to the path bar, or use CLI `--engine mft`.

### Engine policy

| Engine | Behavior | When to use |
|---|---|---|
| Auto (default) | Drive roots: MFT (elevated + NTFS); subdirectories: parallel enumeration | Everyday use |
| MFT fast | Force a full-volume MFT read and extract the target subtree for any local folder | Large subdirectories; requires admin + NTFS, falls back on failure |
| Directory | Always parallel directory enumeration | Baseline comparisons, non-NTFS, MFT unavailable |

Reading the whole MFT is a fixed cost (on the reference machine ≈5s read+parse + 0.95s attribute lists + 2.6–2.9s tree build); small subdirectories are usually faster with enumeration (`%LOCALAPPDATA%` 2.88s vs MFT 8.61s), which is why Auto enables MFT only for drive roots. See [docs/performance.md](docs/performance.md) for measurements and the breakdown.

## Usage

### Pages and shortcuts

Pages: Space Analysis, Treemap, Junk Cleanup, AI Diagnosis (`Ctrl+1/2/3/4`).

| Shortcut | Action |
|---|---|
| `Ctrl+1/2/3/4` | Switch Space Analysis / Treemap / Junk Cleanup / AI Diagnosis |
| `F5` | Refresh current page: re-analyze on Analysis/Treemap; rescan junk on Cleanup (shows a notice while scanning) |
| `Ctrl+F` | Focus the folder filter box on the Analysis page |
| `Backspace` / `Alt+↑` | Go to parent folder (when focus is not in a text box) |
| `Enter` in path box | Start analysis |
| `↑/↓` in folder list | Move selection |
| `Enter` / `Space` | Open folder; `Enter` on a file opens it with the default program |
| `Delete` | Move selection to the Recycle Bin (confirmation flow) |
| `Apps` / `Shift+F10` | Open the context menu for the selected row |
| `Enter` in AI input | Send message |
| `Esc` | Close cleanup confirmation/report dialogs; cancel the delete confirmation dialog |

### Cleanup safety model

1. Scanning is read-only; only checked rules with cleanable findings enter the confirmation page.
2. The confirmation page lists total reclaimable space, Top-5 preview per group, post-cleanup impact, warnings and irreversible notices; Dangerous rules require ticking "I understand the risk".
3. Deletion first uses `SHFileOperationW(FOF_ALLOWUNDO)` to move items to the Recycle Bin; when an item cannot be recycled (over the Recycle Bin limit, Recycle Bin disabled, non-recyclable volume, etc.), Windows' own prompt is triggered via `FOF_WANTNUKEWARNING`; choosing "No" cancels.
4. Other failures (in use, access denied, path too long, etc.) are skipped and recorded in the cleanup report, which supports retrying failed items and restarting elevated. Cleaners never silently delete permanently.
5. Closing the report triggers an automatic rescan; the main window re-analyzes the current folder in coordination.
6. "Select all / Safe only / Deselect all" on the cleanup page apply only to rows visible under the current filter; checked items hidden by a filter are kept, and the stats card shows "N checked items hidden by filters".
7. Right-click "Move to Recycle Bin" on the Analysis page shares the same `FileDeleter` semantics; total size, file count and folder count roll back immediately after deletion.

### AI and privacy

- "Local health check" works without a model; once configured, chat content is sent to the endpoint you supply. This app has no backend server, no telemetry and no accounts.
- The API key is stored in **plain text** in `%APPDATA%\DiskAnalyzer\ai-settings.json`; any program able to read your user profile can read it. Use a dedicated low-quota key, and do not store a high-privilege key on shared machines.
- A remote endpoint using `http://` transmits in plain text; prefer HTTPS or a local endpoint (Ollama etc. can leave the key empty).
- The built-in assistant is read-only; write capability exists only in the separate MCP Server's `clean_garbage` tool, which requires explicit `confirm=true`.

## CLI

The CLI and GUI share `DiskOperations`; supports `--json`, text output and exit codes.

```powershell
DiskAnalyzer.exe --scan C:\ --top 12 --json
DiskAnalyzer.exe --scan C:\Windows --engine directory --json
DiskAnalyzer.exe --scan C:\Users --engine mft --json
DiskAnalyzer.exe --list-rules --json
DiskAnalyzer.exe --list-rules --category browser
DiskAnalyzer.exe --scan-garbage --json
DiskAnalyzer.exe --clean user.temp,user.old.logs --json            # preview only, exit code 3
DiskAnalyzer.exe --clean user.temp --confirm --json                # execute cleanup
DiskAnalyzer.exe --mcp
$env:DISKANALYZER_LANG = 'en'; DiskAnalyzer.exe --help
```

| Argument | Description |
|---|---|
| `--scan <path> [--top N] [--json] [--engine auto\|mft\|directory]` | Analyze disk usage (read-only). `--top` 1–100 (default 10); JSON includes `engine: "mft" \| "directory"` |
| `--scan-garbage [--rules <ids>] [--json] [--rules-dir <dir>]` | Scan for cleanable garbage; optionally restrict to rule ids |
| `--list-rules [--category <cat>] [--json] [--rules-dir <dir>]` | List rules (risk, trust, impact) |
| `--clean <ids> [--confirm] [--json] [--rules-dir <dir>]` | Clean the given rules; without `--confirm` it only previews and deletes nothing |
| `--rules-dir <dir>` | Custom rules directory (combines with list-rules / scan-garbage / clean) |
| `--help` / `--version` / `--mcp` | Help / version / MCP stdio server mode |

- **Exit codes**: `0` success; `1` error or invalid arguments; `3` confirmation required (`--confirm` missing; nothing was deleted).
- `--scan` returns an error and exit code 1 for missing paths or unknown arguments (e.g. a misspelled `--engin`); it never silently ignores them.
- Categories: `system` / `browser` / `dev` / `chat` / `media` / `office` / `game` / `other`.

See [docs/cli.md](docs/cli.md) for full fields and examples.

## MCP Server

`DiskAnalyzer.exe --mcp` starts the MCP server over stdio. Client configuration examples (Claude Desktop, Cursor) and protocol details: [docs/mcp-integration.md](docs/mcp-integration.md).

| Tool | Kind | Description |
|---|---|---|
| `analyze_disk` | read-only | Analyze a folder (top subdirectories, total size, file/folder counts) |
| `list_clean_rules` | read-only | List rules (risk, trust, post-cleanup impact) |
| `scan_garbage` | read-only | Scan for cleanable items and reclaimable space |
| `clean_garbage` | **write (delete)** | Requires explicit `confirm=true`; Recycle Bin first; failures skipped and reported |

> **Security note**: `clean_garbage`'s `confirm` is passed by the caller (usually the model), which is not the same as a human end-user confirmation. Enable only with trusted local MCP clients; do not expose `DiskAnalyzer --mcp` to untrusted agents. The built-in AI assistant page does not include this tool.

## Performance

Test machine: Windows 11, 20 logical cores, C: NTFS 952 GB (~852 GB used), C: MFT 2.97 GB / 2,903,296 records; Release build. Figures are measurements on this specific machine/state and indicate orders of magnitude only.

| Scenario | Before | Current | Improvement |
|---|---|---|---|
| `--scan C:\` non-elevated (parallel enumeration) | 222.2s | **15.0s** CLI / **12.5s** GUI | ≈15× |
| `--scan %LOCALAPPDATA%` non-elevated | 23.5s | **2.0s** | ≈12× |
| `--scan C:\` elevated (MFT fast scan) | 222.2s (old engine); elevated enumeration 28.8–41.2s | **≈9.5–10.2s** | ≈22× vs old engine |
| `C:\Windows` forced MFT subtree | elevated enumeration 15.59s | **9.14s** | ≈1.7× |
| `C:\Users` forced MFT subtree | elevated enumeration 17.34s | **9.41s** | ≈1.8× |
| `--scan-garbage` full junk scan | 9.7–16.6s (30s on a cold machine) | **2.2–2.3s** (idle) / 4.8s (loaded) | ≈4× |

### Accounting semantics

- **Hard links**: directory enumeration counts each directory entry; MFT counts each file record once.
- **ACL-protected directories** (e.g. `System Volume Information`): visible and counted by MFT; ordinary enumeration may be denied and skip them.
- **NTFS metadata** (records 0–23) is not counted as user files; both engines skip reparse points / symlinks.
- **Sizes are logical sizes** (`$DATA.dataSize` / `FileInfo.Length`), not physical allocated size after compression/sparse files.
- Consequently MFT totals differ legitimately from Explorer/directory enumeration; see [docs/performance.md](docs/performance.md).

## Localization

- Languages: `简体中文`, `English`. Switch at the bottom of the sidebar (dropdown on wide layouts; `中/EN` cycle button on the compact rail); saved to `%APPDATA%\DiskAnalyzer\settings.json`, with a restart notice and a "Restart now" action.
- Startup resolution order: `DISKANALYZER_LANG` environment variable → settings file → system UI language (Chinese → zh-CN, otherwise → en).
- Implementation: `Localization/Loc.cs` (`T` / `F` / `Context` keys), `TrExtension` (XAML `{loc:Tr 'source'}`), merges embedded `en.{shell,clean,assistant,rules,core}.json`; missing entries fall back to the source text and malformed fragments are ignored.
- Coverage: all UI text, cleanup/confirmation/report, rule content and trust badges, AI assistant (including English system prompt / tool descriptions / health report), CLI/MCP text, MFT fallback reasons.
- Not translated (kept in Chinese): code comments, docs, `[mft]` diagnostic logs, MCP `[Description]` attributes, protocol fields/tool names, machine-specific data (volume labels, user names, etc.).
- Adding a language: add an entry to `Loc.Languages` and add `Localization/<code>.*.json`; no XAML/C# changes required. See [docs/localization.md](docs/localization.md).

## Tests

```powershell
dotnet test tests\DiskAnalyzer.Tests\DiskAnalyzer.Tests.csproj -c Release
# 251 passed / 0 failed
```

Test scope (xUnit):

- **MFT**: synthetic record parsing (fixup, runlist, resident/non-resident `$DATA`, namespace priority, reparse/unused/extension, invalid attribute lengths, `$ATTRIBUTE_LIST`, tree build, subtree extraction, Top-200 cap and summary node, display sorting, empty-root fallback).
- **Scanner**: parallel enumeration totals/counts, Top-200, cancellation, MFT path gates/policy, `TryResolveLocalPath`, engine selection.
- **Cleanup**: rule filtering, empty-directory semantics, parallel partition equivalence, file lock probe (write lock/missing/async/sampling), Recycle Bin/permanent-deletion boundaries, cancellation/failure isolation/retry stats, report grouping, Dangerous confirmation; domestic rule metadata/trust, forbidden user-data directories, positive/negative pattern cases, WeGame synthetic scan (collects Cache, not IndexedDB).
- **AI**: read-only tool registry, prompt-injection defenses (path sanitization), tool round limits, errors/timeouts/cancellation, English system prompt, settings I/O, VM send/cancel/local health check.
- **Localization**: English fallback, language aliases, fragment loading, context keys, preference round-trip and corruption tolerance.
- **Shell interaction**: navigation, filtering, sorting, delete rollback, engine badge, visible collection sync.
- **CLI / MCP**: argument validation, exit codes, `--confirm` guard, JSON fields, rule listing.

`tests/` and `tools/qa_shots.ps1` are available for local regression; audit records (three review rounds + follow-up fixes + rule expansion) are in [docs/audit-2026-12.md](docs/audit-2026-12.md).

## Repository Layout

```
DiskAnalyzer/
├─ Program.cs                  Entry: Loc.Initialize → --mcp / CLI / GUI dispatch
├─ App.axaml(.cs)              Application and main window wiring
├─ Views/                      Main window, Analysis, Treemap, Cleanup, Assistant, confirm/report dialogs
├─ ViewModels/                 MainWindow / Clean / CleanConfirm / CleaningReport / Assistant / DriveCard
├─ Controls/TreemapControl.cs  Squarified treemap custom control
├─ Models/                     FileSystemNode and Cleaning models
├─ Services/
│  ├─ DiskScanner.cs           Parallel directory-enumeration engine
│  ├─ Mft/                     NTFS MFT volume reader, record/attribute parsing, tree builder
│  ├─ DiskOperations.cs        Shared analysis/cleanup service for GUI/CLI/MCP
│  ├─ Cleaning/                FastTreeWalk, rule engine, FileDeleter, FileLockDetector, Cleaners/, Rules/Embedded/
│  ├─ Ai/                      OpenAI-compatible client, read-only tool registry, settings, local health check
│  └─ ElevationService.cs      Elevation detection and elevated restart
├─ Cli/  Mcp/                  CLI argument parsing/output; MCP stdio server and tools
├─ Localization/               Loc, TrExtension, AppPreferences, en.*.json
├─ Styles/                     Theme / Controls / Icons
├─ Assets/                     App icons
├─ tests/DiskAnalyzer.Tests/   xUnit tests
├─ tools/                      qa_shots.ps1 (multi-size/multi-language screenshot matrix), capture.ps1, gen_logo.py
├─ docs/                       Architecture, CLI, MCP, performance, localization, user rules, audit, roadmap, screenshots
├─ LICENSE                     MIT
└─ DiskAnalyzer.csproj / DiskAnalyzer.slnx / app.manifest (longPathAware)
```

## Known Limitations

1. **MFT requires Windows + administrator + local NTFS volumes**; Auto enables it only for drive roots, subdirectories need explicit "MFT fast" / `--engine mft`; failure or non-NTFS falls back to directory enumeration automatically.
2. **Engine accounting differences**: hard-link deduplication, ACL directory visibility, logical sizes; MFT numbers may differ from enumeration/Explorer (see "Accounting semantics").
3. **No signed installer / auto-update**: build from source; unsigned exe may trigger SmartScreen; release engineering is on the roadmap.
4. **API key stored in plain text** (`%APPDATA%\DiskAnalyzer\ai-settings.json`); remote `http://` endpoints transmit in plain text — prefer HTTPS or a local model.
5. **MCP `clean_garbage` `confirm` is controlled by the model/caller**; use only with trusted local clients; removal or a two-step confirmation token is under consideration.
6. **Language switch requires restart** (no live hot-swap); MCP `[Description]`, diagnostic logs, code comments and docs stay in Chinese.
7. **Real high-DPI hardware switching not physically re-verified**: validated across 8 client-area sizes (`1904×1000, 1600×900, 1366×700, 1280×680, 1093×600, 960×580, 900×800, 1500×640`) × 4 pages × Chinese/English, with `ClampToWorkingArea` adapting to the working area. `1366×768@150%` yields an effective area of about `911×512` DIP, below the 580 DIP minimum height — not a recommended combination.
8. **Windows desktop only**: Android / HarmonyOS were evaluated and are not scheduled (weak demand; mobile sandbox/store limits prevent whole-volume MFT, arbitrary directory access and Recycle Bin cleanup). See [docs/roadmap.md](docs/roadmap.md) for the archived assessment and re-evaluation triggers.
9. **No real-disk scan screenshots in the repository**: to avoid exposing personal paths/folder names, public screenshots cover only empty states, rule library, assistant and empty treemap.
10. **Domestic-app rule scope**: 13 verified apps are built in (WeChat incl. new Weixin, QQ/QQNT, WeCom, DingTalk, WPS Office, Tencent Meeting, Yuque, Baidu Netdisk, Baidu Translate, Quark, Ximalaya, WeGame, NetEase Cloud Music). QQ Music, Kugou, Kuwo, Douyin, Bilibili, iQIYI, Youku, Xunlei, 360/QQ/Sogou browsers, Feishu, CapCut/Jianying etc. were **not added by guesswork** because they were not installed or no verifiable cache path was found on this machine; contributions verified in the corresponding environment are welcome.

## Roadmap (desktop-first)

- **P0**: release engineering (MSIX/Inno/portable, code signing, changelog, release channel); harden MCP `clean_garbage`.
- **P1**: duplicate-file finder (size + hash sampling confirmation); folder/disk snapshot diff (differences between two scans); USN incremental refresh (near-instant second scan after a full scan); lazy file nodes to reduce MFT tree memory; real high-DPI/multi-monitor re-verification; more languages and missing-translation fill-in.
- **P2**: rule ecosystem (signed remote ruleset distribution/rollback, more verified rules, rule editor); keep expanding verified rules for popular domestic apps (QQ Music, Kugou, Douyin, Bilibili, iQIYI, Youku, Xunlei, domestic browsers, Feishu, Jianying, etc.); narrow `user.old.logs` root or offer quick/deep modes; performance and stability regressions.

See [docs/roadmap.md](docs/roadmap.md).

## Documentation Index

| Document | Content |
|---|---|
| [docs/architecture.md](docs/architecture.md) | Architecture, data flow, deletion safety model, MFT/scanner design |
| [docs/performance.md](docs/performance.md) | Benchmarks, MFT parsing details, accounting semantics, diagnostic environment variables |
| [docs/cli.md](docs/cli.md) | CLI commands, arguments, JSON fields, exit codes, examples |
| [docs/mcp-integration.md](docs/mcp-integration.md) | MCP startup, client configuration, tools and security notes |
| [docs/user-rules.md](docs/user-rules.md) | User-defined cleanup rule JSON format and validation |
| [docs/localization.md](docs/localization.md) | Localization framework, language switching, adding a language, translation conventions |
| [docs/ui-redesign.md](docs/ui-redesign.md) | UI/interaction specifications and design records |
| [docs/ai-strategy.md](docs/ai-strategy.md) | AI read-only boundary, tool/prompt strategy, privacy |
| [docs/audit-2026-12.md](docs/audit-2026-12.md) | Three audit rounds, follow-up fixes, validation matrix, domestic rule expansion (§7) |
| [docs/roadmap.md](docs/roadmap.md) | Desktop-first roadmap + archived mobile assessment (not scheduled) |
| [docs/implementation-plan.md](docs/implementation-plan.md) | Phased implementation records (phases 1–14) |

## Contributing

- Issues / PRs welcome: for bugs please include Windows version, volume type (NTFS/exFAT/network/virtual), engine (Auto/MFT/Directory), reproduction steps and actual/expected behavior.
- When adding or modifying cleanup rules, confirm on a real machine that the target paths exist, understand the impact and recovery path; rules follow "better missing one than a wrong one", and unverified rules must carry `trust`/verification metadata.
- Before submitting, run `dotnet build -c Release` and `dotnet test -c Release`; for localization changes follow [docs/localization.md](docs/localization.md).

## License

[MIT](LICENSE) © 2026 fengyang86
