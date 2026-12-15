# Worker 零依赖重构执行总览

> 文档状态：P0–P4 源码改写与离线测试完成（真实测试待 P6） · 总进度：0 / 9（验收口径；源码改写 8 / 9）
>
> 依据：[策划](../策划/README.md) 与 [16-Provider-Lite-Worker改写经验](../../开发文档/16-Provider-Lite-Worker改写经验.md)
>
> P0 记录：[01-P0-现状盘点与范围冻结](./01-P0-现状盘点与范围冻结.md)
>
> P1 记录：[02-P1-共享最小件与协议核对](./02-P1-共享最小件与协议核对.md)
>
> P2 记录：[03-P2-第 1 批 OpenAI 兼容 Worker](./03-P2-第1批OpenAI兼容Worker.md)
>
> P3 记录：[04-P3-第 2 批专用兼容 Worker](./04-P3-第2批专用兼容Worker.md)
>
> P4 记录：[05-P4-第 3 批 OpenAI Worker](./05-P4-第3批OpenAI%20Worker.md)

## 1. 阶段与依赖

| 阶段 | 执行文档 | 前置条件 | 核心交付 | 进度 |
| --- | --- | --- | ---: | --- |
| P0 | [01-P0-现状盘点与范围冻结](./01-P0-现状盘点与范围冻结.md) | 本专项实施授权 | 改写清单、现状差距、目录边界、待决项 | 已完成 |
| P1 | [02-P1-共享最小件与协议核对](./02-P1-共享最小件与协议核对.md) | P0 完成 | 帧协议/事件写入/BlobReader 复用件，各 Provider 协议核对表，一致性与失败用例 | 已完成 |
| P2 | [03-P2-第 1 批 OpenAI 兼容 Worker](./03-P2-第1批OpenAI兼容Worker.md) | P1 完成 | OpenAI Compatible、Ollama、GLM 零依赖 Worker | `3 / 3` 源码完成；真实测试待 P6 |
| P3 | [04-P3-第 2 批专用兼容 Worker](./04-P3-第2批专用兼容Worker.md) | P2 完成 | Kimi、Aliyun、Azure OpenAI、Gemini 零依赖 Worker | `4 / 4` 源码完成；真实测试待 P6 |
| P4 | [05-P4 第 3 批 OpenAI Worker](./05-P4-第3批OpenAI%20Worker.md) | P3 完成 | OpenAI 零依赖 Worker | `1 / 1` 源码完成；真实测试待 P6 |
| P5 | [执行计划 P5](./00-执行计划.md#p5) | P4 完成 | Anthropic 零依赖 Worker | `0 / 1`，待执行 |
| P6 | [06-发布接线与真实测试](./00-执行计划.md#p6) | 对应 Worker 实现完成 | `build/provider-workers.json` 切换、AOT 发布、真实 CLI 冒烟 | `0 / 9`，待执行 |
| P7 | [07-验收与交付](./00-执行计划.md#p7) | P6 完成 | 构建/测试证据、体积对比、提交与文档更新 | `0 / 9`，待执行 |

主线按 `P0 → P7` 执行；P6、P7 对每个已授权 Worker 复用，逐批收口，不把最后一批才做真实测试。

## 2. 执行规则

- 每个 Worker 改写前先复核官方协议与模型 ID，先写失败/一致性用例，再写搬运代码。
- 只搬运字段，不构造领域对象、不做策略判断；需要改写字段时用 `Utf8JsonWriter` 直接写目标结构。
- 附件通过 `BlobReader` 分片读取，工具结果附件按协议汇总。
- `hello.ok` 声明真实能力，`tool_call_complete` 分离 `toolId` 与 `name`。
- Debug/Release 均为 0 警告、0 错误；Release Native AOT 保持 0 条 trimming/AOT 警告。

## 3. 验收门禁

| 门禁 | 内容 |
| --- | --- |
| 构建 | Worker Debug/Release 构建通过，0 警告 0 错误 |
| 定向测试 | 流式/非流式、reasoning 回传、工具名映射与 `toolId` 回解析、请求控制透传、附件输入输出（支持时） |
| 真实测试 | 使用主程序 CLI 拉起对应 Worker，真实 Provider 冒烟通过并记录脱敏证据 |
| 发布 | 发布后产物名与 `providers.manifest.json` 的 `fileName` 一致 |
| 提交 | 提交说明中文，逐批提交，不混入未完成改写 |

## 4. 证据维护

- 记录实际修改路径、实际执行命令及结果、覆盖范围、未验证项。
- 真实测试只记录脱敏结果，不落盘 API Key、完整 Prompt 或敏感响应。
- 每个 Worker 的完成状态以 P2–P5 对应任务和 P6/P7 证据为准，不把“项目已存在”当完成。
