# Harness.Provider 与 Harness.Runtime 1.0.0

本文是两个端口和管理面板共用的协议。UTF-8 JSON，字段区分大小写。下文的操作名对应 SDK 的 operation，参数对象对应 payload，返回对象对应 PortResult.Body。除说明外成功为 200。新增可选响应字段时调用方应忽略未知字段。

## 装配

全部使用 local 和 use，自动连接。下表端口均为 command。Daemon 的所有端口均不依赖对端启动。

|所属方与端口|契约|方向与版本|最少 / 最多|startupDependency|
|---|---|---|---|---|
|aar.harness.daemon/main/providers|Harness.Provider|output 1.0.0|0 / null|false|
|适配插件的 provider|Harness.Provider|input ^1.0.0|1 / 1|true|
|aar.harness.daemon/main/runtime|Harness.Runtime|input ^1.0.0|0 / null|false|
|外部调用方|Harness.Runtime|output 1.0.0|按需|true|

启动序为 Daemon 在先，提供方和调用方在后。无反向注册依赖。Daemon 通过 ListPeers("providers") 取得授权且活跃的绑定，TopologyChanged 时重新核对。**providerKey 为宿主 PeerPort.Endpoint 原文**，例如 `sample.harness.alpha/main/provider`。名称、模型、返回体自报 ID 都不能用于路由。缺绑定时不改派。适配插件缺少 Daemon 时由装配图报告依赖缺口。

## Runtime 和管理面板

插件通过 IPortClient.InvokeAsync 调用 runtime。沙箱面板通过 host.ports.query 或 host.ports.command 和宿主 MessageChannel 调用。目标为 `aar.harness.daemon/main/read`（Host.Management.Query）或 `aar.harness.daemon/main/write`（Host.Management.Command），不能把 view 当作请求端口。桥接层负责 launchToken 和契约，业务参数示例

```json
{"targetPort":"aar.harness.daemon/main/write","operation":"runs.start","payload":{"providerKey":"sample.harness.alpha/main/provider","sessionId":"s1","requestId":"q1","input":"hello","timeoutMs":30000}}
```

|操作|管理端口|payload|返回|
|---|---|---|---|
|daemon.status|read|{}|{"status":"ok","version":"1.0.0","providerCount":0}|
|providers.list|read|{}|{"status":"ok","providers":[]}，每项为下述描述加 providerKey|
|providers.probe|write|{"providerKey":"…"}，可加 model、scenario|单个描述加 providerKey|
|runs.start|write|见上例，可加 model、scenario|运行摘要，探测拒绝时已有终态|
|runs.get|read|{"runId":"…"}|运行摘要与全部帧|
|runs.list|read|{}|{"status":"ok","runs":[]}，本调用方的摘要数组|
|runs.poll|read|{"runId":"…","afterSeq":0,"waitMs":1200}|运行摘要与序号大于 afterSeq 的帧|
|runs.cancel|write|{"runId":"…"}|取消并返回含帧快照，已终结则保持原结果|

请求必填非空 providerKey、sessionId、requestId 最多各 320 字符，input 为字符串，最多 8192 字符。可选 model 最长 128，scenario 最长 64，timeoutMs 为 100 至 300000 的整数，默认 30000，含探测。模型由适配插件核验，不支持须拒绝。scenario 仅供合成夹具。afterSeq 非负，waitMs 为 0 至 1500 的整数，两者默认 0。终态或有新帧立即返回。使用 lastSeq 作为下一次游标，按 runId 和 seq 去重，终态停止轮询。

运行摘要示例（start 与 list 的 frames 为空）

```json
{"runId":"r1","providerKey":"sample.harness.alpha/main/provider","sessionId":"s1","requestId":"q1","status":"running","terminal":false,"errorCode":null,"diagnostics":[],"lastSeq":2,"frames":[{"runId":"r1","seq":1,"type":"started","pid":123,"text":null,"errorCode":null,"diagnostics":[]},{"runId":"r1","seq":2,"type":"delta","pid":null,"text":"hello","errorCode":null,"diagnostics":[]}]}
```

状态从 starting 到 running 或直接终结。帧从 1 连续编号，类型为 started、delta、status 或终态 completed、failed、cancelled、timed_out、restricted。pid 仅为合成诊断，严禁用它发起进程操作。首个终态封存记录，忽略后续帧。原生 runs.start 传 IPortStreamWriter 时从头推送同一帧序列，至终态后返回摘要。无 writer 时探测结束即可返回，用 poll 继续读取。首次流调用中断取消运行，重复订阅中断不影响原运行。

管理端共享管理范围，原生调用按 CallerEndpoint 隔离。在同一次 Daemon 激活周期内，以调用范围和 requestId 去重，相同参数重放同一 runId，参数改变返回 request_conflict。会话按调用范围、providerKey 和 sessionId 分开。不同运行使用独立 runId。重启后不恢复历史，不自动重发结果未知的请求。内存上限为 1024 条记录、16 个在途运行，满时拒绝新请求。每次运行最多 2048 个非终态帧、262144 个文本字符，超出返回 output_limit 并取消。

业务拒绝示例为 `{"status":"rejected","errorCode":"provider_unavailable","diagnostics":["provider_unavailable"]}`。还包括 request_conflict、run_not_found、capacity。运行终态通过 status、errorCode、diagnostics 展示原因，如 timeout、user_cancelled、provider_disconnected、worker_crashed。业务结果保留 HTTP 200。畸形请求与未知操作 400，权限 403，宿主未绑定 404，宿主故障或端口未就绪 5xx。探测失败和不可用是单个提供方的诊断，不能隐藏其他提供方。

## Provider

provider.describe 和 provider.probe 接收 `{"providerKey":"…","scenario":null,"model":null}`。describe 供快速枚举，probe 核验当前能力，每次运行前都重新调用，探测上限 2 秒。两者返回同形描述

```json
{"name":"Synthetic","installState":"installed","authState":"not_required","toolPolicyState":"enforced","availability":"available","models":["synthetic"],"userContext":"synthetic","status":"ok","errorCode":null,"diagnostics":[]}
```

安装轴 installed / missing / unknown，认证轴 authenticated / not_required / signed_out / unknown，工具轴 enforced / unsupported / unknown。三个轴独立报告。availability 为 available / restricted / unavailable。只有 installed、authenticated 或 not_required、enforced 且状态 ok、可用性 available 才能执行。探测失败返回 failed 和 probe_failed，无法可靠限制工具返回 restricted 和 cannot_enforce_restriction。userContext 只给上下文类别，models 为可用模型 ID 数组，diagnostics 为脱敏字符串数组。禁止输出登录材料、私人路径或历史。

provider.run 接收下列字段，caller 由 Daemon 填充。禁止接受命令行、任意路径或工具授权覆盖。

```json
{"runId":"r1","caller":"management","providerKey":"sample.harness.alpha/main/provider","sessionId":"s1","requestId":"q1","input":"hello","model":null,"timeoutMs":30000,"scenario":null,"allowedTools":[]}
```

按顺序 await writer.WriteAsync，帧例为 `{"runId":"r1","type":"delta","text":"hello"}`。started 可带整数 pid，status、delta 可带 text。每帧必须带原 runId。Daemon 分配 seq。终态可推送，调用返回体必须为同一终态，如 `{"runId":"r1","type":"completed","status":"completed","errorCode":null,"diagnostics":[]}`。运行期间保持调用存活，不在返回后继续投递。provider.cancel 接收 `{"runId":"r1"}`，幂等返回 `{"runId":"r1","status":"ok"}`。Daemon 通过原调用 CancellationToken 取消，必须响应令牌，不能依赖额外 cancel 消息。断连、撤权、停用、安全模式或退出时响应 Stopping 和 DeactivateAsync，等待自有任务清理。

## 适配步骤与安全要求

1. 参考 [alpha 清单](../../samples/synthetic-harness-alpha/aar-plugin.json) 和 [提供方实现](../../samples/Provider.cs)，在独立目录使用唯一插件 ID、程序集与自己的 IPlugin 工厂，实现 IPluginLifecycle、IPortRequestHandler。按[构建说明](../../README.md)准备 SDK 并单独 publish。无需修改 Daemon。
2. 只复用本机 Harness 自管认证。按 ADR-001 在启动执行前再次验证工具策略。默认禁用原生 Shell、任意文件操作、未经授权的工具及外发。无法强制时直接返回 restricted，不创建执行进程。只运行固定可信可执行文件，参数逐项传递，输入走数据通道。清空环境后按最小白名单构造，禁止继承 AAR_ADMIN_TOKEN、*_API_KEY、*_TOKEN、包含 SECRET 的变量或其他敏感项。
3. 按运行持有本实例启动的 Process，退出时只对该句柄调用 Kill(entireProcessTree: true) 并等待回收，禁止按名称或外部 PID 清理。隔离流、取消和清理失败，返回脱敏诊断。
4. 同装 Daemon 并重启，依次验证 list、probe、start、poll 和 cancel。合成样例支持 normal、slow（延迟 60 秒，可配短 timeoutMs）、crash、late（完成后故意输出）、probe_fault、cannot_enforce_restriction。正常运行的 status 帧 environment_clean 来自子进程。用第二个包验证断开一个提供方不影响另一个。真实适配器应以自身能力探测取代模拟，不读取私人历史。
