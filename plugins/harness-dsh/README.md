# DeepSeek Harness

与 [Harness Daemon](../harness-daemon/README.md) 配套使用。按[仓库说明](../../README.md)准备 SDK 后，在仓库根目录单独发布插件。

```sh
dotnet publish plugins/harness-dsh -c Release -o dist/harness-dsh -p:DebugType=None
```

将两个包分别安装，核对摘要，授予 DSH 插件 `use` 并启用、重启。在 Daemon 面板选择 DeepSeek Harness，点击「探测能力」复查认证和模型。开始运行会向 DeepSeek 发送输入，可能消耗当前账户额度。取消会停止本轮进程，已发出的请求仍可能计费。每轮只发送本次文本，不恢复历史。

## 本机要求

- 使用受信任的 Node.js 和 npm 安装的 `@deepseek-ai/dsh`。当前桥接针对 `0.2.1-rc.5`、内含的同版 DSH 服务模块和 Cordis `4.0.5`，使用 Node.js 26 验证。插件仅携带自有桥接脚本。上述 DSH、Cordis 包均按 MIT 分发，由本机安装提供。
- 发现顺序为 PATH、Unix 登录 Shell 的 PATH（缓存 30 分钟，环境变化时刷新）、桌面包及常见安装位置。只检查绝对路径。登录 Shell 仅用于发现，可能运行该用户的启动脚本。不会执行桌面包装脚本、加载产品 profile、安装依赖或启动 Multica。只有能定位受支持的 DSH npm 目录与独立 Node.js 时才可用。
- 由 DSH 的本地凭据服务使用 `DSH_HOME`（默认用户目录下的 `.dsh`）中的自管认证。优先使用已登录的 DeepSeek 账号，无账号时使用 DSH 保存的官方 API 认证。AAR 不接收密钥。仅在父进程环境变量或项目 `.env` 中配置的认证不可用。
- 使用支持 `--permission` 的 Node.js。桥接进程没有文件写权限，枚举、探测和执行都不会自动迁移凭据文件。未启用只读限制时桥接拒绝加载 DSH。
- 桥接仅加载认证与模型服务，使用临时工作目录和独立的运行时主目录。允许向官方端点查询模型并在运行时发送一次文本请求。禁止重定向和工具声明。不加载工具、会话、MCP、遥测、用户插件或自定义推理地址。
- 使用 [Harness v1](../../contracts/harness-v1/README.md) 的 `aar.harness.dsh/main/provider`。面板默认使用该认证路由返回的第一个文本模型。端口调用方可传列表中的 `model`。每次探测和执行都重新核对，模型和认证不跨进程缓存。

## 诊断和复验

|诊断|处理|
|---|---|
|`dsh_missing`、`node_missing`|检查当前用户的安装位置与 PATH。更改进程环境后重启宿主。|
|`bridge_missing`、`incompatible_version`、`unsupported_runtime`|无法验证桥接或强制工具限制，阻止运行。检查完整安装、版本与目录结构。|
|`signed_out`、`home_missing`|在 DSH 内确认登录和认证目录，再探测。|
|`credential_store_read_only`|DSH 初始化认证时需要写入，例如升级旧版存储。请在 DSH 内确认并完成升级后重新探测。无需向 AAR 提供密钥。|
|`probe_timeout`、`listing_failed`、`no_models`|检查网络或模型权限后重试。探测预算 1650 毫秒，超时不会退回内置模型列表。|
|`model_unavailable`|刷新后使用当前列表中的模型。|

在准备好 Node.js 的环境执行以下命令。测试使用临时合成模块和真实 PluginHost，通过本机回环连接计数，不访问模型服务。修改插件后须重新发布，确保宿主加载最新包。

```sh
scripts/prepare-sdk.sh --host
scripts/build.sh
dotnet publish plugins/harness-dsh -c Release -o dist/harness-dsh -p:DebugType=None
dotnet test tests/Aar.Plugins.HarnessDsh.Tests -c Release
```
