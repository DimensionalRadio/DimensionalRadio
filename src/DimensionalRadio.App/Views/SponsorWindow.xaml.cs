using System.Windows;
using DimensionalRadio.Core;

namespace DimensionalRadio.App.Views;

/// <summary>赞助我们窗口：展示支持方式与赞助鸣谢名单。</summary>
public partial class SponsorWindow : Window
{
    private const string RepoUrl = "https://github.com/DimensionalRadio/DimensionalRadio";

    public SponsorWindow()
    {
        InitializeComponent();

        var sponsors = SponsorsStore.LoadLocal();
        if (sponsors.Count > 0)
        {
            SponsorList.ItemsSource = sponsors;
            SponsorsSection.Visibility = Visibility.Visible;
        }
    }

    private void OpenRepoClicked(object sender, RoutedEventArgs e) => Shell.OpenUrl(RepoUrl);

    private void CopyRepoClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(RepoUrl);
            CopyRepoBtn.Content = "已复制地址";
        }
        catch
        {
        }
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
