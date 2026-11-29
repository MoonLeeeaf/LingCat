using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ProtoMethods = Lingcat.Methods;

namespace LingCat.ClientProtocol.Client;

/// <summary>上传会话信息。</summary>
public sealed record UploadSessionInfo
{
    [JsonPropertyName("upload_id")]
    public required string UploadId { get; init; }

    [JsonPropertyName("offset")]
    public long Offset { get; init; }

    [JsonPropertyName("chunk_size")]
    public long ChunkSize { get; init; }

    [JsonPropertyName("upload_token")]
    public required string UploadToken { get; init; }
}

/// <summary>上传状态信息。</summary>
public sealed record UploadStatusInfo
{
    public long Offset { get; init; }
    public long TotalSize { get; init; }
    public long ExpiresAt { get; init; }
}

/// <summary>分块上传失败（携带 HTTP 状态码）。</summary>
public sealed class UploadChunkException : Exception
{
    public UploadChunkException(HttpStatusCode statusCode, string message, string? responseBody = null, long? uploadOffset = null)
        : base(message)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
        UploadOffset = uploadOffset;
    }

    public HttpStatusCode StatusCode { get; }
    public string? ResponseBody { get; }
    public long? UploadOffset { get; }
}

/// <summary>文件上传/获取 API，移植自 client_protocol/FileApi.ts。</summary>
public static class FileApi
{
    private static readonly HttpClient Http = new()
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public sealed record RequestUploadFileTokenOptions(
        string AccessToken,
        int TimeoutMs = 20000);

    /// <summary>请求上传文件令牌。</summary>
    public static async Task<string> RequestUploadFileTokenAsync(
        LingCatClient client,
        RequestUploadFileTokenOptions options)
    {
        var request = new ProtoMethods.Request_File_Upload_Request
        {
            AccessToken = options.AccessToken,
        };

        var response = await client.InvokeAndDecodeAsync(
            Methods.Request_File_Upload_Request,
            request,
            ProtoMethods.Request_File_Upload_Response.Parser,
            options.TimeoutMs).ConfigureAwait(false);

        return response.Token;
    }

    public sealed record RequestAccessUploadFileTokenOptions(
        string AccessToken,
        string? FileHash = null,
        int TimeoutMs = 20000);

    /// <summary>请求访问已上传文件的令牌。</summary>
    public static async Task<string> RequestAccessUploadFileTokenAsync(
        LingCatClient client,
        RequestAccessUploadFileTokenOptions options)
    {
        var request = new ProtoMethods.Request_File_Access_Request
        {
            AccessToken = options.AccessToken,
        };

        if (options.FileHash is not null) request.FileHash = options.FileHash;

        var response = await client.InvokeAndDecodeAsync(
            Methods.Request_File_Access_Request,
            request,
            ProtoMethods.Request_File_Access_Response.Parser,
            options.TimeoutMs).ConfigureAwait(false);

        return response.Token;
    }

    public sealed record UploadFileOptions(
        string FileUploadToken,
        byte[] FileData,
        string? BelongToChatId = null,
        string? Mime = null,
        string? FileName = null,
        CancellationToken CancellationToken = default);

    /// <summary>上传文件，返回文件 hash。</summary>
    public static Task<string> UploadFileAsync(LingCatClient client, UploadFileOptions options) =>
        UploadFileCoreAsync(client, options.FileUploadToken, new ByteArrayContent(options.FileData),
            options.Mime, options.FileName, options.BelongToChatId, options.CancellationToken);

    /// <summary>Uploads a file without buffering it in memory. The upload disposes the supplied stream.</summary>
    public static Task<string> UploadFileAsync(LingCatClient client, string uploadToken, Stream fileData,
        string? mime = null, string? fileName = null, CancellationToken cancellationToken = default, string? belongToChatId = null) =>
        UploadFileCoreAsync(client, uploadToken, new StreamContent(fileData), mime, fileName, belongToChatId, cancellationToken);

    private static async Task<string> UploadFileCoreAsync(LingCatClient client, string uploadToken, HttpContent fileContent,
        string? mime, string? fileName, string? belongToChatId, CancellationToken cancellationToken)
    {
        using var content = fileContent;
        using var form = new MultipartFormDataContent();

        fileContent.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrEmpty(mime) ? "application/octet-stream" : mime);
        form.Add(fileContent, "file", string.IsNullOrEmpty(fileName) ? "File" : fileName);

        if (!string.IsNullOrEmpty(belongToChatId))
        {
            form.Add(new StringContent(belongToChatId), "belong_to_chat_id");
        }

        if (!string.IsNullOrEmpty(mime))
        {
            form.Add(new StringContent(mime), "mime");
        }

        if (!string.IsNullOrEmpty(fileName))
        {
            form.Add(new StringContent(fileName), "file_name");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(client, "upload_file"))
        {
            Content = form,
        };
        request.Headers.TryAddWithoutValidation("Token", uploadToken);

        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(text, null, response.StatusCode);
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.GetProperty("file_hash").GetString()
                ?? throw new JsonException("file_hash is null");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException)
        {
            throw new HttpRequestException(text, ex, response.StatusCode);
        }
    }

    public sealed record CreateUploadSessionOptions(
        long Size,
        string FileName,
        string Mime,
        string? BelongToChatId = null,
        string? Hash = null);

    /// <summary>创建断点续传上传会话。</summary>
    public static async Task<UploadSessionInfo> CreateUploadSessionAsync(
        LingCatClient client,
        string token,
        CreateUploadSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        using var body = new MemoryStream();
        using (var json = new Utf8JsonWriter(body))
        {
            json.WriteStartObject();
            json.WriteNumber("size", options.Size);
            json.WriteString("file_name", options.FileName);
            json.WriteString("mime", options.Mime);
            if (!string.IsNullOrEmpty(options.BelongToChatId)) json.WriteString("belong_to_chat_id", options.BelongToChatId);
            if (!string.IsNullOrEmpty(options.Hash)) json.WriteString("hash", options.Hash);
            json.WriteEndObject();
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            BuildUrl(client, "upload_file/session"))
        {
            Content = new ByteArrayContent(body.ToArray()) { Headers = { ContentType = new("application/json") } },
        };
        request.Headers.TryAddWithoutValidation("Token", token);

        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Create session failed: {(int)response.StatusCode}",
                null,
                response.StatusCode);
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var result = JsonDocument.Parse(text);
        var root = result.RootElement;
        return new UploadSessionInfo
        {
            UploadId = root.GetProperty("upload_id").GetString() ?? throw new JsonException("Missing upload ID"),
            UploadToken = root.GetProperty("upload_token").GetString() ?? throw new JsonException("Missing upload token"),
            Offset = root.GetProperty("offset").GetInt64(),
            ChunkSize = root.GetProperty("chunk_size").GetInt64(),
        };
    }

    /// <summary>获取上传会话状态。</summary>
    public static async Task<UploadStatusInfo> GetUploadStatusAsync(
        LingCatClient client,
        string token,
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Head,
            BuildUrl(client, $"upload_file/session/{uploadId}"));
        request.Headers.TryAddWithoutValidation("Token", token);

        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Get status failed: {(int)response.StatusCode}",
                null,
                response.StatusCode);
        }

        return new UploadStatusInfo
        {
            Offset = GetLongHeader(response, "Upload-Offset"),
            TotalSize = GetLongHeader(response, "Upload-Length"),
            ExpiresAt = GetLongHeader(response, "Upload-Expires"),
        };
    }

    /// <summary>完成上传，返回文件 hash。</summary>
    public static async Task<string> CompleteUploadAsync(
        LingCatClient client,
        string token,
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            BuildUrl(client, $"upload_file/session/{uploadId}/complete"))
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Token", token);

        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Complete upload failed: {(int)response.StatusCode}",
                null,
                response.StatusCode);
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("file_hash").GetString()
            ?? throw new HttpRequestException("Complete upload returned no file_hash");
    }

    /// <summary>取消上传会话。</summary>
    public static async Task AbortUploadAsync(
        LingCatClient client,
        string token,
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            BuildUrl(client, $"upload_file/session/{uploadId}"));
        request.Headers.TryAddWithoutValidation("Token", token);

        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>断点续传上传，返回文件 hash。</summary>
    public static Task<string> UploadFileResumableAsync(
        LingCatClient client,
        string fileUploadToken,
        byte[] fileData,
        string fileName,
        string mime,
        string? belongToChatId = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) => UploadFileResumableAsync(client, fileUploadToken,
            new MemoryStream(fileData, writable: false), fileName, mime, belongToChatId, progress, cancellationToken);

    /// <summary>Uploads a seekable stream from its current position with bounded memory and per-file progress (0–100). Disposes the stream.</summary>
    public static async Task<string> UploadFileResumableAsync(LingCatClient client, string fileUploadToken,
        Stream fileData, string fileName, string mime, string? belongToChatId = null,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        using var input = fileData;
        if (!input.CanRead || !input.CanSeek) throw new ArgumentException("Upload requires a readable, seekable stream.", nameof(fileData));
        var origin = input.Position;
        var totalSize = input.Length - origin;
        if (totalSize == 0)
        {
            var hash = await UploadFileAsync(client, fileUploadToken, input, mime, fileName, cancellationToken, belongToChatId).ConfigureAwait(false);
            progress?.Report(100);
            return hash;
        }

        var session = await CreateUploadSessionAsync(
            client,
            fileUploadToken,
            new CreateUploadSessionOptions(totalSize, fileName, mime, belongToChatId),
            cancellationToken).ConfigureAwait(false);

        var currentOffset = session.Offset;
        var retries = 0;
        int lastPercent = -1;
        void Report(int percent)
        {
            if (percent <= lastPercent) return;
            lastPercent = percent;
            progress?.Report(percent);
        }

        try
        {
            if (currentOffset < 0 || currentOffset > totalSize) throw new IOException("Invalid upload offset.");
            var buffer = new byte[(int)Math.Min(totalSize, session.ChunkSize > 0 ? Math.Min(session.ChunkSize, 8 * 1024 * 1024) : 1024 * 1024)];
            while (currentOffset < totalSize)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var chunk = buffer.AsMemory(0, (int)Math.Min(totalSize - currentOffset, buffer.Length));
                input.Position = origin + currentOffset;
                await input.ReadExactlyAsync(chunk, cancellationToken).ConfigureAwait(false);

                var startOffset = currentOffset;

                try
                {
                    await UploadChunkAsync(
                        client,
                        session.UploadToken,
                        session.UploadId,
                        chunk,
                        startOffset,
                        totalSize,
                        sent => Report(Math.Min(99, (int)((startOffset + sent) * 100.0 / totalSize))),
                        cancellationToken).ConfigureAwait(false);

                    currentOffset += chunk.Length;
                    retries = 0;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or
                    UploadChunkException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests } ||
                    ex is UploadChunkException chunkError && (int)chunkError.StatusCode >= 500)
                {
                    if (++retries > 5) throw;
                    if (ex is UploadChunkException { StatusCode: HttpStatusCode.Conflict, UploadOffset: { } actual } && actual != currentOffset)
                    {
                        if (actual < 0 || actual > totalSize) throw new InvalidDataException("Invalid upload offset.");
                        currentOffset = actual;
                        continue;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(retries), cancellationToken).ConfigureAwait(false);

                    try
                    {
                        var status = await GetUploadStatusAsync(
                            client, session.UploadToken, session.UploadId, cancellationToken)
                            .ConfigureAwait(false);
                        if (status.Offset < 0 || status.Offset > totalSize || status.TotalSize != totalSize)
                            throw new InvalidDataException("Invalid upload session status.");
                        currentOffset = status.Offset;
                    }
                    catch (HttpRequestException exStatus) when (exStatus.StatusCode is null || (int)exStatus.StatusCode >= 500)
                    {
                        // 查询状态失败时继续循环重试。
                    }
                }
            }
            var hash = await CompleteUploadAsync(client, session.UploadToken, session.UploadId, cancellationToken).ConfigureAwait(false);
            Report(100);
            return hash;
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await AbortUploadAsync(client, session.UploadToken, session.UploadId, cleanup.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
            throw;
        }
    }

    private static async Task UploadChunkAsync(
        LingCatClient client,
        string token,
        string uploadId,
        ReadOnlyMemory<byte> chunk,
        long startOffset,
        long totalSize,
        Action<long>? onProgress,
        CancellationToken cancellationToken)
    {
        using var content = new ProgressByteArrayContent(chunk, onProgress);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");

        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            BuildUrl(client, $"upload_file/session/{uploadId}"))
        {
            Content = content,
        };
        request.Headers.TryAddWithoutValidation("Token", token);
        request.Content.Headers.TryAddWithoutValidation(
            "Content-Range",
            $"bytes {startOffset}-{startOffset + chunk.Length - 1}/{totalSize}");

        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return;

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        throw new UploadChunkException(
            response.StatusCode,
            $"Chunk upload failed: {(int)response.StatusCode}",
            responseBody,
            response.Headers.TryGetValues("Upload-Offset", out var values) && long.TryParse(values.FirstOrDefault(), out var offset) ? offset : null);
    }

    private static string BuildUrl(LingCatClient client, string path)
    {
        return client.ServerHttp.TrimEnd('/') + "/" + path;
    }

    private static long GetLongHeader(HttpResponseMessage response, string name)
    {
        IEnumerable<string>? values = null;

        if (!response.Headers.TryGetValues(name, out values) &&
            !response.Content.Headers.TryGetValues(name, out values))
        {
            return 0;
        }

        var text = values.FirstOrDefault();
        return long.TryParse(text, out var value) ? value : 0;
    }

    /// <summary>边写入请求流边报告进度的 <see cref="HttpContent"/>。</summary>
    private sealed class ProgressByteArrayContent(ReadOnlyMemory<byte> data, Action<long>? onProgress) : HttpContent
    {
        private const int BufferSize = 81920;

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            long sent = 0;

            while (sent < data.Length)
            {
                var count = (int)Math.Min(BufferSize, data.Length - sent);
                await stream.WriteAsync(data.Slice((int)sent, count), cancellationToken)
                    .ConfigureAwait(false);
                sent += count;
                onProgress?.Invoke(sent);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return SerializeToStreamAsync(stream, context, CancellationToken.None);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = data.Length;
            return true;
        }
    }
}
