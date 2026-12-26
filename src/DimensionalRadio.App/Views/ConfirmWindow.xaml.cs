using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 主程序风格的确认弹窗：一句标题、一段说明、取消和确认。
/// 危险操作的确认都用它，不用系统 MessageBox —— owner 传对就不会被压到窗口底下。
/// </summary>
public partial class ConfirmWindow : Window
{
    private static readonly IEasingFunction EaseOut = CreateFrozenCubicOut();
    private static readonly IEasingFunction SpringOut = CreateFrozenBackOut();

    private static IEasingFunction CreateFrozenCubicOut()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static IEasingFunction CreateFrozenBackOut()
    {
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.2 };
        ease.Freeze();
        return ease;
    }
    private readonly bool _canCancelWithEsc;

    public ConfirmWindow(string title, string message, string confirmText, bool showCancel = true)
    {
        InitializeComponent();
        _canCancelWithEsc = showCancel;

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;

        if (!showCancel)
        {
            CancelButton.Visibility = Visibility.Collapsed;
            ConfirmButton.Margin = new Thickness(0);
            if (TryFindResource("PrimaryButton") is Style primary) ConfirmButton.Style = primary;
        }

        Loaded += (_, _) =>
        {
            var duration = TimeSpan.FromMilliseconds(190);
            DialogCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            DialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = SpringOut });
            DialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, duration) { EasingFunction = SpringOut });
            DialogSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, duration) { EasingFunction = EaseOut });
        };
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _canCancelWithEsc)
        {
            Close();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>模态弹一个确认框，点了确认返回 true。</summary>
    public static bool Show(
        Window? owner,
        string title,
        string message,
        string confirmText = "确定",
        string? cancelText = null,
        bool primaryConfirm = false)
    {
        var window = new ConfirmWindow(title, message, confirmText, showCancel: true);
        if (!string.IsNullOrWhiteSpace(cancelText)) window.CancelButton.Content = cancelText;
        if (primaryConfirm && window.TryFindResource("PrimaryButton") is Style primary)
            window.ConfirmButton.Style = primary;
        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        return window.ShowDialog() == true;
    }

    /// <summary>主程序统一的单按钮提示弹窗，替代系统原生 MessageBox。</summary>
    public static void Alert(Window? owner, string title, string message, string okText = "知道了")
    {
        var window = new ConfirmWindow(title, message, okText, showCancel: false);
        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        window.ShowDialog();
    }

    /// <summary>导出 .drpack 时的作者 + 版本双栏轻量输入弹窗。</summary>
    public static bool TryPromptPackMeta(
        Window? owner,
        string initialAuthor,
        string initialVersion,
        out string author,
        out string version)
    {
        var window = new ConfirmWindow("作品包信息", "打包作者署名（留空则匿名，导入预览时展示）：", "选择保存位置", showCancel: true);
        if (window.TryFindResource("PrimaryButton") is Style primary) window.ConfirmButton.Style = primary;

        window.InputBox.Visibility = Visibility.Visible;
        window.InputBox.Text = initialAuthor;

        window.SecondaryInputLabel.Text = "作品包版本号（如 1.0，可留空）：";
        window.SecondaryInputBox.Text = initialVersion;
        window.SecondaryInputPanel.Visibility = Visibility.Visible;

        window.Loaded += (_, _) =>
        {
            window.InputBox.Focus();
            window.InputBox.SelectAll();
        };

        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        if (window.ShowDialog() == true)
        {
            author = window.InputBox.Text.Trim();
            version = window.SecondaryInputBox.Text.Trim();
            return true;
        }

        author = initialAuthor;
        version = initialVersion;
        return false;
    }

    /// <summary>统一导出署名弹窗：支持编辑名称、作者署名、版本号与可选勾选项。</summary>
    public static bool TryPromptPackageExportMeta(
        Window? owner,
        string dialogTitle,
        string nameLabel,
        string initialName,
        string initialAuthor,
        string initialVersion,
        string? optionalCheckBoxLabel,
        out string name,
        out string author,
        out string version,
        out bool optionalChecked)
    {
        var window = new ConfirmWindow(dialogTitle, nameLabel, "选择保存位置", showCancel: true);
        if (window.TryFindResource("PrimaryButton") is Style primary) window.ConfirmButton.Style = primary;

        window.InputBox.Visibility = Visibility.Visible;
        window.InputBox.Text = initialName;

        window.SecondaryInputLabel.Text = "作者署名（留空则匿名）：";
        window.SecondaryInputBox.Text = initialAuthor;
        window.SecondaryInputPanel.Visibility = Visibility.Visible;

        window.ThirdInputLabel.Text = "版本号（如 1.0，可留空）：";
        window.ThirdInputBox.Text = initialVersion;
        window.ThirdInputPanel.Visibility = Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(optionalCheckBoxLabel))
        {
            window.OptionalCheckBox.Content = optionalCheckBoxLabel;
            window.OptionalCheckBox.IsChecked = false;
            window.OptionalCheckBox.Visibility = Visibility.Visible;
        }

        window.Loaded += (_, _) =>
        {
            window.InputBox.Focus();
            window.InputBox.SelectAll();
        };

        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        if (window.ShowDialog() == true)
        {
            name = window.InputBox.Text.Trim();
            author = window.SecondaryInputBox.Text.Trim();
            version = window.ThirdInputBox.Text.Trim();
            optionalChecked = window.OptionalCheckBox.IsChecked == true;
            return true;
        }

        name = initialName;
        author = initialAuthor;
        version = initialVersion;
        optionalChecked = false;
        return false;
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => Close();

    private void ConfirmClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
