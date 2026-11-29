using System.Runtime.InteropServices;

namespace LingCat.LiveKit.Media;

// A private bus connection scopes portal requests and sessions to this capture.
internal sealed partial class LinuxScreenPortal : IDisposable
{
    private const string Desktop = "org.freedesktop.portal.Desktop", Path = "/org/freedesktop/portal/desktop";
    private const string Cast = "org.freedesktop.portal.ScreenCast", Session = "org.freedesktop.portal.Session";
    private nint _bus, _context;
    private string _sender = "", _session = "";
    private uint _closedSubscription;
    private bool _closed;
    public int FileDescriptor { get; private set; } = -1;
    public uint Node { get; private set; }

    public static LinuxScreenPortal Open(CancellationToken token)
    {
        var portal = new LinuxScreenPortal();
        try { portal.Connect(token); return portal; }
        catch { portal.Dispose(); throw; }
    }

    private void Connect(CancellationToken token)
    {
        var address = g_dbus_address_get_for_bus_sync(2, 0, out var error); // G_BUS_TYPE_SESSION
        if (address == 0) throw Error("无法找到会话 D-Bus", error);
        try { _bus = g_dbus_connection_new_for_address_sync(address, 9, 0, 0, out error); } // client + message bus
        finally { g_free(address); }
        if (_bus == 0) throw Error("无法连接会话 D-Bus", error);
        g_dbus_connection_set_exit_on_close(_bus, 0);
        _sender = Utf8(g_dbus_connection_get_unique_name(_bus))[1..].Replace('.', '_');
        _context = g_main_context_new();
        g_main_context_push_thread_default(_context);
        try
        {
            using var properties = Child(Call("org.freedesktop.DBus.Properties", "GetAll", $"('{Cast}',)"), 0, releaseParent: true);
            uint types = GetUInt(properties.Handle, "AvailableSourceTypes") & 3;
            if (types == 0) throw new IOException("当前桌面门户不支持共享显示器或窗口。");
            var sessionToken = NewToken();
            using var created = Request("CreateSession", "", $", 'session_handle_token': <'{sessionToken}'>", token);
            using var session = new Variant(g_variant_lookup_value(created.Handle, "session_handle", 0));
            if (session.Handle == 0) throw new IOException("桌面门户没有返回共享会话。");
            _session = Utf8(g_variant_get_string(session.Handle, 0));
            _closedSubscription = Subscribe(Session, "Closed", _session, (_, _, _, _, _, _, _) => _closed = true);
            var cursor = (GetUInt(properties.Handle, "AvailableCursorModes") & 2) != 0 ? ", 'cursor_mode': <uint32 2>" : "";
            using var selected = Request("SelectSources", $"objectpath '{_session}', ", $", 'types': <uint32 {types}>, 'multiple': <false>{cursor}", token);
            using var started = Request("Start", $"objectpath '{_session}', '', ", "", token);
            using var streams = new Variant(g_variant_lookup_value(started.Handle, "streams", 0));
            if (streams.Handle == 0 || g_variant_n_children(streams.Handle) != 1) throw new IOException("桌面门户没有返回一个可用的共享源。");
            using var stream = Child(streams.Handle, 0);
            using var node = Child(stream.Handle, 0);
            Node = g_variant_get_uint32(node.Handle);
            token.ThrowIfCancellationRequested();
            using var args = Parse($"(objectpath '{_session}', @a{{sv}} {{}})");
            using var reply = new Variant(g_dbus_connection_call_with_unix_fd_list_sync(_bus, Desktop, Path, Cast,
                "OpenPipeWireRemote", args.Handle, 0, 0, 5000, 0, out var list, 0, out error));
            try
            {
                if (reply.Handle == 0) throw Error("无法打开 PipeWire 会话", error);
                if (list == 0) throw new IOException("桌面门户未返回 PipeWire 文件描述符。");
                using var index = Child(reply.Handle, 0);
                FileDescriptor = g_unix_fd_list_get(list, g_variant_get_handle(index.Handle), out error);
                if (FileDescriptor < 0) throw Error("无法读取 PipeWire 文件描述符", error);
            }
            finally { if (list != 0) g_object_unref(list); }
        }
        finally { g_main_context_pop_thread_default(_context); }
    }

    private Variant Request(string method, string positional, string options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string id = NewToken(), path = $"{Path}/request/{_sender}/{id}";
        nint response = 0;
        var subscription = Subscribe("org.freedesktop.portal.Request", "Response", path,
            (_, _, _, _, _, parameters, _) => { if (response == 0) response = g_variant_ref(parameters); });
        try
        {
            var comma = positional.Length == 0 ? "," : "";
            using var request = Child(Call(Cast, method, $"({positional}{{'handle_token': <'{id}'>{options}}}{comma})"), 0, releaseParent: true);
            if (Utf8(g_variant_get_string(request.Handle, 0)) != path) throw new IOException("桌面门户不支持此共享请求。");
            while (response == 0)
            {
                token.ThrowIfCancellationRequested();
                CheckOpen();
                if (response == 0) token.WaitHandle.WaitOne(30);
            }
            using var status = Child(response, 0);
            uint code = g_variant_get_uint32(status.Handle);
            if (code != 0) throw new IOException(code == 1 ? "已取消屏幕共享。" : "桌面门户拒绝了屏幕共享请求。");
            return Child(response, 1);
        }
        finally
        {
            g_dbus_connection_signal_unsubscribe(_bus, subscription);
            if (response != 0) g_variant_unref(response);
        }
    }

    // Keep callbacks alive until their GLib destroy notification, including queued dispatches.
    private uint Subscribe(string iface, string signal, string path, Signal handler) =>
        g_dbus_connection_signal_subscribe(_bus, Desktop, iface, signal, path, 0, 0,
            Dispatch, GCHandle.ToIntPtr(GCHandle.Alloc(handler)), FreeHandler);

    private delegate void Signal(nint connection, nint sender, nint path, nint iface, nint name, nint parameters, nint data);
    private delegate void Destroy(nint data);
    private static readonly Signal Dispatch = (a, b, c, d, e, f, data) => ((Signal)GCHandle.FromIntPtr(data).Target!)(a, b, c, d, e, f, data);
    private static readonly Destroy FreeHandler = data => GCHandle.FromIntPtr(data).Free();

    private nint Call(string iface, string method, string arguments)
    {
        using var args = Parse(arguments);
        var reply = g_dbus_connection_call_sync(_bus, Desktop, Path, iface, method, args.Handle, 0, 0, 5000, 0, out var error);
        return reply != 0 ? reply : throw Error("桌面门户调用失败", error);
    }

    public void CheckOpen()
    {
        while (g_main_context_iteration(_context, 0) != 0) { }
        if (_closed || g_dbus_connection_is_closed(_bus) != 0) throw new IOException("桌面已结束屏幕共享。");
    }

    public void Dispose()
    {
        if (FileDescriptor >= 0) { close(FileDescriptor); FileDescriptor = -1; }
        if (_bus != 0)
        {
            if (_closedSubscription != 0) g_dbus_connection_signal_unsubscribe(_bus, _closedSubscription);
            // Disconnecting the private bus also closes pending requests and the portal session.
            g_dbus_connection_close_sync(_bus, 0, 0);
            g_object_unref(_bus);
            _bus = 0;
        }
        if (_context != 0)
        {
            while (g_main_context_iteration(_context, 0) != 0) { }
            g_main_context_unref(_context);
            _context = 0;
        }
    }

    private static string NewToken() => $"lingcat_{Guid.NewGuid():N}";
    private static string Utf8(nint value) => Marshal.PtrToStringUTF8(value) ?? "";
    private static Variant Parse(string text)
    {
        var variant = g_variant_parse(0, text, 0, 0, out var error);
        return variant != 0 ? new(g_variant_take_ref(variant)) : throw Error("无法构造桌面门户参数", error);
    }
    private static Variant Child(nint parent, nuint index, bool releaseParent = false)
    {
        try { return new(g_variant_get_child_value(parent, index)); }
        finally { if (releaseParent) g_variant_unref(parent); }
    }
    private static uint GetUInt(nint dictionary, string key)
    {
        using var value = new Variant(g_variant_lookup_value(dictionary, key, 0));
        return value.Handle == 0 ? 0 : g_variant_get_uint32(value.Handle);
    }
    private readonly struct Variant(nint handle) : IDisposable
    {
        public nint Handle => handle;
        public void Dispose() { if (handle != 0) g_variant_unref(handle); }
    }

    public static IOException Error(string message, nint error)
    {
        if (error == 0) return new IOException(message);
        try { return new IOException($"{message}：{Utf8(Marshal.ReadIntPtr(error, 8))}"); }
        finally { g_error_free(error); }
    }

    private const string Gio = "libgio-2.0.so.0", Glib = "libglib-2.0.so.0", Obj = "libgobject-2.0.so.0";
    [LibraryImport("libc")] private static partial int close(int fd);
    [LibraryImport(Gio)] private static partial nint g_dbus_address_get_for_bus_sync(int type, nint cancellable, out nint error);
    [LibraryImport(Gio)] private static partial nint g_dbus_connection_new_for_address_sync(nint address, int flags, nint observer, nint cancellable, out nint error);
    [LibraryImport(Gio)] private static partial void g_dbus_connection_set_exit_on_close(nint connection, int exit);
    [LibraryImport(Gio)] private static partial nint g_dbus_connection_get_unique_name(nint connection);
    [LibraryImport(Gio)] private static partial int g_dbus_connection_is_closed(nint connection);
    [LibraryImport(Gio)] private static partial int g_dbus_connection_close_sync(nint connection, nint cancellable, nint error);
    [DllImport(Gio, CallingConvention = CallingConvention.Cdecl)] private static extern uint g_dbus_connection_signal_subscribe(nint connection, [MarshalAs(UnmanagedType.LPUTF8Str)] string sender, [MarshalAs(UnmanagedType.LPUTF8Str)] string iface, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint arg0, int flags, Signal handler, nint data, Destroy destroy);
    [LibraryImport(Gio)] private static partial void g_dbus_connection_signal_unsubscribe(nint connection, uint id);
    [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] private static partial nint g_dbus_connection_call_sync(nint connection, string bus, string path, string iface, string method, nint args, nint replyType, int flags, int timeout, nint cancellable, out nint error);
    [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] private static partial nint g_dbus_connection_call_with_unix_fd_list_sync(nint connection, string bus, string path, string iface, string method, nint args, nint replyType, int flags, int timeout, nint inList, out nint outList, nint cancellable, out nint error);
    [LibraryImport(Gio)] private static partial int g_unix_fd_list_get(nint list, int index, out nint error);
    [LibraryImport(Obj)] private static partial void g_object_unref(nint obj);
    [LibraryImport(Glib)] private static partial void g_free(nint data);
    [LibraryImport(Glib)] private static partial void g_error_free(nint error);
    [LibraryImport(Glib)] private static partial nint g_main_context_new();
    [LibraryImport(Glib)] private static partial void g_main_context_unref(nint context);
    [LibraryImport(Glib)] private static partial void g_main_context_push_thread_default(nint context);
    [LibraryImport(Glib)] private static partial void g_main_context_pop_thread_default(nint context);
    [LibraryImport(Glib)] private static partial int g_main_context_iteration(nint context, int mayBlock);
    [LibraryImport(Glib, StringMarshalling = StringMarshalling.Utf8)] private static partial nint g_variant_parse(nint type, string text, nint limit, nint end, out nint error);
    [LibraryImport(Glib)] private static partial nint g_variant_take_ref(nint value);
    [LibraryImport(Glib)] private static partial nint g_variant_ref(nint value);
    [LibraryImport(Glib)] private static partial void g_variant_unref(nint value);
    [LibraryImport(Glib, StringMarshalling = StringMarshalling.Utf8)] private static partial nint g_variant_lookup_value(nint value, string key, nint type);
    [LibraryImport(Glib)] private static partial nint g_variant_get_child_value(nint value, nuint index);
    [LibraryImport(Glib)] private static partial nuint g_variant_n_children(nint value);
    [LibraryImport(Glib)] private static partial nint g_variant_get_string(nint value, nint length);
    [LibraryImport(Glib)] private static partial uint g_variant_get_uint32(nint value);
    [LibraryImport(Glib)] private static partial int g_variant_get_handle(nint value);
}
