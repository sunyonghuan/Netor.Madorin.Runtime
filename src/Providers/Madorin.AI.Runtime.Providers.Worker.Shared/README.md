# Provider Worker Lite 共享最小件

本目录不包含独立工程，仅保存可被各 `*.Worker` 通过 `<Compile Include>` 链接编译的最小源码，避免复制维护。共享源码只依赖 BCL，不引用 `Madorin.AI.Runtime.Contracts`、`Providers.Abstractions`、`WorkerHost`、MEAI、OpenAI SDK 或 MAF。

| 文件 | 职责 |
| --- | --- |
| `WorkerFrames.cs` | 帧类型常量、`InvokeContext`（含输出附件缓冲上限、历史前缀长度与连接能力）、长度前缀帧读写 |
| `WorkerFrameReader.cs` | 扫描 invoke/ping/blob 帧，解析调用引用、历史边界、连接能力、blob 分片与写入确认，不构建整棵对象树 |
| `WorkerEventWriter.cs` | 直接写出宿主可识别的 event 帧 JSON |
| `WorkerBlobReader.cs` | 通过 blob.read 分片读取附件，校验长度/可选 SHA-256 并拼成 data URI |
| `WorkerBlobTransport.cs` | blob 分片响应与写入确认的记录及传输接口 |
| `WorkerBlobWriter.cs` | 通过 blob.write 的 `begin/chunk/complete` 分片写回输出附件并等待确认 |
| `WorkerInvocation.cs` | 单次调用的事件发送、取消、blob 路由与唯一终态控制 |
| `WorkerSession.cs` | 并发帧会话：单读循环分发 hello/ping/invoke/cancel/blob/shutdown，出站帧串行写入 |
| `WorkerToolNamePolicy.cs` | 工具名映射与回解析，语义与宿主 `ProviderToolNamePolicy` 对齐 |
| `ChatCompletionsProfile.cs` | 兼容与专用兼容 Worker 的 slug、协议、默认基址、认证、能力声明与端点模式 |
| `ChatCompletionsRequestBuilder.cs` | 将 Runtime 请求直接搬运为 Chat Completions JSON（消息、工具、附件、控制项、结构化输出），并执行历史/能力边界校验 |
| `ChatCompletionsClient.cs` | Chat Completions HTTP 调用（含 Azure deployment 端点与 `api-key` 认证）、SSE/非流式响应、工具/推理/usage/音频输出与错误归一 |
| `ChatCompletionsWorkerHost.cs` | 7 个 Chat Completions 系列 Worker 共用的启动、slug 校验、会话、能力错误映射与请求准备编排 |
| `ResponsesProfile.cs` | OpenAI Responses Worker 的 slug、协议、默认基址、认证默认值与 `hello.ok` 能力声明 |
| `ResponsesRequestBuilder.cs` | 将 Runtime 请求直接搬运为 Responses `input`、工具、附件、reasoning、结构化输出与请求控制，并校验历史/能力边界 |
| `ResponsesReasoningStore.cs` | 按 Provider 与 reasoning 文本缓存 Responses 加密签名，供同进程后续调用回传 |
| `ResponsesClient.cs` | Responses HTTP 调用、SSE/非流式事件投影、工具/推理/usage/图片输出与错误归一 |
| `ResponsesWorkerHost.cs` | OpenAI Responses Worker 的启动、slug 校验、会话、请求准备、投影调整与错误映射编排 |
| `AnthropicMessagesProfile.cs` | Anthropic Messages Worker 的 slug、协议、默认基址、API 版本与 `hello.ok` 能力声明 |
| `AnthropicMessagesRequestBuilder.cs` | 将 Runtime 请求搬运为 Messages JSON：system 提取、thinking 签名回传、tool_use/tool_result（含 base64 图片与文档）、tools 与控制项 |
| `AnthropicMessagesClient.cs` | Messages HTTP 调用（`x-api-key` + `anthropic-version`）、SSE/非流式解析、usage、finishReason 映射、thinking 签名进程内缓存，以及容器/代码执行结果文件的受限下载与附件写回 |
| `AnthropicMessagesWorkerHost.cs` | Anthropic Worker 的启动、slug 校验、会话、请求准备与错误映射编排 |

Worker 工程在 `.csproj` 中链接这些文件，例如：

```xml
<ItemGroup>
  <Compile Include="..\Madorin.AI.Runtime.Providers.Worker.Shared\*.cs" Link="Shared\%(Filename)%(Extension)" />
</ItemGroup>
```

当前 Chat Completions 系列共 7 个 Worker（OpenAI Compatible、Ollama、GLM、Kimi、Aliyun、Azure OpenAI、Gemini）；OpenAI Worker 走 Responses 路径并复用 `ResponsesWorkerHost`；Anthropic Worker 走 Messages 路径并复用 `AnthropicMessagesWorkerHost`。全部 10 个 Worker 均为零 `ProjectReference` 的 Lite Worker，不再有旧架构 Worker。
