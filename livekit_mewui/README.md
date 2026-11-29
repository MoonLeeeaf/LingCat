# LingCat LiveKit Demo

独立的 .NET 10 桌面 Demo。从仓库根目录运行：

```sh
dotnet build livekit_mewui/LingCat.LiveKit.slnx -c Release
dotnet run --project livekit_mewui/LingCat.LiveKit.Demo -c Release
```

填入 LiveKit `wss://` 地址和后端签发的短期 JWT，然后加入一个已有视频发布者的房间。仅允许对本机回环地址使用 `ws://`。JWT 输入为密码框，不写入配置、不打印到日志。`ITokenProvider` 在每次加入时提供凭证；Demo 使用手动输入，未来 LingCat 接入可参照 Web `MeetingManager.ts`，由后端 `MeetingApi.GetMeetingToken` 提供地址与令牌，并在适配层解析 `same-origin`。SDK 处理连接期间的重连；人工重新加入可提供新的 JWT。

## 项目与实现

- **Core**：房间状态、参会者信息、凭证提供接口和数据/RPC 的应用层契约。
- **Media**：视频帧布局与托管缓冲视图、容量为 1 的最新帧队列、PCM 帧模型。
- **Rtc**：LiveKit 适配、房间和参会者事件、每条接收轨道的独立任务和取消令牌、数据与 RPC 调用。取消订阅/发布结束/参会者退出会撤下轨道，离房会等待接收任务完成再释放 Room。
- **MewUI**：基于 `SkiaCanvasView` 的视频控件，支持 Contain / Cover / Fill、镜像和帧旋转。新帧合并触发 Dispatcher 重绘；未收到帧时显示占位背景。
- **Demo**：加入/离开、连接状态、远端参会者和最多四路视频。视频网格随窗口宽度切换单列与双列；每个瓦片显示参会者名称、发言标记、视频关闭/暂停状态、接收和丢弃帧数、FPS 与绘制耗时。底部显示进程 CPU（以一个逻辑核心为 100%）和工作集内存。
- 关闭 SDK 自动订阅，只主动订阅最多四路远端视频。每路可暂停/恢复接收；Simulcast 轨道可手动切换低、中、高质量。SDK 的 `SetVideoQuality` 只支持 Simulcast，因此其他轨道不显示质量按钮。

## 源码核对与限制

- 核对 [MewUI v0.22.1](https://github.com/aprillz/MewUI/tree/v0.22.1) 的 `SkiaCanvasView.cs`、Dispatcher、窗口 API 和 [MewUI 文档](https://mewui.aprillz.net/docs/)。`PaintSurface` 的签名是 `Action<SKCanvas, SKImageInfo>`。Direct2D、MewVG Win32/X11/macOS 有各自的 GPU interop；GDI interop 是 Windows 专用。本 Demo 使用 Skia CPU 光栅读取和 MewUI 后端上传，没有启用 GPU interop，也没有假设 LiveKit 能导出 D3D/Vulkan/Metal 纹理。
- 核对 [Livekit.Rtc.Dotnet 0.1.8 对应源码](https://github.com/pabloFuente/livekit-server-sdk-dotnet/tree/66f42071f151a5deb615085ca62150a0e2e9fa91/LivekitRtc) 的 `VideoStream`、`VideoFrame`、`Room`、`AudioFrame`，以及仓库的 `PublishMedia` / `ReceiveMedia` 示例。`VideoStream` 支持异步枚举和有界队列；通过明确请求 BGRA，让 SDK 在 FFI 层处理源视频的多平面格式和 stride。SDK 会复制一份托管像素数组并释放原生缓冲，应用保留该数组，不再复制一份。`GetPlane()` 会新分配并复制平面，当前渲染路径不调用它。丢帧计数只覆盖应用队列；SDK 自身队列中的丢帧不可见。
- NuGet 自带各 RID 的 LiveKit FFI 原生库；Skia 包带对应的原生资源。发布包需保留这些文件。当前验证的是普通 .NET 构建，没有验证 Native AOT。
- SDK 的媒体 Source/Stream、音频重采样、混音和 `AudioProcessingModule` 不等于桌面设备采集/播放。当前只接了 PCM 适配模型；系统麦克风、扬声器、摄像头、屏幕采集、设备切换、AEC/AGC/NS 均未实现或实测。

## 验证

Linux x64 / X11：使用本地 LiveKit Server 1.13.11，四个独立发布进程经 WebRTC 同时发送 1920×1080 动态测试图。Demo 实际绘制四路 BGRA 帧，暂停一路后恢复绘制，最终正常离房。一次测试中四路分别绘制 151、164、193、189 帧。这是短时功能验证，不代表长时间稳定帧率；未验证 Simulcast 层切换或跨平台设备。Windows x64、macOS ARM64/x64 尚未实机运行。

已有测试房间可用 `LIVEKIT_URL` 和 `LIVEKIT_TOKEN` 环境变量运行 `dotnet run --project livekit_mewui/LingCat.LiveKit.Demo -c Release -- --smoke --four-tracks --expect-1080p`。程序等待四路各绘制至少 12 帧，再暂停并恢复其中一路，确认继续绘制后离房；25 秒内未达到条件则失败。省略 `--four-tracks` 或 `--expect-1080p` 可取消对应要求。只传短期参会者 JWT，不传 API Secret。凭证设计参考 [LiveKit 官方认证文档](https://docs.livekit.io/frontends/build/authentication/) 和本仓库 Web 会议管理器。
