# 多媒体技能 CLI 使用指南

[返回多媒体文档](./README.md) · [厂商 API 接入清单](./厂商API接入清单.md)

## 调用前准备

技能 CLI 位于各自的 `src/Multimedia/Madorin.AI.<Provider>.<Capability>/` 项目。源码和发布清单存在不等于本机已经安装或发布技能包。正式发布的包位于 `skills/<skill-name>/`，由各项目或 [Multimedia 发布入口](../../../src/Multimedia/README.md)生成；须先满足源码提交、工具链和包结构要求。视频项目还需要目标平台的 `ffprobe`、`ffmpeg` 和许可证。

以下示例将技能可执行文件名写成 `skill-openai-image` 等，假设它已构建或发布且可由调用方定位。占位符如 `<api-key>`、`<model>` 和 `<task-id>` 需替换为实际值；实际模型和地址必须与服务、地域及账户权限匹配。使用 PowerShell、Shell 或其他进程启动器时，应按其规则分别传递参数；生产程序集成优先使用参数数组，避免密钥进入 Shell 历史或日志。

## 命令和输入

| 命令 | 用途 | 网络和认证 |
| --- | --- | --- |
| `metadata` | 离线查看技能已声明的任务、参数、Schema 和认证要求。 | 不需要网络或 API Key。 |
| `version` | 查看技能和契约版本。 | 不需要网络或 API Key。 |
| `list-models` | 查询模型目录；支持情况因技能而异，详见接入清单。 | 已接入目录的实现访问目标服务；无目录支持的技能返回错误。 |
| `generate` | 解析参数并生成图片或视频；支持请求文件、直接参数及离线 `--try-run`。 | 正式生成需要连接参数；`--try-run` 不联网。 |
| `query` | 支持公开异步恢复的技能查询任务；`--wait` 等待远端终态。 | 需要原任务 ID、完整上下文及连接参数。 |
| `download` | 支持公开异步恢复的技能下载已有任务的结果并验证落盘。 | 需要原任务 ID、完整上下文、连接参数和输出目录。 |

各命令应提供本次调用的 `--request-id`，作为响应 `response_id`；对于 `generate`，也可从请求文件读取有效 ID，两处同时提供时必须一致。跨进程调用应为查询和下载分别提供新的 ID。各技能允许的命令、参数、默认值和实际附件角色以其 `metadata` 为准。

生成使用直接参数时，常见选项包括 `--task`、`--model`、`--prompt`、`--output-dir`、`--timeout`、`--try-run`、`--api-url` 和 `--api-key`。可用的尺寸、数量、视频时长和厂商专用参数因技能而异。显式 argv 覆盖请求文件中的对应值；对象和附件数组整体替换。模型通常按 argv、文件、兼容默认值选择，OpenAI 视频须显式指定模型。

请求文件是 UTF-8 JSON 文件，例如 OpenAI 图片请求：

```json
{
  "schema_version": "1.0",
  "task": "text-to-image",
  "prompt": "一只坐在窗边的橘猫，柔和晨光",
  "parameters": {
    "size": "1024x1024",
    "num_images": 1
  }
}
```

将其保存为当前工作目录中的 `request.json` 后，可由调用方指定模型、关联 ID 和输出目录：

```text
skill-openai-image generate --request-id image-001 --request-file ./request.json --model <model> --api-key <api-key> --output-dir ./output
```

请求文件不保存 API 地址或密钥。公共结构还支持 `attachments`、`provider_parameters` 和 `execution`，但字段可用性取决于任务与技能。文件相对路径以请求文件目录为基准，argv 相对路径以启动 cwd 为基准；两者均不得越过启动 cwd 的授权边界。源文件不因合并而修改。各项目的请求 Schema 链接见[厂商 API 接入清单](./厂商API接入清单.md)。

## 离线预检与正式生成

下面以 OpenAI 图片技能为例。`--try-run` 与正式生成共享参数处理及 Provider 映射，不联网、不读取媒体，也不创建输出目录或文件；认证参数的必需性以各技能实际声明和实现为准。

```text
skill-openai-image metadata --request-id inspect-001
skill-openai-image generate --request-id preview-001 --prompt "一只橘猫" --model <model> --api-key <api-key> --output-dir ./output --try-run
skill-openai-image generate --request-id generate-001 --prompt "一只橘猫" --model <model> --api-key <api-key> --output-dir ./output
```

预检中的 `input_parameters` 是采用的显式输入，`effective_parameters` 是转换及默认值处理后的有效值，`request_preview` 是 Provider 请求映射。`converted_parameters` 和 `ignored_parameters` 分别说明已应用的等价转换及最终丢弃项；预览可能含提示词，应按敏感内容处理。预检不验证远端模型、凭证或文件实际读写权限。

## 异步任务

Grok 视频、阿里视频、智谱视频、可灵图片和视频，以及 OpenAI 视频源码声明跨进程查询和下载。默认 `generate` 会提交、等待并下载；`--no-wait` 只提交并返回任务信息。BFL 图片虽然远端异步，但本技能只在 `generate` 内部轮询，不提供公开 `query` 或 `download`。

以 Grok 视频为例：

```text
skill-grok-video generate --request-id submit-001 --prompt "云海上升起的太阳" --model <model> --api-key <api-key> --no-wait
skill-grok-video query --request-id query-001 --task-id <task-id> --task-context-file ./task-context.json --api-key <api-key> --wait
skill-grok-video download --request-id download-001 --task-id <task-id> --task-context-file ./task-context.json --api-key <api-key> --output-dir ./output
```

提交后由宿主将响应中的 **`task_context` 对象**保存为 `task-context.json`，而不是保存整个响应或重新使用生成请求文件。后续命令须传原 `task_id`、上下文、同一服务地址和有权限的 Key；查询不重新选模型。上下文文件应受限保存，不能视为认证配置。查询、下载和提交各使用独立调用预算；本地取消或超时不等于远端任务已取消，实际远端取消能力见各技能协议。

## 输出与错误

stdout 输出一个终态 JSON；正式 `--verbose` 诊断写入 stderr。`--output-format json` 控制协议输出，不是图片或视频编码格式。成功产物路径相对输出目录，文件名从 `image_001` 或 `video_001` 起避开已有文件；不要把远端 URL 当成本地产物。

常见错误包括 `invalid_parameter`、`authentication_failed`、`rate_limit_exceeded`、`network_error`、`timeout`、`provider_error`，异步下载未就绪可返回 `task_not_ready`。不同技能的具体分类及其他错误以对应协议和实际响应为准。`request_id`、远端 `task_id` 和 `provider_metadata.request_id` 用途不同，不能互相替代。
