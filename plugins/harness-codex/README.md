# Codex 提供方

通过 [Harness.Provider v1](../../contracts/harness-v1/README.md) 使用本机 codex-cli 0.177.3。安装后在 Daemon 面板选择 Codex，点击“探测能力”查看登录状态和模型。每次运行都创建独立的临时会话，按顺序显示文本增量，可中途取消。发送输入会使用当前 Codex 账号的推理额度。中断不撤销已发出的请求，断线后不会自动重发。

## 安装

按[仓库说明](../../README.md)准备 SDK，在仓库根目录独立构建。

```sh
dotnet publish plugins/harness-codex -c Release -o dist/harness-codex -p:DebugType=None
```

将整个输出目录装入宿主。授权、启用兼容的 Harness Daemon 和本插件，重启宿主。缺少对端时装配图显示 `aar.harness.codex/main/provider` 未绑定。运行时无需 DSH、合成包或 AAR 登录。

- 在可信用户环境运行宿主。使用宿主 PATH 中绝对目录下的 codex。Windows 需要原生 codex.exe，WSL 使用 Linux 安装。检查 `codex --version`，环境变更后重启宿主。
- 在同一用户、同一环境执行 `codex login status`。由 Codex 管理 ChatGPT 登录。仅使用当前 CODEX_HOME，未设置时使用用户目录下的 .codex。仅有系统钥匙串凭据、找不到 auth.json 或无法建链接时停止，不会搜索其他账号。Windows 优先符号链接，失败时仅尝试同卷 NTFS 硬链接。
- 探测有 2 秒宿主时限。网络慢时请手动复查。清理失败请检查本机临时目录权限。

## 隔离范围

探测和运行各自创建独立的用户目录、Codex 目录、工作目录和临时目录。插件仅链接 auth.json，凭据内容由 CLI 自身处理。用户配置、历史、Skills、MCP 和密钥环境变量不传入。CLI 自带的系统技能和默认提示仍可能出现。退出时仅回收本次进程树，先移除链接，再删除本次隔离目录及临时数据库。

每次会话显式选择独立的 OpenAI Responses 提供方配置，使用 Codex 自管登录和默认服务地址。关闭 WebSocket、HTTP 请求重试与流重试。首条输入前核对实际提供方，断流后保留已收到的文本并以失败结束。

仅接受空工具授权。关闭 Shell、插件、Apps、搜索、图片和多代理等功能。发送输入前检查临时线程、只读沙箱、禁止审批、无网络沙箱及空 MCP 列表。遇到无法隔离的系统级配置、服务端请求或工具执行项时拒绝执行。CLI 仍声明内建 message_user，Default 模式下本地拒绝 request_user_input。取消时先尝试中断当前轮，再强制回收。

## 验证范围

Linux 使用 .NET 10 和 Node.js 24 或更高版本。准备 SDK 和宿主、构建本插件后运行以下命令。DSH 包只用于并存测试。

```sh
scripts/prepare-sdk.sh --host
scripts/build.sh
dotnet publish plugins/harness-dsh -c Release -o dist/harness-dsh -p:DebugType=None
AAR_TEST_CODEX_CLI="$(command -v codex)" dotnet test tests/Aar.Plugins.HarnessCodex.Tests -c Release
node --test tests/Aar.Plugins.HarnessCodex.Tests/wire.test.mjs
```

- PluginHost 与 Daemon 集成测试使用协议夹具。覆盖流式运行、取消和超时回收、拦截、恢复和多提供方隔离。
- 指定 AAR_TEST_CODEX_CLI 为可信的 codex-cli 0.177.3 绝对路径时，额外运行发布包回归。测试代理替换账户和模型回包并将请求定向本机回环，验证断流、HTTP 401 和 503 每轮均只发送一次 POST，且下一独立会话正常完成。仅 401 对应的结构化 unauthorized 错误提示在宿主同一环境、同一用户下运行 codex login status，登录后点击“探测能力”。未设置时跳过这三项。
- 最后一条命令需要真实 codex-cli 0.177.3。使用临时合成配置与本机回环 Responses 服务验证 MCP、技能隔离、文本增量、中断及下一轮完成。对照组证明只传空 MCP 表或只隔离 CODEX_HOME 均不充分。
- Linux 发布包实测可识别本机 ChatGPT 登录和模型列表。该探测不发送推理请求。真实账号推理及 Windows、WSL 实机验证尚未运行。
