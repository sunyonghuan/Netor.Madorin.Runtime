# Third-Party Notices

本技能 CLI 使用发布包中的 ffmpeg、ffprobe 探测并完整解码 MP4，不把这两个程序作为 NuGet 依赖引入。正式发布要求每个目标 RID 在 `tools/<RID>/` 下放置经许可核对的 ffmpeg、ffprobe 及随附 `LICENSE.txt`；仓库目前不携带这些第三方二进制。

视频下载与验证外的公共能力随 `Madorin.AI.Multimedia.Core` 使用 SkiaSharp 校验图片附件，许可见该库随附声明。
