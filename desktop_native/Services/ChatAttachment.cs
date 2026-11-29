namespace LingCat_Desktop.Services;

internal sealed class ChatAttachment(string name, string mime, string? path, byte[]? bytes = null)
{
    public string Name { get; } = name;
    public string Mime { get; } = mime;
    public string DraftKey { get; } = $"pending-{Guid.NewGuid():N}";
    public string DraftReference => $"![{Mime.Split('/')[0] switch { "image" => "图片", "video" => "视频", "audio" => "音频", _ => "文件" }}-{Name.Replace('[', '［').Replace(']', '］').Replace('\r', ' ').Replace('\n', ' ')}](file:{DraftKey})";
    public string? Hash { get; set; }
    public Stream Open() => path is not null ? File.OpenRead(path) : new MemoryStream(bytes!, writable: false);

    public static ChatAttachment FromPath(string path) => new(System.IO.Path.GetFileName(path),
        System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp",
            ".bmp" => "image/bmp", ".tiff" or ".tif" => "image/tiff", ".svg" => "image/svg+xml", ".avif" => "image/avif",
            ".mp4" => "video/mp4", ".webm" => "video/webm", ".mov" => "video/quicktime",
            ".mp3" => "audio/mpeg", ".ogg" => "audio/ogg", ".wav" => "audio/wav", ".m4a" => "audio/mp4",
            ".pdf" => "application/pdf", ".zip" => "application/zip", ".txt" => "text/plain",
            _ => "application/octet-stream",
        }, path);

    public static string[] LocalPaths(string uriList) => uriList.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(s => Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.IsFile && uri.Host is "" or "localhost" ? uri.LocalPath : null)
        .OfType<string>().ToArray();
}
