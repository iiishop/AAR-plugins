# Codex 提供方

面向 [Harness.Provider v1](../../contracts/harness-v1/README.md)，复用 Daemon 管理面板。当前支持识别安装、检查 Codex 自管的 ChatGPT 登录状态、列出候选模型。**0.177.3 只能探测，不能运行。** 即使隔离环境并禁用多项功能，本地协议测试仍发现原生工具。只读沙箱和禁止审批都无法证明工具清单为空。面板显示 `cannot_enforce_restriction` 时，重新登录无法解除限制。直接调用也不会启动会话或发送输入。

## 安装与复查

在仓库根目录按[构建说明](../../README.md)准备 SDK。单独构建并将整个输出目录装入宿主。

```sh
dotnet publish plugins/harness-codex -c Release -o dist/harness-codex -p:DebugType=None
```

安装、授权并启用兼容的 Daemon 与本插件后重启。缺少对端时，装配图显示 `aar.harness.codex/main/provider` 未绑定。无需 DSH 或合成包。

- 只在可信用户环境运行宿主。使用宿主 PATH 中绝对目录下的 codex，Windows 需要原生 codex.exe，不执行 cmd 脚本。WSL 使用 Linux 安装。找不到时检查宿主启动环境和 PATH，更新环境后重启宿主。
- 仅在同一用户上下文用 Codex 自身检查登录。自定义 CODEX_HOME 标记为 isolated，不切换目录寻找其他登录。认证未知或退出时在同一环境运行 `codex login status`，按需在 Codex 处理后复查。插件不提供登录入口。
- 仅核对过 codex-cli 0.177.3 的 stdio 协议。版本不兼容时检查 `codex --version`。每次探测新建进程，超时或断开后手动复查，不重发请求。清理失败时检查本机运行环境和临时目录权限。

## 验证

Linux 需要 Node.js 和 .NET 10。按仓库说明执行 `scripts/prepare-sdk.sh --host`、`scripts/build.sh` 并单独构建本插件，然后运行

```sh
dotnet test tests/Aar.Plugins.HarnessCodex.Tests -c Release
```

下列可选测试使用本机 codex-cli 0.177.3、临时 HOME 和 CODEX_HOME、合成 stdio MCP 及回环 Responses 替身。空配置仍暴露 `message_user`。在临时 config.toml 加入 `[mcp_servers.fixture]` 后，`-c mcp_servers={}` 不能清空已有配置。仅 `initialize → initialized → account/read → model/list` 未启动该 MCP。调用 `thread/start` 后、发送首轮输入前已观察到 MCP 进程启动，后续合成请求包含 `list_mcp_resources`、`list_mcp_resource_templates` 和 `read_mcp_resource`。增量和中断测试不使用真实推理。

```sh
node --test tests/Aar.Plugins.HarnessCodex.Tests/wire.test.mjs
```
