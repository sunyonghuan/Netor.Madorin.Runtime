# Provider Worker Lite 共享最小件

本目录不包含独立工程，仅保存可被各 `*.Worker` 通过 `<Compile Include>` 链接编译的最小源码，避免复制维护。共享源码只依赖 BCL，不引用 `Madorin.AI.Runtime.Contracts`、`Providers.Abstractions`、`WorkerHost`、MEAI、OpenAI SDK 或 MAF。

| 文件 | 职责 |
| --- | --- |
| `WorkerFrames.cs` | 帧类型常量、`InvokeContext`、长度前缀帧读写 |
| `WorkerFrameReader.cs` | 扫描 invoke/ping/blob 帧，不构建整棵对象树 |
| `WorkerEventWriter.cs` | 直接写出宿主可识别的 event 帧 JSON |
| `WorkerBlobReader.cs` | 通过 blob.read 分片读取附件并拼成 data URI |
| `WorkerToolNamePolicy.cs` | 工具名映射与回解析，语义与宿主 `ProviderToolNamePolicy` 对齐 |

Worker 工程在 `.csproj` 中链接这些文件，例如：

```xml
<ItemGroup>
  <Compile Include="..\Madorin.AI.Runtime.Providers.Worker.Shared\*.cs" Link="Shared\%(Filename)%(Extension)" />
</ItemGroup>
```
