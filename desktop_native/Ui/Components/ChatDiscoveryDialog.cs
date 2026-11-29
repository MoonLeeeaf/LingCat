using System.Text.Json;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using LingCat.ClientProtocol.Client;
using LingCat_Desktop.Services;
using MewUI.Material.Controls;

namespace LingCat_Desktop.Ui.Components;

internal static class ChatDiscoveryDialog
{
    public static Chat? Open(Window owner, AuthSession auth)
    {
        var dialog = new ProfileDialog("打开对话");
        dialog.Window.Resizable(460, 300, 360, 260, 720, 560);
        var input = new OutlinedTextField { Label = "对话标识符 / 用户名 / 用户 ID" };
        Chat? selected = null;
        void Select(Chat chat) { selected = chat; dialog.Window.Close(); }
        void Submit()
        {
            var identifier = input.Text.Trim();
            if (identifier.Length == 0) { dialog.SetStatus("请输入对话标识符、用户名或用户 ID。", error: true); return; }
            dialog.Run("正在打开对话...", "打开对话失败", async () =>
            {
                var id = await ChatApi.ResolveChatIdentifierAsync(auth.Client, new(auth.Stored.Token, identifier)).ConfigureAwait(false);
                return await ChatApi.QueryChatInfoAsync(auth.Client, new(auth.Stored.Token, id)).ConfigureAwait(false);
            }, chat =>
            {
                if (chat.IsMember != false) { Select(chat); return; }
                dialog.Clear();
                dialog.Add(ProfileDialog.Text(chat.Title ?? chat.ChatUnique ?? chat.Id, UiTheme.Type.TitleLarge.FontSize));
                if (CanJoin(chat))
                {
                    var join = new FilledButton().Content("加入对话");
                    join.Click += () => dialog.Run("正在加入...", "加入对话失败", () =>
                        ChatApi.JoinChatAsync(auth.Client, new(auth.Stored.Token, chat.Id)), result =>
                        {
                            if (result.PendingApproval)
                            {
                                join.IsEnabled = false;
                                dialog.SetStatus("加入对话申请已提交");
                            }
                            else Select(chat with { IsMember = true });
                        });
                    dialog.Add(join);
                }
                else dialog.SetStatus("你不是该对话的成员，此对话未开放加入");
            });
        }

        input.SubmitRequested += Submit;
        dialog.Add(input);
        dialog.Add(new FilledButton().Content("打开").HorizontalAlignment(HorizontalAlignment.Right).OnClick(Submit));
        dialog.Show(owner, () => input.Editor.Focus());
        return selected;
    }

    public static Chat? Search(Window owner, AuthSession auth)
    {
        var window = new Window { Title = "搜索对话", StartupLocation = WindowStartupLocation.CenterOwner, Padding = Thickness.Zero };
        window.Resizable(500, 470, 360, 300, 850, 750);
        var input = new MaterialSearchBar { Variant = MaterialTextFieldVariant.Outlined, Placeholder = "搜索对话标题、标识符或用户...", ClearButtonText = "清除" };
        var feedback = ProfileDialog.Text("输入关键词查找对话", 12, UiTheme.TextSecondary);
        var results = new StackPanel().Spacing(4);
        var progress = new MaterialProgressBar { IsVisible = false, Height = 4 };
        Chat? selected = null;
        int revision = 0;
        bool closed = false;
        window.Closed += () => closed = true;
        window.Loaded += () => input.Editor.Focus();
        window.PreviewKeyDown += e => { if (e.Key == Key.Escape) { e.Handled = true; window.Close(); } };
        input.Editor.TextChanged += text => _ = SearchAsync(text.Trim());

        async Task SearchAsync(string keyword)
        {
            int request = ++revision;
            results.Clear();
            bool searching = keyword.Length != 0;
            progress.IsVisible = progress.IsIndeterminate = searching;
            feedback.Foreground = UiTheme.TextSecondary;
            feedback.Text = searching ? "正在搜索…" : "输入关键词查找对话";
            if (!searching) return;

            await Task.Delay(300).ConfigureAwait(false);
            UiThread.Post(() =>
            {
                if (!closed && request == revision) _ = FetchAsync(keyword, request);
            });
        }

        async Task FetchAsync(string keyword, int request)
        {
            IReadOnlyList<Chat> chats;
            try { chats = await ChatApi.SearchMyChatsAsync(auth.Client, new(auth.Stored.Token, keyword, Limit: 100)).ConfigureAwait(false); }
            catch (Exception ex)
            {
                UiThread.Post(() => Complete(request, $"搜索失败：{ex.Message}", error: true));
                return;
            }
            UiThread.Post(() =>
            {
                if (!Complete(request, chats.Count == 0 ? "没有找到匹配的对话" : $"找到 {chats.Count} 个对话")) return;
                foreach (var chat in chats)
                {
                    var summary = ChatService.ToSummary(chat);
                    var title = ProfileDialog.Text(auth.Profiles.ChatTitle(summary));
                    var snippet = ProfileDialog.Text(summary.Snippet.ReplaceLineEndings(" "), 12, UiTheme.TextSecondary);
                    title.TextWrapping = snippet.TextWrapping = TextWrapping.NoWrap;
                    title.TextTrimming = snippet.TextTrimming = TextTrimming.CharacterEllipsis;
                    snippet.IsVisible = snippet.Text.Length != 0;
                    var avatar = new UserAvatar(chat.AvatarFileHash, auth, 36).Root;
                    var row = new Grid().Columns("Auto,*").Children(avatar.VerticalAlignment(VerticalAlignment.Center).GridPosition(0, 0),
                        new StackPanel().Spacing(2).Children(title, snippet).Margin(10, 0, 0, 0).GridPosition(0, 1));
                    results.Add(new TextButton { Content = row }.Padding(8, 4).OnClick(() => { selected = chat; window.Close(); }));
                }
            });
        }

        bool Complete(int request, string status, bool error = false)
        {
            if (closed || request != revision) return false;
            progress.IsVisible = progress.IsIndeterminate = false;
            feedback.Foreground = error ? UiTheme.Danger : UiTheme.TextSecondary;
            feedback.Text = status;
            return true;
        }

        window.Content = new MaterialSurface
        {
            Variant = MaterialSurfaceVariant.Dialog, CornerRadius = 0, Padding = new Thickness(16),
            Content = new Grid().Rows("Auto,Auto,*,Auto").Children(input.GridPosition(0, 0),
                new StackPanel().Spacing(4).Children(progress, feedback).Margin(0, 8, 0, 6).GridPosition(1, 0),
                new ScrollViewer().VerticalScroll(ScrollMode.Auto).HorizontalScroll(ScrollMode.Disabled).Content(results).GridPosition(2, 0),
                new TextButton().Content("关闭").HorizontalAlignment(HorizontalAlignment.Right).OnClick(window.Close).GridPosition(3, 0)),
        };
        try { window.ShowDialog(owner); }
        finally { closed = true; }
        return selected;
    }

    private static bool CanJoin(Chat chat)
    {
        if (chat.Type != "group" || string.IsNullOrWhiteSpace(chat.Settings)) return false;
        try
        {
            using var settings = JsonDocument.Parse(chat.Settings);
            return settings.RootElement.ValueKind == JsonValueKind.Object &&
                settings.RootElement.TryGetProperty("allow_join", out var allow) && allow.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }
}
