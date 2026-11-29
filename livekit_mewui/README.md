# LingCat LiveKit Demo

独立的 .NET 10 桌面 Demo。从仓库根目录运行：

```sh
dotnet build livekit_mewui/LingCat.LiveKit.slnx -c Release
dotnet run --project livekit_mewui/LingCat.LiveKit.Demo -c Release
```

填入 LiveKit `wss://` 地址和后端签发的短期 JWT，然后加入一个已有视频发布者的房间。仅允许对本机回环地址使用 `ws://`。JWT 输入为密码框，不写入配置、不打印到日志。`ITokenProvider` 在每次加入时提供凭证；独立 Demo 使用手动输入，[LingCat Desktop](../desktop_native/README.md) 通过后端获取凭证，并把 `same-origin` 解析为当前聊天服务器的 WebSocket 源。SDK 处理连接期间的重连；手动重新加入可获取新的 JWT。

## 项目与实现

- **Core**：房间状态、参会者信息、凭证提供接口和数据/RPC 的应用层契约。
- **Media**：视频帧布局与托管缓冲视图、容量为 1 的最新帧队列、PCM 帧模型。
- **Rtc**：LiveKit 适配、房间和参会者事件、每条接收轨道的独立任务和取消令牌、数据与 RPC 调用。取消订阅/发布结束/参会者退出会撤下轨道，离房会等待接收任务完成再释放 Room。
- **MewUI**：基于 `SkiaCanvasView` 的视频控件，支持 Contain / Cover / Fill、镜像和帧旋转。新帧合并触发 Dispatcher 重绘；未收到帧时显示占位背景。
- **Demo**：加入/离开、连接状态、远端参会者和最多四路视频。视频网格根据窗口尺寸与瓦片数量调整列数；视频瓦片显示参会者名称、发言标记、视频关闭/暂停状态、接收和丢弃帧数、FPS 与绘制耗时。「会议设置」显示进程 CPU（以一个逻辑核心为 100%）和工作集内存。
- 关闭 SDK 自动订阅，只主动订阅最多四路远端视频。每路可暂停/恢复接收；Simulcast 轨道可手动切换低、中、高质量。SDK 的 `SetVideoQuality` 只支持 Simulcast，因此其他轨道不显示质量按钮。

## 本地摄像头（第三阶段）

安装 FFmpeg 并确保 `ffmpeg` 位于 `PATH`。加入允许发布视频的房间后，在「摄像头设备」输入设备，点击「开启摄像头」。Demo 会显示镜像本地预览，但发布的画面不镜像。关闭摄像头或离房会停止采集并撤下轨道；切换设备时先关闭摄像头，再填写新设备重新开启。

| 平台 | FFmpeg 输入后端 | 设备字段 |
|---|---|---|
| Linux | Video4Linux2 | `/dev/video0` 等设备路径 |
| Windows | DirectShow | 摄像头名称，可用 `ffmpeg -list_devices true -f dshow -i dummy` 查询 |
| macOS | AVFoundation | 视频设备索引，可用 `ffmpeg -f avfoundation -list_devices true -i ""` 查询 |

`--camera-test-pattern` 可用 FFmpeg 测试图代替物理摄像头，仍需主动点击开启。采集进程输出 640×480、24 FPS 的 BGRA；发布端复用一个读取缓冲，本地预览使用容量为 1 的队列和池化缓冲。运行系统需提供相应的 FFmpeg 输入后端和摄像头权限。

## 音频（第四阶段）

- 音频由 [SDL2](https://wiki.libsdl.org/SDL2/CategoryAudio) 在进程内采集和播放，不需要 FFmpeg。建议使用 SDL 2.0.16 或更新的 2.x 版本。Linux 安装系统 SDL2 运行库；Windows 把与进程架构匹配的 `SDL2.dll` 放在应用程序目录；macOS 可用 `brew install sdl2`，或随应用提供相应架构的 SDL2 dylib。Demo 不自带 SDL2；macOS 发布包还需配置麦克风用途说明及权限。
- 麦克风和扬声器旁的下拉菜单在打开时枚举设备，也可选择系统默认设备。加入房间后可分别开启麦克风和声音，两者默认都关闭。切换正在使用的设备时会短暂中断。「关闭麦克风」会释放设备并撤下轨道；「关闭声音」会停止播放及音频订阅。
- 双向音频以 48 kHz 单声道 PCM 处理，按 10 ms 分块。远端音频独立于视频订阅，使用有界缓冲并混合至同一个 SDL 输出。「降噪 / 自动增益」会为麦克风启用 LiveKit 音频处理模块；可在下次开启麦克风时更改。尚未启用 AEC：需要实际送往扬声器的参考信号和可验证的输入/输出延迟，联调前建议戴耳机。
- 若要去掉摄像头对 FFmpeg 的依赖，优先验证 [SDL3 Camera](https://wiki.libsdl.org/SDL3/CategoryCamera)。它提供设备枚举、格式查询和原始帧，可交给现有 LiveKit 发布链路；真实设备兼容性、权限和像素格式需分别验证。验证通过后可评估将音视频设备后端统一到 SDL3。

## 屏幕共享（第五阶段）

Linux 需要支持 [ScreenCast](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.ScreenCast.html) 的桌面门户后端、PipeWire 和 GStreamer。Debian / Ubuntu 的 KDE Plasma 会话可用：

```sh
sudo apt install pipewire xdg-desktop-portal xdg-desktop-portal-kde \
  gstreamer1.0-plugins-base gstreamer1.0-pipewire
```

GNOME 会话将 `xdg-desktop-portal-kde` 替换为 `xdg-desktop-portal-gnome`。首次安装门户后端后如果没有选源弹窗，可重新登录桌面会话。客户端通过 GLib/GIO 和 GStreamer 原生库在进程内采集，无须为屏幕共享安装 Python 或 FFmpeg。共享按钮只在 Linux 显示；Windows 和 macOS 仍可接收共享视频。

加入可发布视频的房间后点击「共享屏幕」，在系统弹窗中选择一个显示器或窗口并确认。Demo 显示不镜像的本地预览；点击「停止共享」、在系统端结束共享或离房都会结束采集。屏幕以保持原宽高比的 1280×720、15 FPS 画面发布，不捕获系统音频。远端按轨道来源标注「屏幕共享」，在四路上限内优先订阅。

`--screen-test-pattern` 将按钮切换成 GStreamer 的动态测试图，不会读取桌面。接收方可用 `--smoke --expect-screen` 验证 720p 屏幕轨道实际绘制，并暂停、恢复该轨道。

会议布局参考 Web 版：顶部显示标题、连接状态和人数，底部居中放置通话控制。点击麦克风或扬声器旁的上箭头可选择设备，当前选择以勾号标记；使用中的设备会短暂停顿后切换。右侧「会议设置」打开对话框，提供摄像头选项、麦克风降噪设置和进程统计。共享画面默认放大，其他参会者在下方横向滚动；也可手动放大、全屏或返回网格。按钮使用 `Assets/ic_*.svg` 内嵌图标。

## 源码核对与限制

- 核对 [MewUI v0.22.1](https://github.com/aprillz/MewUI/tree/v0.22.1) 的 `SkiaCanvasView.cs`、Dispatcher、窗口 API 和 [MewUI 文档](https://mewui.aprillz.net/docs/)。`PaintSurface` 的签名是 `Action<SKCanvas, SKImageInfo>`。Direct2D、MewVG Win32/X11/macOS 有各自的 GPU interop；GDI interop 是 Windows 专用。本 Demo 使用 Skia CPU 光栅读取和 MewUI 后端上传，没有启用 GPU interop，也没有假设 LiveKit 能导出 D3D/Vulkan/Metal 纹理。
- 核对 [Livekit.Rtc.Dotnet 0.1.8 对应源码](https://github.com/pabloFuente/livekit-server-sdk-dotnet/tree/66f42071f151a5deb615085ca62150a0e2e9fa91/LivekitRtc) 的 `VideoStream`、`VideoFrame`、`Room`、`AudioFrame`，以及仓库的 `PublishMedia` / `ReceiveMedia` 示例。`VideoStream` 支持异步枚举和有界队列；通过明确请求 BGRA，让 SDK 在 FFI 层处理源视频的多平面格式和 stride。SDK 会复制一份托管像素数组并释放原生缓冲，应用保留该数组，不再复制一份。`GetPlane()` 会新分配并复制平面，当前渲染路径不调用它。丢帧计数只覆盖应用队列；SDK 自身队列中的丢帧不可见。
- NuGet 自带各 RID 的 LiveKit FFI 原生库；Skia 包带对应的原生资源。发布包需保留这些文件。LingCat Desktop 已通过 Linux x64 Native AOT 发布构建；Windows 与 macOS 发布和实机运行仍待验证。
- 音频的 AEC、热插拔自动恢复及长时稳定性尚未验证。屏幕采集目前仅接入 Linux 桌面门户，没有绕过门户的 X11 抓屏路径。

## 验证

Linux x64 / X11：使用本地 LiveKit Server 1.13.11，四个独立发布进程经 WebRTC 同时发送 1920×1080 动态测试图。Demo 实际绘制四路 BGRA 帧，暂停一路后恢复绘制，最终正常离房。一次测试中四路分别绘制 151、164、193、189 帧。这是短时功能验证，不代表长时间稳定帧率；未验证 Simulcast 层切换或跨平台设备。Windows x64、macOS ARM64/x64 尚未实机运行。

第三阶段：在 Linux x64 用 FFmpeg `lavfi` 测试源跑通采集、池化预览队列、LiveKit 发布和独立接收 Demo 的实际绘制，并验证停止、重开和离房释放。测试环境没有物理摄像头，三平台的物理设备采集尚未实测。

第四阶段：在 Linux x64 使用 PipeWire 的 PulseAudio 兼容层和虚拟输入、输出，经本地 LiveKit Server 两路同时发布不同频率的信号，并从输出监听设备确认两路都进入混音。还验证了撤下轨道、切换输入、启用降噪/自动增益后重新发布，以及离房释放。系统列出的 USB 和板载音频设备均通过短时采集及静音输出队列检查；实际听感、降噪/增益效果，以及 Windows 和 macOS 设备链路仍需实机验收。

屏幕共享验证：在 Linux Wayland 会话走通了原生门户的会话创建、来源配置以及等待确认期间的取消。进程内 GStreamer 动态测试图通过本地 LiveKit Server 发布，独立接收 Demo 实际绘制了 1280×720 BGRA 画面，并验证暂停恢复、停止、重开和离房释放。尚未验收系统弹窗选源之后的实际桌面像素采集。

已有测试房间可用 `LIVEKIT_URL` 和 `LIVEKIT_TOKEN` 环境变量运行 `dotnet run --project livekit_mewui/LingCat.LiveKit.Demo -c Release -- --smoke --four-tracks --expect-1080p`。程序等待四路各绘制至少 12 帧，再暂停并恢复其中一路，确认继续绘制后离房；25 秒内未达到条件则失败。省略 `--four-tracks` 或 `--expect-1080p` 可取消对应要求。只传短期参会者 JWT，不传 API Secret。凭证设计参考 [LiveKit 官方认证文档](https://docs.livekit.io/frontends/build/authentication/) 和本仓库 Web 会议管理器。

## 阶段计划

1. 单路远端视频。
2. 四路远端视频与订阅控制。
3. 本地摄像头采集、预览和发布。
4. 麦克风、扬声器、混音和音频设备管理。
5. 屏幕共享。
6. LingCat Desktop 接入及跨平台验收。
