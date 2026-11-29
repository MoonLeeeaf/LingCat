using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Resources;
using MewUI.Material.Controls;
using MewUI.Material.Themes;

namespace LingCat.LiveKit.MewUI;

internal sealed class SvgIconButton : MaterialButton
{
    private readonly Image _image = new Image().Width(22).Height(22)
        .HorizontalAlignment(HorizontalAlignment.Center).VerticalAlignment(VerticalAlignment.Center);
    private readonly Dictionary<string, SimpleSvgSource> _sources = [];
    private string? _icon, _label;

    public SvgIconButton(string icon, string label, bool tonal = false)
    {
        Variant = tonal ? MaterialButtonVariant.TonalIcon : MaterialButtonVariant.StandardIcon;
        Content = _image;
        Set(icon, label);
    }

    public void Set(string icon, string label)
    {
        if (_label != label) { _label = label; this.ToolTip(label); }
        if (!_sources.TryGetValue(icon, out var source))
        {
            source = SimpleSvgSource.FromResource(typeof(SvgIconButton).Assembly, $"LingCat.LiveKit.MewUI.Assets.ic_{icon}.svg");
            _sources.Add(icon, source);
        }
        source.Tint = MaterialThemeManager.Current.Colors.OnSurface;
        if (_icon != icon) { _icon = icon; _image.Source = source; }
    }
}
