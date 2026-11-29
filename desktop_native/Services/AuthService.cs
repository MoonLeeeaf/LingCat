using System.Net;
using System.Text.Json;
using LingCat.ClientProtocol.Client;

namespace LingCat_Desktop.Services;

internal sealed record ServerConfig(string? PublicKey);
internal sealed record ServerTrustPrompt(string Server, string PublicKey, string? PreviousPublicKey);

internal sealed class AuthSession : IAsyncDisposable
{
    private ProfileCache? _profiles;
    public ProfileCache Profiles => _profiles ??= new(this);
    public required StoredSession Stored { get; init; }
    public required User User { get; set; }
    public required LingCatClient Client { get; init; }
    public required string ConnectionSessionId { get; init; }
    public required long AuthorizedConnectionGeneration { get; init; }

    public ValueTask DisposeAsync() => Client.DisposeAsync();
}

/// <summary>
/// 登录、注册与会话恢复。对应 useAuthFlow.tsx + UserMainLayout 的初始化流程。
/// </summary>
internal static class AuthService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    public static async Task<AuthSession> LoginAsync(
        string rawServer,
        string account,
        string password,
        Func<ServerTrustPrompt, Task<bool>> confirmTrust,
        CancellationToken cancellationToken = default)
    {
        var server = ServerAddress.Normalize(rawServer);
        var client = await ConnectTrustedAsync(server, confirmTrust, cancellationToken).ConfigureAwait(false);

        try
        {
            var token = await UserApi.LoginAsync(
                client,
                new UserApi.LoginOptions(account, password)).ConfigureAwait(false);

            return await CompleteLoginAsync(
                client, server, token, account, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<AuthSession> RegisterAsync(
        string rawServer,
        string username,
        string nickname,
        string password,
        Func<ServerTrustPrompt, Task<bool>> confirmTrust,
        CancellationToken cancellationToken = default)
    {
        var server = ServerAddress.Normalize(rawServer);
        var client = await ConnectTrustedAsync(server, confirmTrust, cancellationToken).ConfigureAwait(false);

        try
        {

            var trimmedUsername = string.IsNullOrWhiteSpace(username) ? null : username.Trim();
            await UserApi.RegisterAsync(client, new UserApi.RegisterOptions(
                password,
                nickname.Trim(),
                trimmedUsername)).ConfigureAwait(false);

            var account = trimmedUsername ?? nickname.Trim();
            var token = await UserApi.LoginAsync(
                client,
                new UserApi.LoginOptions(account, password)).ConfigureAwait(false);

            return await CompleteLoginAsync(
                client, server, token, account, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<AuthSession> RestoreAsync(
        StoredSession stored,
        Func<ServerTrustPrompt, Task<bool>> confirmTrust,
        CancellationToken cancellationToken = default)
    {
        var client = await ConnectTrustedAsync(stored.Server, confirmTrust, cancellationToken, preferPinned: true).ConfigureAwait(false);
        try
        {
            var connectionSessionId = NewConnectionSessionId();
            var authorizedGeneration = client.ReconnectCount;
            await UserApi.AuthorizeAsync(client, new UserApi.AuthorizeOptions(
                stored.Token,
                connectionSessionId)).ConfigureAwait(false);

            var me = await UserApi.QueryMyUserInfoAsync(client, new UserApi.QueryMyUserInfoOptions(
                stored.Token)).ConfigureAwait(false);

            stored.Account = me.Username ?? stored.Account;
            stored.Nickname = me.Nickname;
            SessionStore.Instance.TouchSession(stored);

            return new AuthSession
            {
                Stored = stored,
                User = me,
                Client = client,
                ConnectionSessionId = connectionSessionId,
                AuthorizedConnectionGeneration = authorizedGeneration,
            };
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<AuthSession> CompleteLoginAsync(
        LingCatClient client,
        string server,
        string token,
        string fallbackAccount,
        CancellationToken cancellationToken)
    {
        var connectionSessionId = NewConnectionSessionId();
        var authorizedGeneration = client.ReconnectCount;
        await UserApi.AuthorizeAsync(client, new UserApi.AuthorizeOptions(
            token,
            connectionSessionId)).ConfigureAwait(false);

        var me = await UserApi.QueryMyUserInfoAsync(client, new UserApi.QueryMyUserInfoOptions(
            token)).ConfigureAwait(false);

        var stored = new StoredSession
        {
            Key = $"{server}::{me.Id}",
            Server = server,
            UserId = me.Id,
            Account = me.Username ?? fallbackAccount,
            Nickname = me.Nickname,
            Token = token,
            LastUsedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        SessionStore.Instance.UpsertSession(stored);

        return new AuthSession
        {
            Stored = stored,
            User = me,
            Client = client,
            ConnectionSessionId = connectionSessionId,
            AuthorizedConnectionGeneration = authorizedGeneration,
        };
    }

    private sealed class ServerKeyMismatchException() : IOException("服务端握手公钥与预期不一致，已阻止连接。");

    private static async Task<LingCatClient> ConnectTrustedAsync(string server,
        Func<ServerTrustPrompt, Task<bool>> confirmTrust, CancellationToken cancellationToken, bool preferPinned = false)
    {
        var store = SessionStore.Instance;
        var known = store.GetTrustedPublicKey(server);
        if (preferPinned && known is not null)
        {
            try { return await ConnectWithKeyAsync(server, known, cancellationToken).ConfigureAwait(false); }
            catch (ServerKeyMismatchException) { /* Fetch the new key for explicit confirmation. */ }
        }

        var config = await FetchConfigAsync(server, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(config.PublicKey))
        {
            throw new InvalidOperationException("服务端未返回公钥");
        }

        var publicKeyHex = config.PublicKey.Trim().ToLowerInvariant();
        if (publicKeyHex.Length != 64 || !publicKeyHex.All(Uri.IsHexDigit))
            throw new InvalidDataException("服务端返回的 Ed25519 公钥格式无效。");
        bool changed = !string.Equals(known, publicKeyHex, StringComparison.OrdinalIgnoreCase);
        if (changed && !await confirmTrust(new(server, publicKeyHex, known)).ConfigureAwait(false))
            throw new InvalidOperationException("未信任服务端公钥，连接已取消。");

        var client = await ConnectWithKeyAsync(server, publicKeyHex, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!store.TryTrustServer(server, known, publicKeyHex))
                throw new InvalidOperationException("连接期间本地公钥记录已改变，请重试。");
            return client;
        }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static async Task<LingCatClient> ConnectWithKeyAsync(string server, string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var client = CreateClient(server, Convert.FromHexString(key));
        try { await ConnectAsync(client, token).ConfigureAwait(false); return client; }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private static async Task<ServerConfig> FetchConfigAsync(
        string server,
        CancellationToken cancellationToken)
    {
        var url = ServerAddress.ToHttpUrl(server).TrimEnd('/') + "/config.json";

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode < 500 || attempt >= 1)
                    {
                        throw new HttpRequestException(
                            $"config.json 返回 {(int)response.StatusCode}",
                            null,
                            response.StatusCode);
                    }
                }
                else
                {
                    var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(json);
                    var publicKey = document.RootElement.TryGetProperty("public_key", out var key)
                        ? key.GetString()
                        : null;
                    return new ServerConfig(publicKey);
                }
            }
            catch (HttpRequestException) when (attempt == 0)
            {
                // 服务重启或代理连接复用竞态，稍后重试一次。
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("连接服务端超时");
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }
    }

    private static LingCatClient CreateClient(string server, byte[] publicKey)
    {
        return new LingCatClient(
            ServerAddress.ToWsUrl(server),
            ServerAddress.ToHttpUrl(server),
            publicKey);
    }

    private static async Task ConnectAsync(
        LingCatClient client,
        CancellationToken cancellationToken)
    {
        if (client.IsConnected) return;

        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnStateChanged()
        {
            if (client.IsConnected)
            {
                completion.TrySetResult();
            }
        }

        void OnHandshakeFailed(string reason)
        {
            completion.TrySetException(reason == "server_public_key_mismatch"
                ? new ServerKeyMismatchException() : new IOException($"连接失败：{reason}"));
        }

        using var subscription = client.SubscribeConnectionState(OnStateChanged);
        client.HandshakeFailed += OnHandshakeFailed;

        try
        {
            client.Init();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            client.HandshakeFailed -= OnHandshakeFailed;
        }
    }

    private static string NewConnectionSessionId()
    {
        return $"desktop-{Guid.NewGuid():N}";
    }
}
