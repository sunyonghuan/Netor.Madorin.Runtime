# 多媒体技能 CLI 使用指南

[返回多媒体文档](./README.md) · [厂商 API 接入清单](./厂商API接入清单.md)

## 选择技能并启动

先从[厂商 API 接入清单](./厂商API接入清单.md)选择支持目标任务的技能，并查看模型、认证和验证状态。这些技能是独立程序，可以直接调用。若工作树里只有源码，先参考 [Multimedia 发布说明](../../../src/Multimedia/README.md)取得对应平台的可执行程序；视频完整落盘还依赖 `ffprobe` 和 `ffmpeg`。

已发布的技能包在 `skills/<skill-name>/`，可通过 `scripts/invoke.ps1` 或 `scripts/invoke.sh` 启动，也可直接运行 `runtime/<RID>/` 下的程序。先进入存放输入文件和输出目录的业务工作目录，再通过技能入口的路径调用，避免误把技能安装目录当成输入文件的基准。例如，在仓库根目录使用 PowerShell 检查已发布的 OpenAI 图片技能：

```powershell
& ./skills/skill-openai-image/scripts/invoke.ps1 metadata --request-id inspect-image-001
```

只有源码时，可在仓库根目录通过 .NET SDK 构建并运行。`metadata` 本身不联网，但构建前还原依赖时可能访问 NuGet 源：

```powershell
dotnet run --project ./src/Multimedia/Madorin.AI.OpenAI.Image/Madorin.AI.OpenAI.Image.csproj -- metadata --request-id inspect-image-001
```

下文用 `skill-openai-image` 等程序名表示对应技能入口。如果程序不在 PATH 中，把程序名替换成实际路径或包内脚本。`<model>`、`<api-key>`、`<task-id>` 等是参数占位符。主程序应以参数数组传值，避免拼接 Shell 命令或记录带真实密钥的命令行。

## 命令速查

| 命令 | 用途 | 网络和认证 |
| --- | --- | --- |
| `metadata` | 离线查看技能已声明的任务、参数、Schema 和认证要求。 | 不需要网络或 API Key。 |
| `version` | 查看技能和契约版本。 | 不需要网络或 API Key。 |
| `list-models` | 查询模型目录；支持情况因技能而异，详见接入清单。 | 已接入目录的实现访问目标服务；无目录支持的技能返回错误。 |
| `generate` | 解析参数并生成图片或视频；支持请求文件、直接参数及离线 `--try-run`。 | 正式生成需要连接参数；`--try-run` 不联网。 |
| `query` | 支持公开异步恢复的技能查询任务；`--wait` 等待远端终态。 | 需要原任务 ID、完整上下文及连接参数。 |
| `download` | 支持公开异步恢复的技能下载已有任务的结果并验证落盘。 | 需要原任务 ID、完整上下文、连接参数和输出目录。 |

每次调用须提供有效的调用 ID，例如 `--request-id image-001`。`generate` 也可从请求文件读取 `request_id`；两处同时提供时必须一致。响应的 `response_id` 对应本次调用；`task_id` 是远端异步任务句柄，`provider_metadata.request_id` 是厂商的请求追踪 ID。

先看 `metadata` 的 `commands`、`tasks` 和 `authentication`，确认任务、选项、附件角色和认证；需要查模型时，再按[接入清单](./厂商API接入清单.md)使用 `list-models`。已知实际模型 ID 时可直接生成，无须先查目录。主程序跨技能调用时显式传 `--model`；手动调用可通过请求文件选模型，也可使用技能提供的兼容默认值。OpenAI 视频没有默认模型，须通过 argv 或请求文件提供。

## 文生图：先预检，再正式生成

用 OpenAI 图片技能离线检查参数。该技能的预检也检查 `--api-key` 是否非空，传占位值即可：

```text
skill-openai-image generate --request-id preview-001 --prompt "一只橘猫" --model gpt-image-1 --size 1024x1024 --api-key dry-run-placeholder --try-run
```

预检成功时看 `status=validated`。用 `effective_parameters` 检查生效值、`request_preview` 核对发给厂商的请求格式，用 `converted_parameters` 和 `ignored_parameters` 排查转换及未采用的参数。若为 `invalid`，查看 `errors[]`。预检不联网、不读媒体、不写文件；真实凭证、模型权限及文件实际读写能力仍需在正式运行时确认。预览可能含提示词，分享前请检查内容。

提示词较长或需要复用参数时，可以使用 UTF-8 JSON 请求文件。以下示例文件名为 `request.json`：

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

正式调用用实际可用的模型和密钥，并指定输出目录：

```text
skill-openai-image generate --request-id image-001 --request-file ./request.json --model <model> --api-key <api-key> --output-dir ./output
```

显式选项只覆盖对应字段。例如追加 `--size 1536x1024` 会替换文件中的 `size`，并保留 `num_images`。若覆盖的是对象参数值或附件数组，则整体替换对应值。裸开关 `--try-run` 表示 `true`；覆盖文件里的 `true` 时写成 `--try-run=false`。API 地址与密钥通过 argv 传入，文件中不保存这两项。生成或联网查询前，确认 `--api-url`、账户、模型和地域相互匹配。

`--request-file` 和 argv 里的本地路径相对于启动工作目录；文件内的附件路径和 `execution.output_dir` 相对于请求文件所在目录。本地读写仍受启动工作目录的授权边界限制。通常可在 `parameters` 中写任务参数，在 `provider_parameters` 中写该厂商的专用参数，在 `execution` 中写执行控制；各字段的格式和限制见技能的请求 Schema 与 `metadata`。

## 图生视频：传入首帧

以阿里云万相视频为例，使用 `image-to-video`，通过 `--first-frame-url` 传一张服务可访问的 HTTPS 首帧：

```text
skill-aliyun-video generate --request-id video-001 --task image-to-video --model <model> --first-frame-url <https-image-url> --prompt "镜头缓慢向前推进" --api-key <api-key> --output-dir ./output
```

如果首帧在本地，改用请求文件 `video-request.json`，其中的 `path` 相对于该文件所在目录：

```json
{
  "schema_version": "1.0",
  "task": "image-to-video",
  "prompt": "镜头缓慢向前推进",
  "attachments": [
    {"id": "frame-1", "role": "first_frame", "source": {"path": "./input/start.png"}}
  ]
}
```

```text
skill-aliyun-video generate --request-id video-002 --request-file ./video-request.json --model <model> --api-key <api-key> --output-dir ./output
```

同一附件的 `source` 选择 `path` 或 `uri` 之一。阿里云此任务只传一张首帧；其他技能接受的角色和数量见 `metadata`。

## 异步任务：提交、查询、下载

对声明公开异步能力的任务，默认 `generate` 会提交、等待并将结果写入本地。若希望稍后恢复，使用 `--no-wait` 只提交任务。先在 `metadata` 中确认任务允许此选项；例如 BFL 图片在 `generate` 内部轮询，不提供独立查询和下载。

1. **提交**。以 Grok 文生视频为例，提交时可以省略输出目录：

   ```text
   skill-grok-video generate --request-id submit-001 --prompt "云海上升起的太阳" --model <model> --api-key <api-key> --no-wait
   ```

2. **保存并查询**。从 stdout JSON 中提取 `task_id`，将 `task_context` 对象单独保存为 `./task-context.json`；不要保存整个响应。宿主应以受限权限原子保存上下文。后续传原任务 ID、上下文文件、同一 API 地址和有权限的密钥，不再传 `--model`。若提交时指定过 `--api-url`，查询和下载也传同一个值。每次调用使用新的 `--request-id`。

   ```text
   skill-grok-video query --request-id query-001 --task-id <task-id> --task-context-file ./task-context.json --api-key <api-key> --wait
   ```

   `--wait` 只等远端终态，不下载；省略则查询一次。查询返回有效、非空的 `task_context` 时，保存最新完整对象。没有新上下文时保留已保存的版本。只有任务已就绪才进入下载；Grok 的成功任务状态是 `succeeded`。

3. **下载已有结果**。使用相同任务 ID 和最新上下文，指定本地输出目录：

   ```text
   skill-grok-video download --request-id download-001 --task-id <task-id> --task-context-file ./task-context.json --api-key <api-key> --output-dir ./output
   ```

   下载不会创建新任务。如果返回 `task_not_ready`，继续查询原任务。上下文及产物的可恢复时间取决于厂商，不要假定远端文件永久可下载。

## 读取结果与排查错误

调用结束后，从 stdout 读取 UTF-8 JSON，并结合命令、退出码和响应内容判断。`metadata`、`version`、`list-models` 成功时返回各自的数据结构，不要对它们套用生成状态。正式调用的诊断信息从 stderr 读取；不要将 stderr 混入 JSON。`--output-format json` 是协议格式，媒体编码由各技能的生成参数决定。

| 调用 | 如何判断 |
| --- | --- |
| `generate --try-run` | `validated` 表示预检通过；`invalid` 时看 `errors[]`。 |
| `generate --no-wait` | `submitted` 表示已提交；保存返回的任务信息。 |
| `query` | 状态是对远端任务的观察；即使退出码为 `0`，也可能仍在运行，或已完成但未下载。 |
| 等待完成的 `generate` 或 `download` | `success` 时读取 `artifacts[]`。用实际输出目录与 `artifacts[].path` 拼接得到文件路径，按返回的路径取文件，不猜测文件名。 |
| `partial`（仅限任务声明 `supports_partial=true`） | 契约使用退出码 `124`。生成或下载时，分别处理 `artifacts[]` 中的本地文件和 `errors[]` 中的失败槽位；查询的 `partial` 仅表示远端部分完成。 |
| 常规失败 | 查看 `error.code`、`error.message` 和响应中的已知任务信息。 |

排查时，`invalid_parameter` 先检查任务、参数和本地路径；`authentication_failed` 先检查密钥、权限和地址；`rate_limit_exceeded` 检查厂商限额；`file_write_error` 检查实际输出目录及权限。完整退出码和响应定义见[技能 CLI 设计方案](../../图标视频/策划/技能CLI设计方案.md)第 3、4 节。

## 超时与协作取消

`--timeout` 以正整数秒设置本次调用的总预算，从识别命令起覆盖文件处理、网络、轮询、下载及落盘。生成按 argv、请求文件的 `execution.timeout`、默认 `300` 秒取值；查询和下载各自计时。仅提交模式的本地预算不限制远端任务的寿命。

宿主应并行读取 stdout 和 stderr。需要协作取消时，向重定向的 stdin 写入并刷新以下一行无 BOM 的 UTF-8 JSON；正文最多 4096 字节，以 LF 或 CRLF 结尾，`request_id` 替换成本次调用 ID。详细规则见[技能 CLI 设计方案](../../图标视频/策划/技能CLI设计方案.md)第 2.11 节：

```json
{"schema_version":"1.0","type":"cancel","request_id":"submit-001"}
```

建议使用 LF。当前实现会把 CR 计入缓冲区；正文恰好为 4096 字节时，CRLF 结尾的帧会被忽略。

关闭 stdin 不等于取消。发送后继续收集响应和退出码，按契约留出最多 5 秒供清理和返回结果。强制结束时可能收不到完整响应。本地取消或超时不代表远端任务已撤销；若响应给出了有效任务 ID 和上下文，保留后查询原任务。提交阶段断连或超时且未取得任务 ID 时，远端是否已受理可能未知，应先核实，避免自动重发生成请求。
