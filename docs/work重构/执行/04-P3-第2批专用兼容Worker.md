# P3 第 2 批专用兼容 Worker

> 文档状态：源码改写与离线测试完成；真实 API 与 AOT 体积待 P6 · 执行日期：2026-12-15
>
> 依据：[执行计划](./00-执行计划.md#p3) · [P1 公共最小件与协议核对](./02-P1-共享最小件与协议核对.md) · [P2 第 1 批 OpenAI 兼容 Worker](./03-P2-第1批OpenAI兼容Worker.md)
>
> 说明：本记录覆盖 Kimi、Aliyun、Azure OpenAI、Gemini 四个专用兼容 Worker 的零依赖改写与离线验证；真实 Provider API 冒烟、Native AOT 发布与体积对比按执行计划在 P6 收口。

## 1. 结论摘要

- Kimi、Aliyun、Azure OpenAI、Gemini 四个 Worker 已改为零依赖 Lite Worker，删除 `WorkerHost` 与各自 Provider 项目引用，仅保留 BCL 与 `Worker.Shared` 源码链接。
- 保留原产物名：`madorin-provider-kimi`、`madorin-provider-aliyun`、`madorin-provider-azure-openai`、`madorin-provider-gemini`，不改变宿主启动与清单约定。
- 共享 Chat Completions 搬运器扩展了专用兼容能力：Kimi thinking/partial/工具上限/空文本过滤、Aliyun `video_url` 与 10 MB 预检、Azure deployment 端点与 `api-key` 认证、Gemini 默认兼容基址。
- 补齐能力边界：解析 `historyMessageCount` 与 `connection.capabilities`，历史 reasoning 按能力过滤，当前调用不支持 reasoning/tool_calling 时在附件读取与 HTTP 前返回 `CapabilityNotSupported`。
- 7 个已改写 Lite Worker（P2 + P3）串行 Release 构建均为 0 警告 0 错误；测试工程 Debug 构建 0 警告 0 错误。
- `WorkerDedicatedCompatibleTests` 15/15 通过，`WorkerChatCompletionsTests` 19/19 通过；核心回归集合 117 项通过、0 失败；扩展回归 111 项通过、3 项既有环境跳过、0 失败。
- 真实 Provider API 与 Native AOT 体积尚未验证，留待 P6；本批不新增静态模型目录，模型 ID 仍按连接配置与调用请求原样搬运。

## 2. 实际修改路径

### 2.1 共享最小件

修改：

| 文件 | 调整 |
| --- | --- |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerFrames.cs` | 增加连接能力子集 `InvokeCapabilities`；`InvokeContext` 增加 `ConnectionCapabilities` 与 `HistoryMessageCount` |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerFrameReader.cs` | 解析 invoke 顶层 `historyMessageCount` 与 `connection.capabilities`（`reasoning`、`toolCalling`），不展开完整对象树 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/WorkerEventWriter.cs` | `FailedWithMessage` 增加可选 `category`，能力错误输出 `CapabilityNotSupported` / `capability` |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ChatCompletionsProfile.cs` | 增加 thinking 注入、assistant `partial`、空 text 过滤、默认工具上限、认证默认值、Azure deployment 模式、默认 API 版本、视频 `video_url` 与内联上限 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ChatCompletionsRequestBuilder.cs` | 支持 profile 专用字段搬运；增加历史边界与当前调用能力校验；视频在读取 Blob 前预检；错误文案与旧 10 MB 限制对齐 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ChatCompletionsClient.cs` | 支持标准与 Azure deployment 端点、`api-key` 认证、默认/覆盖 `api-version` 与 BaseUrl 校验 |
| `src/Providers/Madorin.AI.Runtime.Providers.Worker.Shared/ChatCompletionsWorkerHost.cs` | 将能力边界失败映射为 `CapabilityNotSupported` 终态，位于通用请求失败之前 |

### 2.2 四个 Worker 项目

| Worker / slug | 修改文件 | 调整 |
| --- | --- | --- |
| Kimi / `kimi` | `Madorin.AI.Runtime.Providers.Kimi.Worker.csproj`、`Program.cs` | 删除旧项目引用，链接共享源码，补齐 AOT/裁剪配置；声明 Kimi profile |
| Aliyun / `aliyun` | `Madorin.AI.Runtime.Providers.Aliyun.Worker.csproj`、`Program.cs` | 同上；声明 DashScope 兼容基址与视频限制 profile |
| Azure OpenAI / `azure-openai` | `Madorin.AI.Runtime.Providers.AzureOpenAI.Worker.csproj`、`Program.cs` | 同上；声明 deployment 端点、`api-key` 与默认 API 版本 |
| Gemini / `gemini` | `Madorin.AI.Runtime.Providers.Gemini.Worker.csproj`、`Program.cs` | 同上；声明 Gemini OpenAI 兼容基址 profile |

四个 `.csproj` 均保持 `AssemblyName` 不变，并沿用 `ProviderWorker.props` 的版本、图标和元数据。

### 2.3 测试

| 文件 | 调整 |
| --- | --- |
| `tests/Madorin.AI.Runtime.Provider.Tests/WorkerDedicatedCompatibleTests.cs` | 新增 10 个测试方法（15 个用例），覆盖四个 Worker 的端点/认证/协商能力、Azure 参数校验、缺失 API Key、Kimi thinking/partial/空文本/工具上限、Aliyun 视频限制与连接能力覆盖 |
| `tests/Madorin.AI.Runtime.Provider.Tests/WorkerBlobInputTests.cs` | 历史 reasoning 边界用例补充断言：当前调用 reasoning 返回 `CapabilityNotSupported` / `capability` / 不可重试 |
| `tests/Madorin.AI.Runtime.Provider.Tests/WorkerChatCompletionsTests.cs` | assistant 历史 reasoning 用例显式设置 `HistoryMessageCount = 3`，与历史边界语义一致 |

## 3. 能力与协议搬运

### 3.1 Worker profile

| Worker / slug | 默认基址 | API Key | 认证 | `hello.ok` 能力 | 专属规则 |
| --- | --- | --- | --- | --- | --- |
| Kimi / `kimi` | `https://api.moonshot.cn/v1` | 必填 | `Authorization: Bearer` | `streaming`、`toolCalling`、`reasoning`、`usage` | 顶层注入 `thinking={"type":"enabled"}`；带 `tool_calls` 的 assistant 写 `partial=true`；省略空白 text part；工具默认上限 128 |
| Aliyun / `aliyun` | `https://dashscope.aliyuncs.com/compatible-mode/v1` | 必填 | `Authorization: Bearer` | `streaming`、`toolCalling`、`usage` | 视频使用 `video_url`；内联视频在读取 Blob 前按 10 MB 编码上限预检 |
| Azure OpenAI / `azure-openai` | 无默认值，必须由连接配置提供 | 必填 | `api-key`（无 scheme，不发 `Authorization`） | `streaming`、`toolCalling`、`usage` | `{baseUrl}/openai/deployments/{modelId}/chat/completions?api-version=...`；默认 `2024-10-21`；拒绝带 query/fragment 的 BaseUrl 与非法 api-version |
| Gemini / `gemini` | `https://generativelanguage.googleapis.com/v1beta/openai` | 必填 | `Authorization: Bearer` | `streaming`、`toolCalling`、`usage` | 继续走 OpenAI 兼容 Chat Completions，不改为原生 `generateContent` |

四者均在 `hello.ok` 中声明 `ipcVersion=3`，不返回静态模型目录；模型 ID 按调用请求原样搬运。连接配置的 `capabilities` 若存在，优先于 profile 默认能力。

### 3.2 能力边界与历史投影

- `InvokeFrame.historyMessageCount` 表示请求消息数组的规范历史前缀；Worker 在构造上游请求前校验范围 `[0, messages.length]`。
- 对于历史前缀中的 reasoning，`ChatCompletionsRequestBuilder` 不写入上游 assistant 消息，也不补写 `reasoning_content`；带附件的历史消息中遇到 reasoning 块按过滤处理。
- 对于当前调用部分（索引不早于 `historyMessageCount`），当有效能力不支持 reasoning 或 tool_calling 时，在读取附件与发起 HTTP 之前返回 `CapabilityNotSupported`；错误类别为 `capability`，不可重试。
- 连接配置可通过 `connection.capabilities.reasoning` / `toolCalling` 覆盖 Worker profile 默认值；未提供时回落 profile（Kimi 默认支持 reasoning，其余 Chat Completions Worker 默认不支持）。
- 历史工具协议修复（孤立 tool 结果、非相邻 tool 结果等）仍由既有 Provider 兼容逻辑承担；Lite Worker 本批只补齐与 `historyMessageCount` 直接相关的 reasoning/能力边界。

### 3.3 请求、响应与长任务

- 顶层写入 `model`、`messages`、`stream`、`stream_options.include_usage`；透传采样、惩罚、`seed`、`stop`、工具与结构化输出。
- 响应继续支持 SSE 流式与非流式，映射文本、reasoning、工具增量和完成、usage、输出附件；异常流与 HTTP 错误按既有分类返回终态。
- HTTP 超时保持无限，由调用方取消令牌控制长任务；本次未调整超时策略。

## 4. 验证证据

### 4.1 实际执行命令

```powershell
# 7 个 Lite Worker 串行 Release 构建（P2 的 3 个 + P3 的 4 个）
foreach ($p in @(
  'src/Providers/Madorin.AI.Runtime.Providers.OpenAICompatible.Worker/Madorin.AI.Runtime.Providers.OpenAICompatible.Worker.csproj',
  'src/Providers/Madorin.AI.Runtime.Providers.Ollama.Worker/Madorin.AI.Runtime.Providers.Ollama.Worker.csproj',
  'src/Providers/Madorin.AI.Runtime.Providers.GLM.Worker/Madorin.AI.Runtime.Providers.GLM.Worker.csproj',
  'src/Providers/Madorin.AI.Runtime.Providers.Kimi.Worker/Madorin.AI.Runtime.Providers.Kimi.Worker.csproj',
  'src/Providers/Madorin.AI.Runtime.Providers.Aliyun.Worker/Madorin.AI.Runtime.Providers.Aliyun.Worker.csproj',
  'src/Providers/Madorin.AI.Runtime.Providers.AzureOpenAI.Worker/Madorin.AI.Runtime.Providers.AzureOpenAI.Worker.csproj',
  'src/Providers/Madorin.AI.Runtime.Providers.Gemini.Worker/Madorin.AI.Runtime.Providers.Gemini.Worker.csproj'
)) { dotnet build $p -c Release --no-restore -v q }

dotnet build tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-restore -v q

dotnet test tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~WorkerDedicatedCompatibleTests|FullyQualifiedName~WorkerChatCompletionsTests|FullyQualifiedName~WorkerBlobInputTests|FullyQualifiedName~WorkerBlobOutputTests|FullyQualifiedName~ProviderWorkerProcessTests|FullyQualifiedName~ProviderWorkerIsolationTests|FullyQualifiedName~WorkerSharedMinimalTests|FullyQualifiedName~DeepSeekWorkerProcessTests" -v q

dotnet test tests/Madorin.AI.Runtime.Provider.Tests/Madorin.AI.Runtime.Provider.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~ProviderCompatiblePresetTests|FullyQualifiedName~OllamaProviderTests|FullyQualifiedName~ProviderMediaAttachmentTests|FullyQualifiedName~AliyunProviderTests|FullyQualifiedName~AzureOpenAIProviderTests|FullyQualifiedName~DedicatedOpenAICompatibleProviderToolTests|FullyQualifiedName~ProviderWorkersManifestTests|FullyQualifiedName~ProviderWorkerFrameCodecTests|FullyQualifiedName~NonStreamingSummaryTests|FullyQualifiedName~ExpertRequestControlTests|FullyQualifiedName~ProviderWorkerLifecycleTests|FullyQualifiedName~ProviderWorkerCrashFuseTests" -v q
```

### 4.2 实际结果

- 7 个 Lite Worker Release 构建：全部 0 警告、0 错误。
- Provider 测试工程 Debug 构建：0 警告、0 错误。
- `WorkerDedicatedCompatibleTests`：15 通过、0 失败。
- `WorkerChatCompletionsTests`：19 通过、0 失败。
- 核心回归集合：117 通过、0 失败。
- 扩展回归集合：111 通过、3 跳过、0 失败；跳过项为 `ConfiguredDashScope_ReturnsTerminalEvent`、`ConfiguredAzureOpenAI_ReturnsTerminalEvent`、`ConfiguredLocalOllama_ReturnsTerminalEvent`（本机未启用对应真实配置/服务）。

### 4.3 覆盖矩阵

| 能力 | 覆盖内容 | 证据 |
| --- | --- | --- |
| 四 Worker 进程链路 | Kimi/Aliyun/Gemini 兼容端点与 Bearer；Azure deployment 路径/query/`api-key`；协商能力 | `WorkerDedicatedCompatibleTests` |
| Azure 参数校验 | 带 query/fragment BaseUrl、非法及超长 api-version 在 HTTP 前失败 | `WorkerDedicatedCompatibleTests` |
| 认证前置校验 | 四个 Worker 缺失 API Key 不发起 HTTP | `WorkerDedicatedCompatibleTests` |
| Kimi 专属字段 | `thinking` 注入、assistant `partial`、空 text 过滤；默认 128 截断、显式上限覆盖、0 不截断、负数拒绝 | `WorkerDedicatedCompatibleTests` |
| Aliyun 视频限制 | 超大内联视频在读取 Blob 与 HTTP 前失败，错误含 10 MB 说明 | `WorkerDedicatedCompatibleTests` |
| 能力边界 | 历史 reasoning 过滤；当前 reasoning 拒绝并返回 `CapabilityNotSupported`；连接能力覆盖 reasoning；禁用 tool_calling 时拒绝当前工具调用 | `WorkerBlobInputTests`、`WorkerDedicatedCompatibleTests` |
| 兼容回归 | 流式/非流式、工具、附件、并发调用、Blob 输出、DeepSeek 与宿主进程隔离 | 核心回归 117 项；扩展回归 111 项 |

## 5. 未验证项与后续

- Kimi、Aliyun 虽有本机配置，但本批未执行真实在线 API 冒烟；Azure OpenAI、Gemini 当前缺少真实测试配置，留待 P6 补齐或标记未验证。
- 四个 Worker 尚未执行 Release Native AOT 发布与体积测量；AOT 警告与包体对比留到 P6。
- 模型目录在线查询未在 Lite Worker 中新增代理；按 P1 基线省略静态 `models`，P6 真实测试前复核宿主侧模型目录路径是否需要补充。
- P4 将处理 OpenAI Worker（Responses API）；本轮不混入其改写。

## 6. P3 任务核对

| 序号 | 任务 | 状态 |
| --- | --- | --- |
| 3.1 | 改写 Kimi Worker，核对 Moonshot base URL 与模型目录 | 已完成零依赖改写；模型目录按 P1 基线不内嵌 |
| 3.2 | 改写 Aliyun Worker，核对 DashScope 认证与模型目录 | 已完成零依赖改写与视频限制；模型目录按 P1 基线不内嵌 |
| 3.3 | 改写 Azure OpenAI Worker，核对 deployment/api-version/api-key 头 | 已完成源码与离线测试 |
| 3.4 | 改写 Gemini Worker，核对 OpenAI 兼容端点与 Gemini 模型目录 | 已完成零依赖改写；模型目录按 P1 基线不内嵌 |
| 3.5 | 切换测试接线并跑定向测试 | 已完成；117 项核心回归与 111 项扩展回归通过 |
