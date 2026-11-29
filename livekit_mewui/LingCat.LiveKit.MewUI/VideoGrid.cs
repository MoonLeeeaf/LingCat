using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using LingCat.LiveKit.Media;
using MewUI.Material.Controls;

namespace LingCat.LiveKit.MewUI;

public sealed class VideoGrid : UniformGrid
{
    public VideoGrid()
    {
        Spacing = 8;
        SizeChanged += _ => Reflow();
    }

    public void Reflow()
    {
        int count = Children.Count;
        if (count <= 1 || ActualWidth <= 0 || ActualHeight <= 0) { Columns = 1; return; }
        // Pick the grid that gives each 16:9 picture the most usable space.
        int best = 1;
        double bestWidth = 0;
        for (int columns = 1; columns <= count; columns++)
        {
            int rows = (count + columns - 1) / columns;
            double width = (ActualWidth - (columns - 1) * Spacing) / columns;
            double height = (ActualHeight - (rows - 1) * Spacing) / rows;
            double usableWidth = Math.Min(width, height * 16 / 9);
            if (usableWidth > bestWidth) { best = columns; bestWidth = usableWidth; }
        }
        Columns = best;
    }
}

public sealed class ParticipantTile : IDisposable
{
    private readonly TextBlock _title = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _stats = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _placeholder = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Color.White };
    private long _lastPresented;

    public ParticipantTile(IDispatcher dispatcher, FrameworkElement actions)
    {
        Video = new VideoView(dispatcher);
        Root = new MaterialSurface
        {
            Variant = MaterialSurfaceVariant.FilledCard,
            Padding = new Thickness(6),
            Content = new Grid().Rows("Auto,*,Auto").Children(
                _title.GridPosition(0, 0),
                new Grid().Children(Video, _placeholder).GridPosition(1, 0),
                new Grid().Columns("*,Auto").Children(_stats.VerticalAlignment(VerticalAlignment.Center).GridPosition(0, 0),
                    actions.GridPosition(0, 1)).GridPosition(2, 0)),
        };
        Video.FramePainted += _ => _placeholder.IsVisible = false;
    }

    public MaterialSurface Root { get; }
    public VideoView Video { get; }
    public VideoFrameQueue? Frames { get; private set; }

    public void Update(string name, VideoFrameQueue? frames, string placeholder)
    {
        _title.Text = name;
        Frames = frames;
        if (Video.Bind(frames) || frames is null) _placeholder.IsVisible = true;
        _placeholder.Text = placeholder;
    }

    public void UpdateStats(double interval)
    {
        var current = Video.Presented;
        _stats.Text = Frames is { } frames
            ? $"{(current - _lastPresented) / interval:F1} FPS · 收 {frames.Received} / 丢 {frames.Dropped} · {Video.LastRenderMs:F1} ms"
            : string.Empty;
        _lastPresented = current;
    }

    public void Dispose() => Root.Dispose();
}
