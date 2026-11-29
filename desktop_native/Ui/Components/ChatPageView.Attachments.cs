using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Platform;
using LingCat_Desktop.Services;
using MewUI.Material.Controls;

namespace LingCat_Desktop.Ui.Components;

internal sealed partial class ChatPageView
{
    private Button? _attach;
    private bool _picking;

    private async Task PickAttachmentsAsync()
    {
        if (_picking || _chat is not { Sending: false } chat || Root.FindVisualRoot() is not Window owner) return;
        _picking = true;
        try
        {
            var paths = await FileDialog.OpenFilesAsync(new() { Owner = owner, Title = "添加附件", Multiselect = true });
            if (paths is not null && ReferenceEquals(_chat, chat) && !chat.Sending && Root.FindVisualRoot() == owner)
                AddPaths(chat, paths);
        }
        catch (Exception) { owner.ShowToast("无法打开文件选择器。"); }
        finally { _picking = false; }
    }

    private void AcceptAttachmentDrop(DragEventArgs e)
    {
        if (_chat is not { Sending: false } || (e.AllowedEffects & DragDropEffects.Copy) == 0) return;
        if (!e.Data.Contains(StandardDataFormats.StorageItems) && !e.Data.Contains(StandardDataFormats.Uris) &&
            !e.Data.Contains("image/png")) return;
        e.Accepted = true;
        e.Effect = DragDropEffects.Copy;
    }

    private void DropAttachments(DragEventArgs e)
    {
        if (_chat is not { Sending: false } chat || (e.AllowedEffects & DragDropEffects.Copy) == 0) return;
        bool added = false;
        try
        {
            if (e.Data.TryGetData(DataFormats.StorageItems, out var paths)) added = AddPaths(chat, paths);
            if (!added && e.Data.TryGetData(DataFormats.Uris, out var uris)) added = AddPaths(chat, ChatAttachment.LocalPaths(string.Join('\n', uris)));
            if (!added && e.Data.TryGetData(DataFormats.FromPlatformName("image/png"), out var png)) added = AddImage(chat, png);
        }
        catch (Exception) { (Root.FindVisualRoot() as Window)?.ShowToast("无法读取拖入的附件。"); }
        e.Accepted = added;
        e.Effect = added ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private bool TryPasteAttachments()
    {
        if (_chat is not { Sending: false } chat) return false;
        var (paths, png) = ChatClipboard.ReadAttachments();
        return AddPaths(chat, paths) || (png is not null && AddImage(chat, png));
    }

    private bool AddPaths(ChatSummary chat, IEnumerable<string> paths)
    {
        var files = paths.Where(p => Path.IsPathFullyQualified(p) && File.Exists(p)).Select(ChatAttachment.FromPath).ToArray();
        if (files.Length == 0) return false;
        InsertAttachments(chat, files);
        return true;
    }

    private bool AddImage(ChatSummary chat, byte[] png)
    {
        if (png.Length is 0 or > ChatClipboard.MaxPastedImageBytes) return false;
        InsertAttachments(chat, [new($"剪贴板-{DateTime.Now:yyyyMMdd-HHmmssfff}.png", "image/png", null, png)]);
        return true;
    }

    private void InsertAttachments(ChatSummary chat, IReadOnlyList<ChatAttachment> files)
    {
        chat.Attachments.AddRange(files);
        chat.SendError = null;
        _editor.ReplaceSelection(string.Join(' ', files.Select(file => file.DraftReference)));
        UpdateAppearance();
        _editor.Focus();
    }

    private void RefreshAttachments()
    {
        if (_attach is not null) _attach.IsEnabled = _chat is { Sending: false };
    }
}
