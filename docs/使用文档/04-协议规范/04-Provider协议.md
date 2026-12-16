# Provider 协议（Worker IPC V3）

Runtime 按协议 slug 启动独立的 Provider Worker，通过 stdin 发送请求、从 stdout 接收响应。当前握手值为整数 `ipcVersion: 3`。这个版本号只用于 Runtime 与 Worker 之间的 IPC。Host 与 Runtime 的握手和厂商 HTTP API 各有自己的版本。[版本与配额常量](../../../src/Providers/Madorin.AI.Runtime.Providers.WorkerHost/ProviderWorkerIpc.cs)

## 概述

同一 Runtime 中，同一 slug 的多个连接复用一个 Worker。`providerId` 标识连接，`protocol` 映射到 slug，例如 `OpenAI` 对应 `openai`，`Custom` 与 `OpenAI Compatible` 共用 `openai-compatible`。Runtime 管理会话，每次 `invoke` 都携带本次连接、模型和消息。多个调用的帧可以交错，写入同一条流时必须逐帧串行。[协议与 slug 映射](../../../src/Providers/Madorin.AI.Runtime.Providers.WorkerHost/ProviderProtocolSlugs.cs)

## 传输层

每帧由 **4 字节大端 UInt32 长度前缀**和紧随其后的 **UTF-8 JSON 对象**组成。长度只计算正文的字节数。每端循环读满前缀和正文，每次写完整帧后刷新。stdout 专用于二进制帧，诊断写 stderr。

例如下面的 `ping` 正文为 26 字节。线上先写 `00 00 00 1A`，再写以下 JSON 的 UTF-8 字节，末尾无换行。

```json
{"type":"ping","id":"123"}
```

| 限制 | 编解码器行为 |
| --- | --- |
| 所有帧 | 正文长度为 1 至 16 MiB（含）。读到零长或超限前缀时，WorkerHost 发送全局 `error`（`WorkerCrashed`）并以 2 退出。 |
| `blob.chunk`、`blob.write` | JSON 正文最多 256 KiB，`data` 解码后最多 128 KiB。两项分别检查，超过任一分块配额均属无效数据。 |
| EOF 或截断 | 读前缀或正文遇到 EOF 时，编解码器返回流结束。WorkerHost 取消活动调用，握手前退出码为 1，握手后为 0。 |

JSON 属性名使用 camelCase。帧、事件和内容块都以各自对象的首个属性 `type` 判别类型。可空属性值为 `null` 时，参考实现省略该属性。`byte[]` 写作 Base64 字符串，空字节数组写作 `""`。[帧编解码器](../../../src/Providers/Madorin.AI.Runtime.Providers.WorkerHost/ProviderWorkerFrameCodec.cs) · [序列化设置](../../../src/Providers/Madorin.AI.Runtime.Providers.WorkerHost/ProviderWorkerJsonContext.cs)

## 帧类型

| 方向 | 帧及其用途 |
| --- | --- |
| Runtime → Worker | `hello` 握手，`invoke` 发起调用，`cancel` 取消调用，`ping` 探活，`shutdown` 停止进程 |
| Worker → Runtime | `hello.ok` / `hello.rejected` 握手结果，`event` 调用事件，`error` 调用级或进程级故障，`pong` 探活响应 |
| Worker → Runtime | `blob.read` 请求读取输入附件，`blob.write` 请求写入输出附件 |
| Runtime → Worker | `blob.chunk` 返回输入数据，`blob.write.ack` 确认输出写入 |

全部帧的字段由同一组记录类型定义。[帧定义](../../../src/Providers/Madorin.AI.Runtime.Providers.WorkerHost/ProviderWorkerFrames.cs)

### 握手

Runtime 启动 Worker 后首先发送 `hello`。`runtimeVersion` 是 Runtime 软件版本字符串。

```json
{"type":"hello","ipcVersion":3,"protocol":"OpenAI","slug":"openai","runtimeVersion":"1.0.0"}
```

WorkerHost 先检查 `ipcVersion` 是否等于 3，再按大小写精确匹配 `slug`。通过后返回自身的协议名和 slug。`capabilities` 和 `models` 均可省略，分别携带 Worker 声明的能力和模型描述列表。每个模型有 `id`、`displayName`，可带 `providerModelId`、`contextWindow`、`maxOutputTokens`、`capabilities` 和布尔标记 `isDeprecated`。

```json
{"type":"hello.ok","ipcVersion":3,"slug":"openai","protocol":"OpenAI"}
```

V1、V2 握手都会收到 `hello.rejected`，错误码为 `IpcVersionMismatch`。版本正确但 slug 不匹配时，错误码为 `SlugMismatch`。Runtime 收到拒绝或等待握手响应超过 3 秒会终止该 Worker。`connection.protocol` 与 slug 的匹配在处理 `invoke` 时检查。[握手与分派](../../../src/Providers/Madorin.AI.Runtime.Providers.WorkerHost/ProviderWorkerHost.Dispatch.cs)

```json
{"type":"hello.rejected","code":"IpcVersionMismatch","message":"ipcVersion 1 is not 3."}
```

### InvokeFrame（Runtime → Worker）

```json
{
  "type": "invoke",
  "invocationId": "inv-123",
  "generation": "7fe3caa75395452292ab5b0dc5d86b3d",
  "connection": {
    "providerId": "my-openai",
    "protocol": "OpenAI",
    "baseUrl": "https://api.openai.com/v1",
    "apiKey": "example-only"
  },
  "request": {
    "invocationId": "inv-123",
    "agentId": "assistant",
    "providerId": "my-openai",
    "modelId": "gpt-4o",
    "messages": [{"role":"user","content":[{"type":"text","text":"你好"}]}],
    "maxTokens": 256
  },
  "maximumBufferedBlobBytes": 67108864,
  "historyMessageCount": 0
}
```

- `invocationId` 在并发调用中唯一，外层与 `request.invocationId` 一致。Runtime 为每次调用新建 `generation`。Worker 在返回的每个 `event` 及附件交换中原样回传该值。即使同一 ID 稍后复用，上一代迟到的事件也会被忽略。
- `maximumBufferedBlobBytes` 和 `historyMessageCount` 位于帧外层。前者是本次调用的附件配额，Runtime 发送时限制在 1 字节至 64 MiB。后者是 `messages` 开头属于历史记录的消息数，默认 0。
- **注意：专家模式顶层 Run 在同一次 Run 内的多次模型调用复用同一个 `invocationId`**（`ExpertModeOrchestrator` 在 Run 开始时生成一次），因此宿主不能把 `invocationId` 当作"一条消息"的身份；需要按消息拆分时，应以 `invocation.completed` / `invocation.failed` 作为切点，或改用 Runtime 落库的 `MessageId`。子 Agent 路径会为每次调用新建 `invocationId`，不受此影响。
- `connection` 携带本次使用的连接与凭据。可选字段有 `authenticationHeader`、`authenticationScheme`、`userAgent`、`apiVersion`、`models`（模型 ID 列表）、`configurationVersion`、`capabilities`、`probePath`、`maxTools` 和 `modelDescriptors`（模型描述列表）。[连接契约](../../../src/Providers/Madorin.AI.Runtime.Providers.Abstractions/ProviderConnectionConfig.cs)
- `request.messages[].role` 使用 `system`、`user`、`assistant` 或 `tool`。`content` 为有序数组，块类型有 `text`、`reasoning`、`tool_call`、`tool_result`、`blob_ref`。附件通过 `blob_ref.blob`（即内容块的 `blob` 属性）引用。[内容块定义](../../../src/Madorin.AI.Runtime.Contracts/Content/ContentBlock.cs)
- `request` 还可携带 `tools`、`temperature`、`maxTokens`、`structuredOutput`、`internalRequestId`、`attemptNumber`、`isIdempotent`、`hasIrreversibleToolSideEffects`、`requestControl` 和 `useNonStreamingResponse`。`topP`、`stopSequences`、`stream` 属于 `requestControl`。`useNonStreamingResponse` 独立控制内部调用获取完整响应，Worker 仍通过事件帧返回结果。取消令牌、Skills 和 Blob 读写委托只在进程内传递。[请求契约](../../../src/Providers/Madorin.AI.Runtime.Providers.Abstractions/RuntimeProviderRequest.cs) · [请求控制字段](../../../src/Madorin.AI.Runtime.Contracts/Agent/ExpertRequestControl.cs)

### EventFrame（Worker → Runtime）

一次成功的纯文本调用可以只返回以下两帧。外层 `type` 选择 IPC 帧，内层 `event.type` 选择 Provider 事件。内外层均携带本次 `invocationId`，外层另带 `generation`。

```json
{"type":"event","invocationId":"inv-123","generation":"7fe3caa75395452292ab5b0dc5d86b3d","event":{"type":"text_delta","invocationId":"inv-123","delta":"你好"}}
```

```json
{"type":"event","invocationId":"inv-123","generation":"7fe3caa75395452292ab5b0dc5d86b3d","event":{"type":"invocation_completed","invocationId":"inv-123","finishReason":"stop"}}
```

| `event.type` | 除 `invocationId` 外的字段与含义 |
| --- | --- |
| `text_delta` | `delta` 为本次新增文本。 |
| `reasoning_delta` | `delta` 为思考增量，可附 `providerExtensions`。 |
| `reasoning_completed` | 当前思考段结束，调用仍可继续。 |
| `tool_call_delta` | `callId`、`name`、`argumentsDelta` 传递工具参数片段。 |
| `tool_call_complete` | `callId`、`toolId`、`name`、`argumentsJson` 描述完整工具调用，参数是 JSON 字符串。 |
| `usage_updated` | 可空的 `inputTokens`、`outputTokens` 及数值枚举 `accuracy`（0 未知、1 估算、2 精确）。 |
| `projection_adjusted` | `code`、`extensionNamespace`、`extensionName` 标识投影调整。 |
| `attachment_completed` | `blob` 和可选 `fileName`，引用必须已经在本次调用中获得写入确认。 |
| `invocation_completed` | 成功终态，携带 `finishReason`。 |
| `invocation_failed` | 失败终态，携带结构化 `error`。 |

Runtime 收到两种调用终态中的任意一种后关闭该调用的事件通道。工具调用完成、附件完成和思考段完成都可以出现在调用终态之前。[事件契约](../../../src/Providers/Madorin.AI.Runtime.Providers.Abstractions/RuntimeProviderEvent.cs) · [Runtime 帧接收逻辑](../../../src/Madorin.AI.Runtime.Server/ProviderWorkers/ProviderWorkerProcess.Reader.cs)

## 附件传输

附件字节独立于 `invoke` 和 `event` 传输。四种 Blob 帧都携带 `invocationId`、`generation`、`transferId`、`offset`。同一附件复用同一个 `transferId`，`offset` 以原始字节计，从 0 开始。输入和输出分别累计本次调用的附件字节数。`BlobReference` 包含 `blobId`、`length`、`sha256`、`contentType`、`accessScope`、`expiresAt`。[Blob 引用](../../../src/Madorin.AI.Runtime.Contracts/Blob/BlobReference.cs)

### 读取输入附件

1. Worker 发送 `blob.read`，携带请求消息中的完整 `blob` 和 `count`。Runtime 只允许本次消息所引用的未过期附件，包括嵌套 `tool_result` 中的引用。
2. 每次请求的 `count` 必须等于 `min(131072, blob.length - offset)`。同一调用一次只允许一个未完成的读取，确认上一块后按顺序继续。
3. Runtime 以 `blob.chunk` 回传相同的标识和 `offset`，以及 `data` 和 `endOfBlob`。成功时解码长度等于 `count`，恰好到末尾时 `endOfBlob` 为 `true`。零长度附件也交换一次，`count` 为 0。若响应含 `error`，本次读取失败。[输入读取器](../../../src/Providers/Madorin.AI.Runtime.Providers.WorkerHost/WorkerInputBlobResolver.cs) · [Runtime 读取校验](../../../src/Madorin.AI.Runtime.Server/ProviderWorkers/WorkerBlobInputLease.cs)

### 写入输出附件

Worker 为每次输出传输生成 32 位无连字符 GUID 作为 `transferId`，依次发送以下 `blob.write`。每一步都等待 `blob.write.ack`，核对调用、代次、传输 ID、`operation` 和 `offset`。响应含 `error` 时该步失败。

| `operation` | `offset`、`data` 及附加字段 |
| --- | --- |
| `begin` | `offset: 0`，`data: ""`。提供 `length`（总字节数）、`contentType`（不带参数的媒体类型）和 `sha256`（64 位十六进制摘要）。 |
| `chunk` | `offset` 为已确认字节数。发送非空 Base64 数据，解码后最多 128 KiB，且不能超过剩余长度。零长度附件跳过这一步。 |
| `complete` | `offset` 等于总长度，`data: ""`。Runtime 完成存储后，在 ACK 的 `blob` 中返回最终引用。 |

随后 Worker 用 `event.type = attachment_completed` 回传 ACK 中的完整 `blob`。若引用不在本次调用已确认的输出集合中，Runtime 以 `InvokeFailed` 结束调用。[输出写入器](../../../src/Providers/Madorin.AI.Runtime.Providers.WorkerHost/WorkerOutputBlobWriter.cs) · [Runtime 写入校验](../../../src/Madorin.AI.Runtime.Server/ProviderWorkers/WorkerBlobOutputLease.cs)

## 生命周期

| 阶段 | Runtime 与 Worker 的行为 |
| --- | --- |
| 启动 | Runtime 在 Worker 目录启动 `madorin-provider-<slug> --slug <slug>`（Windows 加 `.exe`），重定向三个标准流，设置 `DOTNET_EnableDiagnostics=0`。目录优先取 `MADORIN_PROVIDER_DIR`，再取当前进程目录，最后回退至应用基目录。 |
| 复用 | 复用已有进程前，Runtime 发送 `ping`，Worker 在 `pong.id` 中原样返回 `ping.id`。Runtime 最多等待 3 秒。 |
| 调用 | 握手后可并发处理不同的 `invocationId`。握手前收到 `invoke` 或收到与活动调用重复的 ID，WorkerHost 返回 `error`，错误码为 `InvokeFailed`。 |
| 取消 | Runtime 发 `cancel`，带 `invocationId` 和 `generation`。WorkerHost 取消匹配调用的令牌。省略代次时只按 ID 取消。取消路径抛出并由 WorkerHost 捕获的 `OperationCanceledException` 映射为 `invocation_failed`，错误码为 `InvokeFailed`。调用方停止枚举后可能收不到终态。 |
| 关闭 | 收到 `shutdown` 后，WorkerHost 取消活动调用并以 0 退出。Runtime 等待退出最多 2 秒，超时后尝试强制终止。 |
| 异常退出 | Runtime 将该 Worker 上仍活动的调用标记为 `ProviderWorkerExited`。后续请求按需重启。某 slug 在 30 秒内记录 3 次异常后熔断，直到 Runtime 重启。 |

连接凭据随 `invoke.connection` 进入 Worker。Worker 应避免把密钥、请求正文或原始响应写入诊断。Runtime 捕获 stderr 时会替换已知 API Key。[启动逻辑](../../../src/Madorin.AI.Runtime.Server/ProviderWorkers/ProviderWorkerProcess.Lifecycle.cs) · [调用与取消](../../../src/Madorin.AI.Runtime.Server/ProviderWorkers/ProviderWorkerProcess.IO.cs) · [崩溃熔断](../../../src/Madorin.AI.Runtime.Server/ProviderWorkers/ProviderWorkerCrashFuse.cs)

## 错误处理

`hello.rejected` 报告握手失败。握手后的 `error` 帧含 `code`、`message`，调用级错误应带 `invocationId` 和本次 `generation`。Runtime 丢弃代次不匹配的调用级错误，省略代次时按 ID 处理。省略 `invocationId` 的全局错误使该 Worker 的所有活动调用以 `ProviderWorkerExited` 失败。

| 出错位置 | 调用方观察到的结果 |
| --- | --- |
| 启动时找不到可执行文件、握手被拒绝或超时 | `ProviderWorkerUnavailable`。 |
| `connection.protocol` 映射不到当前 slug | Worker 返回 `error`，Runtime 映射为 `ProtocolMismatch`。 |
| 创建适配器失败、重复调用 ID | Worker 返回 `error`，Runtime 映射为 `InvokeFailed`。 |
| Runtime 写 `invoke` 时正文超过 16 MiB | 此次调用返回 `InvokeFailed`。 |
| Worker stdout 关闭、帧超过总长度限制或读取失败 | 活动调用返回 `ProviderWorkerExited`。 |

模型服务的失败通常通过 `event.type = invocation_failed` 返回。内层 `error` 包含 `code`、`category`、`message`、`isRetryable`，以及可选诊断信息 `providerDetails`、`diagnosticId`。`ProviderErrorFactory` 将 HTTP 401/403 映射为 `AuthenticationFailed`、429 映射为 `ProviderRateLimited`，超时异常映射为 `ProviderTimeout`，协议或 JSON 解析错误映射为 `ProviderProtocolError`，其余通常为 `ProviderRequestFailed`。可重试标记单独计算，涵盖 HTTP 408、409、429、5xx、超时及无状态码的 HTTP 故障。[错误映射](../../../src/Providers/Madorin.AI.Runtime.Providers.Abstractions/ProviderErrorFactory.cs)

## 实现与验证入口

C# Worker 可用 `ProviderWorkerStreams.Bind()` 取得标准流，用 `ProviderWorkerHost.RunWithBlobResolverAsync` 注入连接和输入附件读取器。WorkerHost 负责握手、分派、取消、写帧串行化和输出附件回写，适配器按调用创建。其他语言可按上面的帧边界、字段和时序实现相同接口。[OpenAI Worker 入口](../../../src/Providers/Madorin.AI.Runtime.Providers.OpenAI.Worker/Program.cs) · [调用执行逻辑](../../../src/Providers/Madorin.AI.Runtime.Providers.WorkerHost/ProviderWorkerHost.Invoke.cs)

仓库中有可对照的编解码和附件测试，分别覆盖帧边界、输入分块，以及输出引用经 Runtime 确认后才能发布的行为。[帧编解码测试](../../../tests/Madorin.AI.Runtime.Provider.Tests/ProviderWorkerFrameCodecTests.cs) · [输入附件测试](../../../tests/Madorin.AI.Runtime.Provider.Tests/WorkerBlobInputTests.cs) · [输出附件测试](../../../tests/Madorin.AI.Runtime.Provider.Tests/WorkerBlobOutputTests.cs)
