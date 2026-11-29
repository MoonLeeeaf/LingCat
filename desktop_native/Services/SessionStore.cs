using System.Text.Json;
using System.Text.Json.Serialization;

namespace LingCat_Desktop.Services;

internal sealed class StoredSession
{
    public string Key { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Account { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public long LastUsedAt { get; set; }
}

internal sealed class StoreData
{
    public int Version { get; set; } = 1;
    public int TextScalePercent { get; set; } = 100;
    public string? ActiveSessionKey { get; set; }
    public Dictionary<string, StoredSession> Sessions { get; set; } = new();
    public Dictionary<string, string> ServerPublicKeys { get; set; } = new();
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(StoreData))]
internal partial class SessionStoreJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 本地会话与受信任服务端公钥的持久化存储，对应 TS 端的 ClientStorage / ClientManager 子集。
/// </summary>
internal sealed class SessionStore
{
    private readonly object _lock = new();
    private StoreData _data;

    private SessionStore()
    {
        _data = Load();
    }

    public static SessionStore Instance { get; } = new();

    public int TextScalePercent
    {
        get { lock (_lock) return Math.Clamp(_data.TextScalePercent, 100, 200); }
        set
        {
            lock (_lock)
            {
                value = Math.Clamp(value, 100, 200);
                if (_data.TextScalePercent == value) return;
                _data.TextScalePercent = value;
                Save();
            }
        }
    }

    public string? GetTrustedPublicKey(string server)
    {
        lock (_lock)
        {
            return _data.ServerPublicKeys.TryGetValue(server, out var key) ? key : null;
        }
    }

    public bool TryTrustServer(string server, string? expected, string publicKeyHex)
    {
        lock (_lock)
        {
            _data.ServerPublicKeys.TryGetValue(server, out var current);
            if (string.Equals(current, publicKeyHex, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.Equals(current, expected, StringComparison.OrdinalIgnoreCase)) return false;
            _data.ServerPublicKeys[server] = publicKeyHex;
            try { WriteStore(); }
            catch
            {
                if (current is null) _data.ServerPublicKeys.Remove(server);
                else _data.ServerPublicKeys[server] = current;
                throw;
            }
            return true;
        }
    }

    public StoredSession? GetActiveSession()
    {
        lock (_lock)
        {
            return _data.ActiveSessionKey is not null
                && _data.Sessions.TryGetValue(_data.ActiveSessionKey, out var active) ? active : null;
        }
    }

    public IReadOnlyList<StoredSession> ListSessions()
    {
        lock (_lock)
        {
            return _data.Sessions.Values
                .OrderByDescending(session => session.LastUsedAt)
                .ToList();
        }
    }

    public StoredSession? GetSession(string key)
    {
        lock (_lock)
        {
            return _data.Sessions.TryGetValue(key, out var session) ? session : null;
        }
    }

    public void UpsertSession(StoredSession session)
    {
        lock (_lock)
        {
            _data.Sessions[session.Key] = session;
            _data.ActiveSessionKey = session.Key;
            Save();
        }
    }

    public void TouchSession(StoredSession session)
    {
        lock (_lock)
        {
            session.LastUsedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _data.Sessions[session.Key] = session;
            _data.ActiveSessionKey = session.Key;
            Save();
        }
    }

    public void RemoveSession(string key)
    {
        lock (_lock)
        {
            _data.Sessions.Remove(key);
            if (_data.ActiveSessionKey == key)
            {
                _data.ActiveSessionKey = null;
            }

            Save();
        }
    }

    public string? GetLastServer()
    {
        lock (_lock)
        {
            return _data.Sessions.Values
                .OrderByDescending(session => session.LastUsedAt)
                .Select(session => session.Server)
                .FirstOrDefault();
        }
    }

    private static string FilePath => AppPaths.StoreFilePath;

    private static StoreData Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new StoreData();

            var json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize(json, SessionStoreJsonContext.Default.StoreData) ?? new StoreData();
        }
        catch
        {
            return new StoreData();
        }
    }

    private void Save()
    {
        try { WriteStore(); }
        catch
        {
            // 本地存储失败不应阻断登录流程。
        }
    }

    private void WriteStore()
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(_data, SessionStoreJsonContext.Default.StoreData));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
