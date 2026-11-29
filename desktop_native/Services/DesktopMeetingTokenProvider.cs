using LingCat.ClientProtocol.Client;
using LingCat.LiveKit.Core;

namespace LingCat_Desktop.Services;

internal sealed class DesktopMeetingTokenProvider(LingCatClient client, string accessToken, string chatId, string meetingId) : ITokenProvider
{
    public async ValueTask<RoomCredentials> GetCredentialsAsync(CancellationToken cancellationToken)
    {
        var credentials = await MeetingApi.GetMeetingTokenAsync(client, new(accessToken, chatId, meetingId))
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(ResolveUrl(credentials.Url, client.ServerWs), credentials.Token);
    }

    internal static Uri ResolveUrl(string? url, string serverWs)
    {
        var sameOrigin = string.IsNullOrWhiteSpace(url) || url == "same-origin";
        if (!Uri.TryCreate(sameOrigin ? serverWs : url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("ws" or "wss") || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("Invalid LiveKit URL.");
        return sameOrigin ? new Uri(uri.GetLeftPart(UriPartial.Authority)) : uri;
    }
}
