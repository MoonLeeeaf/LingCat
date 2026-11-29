using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Aprillz.MewUI;

namespace LingCat_Desktop.Services;

internal static partial class ChatClipboard
{
    private static Process? _linuxOwner;

    public static bool CopyText(string text) => OperatingSystem.IsLinux()
        ? StartLinuxOwner("text", Encoding.UTF8.GetBytes(text))
        : Application.Current?.PlatformServices.Clipboard?.TrySetText(text) == true;

    public static unsafe bool CopyImage(byte[] png, byte[]? dib)
    {
        if (OperatingSystem.IsLinux()) return StartLinuxOwner("image", png);

        if (OperatingSystem.IsWindows())
        {
            var owner = Application.Current?.MainWindow?.Handle ?? 0;
            if (owner == 0 || OpenClipboard(owner) == 0) return false;
            try
            {
                if (EmptyClipboard() == 0) return false;
                bool copied = SetWindowsData(RegisterClipboardFormat("PNG"), png);
                if (dib is not null) copied |= SetWindowsData(17, dib); // CF_DIBV5
                return copied;
            }
            finally { CloseClipboard(); }
        }

        if (OperatingSystem.IsMacOS())
        {
            var pasteboard = Send(GetClass("NSPasteboard"), Selector("generalPasteboard"));
            var type = SendString(GetClass("NSString"), Selector("stringWithUTF8String:"), "public.png");
            fixed (byte* bytes = png)
            {
                var data = SendBytes(GetClass("NSData"), Selector("dataWithBytes:length:"), bytes, (nuint)png.Length);
                if (pasteboard == 0 || data == 0 || type == 0) return false;
                Send(pasteboard, Selector("clearContents"));
                return SendPasteboardData(pasteboard, Selector("setData:forType:"), data, type) != 0;
            }
        }
        return false;
    }

    private static bool StartLinuxOwner(string kind, byte[] bytes)
    {
        Process? process = null;
        try
        {
            if (Environment.ProcessPath is not { } executable) return false;
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            };
            start.Environment["GDK_BACKEND"] = "x11";
            if (Path.GetFileName(executable) == "dotnet")
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, typeof(ChatClipboard).Assembly.GetName().Name + ".dll"));
            start.ArgumentList.Add("--clipboard-owner");
            start.ArgumentList.Add(kind);
            process = Process.Start(start);
            if (process is null) return false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var input = process.StandardInput.BaseStream;
            input.WriteAsync(BitConverter.GetBytes(bytes.Length), timeout.Token).AsTask().GetAwaiter().GetResult();
            input.WriteAsync(bytes, timeout.Token).AsTask().GetAwaiter().GetResult();
            if (process.StandardOutput.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult() != "ready") return false;
            Stop();
            _linuxOwner = process;
            process = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return false;
        }
        finally { ReleaseOwner(process); }
    }

    // GTK and Notify.NET both use the default GLib context. Keep the clipboard event loop
    // in a separate process so GTK callbacks never run on Notify.NET's worker thread.
    public static unsafe int RunLinuxOwner(string kind)
    {
        if (kind is not ("text" or "image")) return 1;
        try
        {
            var input = Console.OpenStandardInput();
            Span<byte> length = stackalloc byte[4];
            input.ReadExactly(length);
            int size = BitConverter.ToInt32(length);
            if (size is < 0 or > 300 * 1024 * 1024) return 1;
            var data = new byte[size];
            input.ReadExactly(data);
            // The main window uses X11/XWayland. A windowless Wayland helper has no input
            // serial and cannot reliably claim the regular clipboard.
            GdkSetAllowedBackends("x11");
            if (GtkInit(0, 0) == 0) return 1;
            var clipboard = GtkGetClipboard(GdkAtom("CLIPBOARD", 0));
            if (clipboard == 0) return 1;
            if (kind == "text") GtkSetText(clipboard, Encoding.UTF8.GetString(data), -1);
            else
            {
                var loader = PixbufLoaderNew();
                if (loader == 0) return 1;
                try
                {
                    fixed (byte* bytes = data)
                        if (PixbufLoaderWrite(loader, bytes, (nuint)data.Length, 0) == 0) return 1;
                    if (PixbufLoaderClose(loader, 0) == 0) return 1;
                    var pixbuf = PixbufLoaderGetPixbuf(loader);
                    if (pixbuf == 0) return 1;
                    GtkSetImage(clipboard, pixbuf);
                }
                finally { ObjectUnref(loader); }
            }
            var parentClosed = Task.Run(() => input.ReadByte());
            Console.WriteLine("ready");
            while (!parentClosed.IsCompleted)
            {
                for (int i = 0; i < 16 && GtkEventsPending() != 0; i++) GtkIterate(0);
                Thread.Sleep(15);
            }
            return 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException)
        {
            return 1;
        }
    }

    public static void Stop()
    {
        ReleaseOwner(_linuxOwner);
        _linuxOwner = null;
    }

    private static void ReleaseOwner(Process? process)
    {
        if (process is null) return;
        try { process.StandardInput.Close(); }
        catch (IOException) { }
        finally { process.Dispose(); }
    }

    private static bool SetWindowsData(uint format, byte[] data)
    {
        if (format == 0) return false;
        var memory = GlobalAlloc(2, (nuint)data.Length); // GMEM_MOVEABLE
        if (memory == 0) return false;
        try
        {
            var buffer = GlobalLock(memory);
            if (buffer == 0) return false;
            try { Marshal.Copy(data, 0, buffer, data.Length); }
            finally { GlobalUnlock(memory); }
            if (SetClipboardData(format, memory) == 0) return false;
            memory = 0; // Clipboard now owns the allocation.
            return true;
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }

    private const string Gtk = "libgtk-3.so.0";
    private const string Pixbuf = "libgdk_pixbuf-2.0.so.0";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    [LibraryImport(Gtk, EntryPoint = "gtk_init_check")] private static partial int GtkInit(nint argc, nint argv);
    [LibraryImport(Gtk, EntryPoint = "gtk_events_pending")] private static partial int GtkEventsPending();
    [LibraryImport(Gtk, EntryPoint = "gtk_main_iteration_do")] private static partial int GtkIterate(int blocking);
    [LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_atom_intern", StringMarshalling = StringMarshalling.Utf8)] private static partial nint GdkAtom(string name, int onlyIfExists);
    [LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_set_allowed_backends", StringMarshalling = StringMarshalling.Utf8)] private static partial void GdkSetAllowedBackends(string backends);
    [LibraryImport(Gtk, EntryPoint = "gtk_clipboard_get")] private static partial nint GtkGetClipboard(nint atom);
    [LibraryImport(Gtk, EntryPoint = "gtk_clipboard_set_text", StringMarshalling = StringMarshalling.Utf8)] private static partial void GtkSetText(nint clipboard, string text, int length);
    [LibraryImport(Gtk, EntryPoint = "gtk_clipboard_set_image")] private static partial void GtkSetImage(nint clipboard, nint pixbuf);
    [LibraryImport(Pixbuf, EntryPoint = "gdk_pixbuf_loader_new")] private static partial nint PixbufLoaderNew();
    [LibraryImport(Pixbuf, EntryPoint = "gdk_pixbuf_loader_write")] private static unsafe partial int PixbufLoaderWrite(nint loader, byte* bytes, nuint length, nint error);
    [LibraryImport(Pixbuf, EntryPoint = "gdk_pixbuf_loader_close")] private static partial int PixbufLoaderClose(nint loader, nint error);
    [LibraryImport(Pixbuf, EntryPoint = "gdk_pixbuf_loader_get_pixbuf")] private static partial nint PixbufLoaderGetPixbuf(nint loader);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_object_unref")] private static partial void ObjectUnref(nint obj);
    [LibraryImport("user32.dll")] private static partial int OpenClipboard(nint owner);
    [LibraryImport("user32.dll")] private static partial int CloseClipboard();
    [LibraryImport("user32.dll")] private static partial int EmptyClipboard();
    [LibraryImport("user32.dll")] private static partial nint SetClipboardData(uint format, nint memory);
    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterClipboardFormat(string name);
    [LibraryImport("kernel32.dll")] private static partial nint GlobalAlloc(uint flags, nuint bytes);
    [LibraryImport("kernel32.dll")] private static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32.dll")] private static partial int GlobalUnlock(nint memory);
    [LibraryImport("kernel32.dll")] private static partial nint GlobalFree(nint memory);
    [LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)] private static partial nint GetClass(string name);
    [LibraryImport(ObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)] private static partial nint Selector(string name);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] private static partial nint Send(nint receiver, nint selector);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)] private static partial nint SendString(nint receiver, nint selector, string text);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] private static unsafe partial nint SendBytes(nint receiver, nint selector, byte* bytes, nuint length);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] private static partial byte SendPasteboardData(nint receiver, nint selector, nint data, nint type);
}
