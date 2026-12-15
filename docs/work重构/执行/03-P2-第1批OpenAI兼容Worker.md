# P2 第 1 批 OpenAI 兼容 Worker

> 文档状态：源码改写与离线测试完成；真实 API 与 AOT 体积待 P6 · 执行日期：2026-12-15
>
> 依据：[执行计划](./00-执行计划.md#p2) · [P1 公共最小件与协议核对](./02-P1-共享最小件与协议核对.md)
>
> 说明：本记录覆盖 OpenAI Compatible、Ollama、GLM 三个 Worker 的零依赖改写与离线验证；真实 Provider API 冒烟、Native AOT 发布与体积对比按执行计划在 P6 收口。

## 1. 结论摘要

- OpenAI Compatible、Ollama、GLM 三个 Worker 已改为零依赖 Lite Worker，删除对 `WorkerHost`、各自 Provider 库及 Contracts/Abstractions/MEAI/OpenAI SDK 的项目引用，仅保留 BCL 与 `Worker.Shared` 源码链接。
- 保留原产物名：`madorin-provider-openai-compatible`、`madorin-provider-ollama`、`madorin-provider-glm`，不改变宿主启动与清单约定。
- Chat Completions 请求构造、HTTP 调用、SSE/非流式搬运、附件读写、并发帧会话与通用入口已沉淀到 `Worker.Shared`，三个 Worker 的 `Program.cs` 只保留各自 profile 配置。
- `WorkerSession` 支持同一进程内并发调用与按 `invocationId` 路由 blob 帧；HTTP 使用无限超时，由调用方取消令牌控制长时间任务。
- 三个 Worker Release 构建均为 0 警告 0 错误；测试工程 Debug 构建 0 警告 0 错误；新增 `WorkerChatCompletionsTests` 19/19 通过；组合定向回归 126 通过、1 跳过、0 失败。
- 真实 Provider API 与 Native AOT 体积尚未验证，留待 P6；本轮不将离线通过表述为真实服务验收通过。

## 2. 实际修改路径

### 2.1 共享最小件

新增：

| 文件 | 职责 |
| --- | --- |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ChatCompletionsProfile.cs` | 声明 Worker 的 slug、协议名、默认基址、认证与 `hello.ok` 能力 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ChatCompletionsRequestBuilder.cs` | 直接搬运 Runtime 请求为 Chat Completions JSON，不构造领域对象树 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ChatCompletionsClient.cs` | Chat Completions HTTP、流式/非流式响应、工具、reasoning、usage、音频输出与错误归一 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ChatCompletionsWorkerHost.cs` | 三个 Worker 共用的启动、slug 校验、会话与请求准备编排 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerBlobTransport.cs` | 定义 blob 分片读响应与 `blob.write` 确认的传输记录及接口 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerBlobWriter.cs` | 通过 `blob.write` 的 `begin/chunk/complete` 分片写回输出附件并校验确认 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerInvocation.cs` | 单次调用的事件发送、取消、blob 分片/写入确认路由与唯一终态控制 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerSession.cs` | 并发帧会话：hello、ping、invoke、cancel、blob、shutdown 的单一读循环与串行写锁 |

修改：

| 文件 | 调整 |
| --- | --- |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerBlobReader.cs` | 支持按会话传输读取分片；校验附件 `length` 与可选 `sha256`，拒绝损坏缓存或坏哈希 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerFrameReader.cs` | 解析 `maximumBufferedBlobBytes`、调用引用、blob 分片与 blob 写入确认帧 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerFrames.cs` | `InvokeContext` 增加每次调用可缓冲输出附件上限 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerToolNamePolicy.cs` | 增加历史工具调用名称回退解析，供多轮工具消息复用 |

### 2.2 三个 Worker 项目

| Worker | 修改文件 | 调整 |
| --- | --- | --- |
| OpenAI Compatible | `Madorin.AI.Runtime.Providers.OpenAICompatible.Worker.csproj`、`Program.cs` | 删除旧项目引用，链接共享源码，补齐 AOT/裁剪配置；仅声明 OpenAI Compatible profile |
| Ollama | `Madorin.AI.Runtime.Providers.Ollama.Worker.csproj`、`Program.cs` | 同上；声明本地默认基址与可选认证 profile |
| GLM | `Madorin.AI.Runtime.Providers.GLM.Worker.csproj`、`Program.cs` | 同上；声明必填 API Key、默认 Bearer 认证 profile |

三个 `.csproj` 保持 `AssemblyName` 不变，并沿用 `ProviderWorker.props` 的版本、图标和元数据。

### 2.3 测试

新增 `tests/Madorin.AI.Runtime.Provider.Tests/WorkerChatCompletionsTests.cs`。测试工程继续通过既有 `ProjectReference` 与 `_ProviderWorkerOut` 路径加载三个 Worker，无需改项目接线。

## 3. 能力与协议搬运

### 3.1 Worker profile

| Worker / slug | 默认基址 | API Key | 认证头 | `hello.ok` 能力 |
| --- | --- | --- | --- | --- |
| OpenAI Compatible / `openai-compatible` | `https://api.openai.com/v1` | 必填 | 默认 `Authorization: Bearer`；头与方案可由连接配置覆盖 | `streaming`、`toolCalling`、`usage` |
| Ollama / `ollama` | `http://localhost:11434/v1` | 可选 | 未配置凭证时不发认证头；配置后按连接的头/方案发送 | `streaming`、`toolCalling`、`usage` |
| GLM / `glm` | 无默认值，必须由连接配置提供 | 必填 | 默认 `Authorization: Bearer` | `streaming`、`toolCalling`、`usage` |

三者均在 `hello.ok` 中声明 `ipcVersion=3`，不返回静态模型目录；模型 ID 按调用请求原样搬运。

### 3.2 请求搬运

- 顶层写入 `model`、`messages`、`stream`，流式请求按 profile 写入 `stream_options.include_usage=true`。
- 消息覆盖 `system`、`user`、`assistant`、`tool` 角色；assistant 历史保留正文与 `tool_calls`，不主动补写 `reasoning_content`，与 DeepSeek 的强制回传要求区分。
- 工具声明经 `ToolNamePolicy` 映射为 Provider 安全名称；后续工具调用与工具历史按当前目录映射或已存名称还原。
- 附件通过 `blob.read` 拉取后转为 `data:` URI，按类型映射为 `image_url`、`input_audio`、`file`；连续工具结果中的附件汇总为后续一条 user 多媒体消息。
- 透传 `temperature`、`max_tokens`、`top_p`、`frequency_penalty`、`presence_penalty`、`seed`、`stop`；支持 `tools` 与 `response_format` 的结构化输出 `json_schema`。
- 缺少必填 API Key、基址非法或请求无法构造时，在发起 HTTP 前返回失败终态。

### 3.3 响应搬运

- 同时支持 SSE 流式与非流式响应；`content` 映射为 `text_delta`，`reasoning_content`/`reasoning` 映射为 `reasoning_delta`。
- `tool_calls` 流式增量映射为 `tool_call_delta`，调用结束后发送 `tool_call_complete`，同时保留 Provider 名称并还原 Runtime `toolId`。
- `prompt_tokens`/`completion_tokens` 映射为 `usage_updated`；`finish_reason` 进入 `invocation_completed`。
- 输出音频按规范分片经 `blob.write` 写回，受 `MaximumBufferedBlobBytes` 配额约束，并通过 `attachment_completed` 交付。

### 3.4 HTTP、取消与错误

- 使用 `SocketsHttpHandler` 并开启自动解压；`HttpClient.Timeout` 设为无限，长任务不会因固定 10 分钟超时被 Worker 主动终止，取消由宿主调用令牌驱动。
- HTTP 错误只返回规范化状态与错误分类，不读取或回显上游响应体；401/429/503 分别映射认证失败、限流与 Provider 失败，并保持可重试标记与诊断 ID。
- 畸形 SSE、网络中断、流提前结束、输出落盘失败均转换为失败终态，不输出原始协议片段；单次调用失败后 Worker 会话仍可继续处理后续调用。

### 3.5 并发与附件

- 单一 stdin 读循环分发并发 invoke，每次调用拥有独立取消令牌和终态；出站帧由同一写锁串行化，避免帧交错。
- blob 分片与写入确认按 `invocationId`、`transferId`、offset 路由到对应调用，避免并发调用互相污染。
- 输入附件校验声明长度与可选 SHA-256；输出附件按 128 KiB 分片写入，并校验宿主逐片确认。

## 4. 验证证据

### 4.1 实际执行命令

```powershell
dotnet build src/Providers/Madorin.AI.Runtime.Providers.OpenAICompatible.Worker/Madorin.AI.Runtime.Providers.OpenAICompatible.Worker.csproj -c Release --no-restore
dotnet build src/Providers/Madorin.AI.Runtime.Providers.Ollama.Worker/Madorin.AI.Runtime.Providers.Ollama.Worker.csproj -c Release --no-restore
dotnet build src/Providers/Madorin.AI.Runtime.Providers.GLM.Worker/Madorin.AI.Runtime.Providers.GLM.Worker.csproj -c Release --no-restore
dotnet build tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-restore
dotnet test tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~WorkerChatCompletionsTests"
dotnet test tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~WorkerChatCompletionsTests|FullyQualifiedName~WorkerBlobOutputTests|FullyQualifiedName~WorkerBlobInputTests|FullyQualifiedName~ProviderWorkerProcessTests|FullyQualifiedName~ProviderWorkerIsolationTests|FullyQualifiedName~ProviderCompatiblePresetTests|FullyQualifiedName~OllamaProviderTests|FullyQualifiedName~DeepSeekWorkerProcessTests|FullyQualifiedName~WorkerSharedMinimalTests"
```

### 4.2 实际结果

- 三个 Worker Release 构建：均 0 警告、0 错误。
- Provider 测试工程 Debug 构建：0 警告、0 错误。
- `WorkerChatCompletionsTests`：19 通过、0 失败。
- 组合定向回归：126 通过、1 跳过、0 失败；跳过项为既有 `ConfiguredLocalOllama_ReturnsTerminalEvent`，原因是本机未启用可配置的本地 Ollama 服务，不属于本次失败。

### 4.3 覆盖矩阵

| 能力 | 覆盖内容 | 证据 |
| --- | --- | --- |
| 三 Worker 进程链路 | `/v1/chat/completions` 端点、流式文本/推理/usage、默认认证头、Ollama 无认证 | `WorkerChatCompletionsTests` |
| 认证与请求头 | Ollama 自定义认证头与方案、OpenAI Compatible 自定义 User-Agent | `WorkerChatCompletionsTests` |
| 非流式 | `stream=false`、文本、工具调用、usage、`stream_options` 不写出 | `WorkerChatCompletionsTests` |
| 工具调用 | 工具名短名化、流式增量、完成事件、`toolId` 回解析 | `WorkerChatCompletionsTests` |
| 多轮历史 | assistant 工具历史不强制补写 `reasoning_content` | `WorkerChatCompletionsTests` |
| 请求控制与结构化输出 | 温度/采样/惩罚/seed/stop、`max_tokens`、`response_format` JSON Schema | `WorkerChatCompletionsTests` |
| HTTP 失败与稳定存活 | 401/429/503 分类、可重试标记、诊断 ID、不泄漏响应体；畸形流失败后继续调用 | `WorkerChatCompletionsTests` |
| 认证前置校验 | OpenAI Compatible、GLM 缺失 API Key 时不发起 HTTP | `WorkerChatCompletionsTests` |
| 附件输入 | 图片、PDF、音频、工具结果附件、空/大/损坏附件、并发调用隔离、取消后继续调用 | `WorkerBlobInputTests` |
| 附件输出与配额 | 音频分片写入、调用配额、取消/非法传输不发布、帧长度约束 | `WorkerBlobOutputTests` |
| 共享协议回归 | 帧编解码、事件字段、DeepSeek 与隔离/预设/进程测试 | `WorkerSharedMinimalTests`、`DeepSeekWorkerProcessTests`、`ProviderWorkerProcessTests` 等 |

## 5. 未验证项与后续

- 三个 Worker 均未执行真实 Provider API；GLM、Ollama 当前缺少可用配置/本地服务，OpenAI Compatible 未做真实冒烟，留到 P6 使用主程序 CLI 拉起 Worker 验证。
- 尚未执行这三个 Worker 的 Release Native AOT 发布与体积测量；AOT 警告与包体对比留到 P6。
- OpenAI Compatible 的渠道差异（如高级采样参数、`stream_options.include_usage` 兼容性）以及 GLM 实际字段差异尚未通过真实端点复核；当前 profile 只冻结基址、认证与 usage 流式开关。
- P3 将处理 Kimi、Aliyun、Azure OpenAI、Gemini；本轮不混入其改写。

## 6. P2 任务核对

| 序号 | 任务 | 状态 |
| --- | --- | --- |
| 2.1 | 改写 OpenAICompatible Worker 为零依赖 | 已完成源码与离线测试 |
| 2.2 | 改写 Ollama Worker，复用 OpenAI 兼容搬运器 | 已完成源码与离线测试 |
| 2.3 | 改写 GLM Worker，核对智谱字段差异 | 已完成零依赖改写；真实字段差异待 P6 复核 |
| 2.4 | 切换三个 Worker 的测试接线并跑定向测试 | 已完成；沿用既有接线并刷新输出，19 + 组合回归通过 |
