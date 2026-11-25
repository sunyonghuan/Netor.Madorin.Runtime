# 厂商 API 接入清单

[返回多媒体文档](./README.md) · [技能 CLI 使用指南](./技能CLI使用指南.md)

本文列出当前技能源码实际构造的请求，路径相对于所列默认 API 根地址；结果 URL 下载与生成 API 是不同请求。模型默认值只表示本地兼容选择，不保证服务仍提供该模型。证据来自源码、技能源协议和执行记录，整理日期 2026-11-25；除引用材料标注的历史核对外，本次没有重新核验厂商线上文档或调用真实服务。

## OpenAI

### 图片：`skill-openai-image`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | `https://api.openai.com/v1`；`Authorization: Bearer <API Key>`。 |
| 生成 / 目录 | `POST /images/generations`；`GET /models`。 |
| 任务 / 模型 | 同步文生图；兼容默认 `gpt-image-1`，支持显式模型。 |
| 请求 / 结果 | `prompt`、`model`、`n`、`size`、`quality` 和图片 `output_format`；读取 `data[].b64_json`，解码验证后写本地图片。 |
| 边界 | 不支持图像编辑、遮罩、附件或公开异步；`--output-format json` 是 CLI 输出协议，图片编码使用 `--provider-openai-output-format`。 |

执行记录有 GPT Image 2 真实生成成功证据；不代表所有模型和参数都已验证。详见[技能说明](../../../src/Multimedia/Madorin.AI.OpenAI.Image/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.OpenAI.Image/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.OpenAI.Image/skill/references/request.schema.json)和[动态模型目录记录](../../图标视频/执行/执行记录(动态模型目录).md)。

### 视频：`skill-openai-video`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | `https://api.openai.com/v1`；Bearer API Key。 |
| 提交 / 查询 / 下载 | `POST /videos`、`GET /videos/{task_id}`、`GET /videos/{task_id}/content`；目录使用 `GET /models`。 |
| 任务 / 请求 | 文生视频或单张本地图片生视频；显式模型，multipart 字段为 `model`、`prompt`、`seconds`、`size`，参考图使用 `input_reference`。 |
| 限制 | 时长 4、8、12 秒；尺寸 `720x1280`、`1280x720`、`1024x1792`、`1792x1024`；参考图须与目标尺寸一致，最大 20 MiB。 |
| 异步 / 产物 | 支持上下文恢复、查询及下载；下载 MP4 后校验。无远端取消、remix、编辑、尾帧或批量视频。 |

项目 README 记录官方 SDK 已标记 Sora API 计划于 2026-09-24 关闭，当前官方服务可用性未核实；兼容服务须自行确认。技能源目录尚缺说明、协议引用和脚本，发布所需媒体工具也未随仓库提供。详见[项目说明](../../../src/Multimedia/Madorin.AI.OpenAI.Video/README.md)和[请求 Schema](../../../src/Multimedia/Madorin.AI.OpenAI.Video/skill/references/request.schema.json)。

## Google Gemini

### 图片：`skill-gemini-image`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | `https://generativelanguage.googleapis.com/v1beta`；请求头 `x-goog-api-key`。 |
| 生成 / 目录 | `POST /models/{model}:generateContent`；`GET /models`。 |
| 任务 / 模型 | 同步文生图，每次一个图片槽位；兼容默认 `gemini-2.0-flash-exp`，建议显式选择实际可用模型。 |
| 请求 / 结果 | 提示词和 `generationConfig.responseModalities=[TEXT, IMAGE]`；可映射比例，读取 `candidates[].content.parts[].inlineData` 并解码落盘。 |
| 边界 | 不支持图片编辑、参考附件或公开异步。模型目录的 `generateContent` 方法不能单独证明模型支持图片生成，应由服务和模型文档确认。 |

前序有离线推演记录，统一测试、真实 API 和发布待验证。详见[技能说明](../../../src/Multimedia/Madorin.AI.Gemini.Image/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Gemini.Image/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.Gemini.Image/skill/references/request.schema.json)和[推进记录](../../图标视频/协议推进记录/01-gemini-image.md)。

## 阿里云百炼

### 图片：`skill-aliyun-image`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | `https://dashscope.aliyuncs.com/api/v1`；Bearer API Key。地址和 Key 须匹配地域及业务空间。 |
| 生成 | `POST /services/aigc/multimodal-generation/generation`，Wan 2.6 同步文生图。 |
| 目录 | 源码尝试 `GET /models`；协议记录未找到该入口的官方依据，因此不能视为已验证的官方模型目录。 |
| 请求 / 结果 | 默认 `wan2.6-t2i`；`input.messages` 包含提示词，`parameters` 包含尺寸、数量、负面提示词及厂商参数；从 `output.choices[].message.content[].image` 取临时 URL，下载验证。 |
| 边界 | 不支持异步图片、编辑、图文混排或参考附件。尺寸和提示词限制、结果 URL 与 MIME 的实际行为仍需复核。 |

详见[技能说明](../../../src/Multimedia/Madorin.AI.Aliyun.Image/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Aliyun.Image/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.Aliyun.Image/skill/references/request.schema.json)和[推进记录](../../图标视频/协议推进记录/02-aliyun-wan-image.md)。

### 视频：`skill-aliyun-video`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | 同阿里图片；Bearer API Key，提交额外发送 `X-DashScope-Async: enable`。 |
| 提交 / 查询 | `POST /services/aigc/video-generation/video-synthesis`；`GET /tasks/{task_id}`。成功后下载返回的 `output.video_url`。 |
| 任务 / 模型 | 文生视频默认 `wan2.7-t2v`；单首帧图生视频默认 `wan2.7-i2v-2026-04-25`。 |
| 参数 / 结果 | 时长 2–15 秒，分辨率 `720P` 或 `1080P`；本地首帧在正式执行时编码为 data URI，支持 HTTPS 首帧。MP4 验证后落盘。 |
| 边界 | 支持公开异步恢复；不支持首尾帧、视频续写、旧版异步协议或远端取消。`list-models` 返回 `provider_error`。 |

源码已落盘；执行记录未列出构建、测试、发布或真实 API 通过证据。详见[技能说明](../../../src/Multimedia/Madorin.AI.Aliyun.Video/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Aliyun.Video/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.Aliyun.Video/skill/references/request.schema.json)和[执行记录](../../图标视频/执行/执行记录(阿里云万相视频).md)。

## Black Forest Labs

### 图片：`skill-bfl-image`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | `https://api.bfl.ai`；请求头 `x-key`。 |
| 提交 / 轮询 | `POST /v1/flux-2-pro`；使用提交响应的原始 `polling_url` 在同次调用内轮询，完成后下载临时图片。 |
| 任务 / 参数 | FLUX.2 Pro 文生图；支持提示词、成对宽高、种子、安全容忍度、图片格式和 `disable_pup`。 |
| 边界 | 固定提交路由；不支持参考图、webhook 或公开异步恢复。无通用目录，`list-models` 返回 `provider_error`。 |

项目说明与推进记录对离线构建状态记载不一致，须复核；真实 API、AOT 和正式发布未验证。详见[技能说明](../../../src/Multimedia/Madorin.AI.Bfl.Image/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Bfl.Image/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.Bfl.Image/skill/references/request.schema.json)和[推进记录](../../图标视频/协议推进记录/03-bfl-flux-image.md)。

## xAI Grok

### 图片：`skill-grok-image`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | `https://api.x.ai/v1`；Bearer API Key。 |
| 生成 / 目录 | `POST /images/generations`；`GET /models`。 |
| 任务 / 请求 | 同步文生图；兼容默认 `grok-imagine-image-2.0`；支持比例和数量，请求 `response_format=b64_json`。 |
| 结果 / 边界 | 读取 `data[].b64_json` 并解码落盘；不支持编辑、参考图或公开异步。 |

离线测试曾通过，历史本机真实请求返回 404，真实成功生成仍待验证。详见[技能说明](../../../src/Multimedia/Madorin.AI.Grok.Image/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Grok.Image/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.Grok.Image/skill/references/request.schema.json)和[执行记录](../../图标视频/执行/执行记录(Grok图片CLI).md)。

### 视频：`skill-grok-video`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | 同 Grok 图片；Bearer API Key。 |
| 提交 / 查询 | `POST /videos/generations`；`GET /videos/{task_id}`；成功后从 `video.url` 下载。模型目录使用 `GET /models`。 |
| 任务 / 请求 | 文生视频；兼容默认 `grok-imagine-video-1.5`，支持时长、比例和分辨率。 |
| 结果 / 边界 | 支持公开异步恢复，验证 MP4 后落盘；不支持图生视频、参考图、首尾帧、编辑、延长或远端取消。 |

真实生成和 AOT 发布待验证。详见[技能说明](../../../src/Multimedia/Madorin.AI.Grok.Video/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Grok.Video/skill/references/protocol.md)和[请求 Schema](../../../src/Multimedia/Madorin.AI.Grok.Video/skill/references/request.schema.json)。

## 智谱

### 图片：`skill-zhipu-image`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | `https://open.bigmodel.cn/api`；Bearer API Key。 |
| 生成 | `POST /paas/v4/images/generations`。 |
| 任务 / 请求 | CogView 同步文生图，默认 `cogview-4`；支持尺寸和 `standard` / `hd` 质量。 |
| 结果 / 边界 | 下载 `data[].url` 中唯一图片并验证；不支持参考图或异步图片，`list-models` 返回 `provider_error`。 |

源码已落盘；执行记录未列出构建、测试或真实 API 通过证据。详见[技能说明](../../../src/Multimedia/Madorin.AI.Zhipu.Image/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Zhipu.Image/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.Zhipu.Image/skill/references/request.schema.json)和[执行记录](../../图标视频/执行/执行记录(智谱CogView-CogVideoX).md)。

### 视频：`skill-zhipu-video`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | 同智谱图片；Bearer API Key。 |
| 提交 / 查询 | `POST /paas/v4/videos/generations`；`GET /paas/v4/async-result/{task_id}`；成功后下载 `video_result` 中的视频。 |
| 任务 / 请求 | CogVideoX-3 文生视频、单图生视频；默认 `cogvideox-3`，时长 5 或 10 秒，帧率 30 或 60。 |
| 边界 | 支持公开异步恢复；不支持首尾帧或远端取消，`list-models` 返回 `provider_error`。本地图片在正式执行时编码为 data URI，最大 5 MiB。 |

源码已落盘；真实 API 和发布待验证。详见[技能说明](../../../src/Multimedia/Madorin.AI.Zhipu.Video/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Zhipu.Video/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.Zhipu.Video/skill/references/request.schema.json)和[执行记录](../../图标视频/执行/执行记录(智谱CogView-CogVideoX).md)。

## 快手可灵

### 图片：`skill-kling-image`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | `https://api-beijing.klingai.com`；Bearer API Key；不实现 Access Key / Secret Key JWT。 |
| 提交 / 查询 | `POST /v1/images/generations`；`GET /v1/images/generations/{task_id}`；成功后下载 `task_result.images[].url`。 |
| 任务 / 请求 | 文生图；请求包含 `model_name`、提示词、分辨率、数量、比例及水印设置。 |
| 边界 | 支持公开异步恢复；不支持参考图或远端取消，`list-models` 返回 `provider_error`。 |

源码已落盘；执行记录未列出构建、测试或真实 API 通过证据。详见[技能说明](../../../src/Multimedia/Madorin.AI.Kling.Image/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Kling.Image/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.Kling.Image/skill/references/request.schema.json)和[执行记录](../../图标视频/执行/执行记录(快手可灵可图).md)。

### 视频：`skill-kling-video`

| 项目 | 实现 |
| --- | --- |
| API 根地址 / 认证 | 同可灵图片；Bearer API Key。 |
| 提交 / 查询 | `POST /text-to-video/{model}` 或 `POST /image-to-video/{model}`；`GET /tasks?task_ids={task_id}`，再下载返回的视频 URL。 |
| 任务 / 请求 | Kling 4.0 文生视频或单首帧图生视频；模型原样作为路径段，本地首帧正式执行时编码为 Base64。 |
| 边界 | 支持公开异步恢复；不支持尾帧、中间帧、多图或远端取消，`list-models` 返回 `provider_error`。 |

源码已落盘；真实 API 和发布待验证。详见[技能说明](../../../src/Multimedia/Madorin.AI.Kling.Video/skill/SKILL.md)、[协议与字段](../../../src/Multimedia/Madorin.AI.Kling.Video/skill/references/protocol.md)、[请求 Schema](../../../src/Multimedia/Madorin.AI.Kling.Video/skill/references/request.schema.json)和[执行记录](../../图标视频/执行/执行记录(快手可灵可图).md)。

## 尚未接入的厂商

腾讯、百度、MiniMax、Stability AI、阶跃星辰、Vidu、Replicate、PixVerse、昆仑万维、商汤、美图和潞晨科技已列入[待接入计划](../../图标视频/执行/待接入厂商与端点计划.md)，尚待逐家核对现行端点、开放状态并实施。火山方舟在历史调研中建议复用外部 `arkcli`；其安装、可用性和 Runtime 集成不属于上述独立技能的已验证范围。
