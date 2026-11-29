namespace LingCat.LiveKit.Core;

public enum MeetingState { Disconnected, Connecting, Connected, Reconnecting }

public sealed record ParticipantInfo(string Identity, string Name)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Identity : Name;
}

public sealed record RoomData(string? Sender, string? Topic, ReadOnlyMemory<byte> Payload);

public sealed class RoomCredentials(Uri url, string token)
{
    public Uri Url { get; } = url;
    public string Token { get; } = token;
}

// Call again for each explicit join/retry; an integration may fetch a fresh short-lived token.
public interface ITokenProvider
{
    ValueTask<RoomCredentials> GetCredentialsAsync(CancellationToken token);
}

public interface IMeetingRoom : IAsyncDisposable
{
    MeetingState State { get; }
    IReadOnlyList<ParticipantInfo> Participants { get; }
    event Action? Changed;
    event Action<RoomData>? DataReceived;
    Task ConnectAsync(ITokenProvider provider, CancellationToken token);
    Task DisconnectAsync();
    Task SendDataAsync(byte[] payload);
    Task<string> PerformRpcAsync(string identity, string method, string payload);
}
