# Provider Lite Worker 改写经验

> 适用版本：Madorin.AI.Runtime V1
>
> 记录日期：2026-12-14
>
> 本文来自 DeepSeek Worker 从「完整 Provider + WorkerHost」改写为「零依赖 Lite Worker」的实战总结，供后续重写 OpenAI、Anthropic、Kimi、Aliyun 等 Worker 时参考。

## 1. 目标与适用场景

Lite Worker 只做一件事：在宿主帧协议与模型 HTTP API 之间搬运字段。它不引用框架、不构建中间对象、不做策略判断，目标是 AOT 体积最小、启动最快、依赖最少。

适合 Lite 化的 Provider 特征：

- 协议是纯 HTTP 请求/响应，没有状态机或长连接握手。
- 输入输出本质是 JSON 字符串的互转，不依赖框架的流式管道。
- 现有体积主要由 MEAI / OpenAI SDK / Contracts 等间接引用贡献。

不适合直接 Lite 化的 Provider：

- 需要框架级重试、鉴权刷新或复杂流式状态机，且短期不能手写对齐。
- 协议包含大量签名、压缩、分片等不可简单搬运的步骤。

## 2. 工程边界

DeepSeek Lite Worker 最终结构如下：

```text
Providers.DeepSeek.Worker.Lite/
├── Program.cs           主循环：Hello / Ping / Invoke / Shutdown
├── WorkerFrames.cs      最小帧协议、InvokeContext、FrameCodec
├── FrameReader.cs       解析 invoke 帧与工具列表
├── RequestBuilder.cs    把 Runtime 请求搬运为 Chat Completions 请求体
├── DeepSeekClient.cs    HTTP 调用与 SSE/非流式解析
├── EventWriter.cs       写宿主可识别的 event 帧
├── BlobReader.cs        附件分片读取
└── ToolNamePolicy.cs    工具名映射与回解析
```

必须遵守的边界：

- 不引用 `Madorin.AI.Runtime.Contracts`、`Providers.Abstractions`、`WorkerHost`，也不引用任何 MEAI / OpenAI SDK。
- `AssemblyName` 必须是 `madorin-provider-{slug}`，不要用 `-lite` 后缀；发布脚本按 slug 找文件。
- `build/provider-workers.json` 的 `project` 指向 Lite 工程；测试工程复制 Worker 产物的路径也要同步改到 Lite。
- 原 `Providers.<Name>.Worker` 工程可以保留不删，但不要再与 Lite 同时发布到同一个 `bin/`，否则同名 exe 互相覆盖。

## 3. 最小帧协议

Lite Worker 只关心 4 种入站帧：

| 帧类型 | 处理 |
| --- | --- |
| `hello` | 返回 `hello.ok` |
| `ping` | 返回 `pong` |
| `invoke` | 构造请求、执行、按序输出事件 |
| `shutdown` | 退出 |

`cancel`、`blob.read`、`blob.write` 等由宿主控制流使用，Lite 模式可忽略；但 `invoke` 的取消要由 `CancellationToken` 传递到 HTTP 请求和逐行读取。

`hello.ok` 必须使用 camelCase，并声明真实能力：

```json
{"type":"hello.ok","ipcVersion":3,"slug":"deepseek","protocol":"DeepSeek","capabilities":{"streaming":true,"toolCalling":true,"reasoning":true,"usage":true}}
```

输出事件帧结构为外层 `type:"event"` + `invocationId`，内层 `event` 再写具体事件；所有字段保持 camelCase，例如 `text_delta`、`reasoning_delta`、`tool_call_delta`、`tool_call_complete`、`usage_updated`、`invocation_completed`、`invocation_failed`。

`tool_call_complete` 必须把 `toolId` 与 `name` 分开写：

```json
{"type":"tool_call_complete","callId":"call-1","toolId":"tool-1","name":"read_file","argumentsJson":"{}"}
```

不要像早期实现那样把模型返回的 `name` 误当成 `toolId`，否则宿主的工具执行链无法还原真实工具。

## 4. 请求搬运

原则：

- 从 `invoke.request` 里按字段原样搬出消息、工具、请求控制、结构化输出，不要构造领域对象。
- 上游和下游都是字符串时，不做无意义的解析再序列化；确实要改写字段时用 `Utf8JsonWriter` 直接写目标结构。
- 附件通过 `BlobReader` 分片读取，不要一次性把大文件读进内存；工具结果附件按协议汇总到一条 user 消息。

DeepSeek 需要特别处理的字段：

- 每条 assistant 消息都要带 `reasoning_content`；工具调用多轮中，只有最后一条带 `tool_calls` 的 assistant 写真实思考内容，其余写空字符串。
- 思考内容不得混入 `content`。
- Chat Completions 的 `arguments` 是 JSON 字符串，不是嵌套对象。
- 函数名只接受 `^[a-zA-Z0-9_-]+$`，带空格或中文的 `DisplayName` 不能直接透传。

## 5. 工具名策略

Lite Worker 不能引用 `Providers.Abstractions`，所以 DeepSeek 项目内复制了一份 `ToolNamePolicy`。**复制时要完整对齐宿主 `ProviderToolNamePolicy` 的语义**，不要简化：

1. `DisplayName` 已是安全名（字母数字、`_`、`-`，长度 ≤64）→ 原样使用。
2. `DisplayName` 是调用名风格（可含 `.` `/` `:` `@`，但不能含空格/中文）→ 做短名化，例如 `cancel.job` → `cancel_job`。
3. 描述性名称（含空格、中文）不压成 `Cancel_agent_job`，而是编码 `ToolId` 作为函数名。

入站 `ResolveToolId` 必须先按 `GetName` 匹配，再兼容 `DisplayName` / `ToolId` 精确相等，最后才尝试 `SanitizeForProvider`。这条规则如果不一致，历史工具调用会出现「发出名字和回传名字对不上」。

## 6. AOT 与体积

Lite 工程建议固定以下属性：

```xml
<PublishAot>true</PublishAot>
<InvariantGlobalization>true</InvariantGlobalization>
<StackTraceSupport>false</StackTraceSupport>
<IlcScanReflection>false</IlcScanReflection>
<OptimizationPreference>Size</OptimizationPreference>
<DebugType>none</DebugType>
<DebugSymbols>false</DebugSymbols>
<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
<UsePublishAotCross>true</UsePublishAotCross>
<IlcGenerateStackTraceData>false</IlcGenerateStackTraceData>
```

发布命令：

```powershell
dotnet publish src/Providers/Madorin.AI.Runtime.Providers.DeepSeek.Worker.Lite/Madorin.AI.Runtime.Providers.DeepSeek.Worker.Lite.csproj -c Release -r win-x64 --self-contained true -o "$env:TEMP\aot-lite" "-p:UsePublishAotCross=true"
```

DeepSeek Lite Worker 当前体积约 3.7 MiB；后续继续压缩时，优先检查是否有框架残留、调试符号和反射元数据，而不是先动功能。

## 7. 发布与测试接线

发布清单：

- 改 `build/provider-workers.json`：DeepSeek 的 `project` 指向 Lite 工程。
- 发布后确认产物名是 `madorin-provider-deepseek.exe`，与 `providers.manifest.json` 中 `fileName` 一致。

测试接线：

- 测试工程引用 Lite 工程，并在 `CopyProviderWorkerClosures` 的 `_ProviderWorkerOut` 中改为 Lite 的 `bin` 目录。
- 如果测试输出目录残留旧 Worker 同名 exe，清理后再跑；`SkipUnchangedFiles` 不保证覆盖语义。
- 优先用真实 CLI 拉起 Worker 做最终验证：

```powershell
& "$env:TEMP\aot-final-cli\madorin-cli.exe" run --provider deepseek --model deepseek-v4-pro --input "Reply with exactly OK." --no-stream --timeout 60
```

回归用例至少覆盖：

- 流式与非流式。
- reasoning 回传（多轮工具调用时每条 assistant 都带 `reasoning_content`）。
- 工具名映射与 `toolId` 回解析。
- 请求控制参数透传。
- 附件输入输出（对应 Provider 支持时）。

## 8. 模型目录与配置

DeepSeek 官方 API 当前只返回两个模型：

| 模型 ID | 显示名 |
| --- | --- |
| `deepseek-v4-pro` | DeepSeek 4.1 Pro |
| `deepseek-flash` | DeepSeek Flash |

教训：

- 不要沿用旧文档里的 `deepseek-chat` / `deepseek-reasoner`，改 Worker 前先调用 `/models` 或 `GET https://api.deepseek.com/models` 核对真实 ID。
- 模型目录要同步更新到 `DeepSeekModelCatalog`、`CompatibleModelCatalog` 和 CLI 独立协议默认值，避免主程序路径和 Worker 路径各自一套模型。

## 9. 已知风险与待办

- 当前 Lite Worker 的 `HttpClient.Timeout` 是 10 分钟。流式请求只约束到响应头，长任务不会因此中断；但非流式请求整体受 10 分钟限制，涉及小时级任务时要改用 `HttpClient.Timeout = Timeout.InfiniteTimeSpan` 并依赖调用方取消。
- Lite Worker 复制了宿主工具名策略，存在双份维护风险。后续应评估把 `ProviderToolNamePolicy` 抽成可被 Lite 工程引用的最小源文件或 source-generator，而不是继续复制。
- 每个新 Provider 改写前先核对官方请求/响应字段；DeepSeek 的 `reasoning_content` 和 `arguments` 是本次最典型的两处协议差异。

## 修订记录

| 日期 | 说明 |
| --- | --- |
| 2026-12-14 | 首次落盘，总结 DeepSeek Lite Worker 改写、模型修正、工具名规范化与测试接线经验 |
