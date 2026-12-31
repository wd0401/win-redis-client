# WinRedis · A Modern Redis Desktop Client

English | [简体中文](README.md)

A local-first Redis desktop client for Windows: a modern WPF interface, real Redis data, and safe defaults (`SCAN` only, local-first search, confirmations for destructive operations, DPAPI-encrypted passwords). The UI ships in Chinese and English (Chinese by default; switch in Settings and restart to apply).

![Data browser](docs/screenshots/ScreenShot_2026-12-31_095428_036.png)

## Quick actions

- Click a connection to open the data browser. Up to three idle connections are kept for 10 minutes by default. You can turn this off in Settings.
- While connected, press **Ctrl+F**, paste the full key, and press **Enter** in the browser. Esc returns to your previous results. Spaces and wildcards are literal in exact mode.
- By default, typing filters only loaded keys. Ctrl+Enter opens the literal name. Database-wide matching requires separate confirmation.
- With a key focused, Ctrl+C copies its name and Ctrl+Shift+C copies the original text String from Redis (up to 256 KiB). F2 renames, Delete asks for confirmation, and Ctrl+Shift+N creates a key.
- Ctrl+D toggles a favorite key or folder prefix. Ctrl+K finds favorites. Favorites are stored in local settings separately from history. Prefixes filter loaded keys only.
- Toggle Compact in the toolbar. Double-click the divider to expand details and click Show keys to restore the list. Width and density persist across restarts.

## Features

- **Connections**: create / edit / test / connect / disconnect / delete; collapsible group tree with drag-and-drop, right-click quick move and preset groups; warning colors; environment tags; sanitized config copy
- **Data browser**: DB switcher with key-count preview, batched SCAN loading, fuzzy / exact / database search (with performance confirmation), type and TTL filters, folder tree view with persisted expansion state
- **Editors for six types**: String (UTF-8/GBK decoding, wrap / horizontal scroll for long values, JSON formatting), Hash, List, Set, ZSet, Stream (paging and element-level writes)
- **Monitoring**: memory, ops/sec, clients, hit rate, top-10 command stats, SlowLog sampling
- **Command console**: L0–L3 risk levels, production and destructive confirmations, read-only enforcement, command history
- **Key compare**: diff String / Hash / List / Set / ZSet across two read-only sessions, exportable
- **BigKey analysis**: SCAN + MEMORY USAGE driven detection with CSV export and side preview
- **Global search (Ctrl+K)**: pages, recent keys and command history
- **Appearance**: 8 themes (Light / Dark / System / Salt / Sugar / Forest / Flower / Wind), global font scaling, Chinese / English UI
- **Close behavior**: choose to minimize to the system tray (keeps running, restore from the tray icon) or quit, with a remember option and a setting
- **Local data**: `connections.json`, `settings.json`, `history.json` under `%AppData%\WinRedis`; nothing is uploaded

## Safety

- Passwords are encrypted with Windows DPAPI; copied / exported connection configs never include passwords or SSH credentials
- Production, Custom and manual-load connections skip browsing scans on connect and DB changes. Open a key by name or load one page. Manual pages process up to 20 names and protected connections fetch type and TTL first.
- Database search runs only after submission and confirmation, one scan page at a time. BigKey checks 100 keys by default in batches of five. It stops after 1,000 keys, 100 pages or 60 seconds, whichever comes first. F5 only refreshes local analysis results.
- The console reviews arguments, environment and workload. Protected connections reject unbounded reads, synchronous deletes and unaudited scripts. For blocked commands, choose a one-page scan or a capped preview where available. Shared connections reject blocking waits. Read-only profiles reject writes.
- Browser deletes require `UNLINK`. Protected connections disallow replacement on create and deleting a list item by index. Close, Escape and default Enter do not authorize a high-risk operation.
- New connections default to Development. Select Production for a live server and use a least-privilege account. This is a test preview. See [results and limitations](docs/WinRedis-1.1-preview2.md).

## Build & Run

Requirements: Windows 10/11 and the .NET 10 SDK.

```powershell
dotnet build WinRedisClient.slnx -c Release
# Only set this to an isolated local test instance. Integration tests skip if unset.
# $env:WINREDIS_TEST_PORT = '16379'
dotnet test WinRedisClient.slnx -c Release
dotnet run --project src/WinRedisClient.App/WinRedisClient.App.csproj
```

### Publish a single-file exe

```powershell
dotnet publish src/WinRedisClient.App/WinRedisClient.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:EnableCompressionInSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish/win-x64
```

Output: `publish/win-x64/WinRedisClient.exe` (~70 MB, self-contained).

### Build an installer

See [docs/安装包制作.md](docs/安装包制作.md) (Inno Setup script: `tools/installer/WinRedis.iss`).

## Repository layout

```
src/
  WinRedisClient.App            WPF UI (views, dialogs, themes, icons)
  WinRedisClient.Presentation   View models and presentation logic (WPF-free)
  WinRedisClient.Core           Models, abstractions, services (localization, TTL, diff)
  WinRedisClient.Redis          StackExchange.Redis implementation
  WinRedisClient.Transport      SSH tunnels (SSH.NET)
  WinRedisClient.Infrastructure JSON persistence with DPAPI encryption
tests/                          unit, integration, performance and Redis tests
docs/                           delivery checklist and screenshots
tools/                          brand assets, localization and installer scripts
```

## Localization

UI text is resolved through `Loc.T("中文原文")` in code and `{loc:Tr '中文原文'}` in XAML. English translations live in `src/WinRedisClient.Core/Localization/en.json`, keyed by the Chinese source text; missing entries fall back to Chinese. Switch language under Settings → Appearance → Language; restart to apply.

## License

[MIT License](LICENSE).

Third-party: [StackExchange.Redis](https://github.com/StackExchange/StackExchange.Redis) (MIT), [SSH.NET](https://github.com/sshnet/SSH.NET) (MIT), [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) (MIT), [Microsoft.Extensions.Logging](https://github.com/dotnet/runtime) (MIT).

## Disclaimer

WinRedis runs commands against real Redis instances. Verify that confirmations and read-only settings match your safety requirements before using it against production; any data change caused by misuse is the operator's responsibility.
