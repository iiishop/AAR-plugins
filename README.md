# AAR-plugins

独立安装的 AAR 插件。宿主源码、SDK 包与测试数据均留在本机。适配基线见 [sdk-version.json](sdk-version.json)，协议见 [Harness v1](contracts/harness-v1/README.md)。

## 构建与验证

需要 Git、.NET 10 SDK 和 Bash（Windows 可用 Git Bash）。在仓库根目录执行

```bash
scripts/prepare-sdk.sh --host
scripts/build.sh
dotnet test tests/Aar.Plugins.HarnessDaemon.Tests -c Release
```

PowerShell 可用 `./scripts/prepare-sdk.ps1 --host` 完成第一步，随后用 `bash scripts/build.sh`。仅构建一个包时可省略准备参数 `--host`，再按需单独执行任一行

```sh
dotnet publish plugins/harness-daemon -c Release -o dist/harness-daemon -p:DebugType=None
dotnet publish samples/synthetic-harness-alpha -c Release -o dist/synthetic-harness-alpha -p:DebugType=None
dotnet publish samples/synthetic-harness-beta -c Release -o dist/synthetic-harness-beta -p:DebugType=None
```

准备程序优先使用 `AAR_SDK_FEED` 指向的平铺本地目录（两个锁定版本的 Aar.Contracts、Aar.PluginSdk nupkg）。否则从 `AAR_REPO_DIR` 指定的干净 AAR 检出目录打包，未指定则按锁定提交拉取并打包。测试需要宿主源码，`--host` 会在只指定 feed 时也准备源码。传入路径相对仓库根解析，源码 HEAD 必须匹配。更换基线或目录后重新准备。仅使用可信的源与 feed。

每个 dist 子目录是完整包，分别复制至宿主插件目录，扫描、核对摘要、授权、启用并重启。更新时整体替换对应目录，避免残留旧文件。插件不携带宿主 SDK。仅安装 [Harness Daemon](plugins/harness-daemon/README.md) 即可启动，两个合成提供方仅供隔离验证。

测试通过宿主已有的友元程序集名调用真实 PluginHost，使用临时数据目录与独立发布包。测试会启动合成子进程，无需模型、个人配置或管理密钥。不要提交构建产物、会话记录、数据库或凭据。

面板回归使用 Node.js 24 和 jsdom，模拟沙箱端口，覆盖同名路由、取消与迟到帧、回执丢失和断连选择。运行时插件无需 Node.js。

```sh
npm ci --prefix tests/ui
node --test tests/ui/panel.test.mjs
```
