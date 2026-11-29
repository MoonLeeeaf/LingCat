using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using LingCat.LiveKit.MewUI;

if (OperatingSystem.IsLinux()) { X11Platform.Register(); MewVGX11Backend.Register(); }
else if (OperatingSystem.IsWindows()) { Win32Platform.Register(); Direct2DBackend.Register(); }
else if (OperatingSystem.IsMacOS()) { MacOSPlatform.Register(); MewVGMacOSBackend.Register(); }
else throw new PlatformNotSupportedException();

var window = new Window { Title = "LingCat LiveKit", Padding = Thickness.Zero };
window.Resizable(960, 650, 480, 370, 2200, 1600);
Application.Create().OnStartup(() => { _ = MeetingWindow.Attach(window, args); }).Run(window);
