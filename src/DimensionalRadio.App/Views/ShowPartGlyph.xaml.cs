using System.Windows;
using System.Windows.Controls;

namespace DimensionalRadio.App.Views;

/// <summary>「显示内容」各部件的小图示：和开关的 Foreground 同色，跟着选中 / 未选一起变色。</summary>
public partial class ShowPartGlyph : UserControl
{
    public static readonly DependencyProperty PartProperty = DependencyProperty.Register(
        nameof(Part), typeof(string), typeof(ShowPartGlyph),
        new PropertyMetadata(string.Empty, (d, _) => ((ShowPartGlyph)d).UpdatePart()));

    public ShowPartGlyph()
    {
        InitializeComponent();
        UpdatePart();
    }

    /// <summary>要画哪个部件：cover / lyrics / translation / romanization / progress / header。</summary>
    public string Part
    {
        get => (string)GetValue(PartProperty);
        set => SetValue(PartProperty, value);
    }

    private void UpdatePart()
    {
        var part = Part;
        Cover.Visibility = Is(part, "cover") ? Visibility.Visible : Visibility.Collapsed;
        Lyrics.Visibility = Is(part, "lyrics") ? Visibility.Visible : Visibility.Collapsed;
        Translation.Visibility = Is(part, "translation") ? Visibility.Visible : Visibility.Collapsed;
        Romanization.Visibility = Is(part, "romanization") ? Visibility.Visible : Visibility.Collapsed;
        Progress.Visibility = Is(part, "progress") ? Visibility.Visible : Visibility.Collapsed;
        Header.Visibility = Is(part, "header") ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool Is(string? part, string expected) =>
        string.Equals(part, expected, StringComparison.OrdinalIgnoreCase);
}
