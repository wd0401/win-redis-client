# WinRedis · 现代化 Redis 桌面客户端

[English](README.en.md) | 简体中文

本地优先的 Windows Redis 桌面客户端：现代化 WPF 界面、真实 Redis 数据、默认安全（默认 `SCAN`、默认本地搜索、高危操作二次确认、密码 DPAPI 加密）。支持中文 / English 界面（默认中文，可在设置中切换并重启生效）。

![数据浏览](<img width="2560" height="1392" alt="image" src="https://github.com/user-attachments/assets/3f1ab352-3fee-4417-ba79-20c55bc44412" />
)

## 常用操作

- 单击连接切换到数据浏览。默认最多保留 3 条后台连接，闲置 10 分钟后释放。可在「设置 → 浏览与连接」关闭保活。
- 已连接后，在数据浏览页按 **Ctrl+F → 粘贴完整 Key → Enter** 直接打开当前 DB 中的 Key。Esc 返回原列表。全匹配保留首尾空格，`*` 和 `?` 按字面查找。
- 在默认搜索框输入片段只过滤已加载数据。按 Ctrl+Enter 可直接查询完整名称。数据库模糊搜索需单独确认。
- 列表或树叶获得焦点时，Ctrl+C 复制名称，Ctrl+Shift+C 复制 Redis 中完整的文本 String（最多 256 KiB），F2 重命名，Delete 请求删除。Ctrl+Shift+N 新建 Key。
- Ctrl+D 收藏当前 Key 或目录前缀，Ctrl+K 搜索收藏。收藏只保存在本机设置中，清理历史不影响收藏。前缀只筛选本地已加载项。
- 顶栏可切换紧凑布局。双击分隔线放大详情，点“显示列表”还原。宽度和显示密度会在下次启动时恢复。

## 功能

- **连接管理**：新建 / 编辑 / 测试 / 连接 / 断开 / 删除；分组目录（折叠展开、拖拽移动、右键快速移动、预置分组）、警告色标记、环境标签、复制脱敏配置
- **数据浏览**：DB 切换（下拉预览各库 Key 数量）、SCAN 分批加载、本地模糊 / 全匹配 / 数据库模糊（性能二次确认）、类型与 TTL 筛选、目录树视图（记住展开状态）
- **六种类型编辑器**：String（UTF-8/GBK 自动解码、超长换行/横向滚动条、JSON 格式化）、Hash、List、Set、ZSet、Stream（分页浏览与元素级写入）
- **监控**：内存、QPS、连接数、命中率、命令统计 TOP 10、SlowLog 采样
- **命令终端**：L0–L3 风险分级、生产环境与高危命令二次确认、只读连接拦截、命令历史
- **Key 对比**：两个只读会话对比 String / Hash / List / Set / ZSet 差异并导出
- **BigKey 分析**：SCAN + MEMORY USAGE 识别大 Key，支持 CSV 导出与右侧预览
- **全局搜索（Ctrl+K）**：页面跳转、最近访问与命令历史
- **外观**：8 套主题（浅色 / 深色 / 跟随系统 / 海盐 / 奶糖 / 森林 / 繁花 / 微风）、全局字体大小、中英文界面
- **关闭行为**：关闭主窗口时可选择最小化到系统托盘（后台继续运行，托盘图标恢复）或直接退出，可记住选择并在设置中修改
- **本地数据**：连接 `connections.json`、设置 `settings.json`、历史 `history.json`，全部保存在 `%AppData%\WinRedis`，不上传任何外部服务

## 安全设计

- 密码经 Windows DPAPI 加密落盘；复制 / 导出连接配置默认不含任何密码或 SSH 凭据
- 生产和自定义环境、已关闭自动加载的连接，连接和切库时不自动扫描。直接精确打开或点“加载首批”。手动读取每次最多处理 20 个名称，生产和自定义连接列表先取类型与 TTL。
- 数据库模糊搜索需输入条件后按 Enter，确认后只执行单页 SCAN。更改条件不联网。BigKey 默认分析 100 个 Key，每批 5 个，单次最多 1,000 个、100 页、60 秒，任一上限触发即停止。F5 只刷新本地分析结果。
- 终端按命令、参数和环境评估风险。受保护连接禁止无界读取、同步删除及未审查脚本。拦截 `KEYS *` 时可改为单页扫描，拦截 `GET`、`HGETALL` 等操作时可打开限量预览。等待命令禁止使用共享连接。只读配置仍禁止写入。
- 浏览器删除使用 `UNLINK`，不可用时停止。受保护连接禁止覆盖创建和按索引删除 List 成员。敏感操作的取消、关闭和默认回车均不会执行。
- 保护依赖正确的环境标签。新建连接默认是开发环境，连接线上实例前请明确选择生产环境，并使用仅具必需权限的账号。当前为测试预览，详见[本轮测试及限制](docs/WinRedis-1.1-preview2.md)。

## 开发与构建

环境：Windows 10/11、.NET SDK 10。

```powershell
# 构建
dotnet build WinRedisClient.slnx -c Release

# 仅在已启动独立测试 Redis 后设置其本机端口。未设置时跳过集成测试。
# $env:WINREDIS_TEST_PORT = '16379'
dotnet test WinRedisClient.slnx -c Release

# 本地运行
dotnet run --project src/WinRedisClient.App/WinRedisClient.App.csproj
```

### 发布单文件 exe

```powershell
dotnet publish src/WinRedisClient.App/WinRedisClient.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:EnableCompressionInSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish/win-x64
```

输出：`publish/win-x64/WinRedisClient.exe`（约 70 MB，包含 .NET 运行时，无需安装）。

### 制作安装包

见 [docs/安装包制作.md](docs/安装包制作.md)（Inno Setup 脚本位于 `tools/installer/WinRedis.iss`）。

## 项目结构

```
src/
  WinRedisClient.App            WPF 界面（视图、对话框、主题、图标）
  WinRedisClient.Presentation   视图模型与展示逻辑（无 WPF 依赖）
  WinRedisClient.Core           模型、抽象与服务（本地化、TTL、Diff 等）
  WinRedisClient.Redis          StackExchange.Redis 实现
  WinRedisClient.Transport      SSH 隧道（SSH.NET）
  WinRedisClient.Infrastructure JSON 持久化（DPAPI 加密）
tests/                          单元、集成、性能与 Redis 测试
docs/                           交付清单与运行截图
tools/                          品牌资源、本地化与安装包脚本
```

## 界面语言

界面文案通过 `Loc.T("中文原文")` / `{loc:Tr '中文原文'}` 获取，英文翻译位于 `src/WinRedisClient.Core/Localization/en.json`，以中文原文为键；缺失翻译自动回退中文。切换语言：设置 → 外观 → 界面语言，保存后重启生效。

## 许可

本项目采用 [MIT License](LICENSE)。

第三方组件：[StackExchange.Redis](https://github.com/StackExchange/StackExchange.Redis)（MIT）、[SSH.NET](https://github.com/sshnet/SSH.NET)（MIT）、[CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet)（MIT）、[Microsoft.Extensions.Logging](https://github.com/dotnet/runtime)（MIT）。

## 免责声明

WinRedis 直接对真实 Redis 实例执行命令。请务必在生产环境使用前确认二次确认与只读设置符合你的安全要求；因误操作造成的数据变更由操作者自行承担。
