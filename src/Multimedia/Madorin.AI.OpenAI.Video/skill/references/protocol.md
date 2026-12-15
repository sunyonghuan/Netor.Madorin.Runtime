# OpenAI Videos API 接入

## 当前范围

| 项目 | 规则 |
| --- | --- |
| Provider | OpenAI，API 根地址默认为 `https://api.openai.com/v1` |
| 提交 | `POST /videos`，multipart 表单字段 `model`、`prompt`、`seconds`、`size`，图生视频追加 `input_reference` 图片 |
| 查询 | `GET /videos/{task_id}`，状态为 `queued`、`in_progress`、`completed`、`failed`、`cancelled`、`canceled`、`expired` |
| 下载 | `GET /videos/{task_id}/content`，返回 `video/mp4`（或二进制）；下载后用 ffprobe/ffmpeg 校验 MP4 |
| 任务 | `text-to-video` 文生视频、`image-to-video` 单张本地参考图生视频 |
| 模型 | 目录从目标 API 查询；视频不设置默认模型，必须显式提供 |
| 附件 | 先校验结构和路径；`first_frame` 等价转换为 `reference`，其他角色按原索引记录 `unsupported_attachment_role` |
| 异步 | `supports_async=true`，`task_context_required=true`。宿主保存返回的 task_context 对象；query/download 必须提供上下文文件与 argv 连接参数，恢复原模型、任务和全部槽位 |

## 认证与端点

| 输入 | 含义 |
| --- | --- |
| `--api-key` | OpenAI API Key，作为 `Authorization: Bearer <key>` 发送；不得写入请求文件或输出 |
| `--api-url` | API 根地址。必须为 HTTPS；仅本机回环地址允许 HTTP，且不得包含用户信息、查询参数或片段 |

下载 URL 不附带 API Key。视频内容只在本机内存与输出目录间流转，不写入响应、诊断或任务上下文。

## 请求字段

| 公共字段 | Provider 字段 | 类型/默认 | 说明 |
| --- | --- | --- | --- |
| `prompt` | `prompt` | string，必需 | 原文透传 |
| `model` | `model` | string，必需 | argv → 文件；非空且无控制字符即原样传递，无默认模型 |
| `parameters.size` | `size` | string，默认 `720x1280` | `720x1280`、`1280x720`、`1024x1792`、`1792x1024` |
| `parameters.duration` | `seconds` | string，默认 `4` | 字符串化秒数，仅 `4`、`8`、`12` |
| `parameters.num_videos` | 无（仅校验） | integer，默认 1 | 每次仅一个远端任务及一个视频，必须为 1 |
| `width`、`height` / `parameters.width`、`parameters.height` | `size` | 正整数，成对 | 精确组成目标尺寸，与显式 size 冲突即失败，记录 `dimensions_to_size` |
| `reference-image` / `attachments[].role=reference` | `input_reference` | multipart 文件 | `image-to-video` 恰好一张；`text-to-video` 不接受；宽高必须等于 `size` |

`aspect-ratio`、`fps`、`seed`、`negative-prompt`、`quality`、`style`、`multi-shot`、`audio` 以及 `provider_parameters` 下所有字段记录为 `ignored_parameters`，不回显未知值。非法类型、无效枚举、认证错误和任务/模型/上下文冲突直接失败。

## 响应与产物

提交成功只保证拿到任务 ID（响应 `id` 映射为顶层 `task_id`）。`status=completed` 且 `/content` 可下载、ffprobe 与 ffmpeg 均确认是可解码 MP4 后，才保留产物。文件名从 `video_001.mp4` 起避开已有文件，响应 `index` 固定为原任务槽位 1，与文件名序号独立。响应 `duration_seconds` 来自本地探测。公共 `response_id` 仍是本次 CLI 调用 ID。HTTP 头 `x-request-id` 若存在，写入 `provider_metadata.request_id`。

查询响应省略 `model` 时，沿用已校验的上下文模型；返回非法或不同模型时为 `provider_error`，保留原上下文。成功查询始终返回完整 task_context，后续失败也保留已验证的任务 ID 和上下文。`list-models` 未传 `--timeout` 时总预算为 300 秒。

轮询间隔 1 秒，总时长受 `--timeout` 约束，默认 300 秒。本机取消或超时停止本地操作，不撤销远端任务；响应的 `remote_cancellation` 如实反映远端状态，未收到取消信号时为 `not_requested`。Provider JSON 响应限制为 1 MiB，拒绝非法 UTF-8、非对象及重复字段，不输出原始响应体。生成等待/下载遇到远端失败返回公共失败对象；query 的远端失败返回失败任务视图。

## 错误映射

| Provider 情况 | 公共错误 |
| --- | --- |
| HTTP 401/403 | `authentication_failed` |
| HTTP 408/504 | `timeout` |
| HTTP 429 | `rate_limit_exceeded` |
| 远端 `content_policy_violation` | `content_policy_violation` |
| 远端 `insufficient_quota` / `billing_hard_limit_reached` | `insufficient_balance` |
| 网络/TLS 传输失败 | `network_error` |
| 查询时状态仍为 `queued`/`in_progress` 且命令是 download | `task_not_ready` |
| 其他非成功响应、未知状态、无效 JSON、非 MP4 | `provider_error` |
| 本地参数、请求文件或路径错误 | `invalid_parameter` |

协议依据：OpenAI Videos API 官方文档，核对日期 2026-10-22。官方 SDK 已标记 Sora API 弃用并注明计划于 2026-09-24 关闭；本技能实现协议，不承诺官方线上服务可用。
