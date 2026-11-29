using System.Runtime.InteropServices;
using System.Text;

namespace LingCat_Desktop.Services;

internal static partial class ChatClipboard
{
    internal const int MaxPastedImageBytes = 32 * 1024 * 1024;

    public static (string[] Paths, byte[]? Png) ReadAttachments()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return ReadLinuxAttachments();
            if (OperatingSystem.IsWindows()) return ReadWindowsAttachments();
            if (OperatingSystem.IsMacOS()) return ReadMacAttachments();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or ArgumentException) { }
        return ([], null);
    }

    private static (string[], byte[]?) ReadLinuxAttachments()
    {
        GdkSetAllowedBackends("x11");
        if (GtkInit(0, 0) == 0) return ([], null);
        var clipboard = GtkGetClipboard(GdkAtom("CLIPBOARD", 0));
        if (clipboard == 0) return ([], null);
        var uris = ReadGtkSelection(clipboard, "text/uri-list", 1024 * 1024);
        if (uris is not null)
        {
            var paths = ChatAttachment.LocalPaths(Encoding.UTF8.GetString(uris).TrimEnd('\0'));
            if (paths.Length > 0) return (paths, null);
        }
        var png = ReadGtkSelection(clipboard, "image/png", MaxPastedImageBytes);
        if (png is not null) return ([], png);
        foreach (var type in new[] { "image/jpeg", "image/webp", "image/gif", "image/bmp" })
        {
            var data = ReadGtkSelection(clipboard, type, MaxPastedImageBytes);
            if (data is not null && EncodePng(data) is { } converted) return ([], converted);
        }
        return ([], null);
    }

    private static byte[]? ReadGtkSelection(nint clipboard, string type, int limit)
    {
        var target = GdkAtom(type, 0);
        if (GtkHasTarget(clipboard, target) == 0) return null;
        var selection = GtkWaitContents(clipboard, target);
        if (selection == 0) return null;
        try
        {
            int size = GtkSelectionLength(selection);
            return size > 0 && size <= limit ? CopyBytes(GtkSelectionBytes(selection), (nuint)size) : null;
        }
        finally { GtkSelectionFree(selection); }
    }

    private static (string[], byte[]?) ReadWindowsAttachments()
    {
        if (OpenClipboard(0) == 0) return ([], null);
        try
        {
            var drop = GetClipboardData(15); // CF_HDROP
            if (drop != 0)
            {
                uint count = DragQueryFile(drop, uint.MaxValue, null, 0);
                var paths = new List<string>();
                for (uint i = 0; i < Math.Min(count, 1024); i++)
                {
                    uint length = DragQueryFile(drop, i, null, 0);
                    if (length == 0 || length > 32767) continue;
                    var path = new char[length + 1];
                    if (DragQueryFile(drop, i, path, (uint)path.Length) == length) paths.Add(new string(path, 0, (int)length));
                }
                if (paths.Count > 0) return (paths.ToArray(), null);
            }
            var png = GetClipboardData(RegisterClipboardFormat("PNG"));
            var bytes = ReadGlobal(png);
            if (bytes is not null) return ([], bytes);
            // Most Windows screenshot tools expose a DIB even when they don't offer PNG.
            var dib = ReadGlobal(GetClipboardData(17)) ?? ReadGlobal(GetClipboardData(8));
            return ([], dib is null ? null : DibToPng(dib));
        }
        finally { CloseClipboard(); }
    }

    private static byte[]? ReadGlobal(nint handle)
    {
        if (handle == 0) return null;
        var buffer = GlobalLock(handle);
        if (buffer == 0) return null;
        try { return CopyBytes(buffer, GlobalSize(handle)); }
        finally { GlobalUnlock(handle); }
    }

    private static byte[]? DibToPng(byte[] dib)
    {
        if (dib.Length < 40) return null;
        var header = BitConverter.ToUInt32(dib, 0);
        var width = BitConverter.ToInt32(dib, 4);
        var height = BitConverter.ToInt32(dib, 8);
        int bits = BitConverter.ToUInt16(dib, 14);
        uint compression = BitConverter.ToUInt32(dib, 16);
        uint colors = BitConverter.ToUInt32(dib, 32);
        if (header < 40 || header > dib.Length || bits is not (1 or 4 or 8 or 16 or 24 or 32) ||
            width <= 0 || height == 0 || width * Math.Abs((long)height) > 25_000_000) return null;
        if (colors == 0 && bits <= 8) colors = 1u << bits;
        long offset = 14L + header + 4L * colors + (header == 40 && compression == 3 ? 12 : 0);
        if (offset >= dib.Length + 14L) return null;
        var bmp = new byte[dib.Length + 14];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2), bmp.Length);
        BitConverter.TryWriteBytes(bmp.AsSpan(10), (int)offset);
        dib.CopyTo(bmp, 14);
        return EncodePng(bmp);
    }

    private static (string[], byte[]?) ReadMacAttachments()
    {
        var pool = Send(Send(GetClass("NSAutoreleasePool"), Selector("alloc")), Selector("init"));
        try
        {
            var pasteboard = Send(GetClass("NSPasteboard"), Selector("generalPasteboard"));
            var files = SendObject(pasteboard, Selector("propertyListForType:"), SendString(GetClass("NSString"), Selector("stringWithUTF8String:"), "NSFilenamesPboardType"));
            var paths = new List<string>();
            for (nuint i = 0, count = (nuint)Send(files, Selector("count")); i < Math.Min(count, 1024u); i++)
            {
                var file = SendObject(files, Selector("objectAtIndex:"), (nint)i);
                if (Marshal.PtrToStringUTF8(Send(file, Selector("UTF8String"))) is { } path) paths.Add(path);
            }
            if (paths.Count > 0) return (paths.ToArray(), null);
            var items = Send(pasteboard, Selector("pasteboardItems"));
            for (nuint i = 0, count = (nuint)Send(items, Selector("count")); i < Math.Min(count, 1024u); i++)
            {
                var item = SendObject(items, Selector("objectAtIndex:"), (nint)i);
                var url = SendObject(item, Selector("stringForType:"), SendString(GetClass("NSString"), Selector("stringWithUTF8String:"), "public.file-url"));
                if (Marshal.PtrToStringUTF8(Send(url, Selector("UTF8String"))) is { } uri) paths.AddRange(ChatAttachment.LocalPaths(uri));
            }
            if (paths.Count > 0) return (paths.ToArray(), null);
            var png = Data("public.png");
            if (png != 0) return ([], CopyBytes(Send(png, Selector("bytes")), (nuint)Send(png, Selector("length"))));
            var tiff = Data("public.tiff");
            if (tiff == 0 || (nuint)Send(tiff, Selector("length")) > MaxPastedImageBytes) return ([], null);
            var bitmap = SendObject(GetClass("NSBitmapImageRep"), Selector("imageRepWithData:"), tiff);
            if ((long)Send(bitmap, Selector("pixelsWide")) * (long)Send(bitmap, Selector("pixelsHigh")) > 25_000_000) return ([], null);
            png = SendTwo(bitmap, Selector("representationUsingType:properties:"), 4, Send(GetClass("NSDictionary"), Selector("dictionary")));
            return ([], CopyBytes(Send(png, Selector("bytes")), (nuint)Send(png, Selector("length"))));

            nint Data(string type) => SendObject(pasteboard, Selector("dataForType:"), SendString(GetClass("NSString"), Selector("stringWithUTF8String:"), type));
        }
        finally { Send(pool, Selector("drain")); }
    }

    private static byte[]? EncodePng(byte[] bytes)
    {
        using var data = SkiaSharp.SKData.CreateCopy(bytes);
        using var codec = SkiaSharp.SKCodec.Create(data);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            (long)codec.Info.Width * codec.Info.Height > 25_000_000) return null;
        using var bitmap = SkiaSharp.SKBitmap.Decode(codec);
        using var encoded = bitmap?.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return encoded is not null && encoded.Size <= MaxPastedImageBytes ? encoded.ToArray() : null;
    }

    private static byte[]? CopyBytes(nint ptr, nuint size)
    {
        if (ptr == 0 || size == 0 || size > MaxPastedImageBytes) return null;
        var bytes = new byte[(int)size];
        Marshal.Copy(ptr, bytes, 0, bytes.Length);
        return bytes;
    }

    [LibraryImport(Gtk, EntryPoint = "gtk_clipboard_wait_is_target_available")] private static partial int GtkHasTarget(nint clipboard, nint target);
    [LibraryImport(Gtk, EntryPoint = "gtk_clipboard_wait_for_contents")] private static partial nint GtkWaitContents(nint clipboard, nint target);
    [LibraryImport(Gtk, EntryPoint = "gtk_selection_data_get_length")] private static partial int GtkSelectionLength(nint selection);
    [LibraryImport(Gtk, EntryPoint = "gtk_selection_data_get_data")] private static partial nint GtkSelectionBytes(nint selection);
    [LibraryImport(Gtk, EntryPoint = "gtk_selection_data_free")] private static partial void GtkSelectionFree(nint selection);
    [LibraryImport("user32.dll")] private static partial nint GetClipboardData(uint format);
    [LibraryImport("kernel32.dll")] private static partial nuint GlobalSize(nint memory);
    [DllImport("shell32.dll", EntryPoint = "DragQueryFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint DragQueryFile(nint drop, uint index, [Out] char[]? path, uint length);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] private static partial nint SendObject(nint receiver, nint selector, nint arg);
    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")] private static partial nint SendTwo(nint receiver, nint selector, nint first, nint second);
}
