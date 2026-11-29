"""Portal/PipeWire source for the desktop demo. Stdout is packed BGRA only."""

import os
import sys
import uuid

try:
    import gi
    gi.require_version("Gst", "1.0")
    gi.require_version("GstVideo", "1.0")
    from gi.repository import Gio, GLib, Gst, GstVideo
except (ImportError, ValueError):
    sys.exit("LingCat: 请安装 PyGObject、GStreamer 和 GstVideo introspection 运行库。")

DESKTOP = "org.freedesktop.portal.Desktop"
PATH = "/org/freedesktop/portal/desktop"
CAST = "org.freedesktop.portal.ScreenCast"
WIDTH, HEIGHT, FPS = 1280, 720, 15


class Portal:
    def __init__(self):
        self.bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        self.sender = self.bus.get_unique_name()[1:].replace(".", "_")
        self.session = None
        self.closed = False
        self.subscription = 0

    def request(self, method, signature, *args, **options):
        token = "lingcat_" + uuid.uuid4().hex
        options["handle_token"] = GLib.Variant("s", token)
        path = f"{PATH}/request/{self.sender}/{token}"
        loop = GLib.MainLoop()
        result = []

        def response(_bus, _sender, _path, _interface, _signal, parameters):
            result.append(parameters.unpack())
            loop.quit()

        subscription = self.bus.signal_subscribe(DESKTOP, "org.freedesktop.portal.Request", "Response",
                                                 path, None, Gio.DBusSignalFlags.NONE, response)
        timeout = GLib.timeout_source_new_seconds(75)
        def timed_out(_):
            loop.quit()
            return GLib.SOURCE_REMOVE

        timeout.set_callback(timed_out)
        timeout.attach()
        try:
            (actual_path,) = self.bus.call_sync(DESKTOP, PATH, CAST, method,
                GLib.Variant(signature, (*args, options)), GLib.VariantType.new("(o)"),
                Gio.DBusCallFlags.NONE, 5000, None).unpack()
            if actual_path != path:
                raise RuntimeError("桌面门户版本不支持此共享请求。")
            loop.run()
            if not result:
                raise RuntimeError("等待桌面门户确认超时。")
            status, values = result[0]
            if status != 0:
                raise RuntimeError("已取消屏幕共享。" if status == 1 else "桌面门户拒绝了屏幕共享请求。")
            return values
        finally:
            timeout.destroy()
            self.bus.signal_unsubscribe(subscription)

    def open(self):
        properties = self.bus.call_sync(DESKTOP, PATH, "org.freedesktop.DBus.Properties", "GetAll",
            GLib.Variant("(s)", (CAST,)), GLib.VariantType.new("(a{sv})"), Gio.DBusCallFlags.NONE, 5000, None).unpack()[0]
        types = properties.get("AvailableSourceTypes", 0) & 3
        if not types:
            raise RuntimeError("当前桌面门户不支持共享显示器或窗口。")
        self.session = self.request("CreateSession", "(a{sv})",
            session_handle_token=GLib.Variant("s", "lingcat_" + uuid.uuid4().hex))["session_handle"]
        self.subscription = self.bus.signal_subscribe(DESKTOP, "org.freedesktop.portal.Session", "Closed",
            self.session, None, Gio.DBusSignalFlags.NONE, self.on_closed)
        options = {"types": GLib.Variant("u", types), "multiple": GLib.Variant("b", False)}
        if properties.get("AvailableCursorModes", 0) & 2:
            options["cursor_mode"] = GLib.Variant("u", 2)
        self.request("SelectSources", "(oa{sv})", self.session, **options)
        streams = self.request("Start", "(osa{sv})", self.session, "").get("streams", [])
        if len(streams) != 1:
            raise RuntimeError("桌面门户没有返回一个可用的共享源。")
        reply, fds = self.bus.call_with_unix_fd_list_sync(DESKTOP, PATH, CAST, "OpenPipeWireRemote",
            GLib.Variant("(oa{sv})", (self.session, {})), GLib.VariantType.new("(h)"),
            Gio.DBusCallFlags.NONE, 5000, None, None)
        return streams[0][0], fds.get(reply.unpack()[0])

    def on_closed(self, *_):
        self.closed = True

    def close(self):
        if self.subscription:
            self.bus.signal_unsubscribe(self.subscription)
        if self.session and not self.closed:
            try:
                self.bus.call_sync(DESKTOP, self.session, "org.freedesktop.portal.Session", "Close",
                                   None, None, Gio.DBusCallFlags.NONE, 1500, None)
            except GLib.Error:
                pass


def capture(test_pattern):
    Gst.init(None)
    portal = pipeline = fd = None
    try:
        if test_pattern:
            source = "videotestsrc is-live=true pattern=ball"
        else:
            if not Gst.ElementFactory.find("pipewiresrc"):
                raise RuntimeError("找不到 GStreamer pipewiresrc，请安装 PipeWire 插件。")
            portal = Portal()
            node, fd = portal.open()
            source = f"pipewiresrc fd={fd} path={node} always-copy=true keepalive-time=200"
        pipeline = Gst.parse_launch(f"{source} ! videoconvert ! videoscale add-borders=true ! videorate "
            f"! video/x-raw,format=BGRA,width={WIDTH},height={HEIGHT},framerate={FPS}/1,pixel-aspect-ratio=1/1 "
            "! appsink name=frames max-buffers=1 drop=true sync=false")
        sink, bus = pipeline.get_by_name("frames"), pipeline.get_bus()
        if pipeline.set_state(Gst.State.PLAYING) == Gst.StateChangeReturn.FAILURE:
            raise RuntimeError("无法启动 GStreamer 采集管道。")
        context = GLib.MainContext.default()
        while True:
            while context.pending():
                context.iteration(False)
            if portal and portal.closed:
                raise RuntimeError("桌面已结束屏幕共享。")
            message = bus.pop_filtered(Gst.MessageType.ERROR | Gst.MessageType.EOS)
            if message:
                if message.type == Gst.MessageType.ERROR:
                    raise RuntimeError(f"屏幕采集失败：{message.parse_error()[0].message}")
                return
            sample = sink.emit("try-pull-sample", 200 * Gst.MSECOND)
            if sample is None:
                continue
            buffer = sample.get_buffer()
            meta = GstVideo.buffer_get_video_meta(buffer)
            info = GstVideo.VideoInfo.new_from_caps(sample.get_caps())
            stride, offset = (meta.stride[0], meta.offset[0]) if meta else (info.stride[0], info.offset[0])
            row = WIDTH * 4
            ok, mapped = buffer.map(Gst.MapFlags.READ)
            if not ok:
                raise RuntimeError("无法读取屏幕像素缓冲区。")
            try:
                data = memoryview(mapped.data)
                if stride < row or offset + (HEIGHT - 1) * stride + row > len(data):
                    raise RuntimeError("屏幕像素缓冲区布局不受支持。")
                if stride == row:
                    sys.stdout.buffer.write(data[offset:offset + row * HEIGHT])
                else:
                    for y in range(HEIGHT):
                        start = offset + y * stride
                        sys.stdout.buffer.write(data[start:start + row])
                sys.stdout.buffer.flush()
                data.release()
            finally:
                buffer.unmap(mapped)
    finally:
        if pipeline is not None:
            pipeline.set_state(Gst.State.NULL)
        if fd is not None:
            os.close(fd)
        if portal is not None:
            portal.close()


if __name__ == "__main__":
    try:
        capture("--test-pattern" in sys.argv[1:])
    except BrokenPipeError:
        pass
    except (GLib.Error, RuntimeError) as exc:
        sys.exit(f"LingCat: {exc}")
