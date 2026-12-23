using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace DimensionalRadio.App.Views;

/// <summary>导入 .drshow / .drweb 前的预览确认窗。</summary>
public partial class PackageImportWindow : Window
{
    public PackageImportWindow(
        string title,
        string name,
        string author,
        string version,
        string? description,
        byte[]? previewBytes)
    {
        InitializeComponent();

        Title = title;
        TitleText.Text = title;
        NameText.Text = name;
        AuthorText.Text = string.IsNullOrWhiteSpace(author) ? "未署名" : author.Trim();
        VersionText.Text = FormatVersion(version);

        if (!string.IsNullOrWhiteSpace(description))
        {
            DescriptionText.Text = description.Trim();
            DescriptionText.Visibility = Visibility.Visible;
        }

        ShowPreview(previewBytes);
        PreviewFrame.SizeChanged += (_, _) =>
        {
            if (PreviewFrame.ActualWidth <= 0 || PreviewFrame.ActualHeight <= 0) return;
            PreviewClip.Rect = new Rect(0, 0, PreviewFrame.ActualWidth, PreviewFrame.ActualHeight);
        };
    }

    public static bool Show(
        Window? owner,
        string title,
        string name,
        string author,
        string version,
        string? description,
        byte[]? previewBytes)
    {
        var window = new PackageImportWindow(title, name, author, version, description, previewBytes);
        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return window.ShowDialog() == true;
    }

    private void ShowPreview(byte[]? previewBytes)
    {
        if (previewBytes is not { Length: > 0 }) return;

        try
        {
            using var stream = new MemoryStream(previewBytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 960;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            PreviewImage.Source = image;
            PreviewFrame.Visibility = Visibility.Visible;
        }
        catch
        {
            PreviewFrame.Visibility = Visibility.Collapsed;
        }
    }

    private static string FormatVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return "未填写版本";
        var trimmed = version.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V') ? trimmed : "v" + trimmed;
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => Close();

    private void ConfirmClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
