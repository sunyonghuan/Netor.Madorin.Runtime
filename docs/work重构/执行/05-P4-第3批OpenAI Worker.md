# P4 第 3 批 OpenAI Worker

> 文档状态：源码改写与离线测试完成；真实 API 与 AOT 体积待 P6 · 执行日期：2026-12-15
>
> 依据：[执行计划](./00-执行计划.md#p4) · [P1 公共最小件与协议核对](./02-P1-共享最小件与协议核对.md) · [P3 第 2 批专用兼容 Worker](./04-P3-第2批专用兼容Worker.md)
>
> 说明：本记录覆盖 OpenAI Worker 的 Responses API 零依赖搬运改造与离线验证；真实 OpenAI API 冒烟、Native AOT 发布与体积对比仍按执行计划在 P6 收口。

## 1. 结论摘要

- OpenAI Worker 已改为零依赖 Lite Worker，删除 `Providers.WorkerHost`、`Providers.OpenAI` 及传递的 Contracts/Abstractions/MEAI/OpenAI SDK 项目引用，仅保留 BCL 与 `Worker.Shared` 源码链接。
- 保留原产物名 `madorin-provider-openai`，不改变宿主启动、slug 与 manifest 文件名约定。
- Worker 只搬运 Responses API：`POST {baseUrl}/responses`，覆盖流式/非流式、文本、reasoning、工具调用、usage、附件输入、图片输出、结构化输出与请求控制；Chat Completions 渠道继续归 OpenAI Compatible。
- `ResponsesClient` 补齐 HTTP、SSE、工具参数乱序补齐、reasoning 加密内容回传、图片配额预检、错误归一与长任务无限超时；Worker 保持单进程并发调用与会话存活。
- OpenAI Worker Release 构建 0 警告 0 错误；Provider 测试工程 Debug 构建 0 警告 0 错误；`WorkerResponsesTests` 35/35 通过；组合定向回归 277 通过、1 跳过、0 失败。
- 全量测试实际执行 793 项：通过 765、失败 2、跳过 26。两个失败均为既有脚本解释器环境问题（Python 不可用、Git Bash 路径分隔符丢失），与 P4 改动无关。
- 真实 OpenAI API 与 Native AOT 发布尚未验证，留待 P6；本批不把离线通过表述为真实服务验收通过。

## 2. 实际修改路径

### 2.1 OpenAI Worker 项目

| 文件 | 调整 |
| --- | --- |
| `src/Providers/Madorin.AI.Runtime.Providers.OpenAI.Worker/Madorin.AI.Runtime.Providers.OpenAI.Worker.csproj` | 删除旧 `WorkerHost`、`OpenAI` 项目引用；改为 `<Compile Include>` 链接 `Worker.Shared` 源码；补齐 Release/AOT/裁剪/无调试符号与警告即错误配置 |
| `src/Providers/Madorin.AI.Runtime.Providers.OpenAI.Worker/Program.cs` | 入口收敛为 `ResponsesWorkerHost.RunAsync`，仅声明 OpenAI Responses profile |

### 2.2 共享 Responses 搬运件

前置提交已落盘、与本批共同构成 P4 的共享文件：

| 文件 | 职责 |
| --- | --- |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ResponsesProfile.cs` | OpenAI Worker 的 slug、协议、默认基址、认证默认值、`hello.ok` 能力声明 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ResponsesRequestBuilder.cs` | Runtime 请求到 Responses `input`、工具、请求控制、结构化输出、附件与 reasoning 的字段搬运及能力边界校验 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ResponsesReasoningStore.cs` | 进程内按 Provider 与 reasoning 文本缓存加密签名，供后续调用回传 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ResponsesWorkerHost.cs` | 启动、slug 校验、会话、请求准备、投影调整事件与错误归一 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerEventWriter.cs` | 增加 `projection_adjusted` 与未知精度 `usage_updated` 写出 |

本批新增：

| 文件 | 职责 |
| --- | --- |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ResponsesClient.cs` | Responses HTTP 调用、SSE/非流式事件投影、工具/推理/usage/图片输出、错误分类与资源上限 |

### 2.3 测试

| 文件 | 调整 |
| --- | --- |
| `tests/Madorin.AI.Runtime.Provider.Tests/WorkerResponsesTests.cs` | 新增 24 个测试方法（35 个用例），覆盖 P4 请求、流式/非流式、工具、reasoning、附件、图片、错误与边界 |
| `tests/Madorin.AI.Runtime.Provider.Tests/ConnectedRuntimeCompactionTests.cs` | 预算断言兼容 Chat Completions 的 `max_tokens` 与 `max_completion_tokens`，校验压缩请求仍透传 512 预算 |
| `tests/Madorin.AI.Runtime.Provider.Tests/StandaloneProviderFactoryTests.cs` | 适配 OpenAI Worker 按连接配置发送自定义认证头与方案 |
| `tests/Madorin.AI.Runtime.Provider.Tests/SkillsCatalogTests.cs` | `demo` 技能定位不再使用全目录 `.Single()`，避免本机真实全局技能目录污染隔离测试 |

## 3. 能力与协议搬运

### 3.1 Worker profile

| 项目 | 取值 |
| --- | --- |
| Protocol / slug | `OpenAI` / `openai` |
| 默认端点 | `https://api.openai.com/v1` + `/responses` |
| API Key | 必填 |
| 默认认证 | `Authorization: Bearer {apiKey}`；连接配置可覆盖认证头与方案 |
| User-Agent | 默认 `Madorin-AI-Runtime/1.0`，连接配置可覆盖 |
| `hello.ok` 能力 | `streaming`、`toolCalling`、`vision`、`structuredOutput`、`reasoning`、`files`、`usage`；`remoteCancellation=false` |

`hello.ok` 不声明静态模型目录，模型 ID 按 invoke 请求原样搬运；连接配置的 `capabilities` 存在时优先于 profile 默认能力。

### 3.2 请求搬运

- 顶层写入 `model`、`input`、`tools`、`text.format`、请求控制、`stream`、`store=false` 与 `include=["reasoning.encrypted_content"]`。
- `system`/`developer` 映射为对应 role 的 `message`；用户文本映射为 `input_text`；图片与 PDF 分别映射为 `input_image` 与 `input_file`，附件通过 `blob.read` 分片读取。
- assistant 文本写 `output_text`；历史工具调用写 `function_call`（`call_id`、`name`、`arguments`）；工具结果写 `function_call_output`，纯文本结果折叠为字符串，包含附件时转为内容数组。
- `temperature`、`maxTokens -> max_output_tokens`、`top_p` 透传；Responses 不支持的 `frequency_penalty`、`presence_penalty`、`seed`、`stop` 不写出。
- 工具声明写 `type=function` 并复用 `ToolNamePolicy` 做安全名映射，支持 `MaxTools` 截断；负数 `MaxTools` 在 HTTP 前失败。
- 结构化输出写 `text.format={type:"json_schema",name,description,strict:true,schema}`。
- 附件媒体类型在读取 Blob 前统一校验；Responses 没有线缆编码的媒体返回不可重试失败，不读取附件、不发起 HTTP。
- `historyMessageCount` 校验为消息数组的合法前缀；当前调用中禁用的 reasoning/tool_calling 返回 `CapabilityNotSupported`。

### 3.3 reasoning 与能力边界

- `reasoning` 历史块写为 Responses `reasoning` item，保留 `summary` 文本；启用 `reasoning.encrypted_content` 后由 Worker 回传加密签名。
- 当前 Worker 进程内按 Provider 与 reasoning 文本缓存加密签名，后续调用无需把签名写入普通文本事件即可回传；`provider.openai/reasoning.signature` 扩展优先于缓存。
- 外来 Provider 扩展不会发往 OpenAI，改为发送 `projection_adjusted` 事件；历史前缀中的 reasoning 在能力关闭时被过滤。
- 加密签名缓存沿用旧适配器的进程内模式，Worker 重启后的跨进程恢复不在本批覆盖范围，真实端点如要求跨重启回传需在 P6 复核。

### 3.4 响应搬运

- 同时支持 SSE 与单个 JSON 响应；流式文本事件映射为 `text_delta`，reasoning summary/text 事件映射为 `reasoning_delta`。
- 文本与 reasoning 在 `*.delta` 与 `*.done` 间去重补齐；工具参数先到而 `output_item.added` 元数据后到时，元数据到达后立即补发暂存增量。
- 工具调用支持增量与仅在 `output_item.done`/`response.completed` 出现的兜底路径；调用结束发送一次 `tool_call_complete` 并回解析 Runtime `toolId`。
- `input_tokens`/`output_tokens` 映射为 `usage_updated`（Exact）；缺失 usage 时发送 Unknown 精度事件；流提前结束但有增量时发送 `stream_ended_without_finish_reason` 投影调整并以 `stop` 收口。
- `incomplete_details.reason` 映射 `max_output_tokens -> length`、`content_filter -> content_filter`、其他为 `stop`；存在工具调用时完成原因为 `tool_calls`。
- `image_generation_call` 的 Base64 结果按字节配额预检后再解码、检测 PNG/JPEG/WEBP 类型并经 `blob.write` 分片落盘；超配额在调用输出存储前失败。

### 3.5 HTTP、取消与错误

- 使用 `SocketsHttpHandler` 自动解压，`HttpClient.Timeout` 设为无限，长任务由调用方取消令牌控制；不因固定 10 分钟超时主动终止。
- API Key 缺失、Base URL 非绝对地址/非 HTTP(S)/含 query 或 fragment 时在 HTTP 前失败。
- 401/429/503 分别映射认证失败、限流与 Provider 失败，保留可重试标记、诊断 ID，不读取或回显上游响应体与密钥。
- 畸形事件、空流、`response.failed`/`error` 转为规范失败终态；单次调用失败后 Worker 会话继续处理后续调用。
- 输出图片处理失败、畸形 Base64、超配额与禁用媒体均转为不可重试的协议或请求失败，不泄漏原始响应片段。

### 3.6 并发与附件

- 复用 `WorkerSession` 的单读循环、按 `invocationId` 分发与串行写锁，支持同一 Worker 进程内并发调用。
- 输入附件通过 `blob.read` 分片读取并校验长度/哈希；输出图片通过 `blob.write` 分片写回，单次调用配额独立计算。

## 4. 验证证据

### 4.1 实际执行命令

```powershell
dotnet build src/Providers/Madorin.AI.Runtime.Providers.OpenAI.Worker/Madorin.AI.Runtime.Providers.OpenAI.Worker.csproj -c Release --no-restore -v q
dotnet build tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-restore -v q
dotnet test tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~WorkerResponsesTests" -v q
dotnet test tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~ConnectedRuntimeCompactionTests.HostRegistryWorkerHttp_ManualSummarySurvivesTurnsRecompactionAndRestart|FullyQualifiedName~SkillsCatalogTests.WorkspaceSourceWinsAndRefreshDoesNotMutateOldSnapshot|FullyQualifiedName~StandaloneProviderFactoryTests.Create_ConfiguredProfile_ReusesCorrectAdapterAndForwardsConfiguration" -v q
dotnet test tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~ProviderConformanceTests|FullyQualifiedName~ProviderCompletionTests|FullyQualifiedName~NonStreamingSummaryTests|FullyQualifiedName~ExpertRequestControlTests|FullyQualifiedName~ProviderWorker|FullyQualifiedName~WorkerResponsesTests|FullyQualifiedName~WorkerBlobInputTests|FullyQualifiedName~WorkerBlobOutputTests|FullyQualifiedName~WorkerChatCompletionsTests|FullyQualifiedName~WorkerDedicatedCompatibleTests|FullyQualifiedName~ProviderAttachmentDeliveryTests|FullyQualifiedName~ToolAttachmentRequestTests|FullyQualifiedName~LongTaskReliabilityTests|FullyQualifiedName~ConnectedRuntimeCompactionTests|FullyQualifiedName~StandaloneProviderFactoryTests|FullyQualifiedName~SkillsCatalogTests" -v q
dotnet test tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-build -v q
```

### 4.2 实际结果

- OpenAI Worker Release 构建：0 警告、0 错误。
- Provider 测试工程 Debug 构建：0 警告、0 错误。
- `WorkerResponsesTests`：35 通过、0 失败、0 跳过。
- 三个回归适配用例：5 通过、0 失败。
- 组合定向回归：277 通过、1 跳过、0 失败。
- 全量测试：总计 793，通过 765、失败 2、跳过 26。两个失败均为既有环境问题：
  - `SkillScriptRunnerTests.SupportedInterpreterExecutesUnicodePathAndArgumentArray (".py")`：退出码 9009，本机没有可用 Python 解释器。
  - `SkillScriptRunnerTests.SupportedInterpreterExecutesUnicodePathAndArgumentArray (".sh")`：退出码 127，Git Bash 收到被 Windows 路径分隔符破坏的脚本路径。
- 上述两个失败与 P4 文件无交集；除这两项外，全量测试无其他失败。

### 4.3 覆盖矩阵

| 能力 | 覆盖内容 | 证据 |
| --- | --- | --- |
| 进程链路与请求 | `/v1/responses`、默认 Bearer、自定义认证头/方案、User-Agent、请求控制、工具与 `json_schema` 结构化输出 | `WorkerResponsesTests` |
| 流式/非流式 | 文本、reasoning、工具调用、usage、完成原因、`response.completed` 兜底输出 | `WorkerResponsesTests` |
| 工具调用 | 流式增量、仅完成项兜底、完整参数、工具名映射、`toolId` 回解析、`MaxTools`、参数先于元数据到达 | `WorkerResponsesTests` |
| 历史与附件 | system/user/assistant/tool 历史、文本/工具结果、图片/PDF 输入、附件读取前媒体编码校验 | `WorkerResponsesTests` |
| reasoning | 加密签名进程内回传、自有签名优先、外来扩展投影调整、禁用 reasoning 的历史过滤与当前拒绝 | `WorkerResponsesTests` |
| 图片输出 | PNG/JPEG/WEBP 检测、Base64 解码前配额预检、分片写回、超配额不触达存储 | `WorkerResponsesTests` |
| 失败与稳定存活 | 401/429/503、无响应体泄漏、缺失 API Key、非法 Base URL、畸形/空/失败流、后续调用恢复 | `WorkerResponsesTests` |
| 宿主与回归 | OpenAI 自定义认证配置透传、上下文压缩预算透传、技能目录隔离、既有 Worker/Provider 回归 | `StandaloneProviderFactoryTests`、`ConnectedRuntimeCompactionTests`、`SkillsCatalogTests` 与组合回归 |

## 5. 未验证项与后续

- 未执行真实 OpenAI Responses API 冒烟；真实凭据、模型与端点验证留到 P6。
- 未执行 OpenAI Worker 的 Release Native AOT 发布与体积测量；AOT 警告与包体对比留到 P6。
- 未切换 `build/provider-workers.json` 与发布清单；按计划在 P6 统一接线并用正式发布产物复测。
- 当前 OpenAI 协议只走 Responses API；若本机配置中的 OpenAI 条目实际指向 Chat Completions 风格代理（如 `/api/v3`），P6 应改用 `openai-compatible` 配置，不在本 Worker 混入第二套协议。
- P5 将处理 Anthropic 原生 Messages API；本轮不混入其改写。

## 6. P4 任务核对

| 序号 | 任务 | 状态 |
| --- | --- | --- |
| 4.1 | 按 P1 定稿范围改写 OpenAI Worker（Responses API 为主，确认 Chat Completions 边界） | 已完成零依赖改写与 Release 构建 |
| 4.2 | 核对工具、reasoning、usage 与结构化输出字段 | 已完成字段搬运、能力边界与离线回归 |
| 4.3 | 切换测试接线并跑定向测试 | 已完成；35 项 P4 用例与 277 项组合回归通过 |
