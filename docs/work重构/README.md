# Worker 零依赖重构专项

> 文档状态：P0–P4 源码改写与离线测试完成（真实测试待 P6） · 总进度：0 / 9（验收口径；源码改写 8 / 9）
>
> 依据：[16-Provider-Lite-Worker改写经验](../开发文档/16-Provider-Lite-Worker改写经验.md)
>
> 最近更新：2026-12-15

本专项把除 DeepSeek 外的 9 个 Provider Worker 从「WorkerHost + Provider 库 + MEAI/OpenAI SDK」改写为零依赖 Lite Worker：只保留宿主帧协议与模型 HTTP API 之间的字段搬运，目标是 AOT 体积更小、启动更快、依赖更少。

## 1. 目录说明

| 路径 | 用途 |
| --- | --- |
| [策划](./策划/README.md) | 改写范围、分批策略、公共复用件评估与待决项 |
| [执行](./执行/README.md) | 阶段任务、实施顺序、验收门禁与执行证据 |

## 2. 当前状态

- DeepSeek Worker 已转正为正式 Worker，产物名 `madorin-provider-deepseek`，零项目引用。
- OpenAI Compatible、Ollama、GLM、Kimi、Aliyun、Azure OpenAI、Gemini、OpenAI 已完成零依赖改写，不再引用 `Providers.WorkerHost`、各自 Provider 库或 Contracts/Abstractions/MEAI/OpenAI SDK；仅 Anthropic 一个 Worker 仍待改写。
- P0 已完成：9 个 Worker 依赖、slug/manifest、配置来源、待决项与改动边界已落盘，见 [P0 现状盘点与范围冻结](./执行/01-P0-现状盘点与范围冻结.md)。
- P1 已完成：共享最小件已抽取并接入 DeepSeek，协议基线与一致性/失败用例已落盘，见 [P1 公共最小件与协议核对](./执行/02-P1-共享最小件与协议核对.md)。
- P2 已完成源码与离线测试：OpenAI Compatible、Ollama、GLM 共用 Chat Completions 搬运器与会话实现，见 [P2 第 1 批 OpenAI 兼容 Worker](./执行/03-P2-第1批OpenAI兼容Worker.md)。
- P3 已完成源码与离线测试：Kimi、Aliyun、Azure OpenAI、Gemini 专用兼容 Worker 复用共享搬运器，并补齐历史/能力边界，见 [P3 第 2 批专用兼容 Worker](./执行/04-P3-第2批专用兼容Worker.md)。
- P4 已完成源码与离线测试：OpenAI Worker 基于 Responses API 共享搬运器完成零依赖改写，补齐 reasoning、工具、附件、图片输出与错误边界，见 [P4 第 3 批 OpenAI Worker](./执行/05-P4-第3批OpenAI%20Worker.md)。
- 下一步进入 P5：改写 Anthropic Worker（原生 Messages API）；真实 Provider 冒烟与 AOT 体积在 P6 收口。

## 3. 不可变约束

- 产物名保持 `madorin-provider-{slug}`，不增加 `-lite` 后缀。
- 不引用 `Madorin.AI.Runtime.Contracts`、`Providers.Abstractions`、`Providers.WorkerHost`，不引用 MEAI / OpenAI SDK。
- 不改变宿主与 Worker 之间的帧协议、事件字段和工具契约；公共契约需要变更时先走协议变更流程。
- 每个 Worker 改写后必须通过 Debug/Release 构建、定向测试，并用主程序 CLI 拉起真实 Provider 做冒烟验证。
- Git 提交说明使用中文。
