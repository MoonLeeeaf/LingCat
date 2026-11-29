using System.Globalization;
using Aprillz.MewUI;
using LingCat.ClientProtocol.Client;
using LingCat_Desktop.Ui;

namespace LingCat_Desktop.Services;

internal sealed class ChatService(AuthSession session)
{
    public const int HistoryPageSize = 50;
    public async Task<IReadOnlyList<ChatSummary>> GetChatsAsync(CancellationToken cancellationToken)
    {
        const uint pageSize = 100;
        var chats = new List<ChatSummary>();
        var seen = new HashSet<string>();
        for (uint offset = 0; ; offset += pageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = await ChatApi.GetMyChatsAsync(session.Client, new(session.Stored.Token, pageSize, offset)).ConfigureAwait(false);
            foreach (var chat in batch)
            {
                if (!seen.Add(chat.Id)) continue;
                chats.Add(ToSummary(chat));
            }
            if (batch.Count < pageSize) return chats;
        }
    }

    public static ChatSummary ToSummary(Chat chat)
    {
        var title = string.IsNullOrWhiteSpace(chat.Title) ? chat.ChatUnique ?? chat.Id : chat.Title;
        return new ChatSummary
        {
            Id = chat.Id, Title = title,
            AvatarText = title.Length == 0 ? "灵" : StringInfo.GetNextTextElement(title),
            AvatarFileHash = chat.AvatarFileHash,
            PeerUserId = chat.PeerUserId,
            AvatarColor = Color.FromRgb(0x71, 0x56, 0x79),
            Snippet = chat.LastMessageText ?? string.Empty,
            Time = FormatTime(chat.LastMessageTime),
            LastMessageId = chat.LastMessageId,
            IsFavourite = chat.Favourited == true,
            IsGroup = chat.Type == "group",
        };
    }

    public async Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(string chatId, uint? before = null, uint? after = null,
        uint limit = HistoryPageSize)
    {
        var messages = await ChatApi.GetChatMessagesAsync(session.Client,
            new(session.Stored.Token, chatId, Before: before, After: after, Limit: limit)).ConfigureAwait(false);
        return messages.OrderBy(message => message.Id).Select(message => ToMessage(
            message.Id, message.Text, message.Time, message.SenderUserId, message.System == true, message.Entities)).ToArray();
    }

    public async Task<ChatMessage?> GetMessageAsync(string chatId, uint id)
    {
        var messages = await ChatApi.GetChatMessagesAsync(session.Client,
            new(session.Stored.Token, chatId, Before: id == uint.MaxValue ? null : id + 1, Limit: 1)).ConfigureAwait(false);
        var message = messages.FirstOrDefault(item => item.Id == id);
        return message is null ? null : ToMessage(message.Id, message.Text, message.Time,
            message.SenderUserId, message.System == true, message.Entities);
    }

    public async Task<(IReadOnlyList<ChatMessage> Messages, bool HasOlder, bool HasNewer)> GetMessagesAroundAsync(string chatId, uint id)
    {
        const uint halfPage = HistoryPageSize / 2;
        var earlier = GetMessagesAsync(chatId, before: id == uint.MaxValue ? null : id + 1, limit: halfPage);
        var later = GetMessagesAsync(chatId, after: id, limit: halfPage);
        await Task.WhenAll(earlier, later).ConfigureAwait(false);
        var before = await earlier.ConfigureAwait(false);
        var after = await later.ConfigureAwait(false);
        return (before.Concat(after).ToArray(), before.Count == halfPage, after.Count == halfPage);
    }

    public ChatMessage ToMessage(uint id, string text, ulong time, string? sender, bool system, IReadOnlyList<MessageEntity>? entities = null) => new()
    {
        Id = id, Text = text, Time = FormatTime(time), IsSystem = system,
        Sender = sender ?? string.Empty, IsMine = sender == session.User.Id,
        Entities = entities ?? [],
    };

    public static MessageEntity ToEntity(Lingcat.Classes.IMessageEntity entity) => new()
    {
        Type = entity.Type, Offset = entity.Offset, Length = entity.Length, Data = entity.HasData ? entity.Data : null,
    };

    public async Task<ChatMessage> SendAsync(string chatId, string text, IReadOnlyList<ChatAttachment> attachments,
        Action<string, int?> progress, CancellationToken token)
    {
        var parsed = MessageParser.ParseMessage(text);
        string? uploadToken = null;
        var entities = new List<MessageEntity>(parsed.Entities);
        var files = attachments.ToDictionary(file => file.DraftKey);
        var references = new List<(int Index, ChatAttachment File)>();
        for (int i = 0; i < entities.Count; i++)
        {
            if (entities[i] is not { Type: "attachment", Data: { } data }) continue;
            var payload = System.Text.Json.JsonSerializer.Deserialize(data, AttachmentJsonContext.Default.AttachmentPayload);
            if (payload?.Hash is not { } key || !key.StartsWith("pending-", StringComparison.Ordinal)) continue;
            if (!files.TryGetValue(key, out var file)) throw new InvalidOperationException("附件引用已失效，请删除该引用并重新添加文件。");
            references.Add((i, file));
        }
        var uploads = references.Select(item => item.File).Where(file => file.Hash is null).Distinct().ToArray();
        for (int i = 0; i < uploads.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var file = uploads[i];
            var label = $"正在上传附件 {i + 1}/{uploads.Length}：{file.Name}";
            progress(label, 0);
            uploadToken ??= await FileApi.RequestUploadFileTokenAsync(session.Client, new(session.Stored.Token)).WaitAsync(token).ConfigureAwait(false);
            using var stream = file.Open();
            file.Hash = await FileApi.UploadFileResumableAsync(session.Client, uploadToken, stream, file.Name,
                file.Mime, progress: new UploadProgress(value => progress(label, (int)value)), cancellationToken: token).ConfigureAwait(false);
        }
        foreach (var (index, file) in references)
            entities[index] = entities[index] with { Data = System.Text.Json.JsonSerializer.Serialize(
                new AttachmentPayload(file.Hash!, file.Name), AttachmentJsonContext.Default.AttachmentPayload) };
        token.ThrowIfCancellationRequested();
        progress("正在发送…", null);
        var finalText = parsed.Text;
        uint id = await ChatApi.SendChatMessageAsync(session.Client,
            new(session.Stored.Token, chatId, finalText, entities)).ConfigureAwait(false);
        return ToMessage(id, finalText, (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), session.User.Id, false, entities);
    }

    private sealed class UploadProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private static string FormatTime(ulong time)
    {
        if (time is 0 or > 253402300799999) return string.Empty;
        var local = DateTimeOffset.FromUnixTimeMilliseconds((long)time).LocalDateTime;
        return local.ToString(local.Date == DateTime.Today ? "HH:mm" : "yyyy-MM-dd HH:mm");
    }
}

internal sealed record AttachmentPayload(
    [property: System.Text.Json.Serialization.JsonPropertyName("hash")] string Hash,
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name);

[System.Text.Json.Serialization.JsonSerializable(typeof(AttachmentPayload))]
internal partial class AttachmentJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
