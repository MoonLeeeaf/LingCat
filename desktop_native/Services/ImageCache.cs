using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Headers;
using Aprillz.MewUI.Resources;
using LingCat.ClientProtocol.Client;

namespace LingCat_Desktop.Services;

internal static class ImageCache
{
    private const long MaxCacheBytes = 256L * 1024 * 1024;
    private const int MaxEntryBytes = 32 * 1024 * 1024;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly SemaphoreSlim WriteLock = new(1);

    public static async Task<bool> IsRemoteImageAsync(AuthSession auth, string hash)
    {
        var token = await FileApi.RequestAccessUploadFileTokenAsync(auth.Client, new(auth.Stored.Token)).ConfigureAwait(false);
        var url = auth.Client.GetFileUrlByHashAndToken(hash, Uri.EscapeDataString(token));
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return false;
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true) return true;
        if (mime is not (null or "application/octet-stream")) return false;

        // A generic MIME type and missing extension do not rule out a WebP or another image.
        using var probe = new HttpRequestMessage(HttpMethod.Get, url);
        probe.Headers.Range = new RangeHeaderValue(0, 63);
        using var partial = await Http.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        if (!partial.IsSuccessStatusCode) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var stream = await partial.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var header = new byte[64];
        int count = await stream.ReadAtLeastAsync(header, header.Length, false, timeout.Token).ConfigureAwait(false);
        return ImageDecoders.DetectFormatId(header.AsSpan(0, count)) is not null;
    }

    public static Task<byte[]> GetAsync(AuthSession auth, string hash) =>
        GetOrFetchAsync(auth.Stored.Server, auth.User.Id, hash, async () =>
        {
            var token = await FileApi.RequestAccessUploadFileTokenAsync(auth.Client, new(auth.Stored.Token)).ConfigureAwait(false);
            return await Http.GetByteArrayAsync(auth.Client.GetFileUrlByHashAndToken(hash, Uri.EscapeDataString(token))).ConfigureAwait(false);
        });

    internal static async Task<byte[]> GetOrFetchAsync(string server, string userId, string hash, Func<Task<byte[]>> fetch)
    {
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("无效的图片文件哈希。");
        var scope = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(server + "\n" + userId)));
        var directory = AppPaths.ImageCacheDirectory;
        var path = Path.Combine(directory, $"{scope}-{hash.ToLowerInvariant()}.image");

        try
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length is > 0 and <= MaxEntryBytes)
            {
                var cached = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                if (MatchesHash(cached, hash))
                {
                    try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    return cached;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var bytes = await fetch().ConfigureAwait(false);
        if (!MatchesHash(bytes, hash)) throw new InvalidDataException("图片内容与文件哈希不一致。");
        if (bytes.Length is > 0 and <= MaxEntryBytes)
            await SaveAsync(directory, path, bytes).ConfigureAwait(false);
        return bytes;
    }

    private static bool MatchesHash(byte[] bytes, string hash) =>
        Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase);

    private static async Task SaveAsync(string directory, string path, byte[] bytes)
    {
        await WriteLock.WaitAsync().ConfigureAwait(false);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);

            // Cache hits touch the timestamp so recently used files are kept first.
            var files = new DirectoryInfo(directory).GetFiles("*.image")
                .OrderByDescending(file => file.LastWriteTimeUtc);
            long remaining = MaxCacheBytes;
            foreach (var file in files)
            {
                if (file.Length <= remaining) remaining -= file.Length;
                else file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            finally { WriteLock.Release(); }
        }
    }
}
