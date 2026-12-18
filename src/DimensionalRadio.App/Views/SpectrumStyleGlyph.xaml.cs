using System.Windows;
using System.Windows.Controls;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.App.Views;

/// <summary>频谱样式的小图示：柱阵、镜像柱、像素柱、声波、光点、峰面和壁纸搬来的六种画法，和按钮 Foreground 同色。</summary>
public partial class SpectrumStyleGlyph : UserControl
{
    public static readonly DependencyProperty PartProperty = DependencyProperty.Register(
        nameof(Part), typeof(string), typeof(SpectrumStyleGlyph),
        new PropertyMetadata(string.Empty, (d, _) => ((SpectrumStyleGlyph)d).UpdatePart()));

    public SpectrumStyleGlyph()
    {
        InitializeComponent();
        UpdatePart();
    }

    /// <summary>要画哪种样式：中文样式名（如「辉光柱」）或图示键（如 round）都认。</summary>
    public string Part
    {
        get => (string)GetValue(PartProperty);
        set => SetValue(PartProperty, value);
    }

    private void UpdatePart()
    {
        var key = SpectrumStyleCatalog.GlyphFor(Part);
        Bars.Visibility = Is(key, "bars");
        Symmetric.Visibility = Is(key, "symmetric");
        Pixel.Visibility = Is(key, "pixel");
        Wave.Visibility = Is(key, "wave");
        Dots.Visibility = Is(key, "dots");
        Area.Visibility = Is(key, "area");
        Round.Visibility = Is(key, "round");
        Outline.Visibility = Is(key, "outline");
        Lines.Visibility = Is(key, "lines");
        Ghost.Visibility = Is(key, "ghost");
        Lightning.Visibility = Is(key, "lightning");
        Layers.Visibility = Is(key, "layers");
    }

    private static Visibility Is(string key, string expected) =>
        string.Equals(key, expected, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
}
