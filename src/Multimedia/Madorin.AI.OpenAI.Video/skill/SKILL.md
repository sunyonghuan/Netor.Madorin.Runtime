---
name: skill-openai-video
description: 通过 OpenAI /videos API 生成视频，支持文生视频、单张参考图生视频、异步查询和 MP4 下载。
---

# OpenAI 视频生成

当前实现 `/videos` 异步视频协议：`text-to-video` 文生视频、`image-to-video` 单张本地参考图生视频，以及提交、查询/等待和下载。命令包括 metadata、list-models、version、generate、query、download。

## 调用

```text
skill-openai-video metadata --request-id <id>
skill-openai-video list-models --request-id <id> --api-url <url> --api-key <key>
skill-openai-video version --request-id <id>
skill-openai-video generate --request-id <id> --model <model> --prompt <text> --api-key <key> --output-dir <dir>
skill-openai-video generate --request-id <id> --task image-to-video --model <model> --prompt <text> --reference-image <local.jpg> --size 1024x1792 --api-key <key> --output-dir <dir>
skill-openai-video generate --request-id <id> --model <model> --prompt <text> --api-key <key> --no-wait
skill-openai-video query --request-id <id> --task-id <task> --task-context-file <context.json> --api-key <key>
skill-openai-video download --request-id <id> --task-id <task> --task-context-file <context.json> --api-key <key> --output-dir <dir>
```

也可使用 `--request-file`。`--api-url` 缺省为 `https://api.openai.com/v1`。提交追加 `videos`，查询使用 `videos/{task_id}`，下载使用 `videos/{task_id}/content`。API Key 仅作为 argv 参数传递，不写入请求文件或日志。

视频不设置默认模型，`--model` 或文件 `model` 必须显式提供；模型只校验非空且无控制字符，原样提交，不按本地清单或目录缺项拒绝，远端拒绝按实际响应返回。

支持 `--size`（默认 `720x1280`，枚举 `720x1280`、`1280x720`、`1024x1792`、`1792x1024`）或成对 `--width/--height` 等价转换，`--duration`（仅 4、8、12 秒，默认 4），`--num-videos`（仅 1）。`text-to-video` 不接受参考图；`image-to-video` 恰好接受一张本地 `reference`（或等价 `first_frame`）图片，宽高必须与目标 `size` 一致，不自动缩放、不下载远端附件。

默认生成会提交、按 1 秒间隔轮询，完成后下载 MP4 并用 ffmpeg/ffprobe 完整解码验证后才落盘。`--no-wait` 只返回任务 ID 和 `task_context`，不下载。宿主将返回的 task_context 对象保存为 JSON 文件；任务恢复必须传原任务 ID、`--task-context-file`、同一 API 地址和有权限的 Key。上下文恢复原模型、任务与输出槽位，查询不会重新选择模型。默认总预算 300 秒，`--timeout` 可覆盖。

`--try-run` 不联网、不读取媒体、不创建输出目录；预览包含提示词，按敏感内容处理。

官方 SDK 已将 Sora API 标记弃用并注明计划于 2026-09-24 关闭；本技能实现协议，不承诺官方线上服务可用。兼容服务使用 `--api-url`。Release 仅使用随技能包打包的 ffmpeg/ffprobe，Debug 可回退到 PATH 中工具；正式发布要求每个目标 RID 提供经许可核对的 ffmpeg、ffprobe 和 `LICENSE.txt`。

请求文件见 [request.schema.json](references/request.schema.json)，协议映射见 [protocol.md](references/protocol.md)。
