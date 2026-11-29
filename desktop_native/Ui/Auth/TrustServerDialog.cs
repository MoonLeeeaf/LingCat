using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using LingCat_Desktop.Services;
using MewUI.Material.Controls;

namespace LingCat_Desktop.Ui.Auth;

internal static class TrustServerDialog
{
    public static Task<bool> ConfirmAsync(UIElement anchor, ServerTrustPrompt prompt)
    {
        if (!Application.IsRunning || Application.Current?.Dispatcher is not { } dispatcher)
            return Task.FromResult(false);

        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.BeginInvoke(() =>
        {
            try { decision.TrySetResult(anchor.FindVisualRoot() is Window owner && Show(owner, prompt)); }
            catch (Exception ex) { decision.TrySetException(ex); }
        });
        return decision.Task;
    }

    private static bool Show(Window owner, ServerTrustPrompt prompt)
    {
        bool changed = prompt.PreviousPublicKey is not null;
        var title = changed ? "服务端公钥已变更" : "首次连接此服务端";
        var dialog = new Window { Title = title, StartupLocation = WindowStartupLocation.CenterOwner, Padding = Thickness.Zero };
        dialog.Resizable(540, 360, 390, 290, 900, 640);
        bool accepted = false;
        var cancel = new TextButton().Content(changed ? "拒绝" : "取消").OnClick(dialog.Close);
        var trust = new TextButton().Content(changed ? "仍要信任" : "信任").OnClick(() =>
        {
            accepted = true;
            dialog.Close();
        });
        if (changed) trust.Foreground = UiTheme.Danger;
        dialog.Loaded += () => cancel.Focus();
        dialog.PreviewKeyDown += e => { if (e.Key == Key.Escape) { e.Handled = true; dialog.Close(); } };

        var keys = new StackPanel().Spacing(6).Children(Text("服务端", UiTheme.TextSecondary), Text(prompt.Server));
        if (prompt.PreviousPublicKey is { } previous)
            keys.Add(new StackPanel().Spacing(4).Children(Text("本地公钥（Hex）", UiTheme.TextSecondary), KeyText(previous)));
        keys.Add(new StackPanel().Spacing(4).Children(Text("当前公钥（Hex）", UiTheme.TextSecondary), KeyText(prompt.PublicKey)));

        var body = new StackPanel().Spacing(12).Children(
            new TextBlock { Text = title, FontSize = UiTheme.Type.HeadlineSmall.FontSize, Foreground = changed ? UiTheme.Danger : UiTheme.Text },
            Text(changed ? "服务端公钥与本地记录不一致。这可能是服务器迁移，也可能是中间人攻击。请向管理员核实新公钥后再继续。"
                : "请确认下方公钥与服务端管理员提供的一致，再信任此服务端。"),
            new MaterialSurface { Variant = MaterialSurfaceVariant.FilledCard, Content = keys });
        dialog.Content = new MaterialSurface
        {
            Variant = MaterialSurfaceVariant.Dialog, CornerRadius = 0, Padding = new Thickness(20),
            Content = new Grid().Rows("*,Auto").Children(
                new ScrollViewer().VerticalScroll(ScrollMode.Auto).HorizontalScroll(ScrollMode.Disabled).Content(body).GridPosition(0, 0),
                new StackPanel().Horizontal().Spacing(8).HorizontalAlignment(HorizontalAlignment.Right)
                    .Children(cancel, trust).Margin(0, 8, 0, 0).GridPosition(1, 0)),
        };
        dialog.ShowDialog(owner);
        return accepted;
    }

    private static TextBlock Text(string text, Color? color = null) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = color ?? UiTheme.Text,
    };

    private static TextBlock KeyText(string key)
    {
        // Short lines remain readable on narrow windows; copy still returns the complete key.
        var text = Text(key.Length == 64 ? key.Insert(32, "\n") : key);
        text.FontFamily = "monospace";
        var copy = new Command("server.copy-public-key", "复制公钥");
        text.Commands.Register(copy, () => { Application.Current?.PlatformServices.Clipboard?.TrySetText(key); });
        text.ContextMenu(new ContextMenu().Item(copy));
        return text;
    }
}
