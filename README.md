# Codex Monitor

在 Windows 11 主任务栏右侧查看 Codex CLI 的剩余额度、重置倒计时、模型标识和最近 20 次请求的完成情况。网关与 WPF 面板在同一个程序中运行，使用内存保存历史。

![浅色与深色界面，使用模拟请求数据](docs/images/preview.png)

## 开始使用

面向 Windows x64、.NET 11 和使用 ChatGPT 登录的 Codex CLI。在本机验证的 CLI 版本为 0.178.0。发布包使用现有的 .NET Desktop Runtime 和 ASP.NET Core Runtime 11，不包含完整的 .NET 运行时。可通过 `dotnet --list-runtimes` 查看。

企业管理的设备如遇安全软件拦截，请将源码和发布包交给 IT 审核。获准使用后按以下步骤操作。

1. 把 `CodexMonitor.exe` 放到固定目录再打开。右键任务栏面板或通知区数字图标，选择“注册 PowerShell 环境”。默认不注册。
2. 新开一个 PowerShell 7 控制台窗口，照常输入 `codex`。网关不在运行时直接使用原版 CLI，不启动监控工具。就绪时还会做本机 HTTPS 鉴权检查，探测超时为 800 毫秒。失败时回到原版 CLI。管道输入直接交给原版 CLI。
3. 右键选择已勾选的“取消注册 PowerShell 环境”，只移除本工具追加的配置块。新开的终端恢复原命令。右键“退出”只结束本次监控，保留注册状态。移动程序或卸载前请先取消注册。

集成仅针对当前用户的 PowerShell 7 控制台 `$PROFILE.CurrentUserCurrentHost`。如果文档目录由 OneDrive 管理，配置文件可能会同步。注册不包含密钥。已有同名函数或别名时不覆盖它。已签名的文件、被手动编辑的集成块不会自动改写。请在菜单项切换后使用新终端，不要重复加载整个配置文件。

启动检查只确认本机网关可用。已交给 CLI 的命令不自动重试，避免重复执行。如果会话中途网关退出，使用 `codex.ps1` 从已安装的 npm 入口手动直连，或退出监控后重新启动会话。

### 可选的独立启动入口

未注册 PowerShell 时仍可点击“复制启动命令”或在发布目录使用下面的脚本。该入口会在需要时启动监控程序。

```powershell
.\codex-mon.cmd
```

指定项目目录时使用 `-C`。下面的路径是示例。

```powershell
.\codex-mon.cmd -C "D:\my-project"
```

只有发往本机网关的模型请求会进入历史。已运行的 CLI 会话不会被自动接管。额度是当前账号的整体用量，不局限于本机代理的请求。

监控入口每次启动时只读解析当前机器的 `$CODEX_HOME/config.toml`（默认在用户目录的 .codex 下），沿用其中的 `model_provider` 名称。只在当前 CLI 子进程临时指定该提供商的本机地址和本地认证头，并使用 `--no-daemon`。退出前请先结束受监控的会话。

支持名称由字母、数字、下划线或短横线构成、使用 ChatGPT 登录且指向默认官方服务的自定义提供商。若使用内置 openai、第三方地址、额外认证或自定义头、显式 profile 或不兼容配置，会保留原版 CLI 路径，模型比对和历史不生效。每台主机都应独立选择是否注册。

HTTP 和 WebSocket 出站共享 .NET 默认代理。请先连接 VPN 或配置 Windows 代理，再启动监控工具。只设置在某个终端里的 HTTPS_PROXY、ALL_PROXY、NO_PROXY 等变量需要由监控进程继承。换代理后建议重启工具。按应用分流时，需确认监控进程也在所需的 VPN 路由规则内。

`X-Codex-Monitor` 用于本地入口鉴权，转发前会被移除。监控程序不会承诺网络特征与原版直连相同。

## 面板读法

- **余量**显示服务器返回的可用百分比。有两个窗口时，默认选剩余百分比较低的窗口，详情同时显示另一个窗口。额度每 4 分钟刷新一次，失败时保留旧值并提示待更新。倒计时到零会重新查询，程序不会自行重置额度。
- **模型**显示本次请求的模型，左键双击任务栏面板或托盘图标展开查看返回值，再次双击收起。悬停及单击不会弹窗，右键打开菜单。对勾表示两个标识完全一致，等号表示返回标识增加了日期版本后缀，感叹号表示不同，横线表示缺少证据。将指针停在详情中的模型名上可查看完整标识和首事件耗时。只能验证服务端声明的模型标识。
- **历史**按结束时间排列，最右是最新一次。悬停不同色块切换详情。青绿色为正常完成，橙色为较慢、限流或未完成，红色为失败或断流，灰色为取消或无法确认。模型比对与响应状态独立显示。
- **健康度**按完成数除以可判定样本数计算。慢响应仍计成功。预热、主动取消、不可判定样本不计入分母。一次对话的工具循环和重试可能对应多次请求。首次输出或没有输出时的首事件耗时达到 5 秒会标为慢。
- **任务栏**使用不抢焦点的无边框窗口，仅在按钮与系统通知区之间有空间时显示。Windows 不为它保留专用位置。窗口变化、缩放和资源管理器重启后会重新测量，布局更新可能短暂滞后。右键可临时切换“仅使用托盘图标”。

## 本机数据与网络

- 只监听 `https://127.0.0.1:17890`，上游固定为 `https://chatgpt.com/backend-api/codex/`。只适用于 OpenAI 第一方推理。端口不可用时会显示网关离线。不要同时运行其他占用该端口的服务。
- 本地入口使用 HTTPS 和独立的随机访问密钥。证书私钥和访问密钥通过当前 Windows 用户的 DPAPI 保护，保存于 `%LOCALAPPDATA%\CodexMonitor\identity.bin`。同目录的 PEM 供启动的 CLI 验证本地连接。没有向 Windows 根证书库添加证书。
- 通过子进程环境设置 `CODEX_CA_CERTIFICATE`、`NO_PROXY` 和本地访问密钥。不会永久修改环境变量、用户的 `config.toml`、系统代理或默认 CLI。网关在内存中处理授权头、提示词和响应内容，向上游转发 Codex 凭据，移除本地密钥头，不落盘记录请求正文、答案、授权头和历史。Codex CLI 自身的数据保留设置不受影响。
- 通过短时运行 `codex app-server --stdio` 查询 `account/rateLimits/read`。程序自身不读取 CLI 的凭据文件。开机启动默认关闭，只有用户从菜单启用才写入当前用户的 Run 启动项。
- HTTP 只观察请求前 128 KiB 的模型元数据，SSE 单事件和 WebSocket 单条消息的观察缓冲上限约为 4 MiB。超出范围时仍转发数据，可能无法比对模型或确认状态。
- 移除工具前，如启用了开机启动，先在菜单中取消勾选。退出后可删除解压目录和上述专用本机数据目录。

## 仓库结构

| 目录 | 内容 |
|---|---|
| [src/CodexMonitor](src/CodexMonitor) | WPF 任务栏面板、网关和 PowerShell 集成 |
| [tests/CodexMonitor.Tests](tests/CodexMonitor.Tests) | 离线检查、回环测试和预览图生成工具 |
| [docs](docs/architecture.md) | 运行机制、权限说明和界面截图 |
| [.github/workflows](.github/workflows/build.yml) | Windows 构建、离线检查和发布验证 |

## 构建与验证

在源码目录安装 .NET 11 SDK 并使用 Windows x64 环境。NuGet 依赖包括处理压缩数据的 ZstdSharp.Port 和只读解析配置的 Tomlyn。

```powershell
dotnet build CodexMonitor.slnx -c Release -warnaserror
dotnet run --project tests/CodexMonitor.Tests -c Release --no-build
dotnet publish src/CodexMonitor -c Release --no-build -o artifacts\CodexMonitor
```

以上命令从仓库根目录执行，只运行离线检查。可在第二条命令末尾追加 `--` 和测试参数。`--visual` 额外生成预览图。以下测试需要对应的本地运行权限。

| 参数 | 验证内容 |
|---|---|
| `--desktop` | 读取当前主任务栏边界并通过已登录的 Codex 查询真实额度 |
| `--gateway` | 打开临时回环端口，以本地模拟上游验证 TLS、鉴权、HTTP、SSE 和 WebSocket |
| `--gateway --cli` | 额外启动本机 Codex CLI，使用隔离的临时目录和模拟凭据测试两种传输，不发送真实推理请求 |

实现参考 [Codex App Server](https://learn.chatgpt.com/docs/app-server)、[ChatGPT 网关接入](https://learn.chatgpt.com/docs/enterprise/connect-to-a-gateway)、[WebSocket 模式](https://developers.openai.com/api/docs/guides/websocket-mode)和[流式事件](https://developers.openai.com/api/reference/resources/responses/streaming-events)。
