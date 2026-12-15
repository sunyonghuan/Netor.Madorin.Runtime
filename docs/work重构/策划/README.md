# Worker 重构范围与方案

> 文档状态：执行中（P0–P4 源码改写完成，真实测试待 P6） · 最近更新：2026-12-15

## 1. 改写对象

| Worker | 当前依赖 | 目标形态 | 协议归类 |
| --- | --- | --- | --- |
| OpenAI | WorkerHost + OpenAI（MAF/MEAI） | 零依赖 Lite | OpenAI Responses API |
| OpenAI Compatible | WorkerHost + OpenAICompatible | 零依赖 Lite | OpenAI 兼容 |
| Azure OpenAI | WorkerHost + AzureOpenAI | 零依赖 Lite | OpenAI 兼容 + Azure 头 |
| Kimi | WorkerHost + Kimi（MEAI） | 零依赖 Lite | OpenAI 兼容（Moonshot） |
| Aliyun | WorkerHost + Aliyun | 零依赖 Lite | OpenAI 兼容（DashScope） |
| GLM | WorkerHost + GLM | 零依赖 Lite | OpenAI 兼容（智谱） |
| Ollama | WorkerHost + Ollama | 零依赖 Lite | OpenAI 兼容（本地） |
| Anthropic | WorkerHost + Anthropic（MAF） | 零依赖 Lite | Messages API |
| Gemini | WorkerHost + Gemini | 零依赖 Lite | OpenAI 兼容（Chat Completions）+ Gemini 模型目录 |

DeepSeek Worker 已完成转正，不在本批改写范围。

## 2. 分批策略

按协议相似度与风险递增推进，每批独立验证、独立提交：

| 批次 | 对象 | 依据 | 风险 |
| --- | --- | --- | --- |
| 第 1 批 | OpenAI Compatible、Ollama、GLM | 都是标准 OpenAI 兼容 Chat Completions，可复用同一搬运器 | 低 |
| 第 2 批 | Kimi、Aliyun、Azure OpenAI、Gemini | OpenAI 兼容基础上叠加专用 base URL / 认证头 / 模型目录 | 中 |
| 第 3 批 | OpenAI | 当前为 Responses API，需确认 Responses 搬运范围与 Chat Completions 边界 | 高 |
| 第 4 批 | Anthropic | 原生 Messages API，需单独核对字段与 thinking/tool_use 事件 | 高 |

每批先核对目标 Provider 的官方请求/响应字段、模型 ID 与能力声明，再开始搬运；不沿用旧目录或旧模型名。P1 的源码/测试基线见 [P1 公共最小件与协议核对](../执行/02-P1-共享最小件与协议核对.md)。

## 3. 公共复用件评估

- 帧协议与事件写入逻辑可由首个小件沉淀为可复用的最小源文件，后续 Worker 通过共享源码或 source-generator 引用，避免 9 份复制。
- `ToolNamePolicy` 当前与宿主双份维护，需评估抽成最小可引用源文件；在未抽离前，每个 Worker 必须完整对齐宿主语义，不得简化。
- `BlobReader` 的附件分片读取逻辑应复用，避免每个 Worker 重复实现。

## 4. 待决项

- OpenAI Worker 当前已使用 Responses API；是否完整搬运 Responses、是否同时保留 Chat Completions 兼容，需在 P1 定稿。
- Gemini 实际走 OpenAI 兼容层 + Gemini 模型目录，仍需核对目标端点、附件与 usage 字段。
- Ollama 本机已安装但服务 11434 未监听且无配置条目；本地服务与真实测试端点待确认。
- Azure OpenAI、Gemini、GLM、Ollama 当前缺少真实测试配置/凭据。

P1 已定稿：OpenAI Worker 只搬运 Responses API，Chat Completions 渠道归 OpenAI Compatible；Gemini 保持 OpenAI 兼容层 + `/models` 目录。其余环境、凭据与真实端点事项保留为 P6 前置验证项。

P2 已落地 OpenAI Compatible、Ollama、GLM 的共享 Chat Completions 搬运器、并发帧会话与离线回归测试，详见 [P2 第 1 批 OpenAI 兼容 Worker](../执行/03-P2-第1批OpenAI兼容Worker.md)。真实 Provider 冒烟、渠道字段复核与 AOT 体积仍按原计划在 P6 验证。

P3 已落地 Kimi、Aliyun、Azure OpenAI、Gemini 的零依赖改写，扩展共享搬运器的专用兼容字段、Azure deployment 端点与历史/能力边界，详见 [P3 第 2 批专用兼容 Worker](../执行/04-P3-第2批专用兼容Worker.md)。真实 Provider 冒烟、模型目录路径复核与 AOT 体积仍在 P6 收口。

P4 已落地 OpenAI Worker 的 Responses API 零依赖搬运器，覆盖流式/非流式、reasoning 加密签名回传、工具调用、附件、图片输出、usage 与请求控制，详见 [P4 第 3 批 OpenAI Worker](../执行/05-P4-第3批OpenAI%20Worker.md)。真实 Provider 冒烟、Responses 端点复核与 AOT 体积仍在 P6 收口。

## 5. 风险控制

- 每批完成后先跑旧 Worker 与 Lite Worker 的协议一致性测试，再切换 `build/provider-workers.json`。
- 切换测试工程引用时同步清理 `_ProviderWorkerOut` 路径与残留 exe，避免同名覆盖。
- 任一 Worker 无法在批内闭合时，保持旧 Worker 可回退，不在同一提交里混入未完成改写。
