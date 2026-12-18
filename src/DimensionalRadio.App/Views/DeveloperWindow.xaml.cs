using System.Windows;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 开发者选项的小窗：调试开关和插件贡献的开发者设置项，从关于页连点五次开发者名字进来。
/// </summary>
public partial class DeveloperWindow : Window
{
    public DeveloperWindow()
    {
        InitializeComponent();
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();
}
