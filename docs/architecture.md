# 运行机制与权限说明

## PowerShell 7 变更

用户主动勾选“注册 PowerShell 环境”时，程序向当前用户的 Microsoft.PowerShell_profile.ps1 添加一个带摘要标记的 codex 函数。取消注册会移除原块，手工改动过的块不会被覆盖。配置文件可能位于 OneDrive 文档目录。写入内容包含本机路径和调用逻辑，不包含授权凭据。启动 PowerShell 时不启动任何监控进程。

用户调用 codex 时，若已有就绪的监控进程，同一 EXE 的 --codex-if-ready 模式会执行一次带证书绑定和鉴权的本机 HEAD /monitor/ready 检查。若未运行或启动检查失败，直接交给原始 CLI。已经执行的命令不会因错误而自动重试。测试只修改临时配置，没有启用本机集成。

## 运行边界

| 项目 | 行为 |
|---|---|
| 进程 | 单个常驻 EXE 承载 WPF、通知图标和 Kestrel。命令入口运行同一 EXE 的 `--codex` 模式，临时作为终端启动器等待 CLI 退出。定期调用本机 Codex App Server 获取账号额度。 |
| 本机监听 | IPv4 回环 `127.0.0.1:17890`，HTTPS/WSS。每次请求须携带当前用户的随机访问密钥。未经授权的请求及含 Origin 的请求被拒绝。 |
| 代理范围 | 应用的生产上游固定为 `https://chatgpt.com/backend-api/codex/`，只接收指定路径前缀。普通 CLI 网络配置保持原状。Codex 自身可能单独访问账号或工具服务。 |
| 授权信息 | 原始请求中的 ChatGPT 授权头、账户标识和正文经进程内存转发至第一方服务。本地密钥头在上游转发前移除。监控工具不直接读取 Codex 登录文件，不持久化请求和响应内容。 |
| 本地身份 | 使用 .NET 生成仅签发回环服务证书的本地签发者，签发后释放签发者私钥。用户目录中的 `identity.bin` 由当前用户 DPAPI 保护。通过启动器子进程的 `CODEX_CA_CERTIFICATE` 指定验证用 PEM，若已配置 CA 文件则保留原有证书。 |
| 任务栏 | 通过 UI Automation 查询主任务栏按钮边界，使用本程序自己的无边框窗口定位。无 Explorer 进程注入。 |
| 启动项 | 默认关闭。仅由右键菜单明确选择后，在 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 设置 `CodexMonitor`。无需管理员权限。 |
| 依赖 | .NET Desktop Runtime 11、ASP.NET Core Runtime 11、Tomlyn 0.19.0、ZstdSharp.Port 0.9.1 和已有的 Codex CLI。构建方法见 README。 |

## 建议验收项

1. 按组织流程审查源码、依赖及文件摘要，确认终端和网关使用符合工作区要求。
2. 验证启动、退出、任务栏空间不足的回退，以及切换深浅色和 DPI 后的布局。
3. 验证命令入口在目标终端保留输入输出，原始 `codex` 路径不受改变。
4. 使用组织批准的账号完成一次短推理，核对流式输出、工具续接、取消与请求历史。上游不返回模型名时，面板应显示未验证。
