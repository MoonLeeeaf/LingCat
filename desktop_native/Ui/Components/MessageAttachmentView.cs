using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Resources;
using LingCat_Desktop.Services;
using MewUI.Material.Controls;
using SkiaSharp;

namespace LingCat_Desktop.Ui.Components;

internal sealed class MessageAttachmentView
{
    public MessageAttachmentView(AuthSession auth, string hash, string name, bool isImage, bool isSticker)
    {
        Root = new StackPanel().Spacing(2).HorizontalAlignment(HorizontalAlignment.Left);
        var filename = new TextBlock
        {
            Text = name, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = UiTheme.TextSecondary,
            FontSize = UiTheme.Type.BodySmall.FontSize,
        };
        var status = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var card = new TextButton
        {
            Content = new MaterialSurface
            {
                Variant = MaterialSurfaceVariant.FilledCard,
                Padding = new Thickness(8, 4),
                Content = new Grid().Columns("Auto,*").Children(
                    IconAssets.Create("ic_attachment.svg", 18, UiTheme.TextSecondary).GridPosition(0, 0),
                    filename.Margin(6, 0, 0, 0).VerticalAlignment(VerticalAlignment.Center).GridPosition(0, 1)),
            },
        }.Padding(0).MinHeight(30).MaxWidth(280).ToolTip(name);
        card.Click += () =>
        {
            if (Root.FindVisualRoot() is Window owner) _ = SaveAsync(auth, hash, name, owner, card, status);
        };

        var preview = new Border().Child(card);
        Root.Add(preview);
        Root.Add(status);
        _ = LoadPreviewAsync(auth, hash, name, isImage, isSticker, preview, status);
    }

    public StackPanel Root { get; }

    private static async Task SaveAsync(AuthSession auth, string hash, string name, Window owner, Button button, TextBlock status)
    {
        if (!button.IsEnabled) return;
        try
        {
            var fileName = Path.GetFileName(name.Replace('\\', '/'));
            var invalid = Path.GetInvalidFileNameChars();
            fileName = string.Concat(fileName.Select(c => char.IsControl(c) || invalid.Contains(c) ? '_' : c)).Trim();
            if (fileName is "" or "." or "..") fileName = "附件";
            var destination = FileDialog.SaveFile(new SaveFileDialogOptions
            {
                Owner = owner, Title = "保存附件", FileName = fileName, OverwritePrompt = true,
            });
            if (string.IsNullOrEmpty(destination)) return;

            button.IsEnabled = false;
            status.IsVisible = true;
            status.Foreground = UiTheme.TextSecondary;
            status.Text = "正在保存…";
            await AttachmentDownload.SaveAsync(auth, hash, destination).ConfigureAwait(false);
            UiThread.Post(() => { status.Text = "已保存"; button.IsEnabled = true; });
        }
        catch (Exception ex)
        {
            UiThread.Post(() =>
            {
                status.IsVisible = true;
                status.Foreground = UiTheme.Danger;
                status.Text = ex switch
                {
                    OperationCanceledException => "保存超时，请重试。",
                    HttpRequestException => "下载失败，请检查连接后重试。",
                    _ => $"保存失败：{ex.Message}",
                };
                button.IsEnabled = true;
            });
        }
    }

    private static async Task LoadPreviewAsync(AuthSession auth, string hash, string name, bool imageHint, bool sticker, Border host, TextBlock status)
    {
        try
        {
            if (!imageHint && !await ImageCache.IsRemoteImageAsync(auth, hash).ConfigureAwait(false)) return;
            var bytes = await ImageCache.GetAsync(auth, hash).ConfigureAwait(false);
            if (!ImageDecoders.TryDecode(bytes, out var pixels, out var orientation)) return;
            var source = orientation == ImageOrientation.Identity ? ImageSource.FromBgraPixels(pixels) : ImageSource.FromBytes(bytes);
            UiThread.Post(() =>
            {
                var thumbnail = new Image().Source(source).StretchMode(Stretch.Uniform)
                    .MaxWidth(sticker ? 120 : 260).MaxHeight(sticker ? 120 : 180);
                var open = new TextButton { Content = thumbnail }.Padding(0).MinWidth(0).MinHeight(0).ToolTip($"预览图片：{name}");
                open.Click += () =>
                {
                    if (host.FindVisualRoot() is Window owner) ShowPreview(owner, auth, hash, name, source);
                };
                AttachImageMenu(open, source, () =>
                {
                    if (host.FindVisualRoot() is Window owner) _ = SaveAsync(auth, hash, name, owner, open, status);
                });
                host.Child = open;
            });
        }
        catch { /* The attachment remains available to save when a preview cannot load. */ }
    }

    private static void ShowPreview(Window owner, AuthSession auth, string hash, string name, ImageSource source)
    {
        var window = new Window
        {
            Title = name, StartupLocation = WindowStartupLocation.CenterScreen, Padding = Thickness.Zero,
        };
        window.Resizable(760, 600, 460, 260, 1800, 1400);
        window.PreviewKeyDown += e => { if (e.Key == Key.Escape) { e.Handled = true; window.Close(); } };
        var status = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var copy = new TextButton().Content("复制").OnClick(() => CopyImage(window, source));
        var save = new TextButton().Content("另存为…");
        void Save() => _ = SaveAsync(auth, hash, name, window, save, status);
        save.Click += Save;
        var close = new TextButton().Content("关闭").OnClick(window.Close);
        var preview = new ZoomableImagePreview(source);
        AttachImageMenu(preview.Viewport, source, Save);
        window.Content = new MaterialSurface
        {
            Variant = MaterialSurfaceVariant.Dialog, CornerRadius = 0, Padding = new Thickness(12),
            Content = new Grid().Rows("*,Auto,Auto").Children(
                preview.Viewport.GridPosition(0, 0), status.GridPosition(1, 0),
                new Grid().Columns("*,Auto").Margin(0, 6, 0, 0).Children(
                    preview.Controls.GridPosition(0, 0),
                    new StackPanel().Horizontal().Spacing(4).Children(copy, save, close).GridPosition(0, 1)).GridPosition(2, 0)),
        };
        window.Icon = owner.Icon;
        window.Show();
    }

    private static void AttachImageMenu(FrameworkElement element, ImageSource image, Action save)
    {
        var copy = new Command("chat.copy-image", "复制图片");
        var saveAs = new Command("chat.save-image", "另存为…");
        element.Commands.Register(copy, () =>
        {
            if (element.FindVisualRoot() is Window owner) CopyImage(owner, image);
        });
        element.Commands.Register(saveAs, () => { Application.Current?.Dispatcher?.BeginInvoke(save); });
        var menu = new ContextMenu().Item(copy).Item(saveAs);
        menu.SetCommandTarget(CommandTarget.From(element));
        element.ContextMenu(menu);
    }

    private static void CopyImage(Window owner, ImageSource source)
    {
        try
        {
            int width = source.PixelWidth, height = source.PixelHeight;
            byte[] pixels = new byte[checked(width * height * 4)];
            source.CopyPixels(pixels, width * 4);
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, source.HasAlpha ? SKAlphaType.Unpremul : SKAlphaType.Opaque);
            using var bitmap = new SKBitmap(info);
            if (bitmap.GetPixels() == 0 || bitmap.RowBytes != width * 4) throw new InvalidOperationException();
            Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);

            byte[]? dib = null;
            if (OperatingSystem.IsWindows())
            {
                dib = new byte[124 + pixels.Length];
                BinaryPrimitives.WriteInt32LittleEndian(dib, 124);
                BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), width);
                BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), -height);
                BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 32);
                BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), 3); // BI_BITFIELDS
                BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(40), 0x00FF0000);
                BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(44), 0x0000FF00);
                BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(48), 0x000000FF);
                BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(52), 0xFF000000);
                BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(56), 0x73524742); // LCS_sRGB
                pixels.CopyTo(dib, 124);
            }
            owner.ShowToast(png is not null && ChatClipboard.CopyImage(png.ToArray(), dib) ? "已复制图片" : "无法访问系统剪贴板");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OverflowException or DllNotFoundException or TypeInitializationException)
        {
            owner.ShowToast("无法复制图片");
        }
    }
}
