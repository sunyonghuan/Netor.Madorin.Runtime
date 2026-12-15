# Worker 重构范围与方案

> 文档状态：规划中 · 最近更新：2026-12-15

## 1. 改写对象

| Worker | 当前依赖 | 目标形态 | 协议归类 |
| --- | --- | --- | --- |
| OpenAI | WorkerHost + OpenAI（MAF/MEAI） | 零依赖 Lite | OpenAI Chat Completions |
| OpenAI Compatible | WorkerHost + OpenAICompatible | 零依赖 Lite | OpenAI 兼容 |
| Azure OpenAI | WorkerHost + AzureOpenAI | 零依赖 Lite | OpenAI 兼容 + Azure 头 |
| Kimi | WorkerHost + Kimi（MEAI） | 零依赖 Lite | OpenAI 兼容（Moonshot） |
| Aliyun | WorkerHost + Aliyun | 零依赖 Lite | OpenAI 兼容（DashScope） |
| GLM | WorkerHost + GLM | 零依赖 Lite | OpenAI 兼容（智谱） |
| Ollama | WorkerHost + Ollama | 零依赖 Lite | OpenAI 兼容（本地） |
| Anthropic | WorkerHost + Anthropic（MAF） | 零依赖 Lite | Messages API |
| Gemini | WorkerHost + Gemini | 零依赖 Lite | generateContent |

DeepSeek Worker 已完成转正，不在本批改写范围。

## 2. 分批策略

按协议相似度与风险递增推进，每批独立验证、独立提交：

| 批次 | 对象 | 依据 | 风险 |
| --- | --- | --- | --- |
| 第 1 批 | OpenAI Compatible、Ollama、GLM | 都是标准 OpenAI 兼容 Chat Completions，可复用同一搬运器 | 低 |
| 第 2 批 | Kimi、Aliyun、Azure OpenAI | OpenAI 兼容基础上叠加专用 base URL / 认证头 / 模型目录 | 中 |
| 第 3 批 | OpenAI | 优先 Chat Completions，确认是否需要 Responses/结构化输出 | 中 |
| 第 4 批 | Anthropic、Gemini | 非 OpenAI 协议，需单独核对字段 | 高 |

每批先核对目标 Provider 的官方请求/响应字段、模型 ID 与能力声明，再开始搬运；不沿用旧目录或旧模型名。

## 3. 公共复用件评估

- 帧协议与事件写入逻辑可由首个小件沉淀为可复用的最小源文件，后续 Worker 通过共享源码或 source-generator 引用，避免 9 份复制。
- `ToolNamePolicy` 当前与宿主双份维护，需评估抽成最小可引用源文件；在未抽离前，每个 Worker 必须完整对齐宿主语义，不得简化。
- `BlobReader` 的附件分片读取逻辑应复用，避免每个 Worker 重复实现。

## 4. 待决项

- OpenAI Worker 是否需要支持 Responses API；优先按 Chat Completions 落地，Responses 作为后续追加。
- Gemini 的附件、工具调用与 usage 字段与 OpenAI 差异较大，需单独核对官方文档。
- Ollama 本地服务在真实 CLI 测试时是否始终可用，测试环境与凭据来源待确认。

## 5. 风险控制

- 每批完成后先跑旧 Worker 与 Lite Worker 的协议一致性测试，再切换 `build/provider-workers.json`。
- 切换测试工程引用时同步清理 `_ProviderWorkerOut` 路径与残留 exe，避免同名覆盖。
- 任一 Worker 无法在批内闭合时，保持旧 Worker 可回退，不在同一提交里混入未完成改写。
