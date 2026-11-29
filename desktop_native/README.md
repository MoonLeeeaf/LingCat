# LingCat 原生桌面客户端

从仓库根目录启动：

```bash
dotnet run --project desktop_native/LingCat.Desktop.csproj
```

发布：`dotnet publish desktop_native/LingCat.Desktop.csproj -c Release`。可执行文件在 Linux 和 macOS 上叫 `LingCat`，在 Windows 上叫 `LingCat.exe`。请保留发布目录中的原生库。升级时建议发布到空目录，避免误点旧版产物。

Linux x64 请启动 `desktop_native/bin/Release/net10.0/linux-x64/publish/LingCat`。相邻的 `native/LingCat` 是 Native AOT 中间产物，不含运行时依赖。移动程序时请复制整个 `publish` 目录，确保 `libSkiaSharp.so` 等原生库与可执行文件在同一目录。

每个系统用户只能运行一个 LingCat Desktop 实例。主窗口隐藏到托盘后仍占用该实例；从托盘退出程序后即可重新启动。

首次连接服务端时，客户端会显示 Ed25519 公钥，请与管理员提供的公钥核对后再信任。服务端公钥变化时会显示新旧公钥，只有手动确认且握手验证通过后才会更新本地记录。登录、注册、恢复会话和切换账号都使用此流程。

默认跟随系统浅色或深色模式，Material 主题种子与 Gallery 的 Teal 一致（`#006A6A`）。登录后可在侧栏的「外观设置」切换主题或减少动态效果。这些外观设置在本次运行中生效。也可在启动时传参，例如：

```bash
dotnet run --project desktop_native/LingCat.Desktop.csproj -- --dark --reduce-motion --data-dir=./LingCat-Data
```

「外观设置」也可将文字缩放设为 100%–200%。调整即时生效，关闭设置时保存，下次启动沿用。

Linux 版在启动时读取 KDE Plasma、GNOME、Cinnamon、MATE 或 Xfce 的界面字体族。修改系统字体后重启 LingCat 即可生效；读取不到设置时使用 MewUI 的默认字体。

头像支持 WebP 和 GIF；动图显示第一帧。发布时请保留输出目录中的 SkiaSharp 原生库。

Linux 上聊天消息的文字和图片复制使用 GTK 3 的 X11 剪贴板接口（Wayland 桌面下通过 XWayland）。请确保系统安装 GTK 3 运行库。

聊天输入框支持多选添加附件、拖入本地文件，以及通过 Ctrl+V（macOS 为 ⌘V）粘贴剪贴板中的文件或图片。附件引用插入光标处，删除引用即不上传。发送时逐个分块上传并显示进度。选中、拖入或复制的是文件时会按原格式上传；粘贴截图等图片数据时保存为 PNG，动图转 PNG 时只保留首帧。图片预览及会议画面可直接用鼠标滚轮缩放，无需按 Ctrl。

## 对话会议

点击对话顶部的「会议」：有进行中的会议时直接加入，否则发起会议。桌面客户端用当前登录会话向 LingCat 后端获取短期 LiveKit 凭证，不需要手填地址或 JWT。麦克风、扬声器、摄像头和屏幕共享均需手动开启。关闭会议窗口只离开会议；发起人可以使用「结束会议」结束整场会议。

发布时请保留 LiveKit FFI 和 SkiaSharp 原生库。音频、摄像头和 Linux 屏幕共享的运行时依赖见 [LiveKit 说明](../livekit_mewui/README.md)。

Windows、支持 StatusNotifierItem 的 Linux 桌面和 macOS 支持托盘图标（macOS 上位于菜单栏）。单击图标切换窗口显隐；关闭主窗口会隐藏窗口并保持运行。右键菜单中的「退出程序」会结束进程，macOS 也可用 Control + 单击打开菜单。Windows 发布时请保留 NotificationIcon.NET 的原生库。

新消息使用 Notify.NET 的平台后端发送系统通知。自己发的消息和前台正在查看的会话不提醒；群聊仅提醒提及自己或回复自己的消息。点击通知可打开对应会话。Linux 需要 `libnotify` 和桌面的通知服务；macOS 需要系统通知权限，建议以 `.app` 包分发。Windows 直接从发布目录加载 Notify.NET 提供的 `WinToastWrapper.dll`，请随程序一起分发该文件。

远程图片按服务器、账号和文件哈希保存在本地，重启后可复用。Linux 默认路径为 `${XDG_CACHE_HOME:-$HOME/.cache}/LingCat/images`；指定 `--data-dir` 时存到该目录下的 `cache/images`。磁盘缓存上限为 256 MiB，单张超过 32 MiB 的图片不写入磁盘缓存。关闭客户端后可以删除缓存目录释放空间。
