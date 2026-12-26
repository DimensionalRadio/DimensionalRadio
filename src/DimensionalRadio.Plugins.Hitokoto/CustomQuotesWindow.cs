using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace DimensionalRadio.Plugins.Hitokoto;

/// <summary>自定义一言管理弹窗：继承主程序配色，支持快捷添加、悬停展示/删除与打开纯文本批量编辑。</summary>
internal sealed class CustomQuotesWindow : Window
{
    private readonly Action<HitokotoQuote> _onShowQuote;
    private readonly Action _onQuotesChanged;
    private readonly TextBlock _countBadge;
    private readonly TextBox _quoteInput;
    private readonly TextBox _sourceInput;
    private readonly StackPanel _listPanel;
    private readonly TextBlock _emptyHint;
    private readonly TextBlock _statusText;

    private List<HitokotoQuote> _quotes = [];

    private readonly Brush _bgBrush;
    private readonly Brush _panelBrush;
    private readonly Brush _panelAltBrush;
    private readonly Brush _borderBrush;
    private readonly Brush _textBrush;
    private readonly Brush _mutedBrush;
    private readonly Brush _accentBrush;
    private readonly Brush _accentSoftBrush;
    private readonly Brush _onAccentBrush;

    public CustomQuotesWindow(Action<HitokotoQuote> onShowQuote, Action onQuotesChanged)
    {
        _onShowQuote = onShowQuote;
        _onQuotesChanged = onQuotesChanged;

        _bgBrush = Res("BgBrush", Color.FromRgb(0x0B, 0x0D, 0x13));
        _panelBrush = Res("PanelBrush", Color.FromRgb(0x14, 0x17, 0x22));
        _panelAltBrush = Res("PanelAltBrush", Color.FromRgb(0x1C, 0x20, 0x30));
        _borderBrush = Res("BorderBrush", Color.FromRgb(0x26, 0x2B, 0x3E));
        _textBrush = Res("TextBrush", Color.FromRgb(0xF1, 0xF5, 0xF9));
        _mutedBrush = Res("MutedBrush", Color.FromRgb(0x94, 0x9B, 0xB3));
        _accentBrush = Res("AccentBrush", Color.FromRgb(0x7C, 0x8C, 0xFF));
        _accentSoftBrush = Res("AccentSoftBrush", Color.FromArgb(0x26, 0x7C, 0x8C, 0xFF));
        _onAccentBrush = Res("OnAccentBrush", Color.FromRgb(0x0E, 0x0F, 0x14));

        Title = "自定义一言";
        Width = 504;
        Height = 556;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 顶栏
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 添加卡片
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 列表
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 底栏

        // 顶栏（可拖动）
        var header = new Grid { Margin = new Thickness(0, 0, 0, 14), Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); };

        var titleText = new TextBlock
        {
            Text = "自定义一言",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = _textBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleText, 0);
        header.Children.Add(titleText);

        _countBadge = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _accentBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        var badgeBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = _accentSoftBrush,
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = _countBadge
        };
        Grid.SetColumn(badgeBorder, 1);
        header.Children.Add(badgeBorder);

        var closeBtn = MakeGhostButton("✕", new Thickness(9, 4, 9, 4), Close);
        closeBtn.ToolTip = "关闭";
        Grid.SetColumn(closeBtn, 2);
        header.Children.Add(closeBtn);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // 快捷添加卡片
        var addCardStack = new StackPanel();
        var quoteLabel = new TextBlock
        {
            Text = "句子（支持「句子 | 出处 | 作者」）",
            FontSize = 11.5,
            Foreground = _mutedBrush,
            Margin = new Thickness(2, 0, 0, 5)
        };
        addCardStack.Children.Add(quoteLabel);

        _quoteInput = MakeInputBox(12.5);
        _quoteInput.KeyDown += (_, e) => { if (e.Key == Key.Enter) AddFromInputs(); };
        addCardStack.Children.Add(_quoteInput);

        var addRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var sourceWrap = new StackPanel();
        sourceWrap.Children.Add(new TextBlock
        {
            Text = "出处（选填）",
            FontSize = 11.5,
            Foreground = _mutedBrush,
            Margin = new Thickness(2, 0, 0, 5)
        });
        _sourceInput = MakeInputBox(12);
        _sourceInput.KeyDown += (_, e) => { if (e.Key == Key.Enter) AddFromInputs(); };
        sourceWrap.Children.Add(_sourceInput);
        Grid.SetColumn(sourceWrap, 0);
        addRow.Children.Add(sourceWrap);

        var addBtn = MakeAccentButton("添加", new Thickness(20, 7, 20, 7), AddFromInputs);
        addBtn.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(addBtn, 2);
        addRow.Children.Add(addBtn);
        addCardStack.Children.Add(addRow);

        var addCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = _panelAltBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 14),
            Margin = new Thickness(0, 0, 0, 14),
            Child = addCardStack
        };
        Grid.SetRow(addCard, 1);
        root.Children.Add(addCard);

        // 句子列表区域
        _listPanel = new StackPanel();
        _emptyHint = new TextBlock
        {
            Text = "还没有自定义句子，在上方输入一句喜欢的台词吧。",
            FontSize = 12.5,
            Foreground = _mutedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 48, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        var scrollHost = new Grid();
        scrollHost.Children.Add(_listPanel);
        scrollHost.Children.Add(_emptyHint);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = scrollHost
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        // 底栏
        var footer = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var openFileBtn = MakeGhostButton("打开文本文件", new Thickness(12, 6, 12, 6), OpenQuotesFile);
        Grid.SetColumn(openFileBtn, 0);
        footer.Children.Add(openFileBtn);

        _statusText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = _mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 10, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(_statusText, 1);
        footer.Children.Add(_statusText);

        var doneBtn = MakeAccentButton("完成", new Thickness(18, 6, 18, 6), Close);
        Grid.SetColumn(doneBtn, 2);
        footer.Children.Add(doneBtn);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = new Border
        {
            CornerRadius = new CornerRadius(18),
            Background = _panelBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20, 18, 20, 18),
            Margin = new Thickness(14),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 22,
                ShadowDepth = 6,
                Opacity = 0.42,
                RenderingBias = RenderingBias.Performance
            },
            Child = root
        };

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        ReloadList();
        Loaded += (_, _) => _quoteInput.Focus();
    }

    public void ReloadList()
    {
        _quotes = HitokotoClient.LoadCustomQuotes();
        _countBadge.Text = $"共 {_quotes.Count} 句";
        _emptyHint.Visibility = _quotes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _listPanel.Children.Clear();

        for (var i = 0; i < _quotes.Count; i++)
        {
            var idx = i;
            var quote = _quotes[i];
            _listPanel.Children.Add(BuildQuoteCard(quote, idx));
        }
    }

    private Border BuildQuoteCard(HitokotoQuote quote, int index)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textStack = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        textStack.Children.Add(new TextBlock
        {
            Text = quote.Text,
            FontSize = 13,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20
        });
        if (!string.IsNullOrEmpty(quote.SourceLine))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = quote.SourceLine,
                FontSize = 11.5,
                Foreground = _mutedBrush,
                Margin = new Thickness(0, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        Grid.SetColumn(textStack, 0);
        grid.Children.Add(textStack);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.25
        };
        var showBtn = MakeGhostButton("展示", new Thickness(8, 3, 8, 3), () =>
        {
            _onShowQuote(quote);
            _statusText.Text = "已展示到桌面";
        });
        showBtn.Margin = new Thickness(0, 0, 6, 0);
        var delBtn = MakeGhostButton("删除", new Thickness(8, 3, 8, 3), () => DeleteAt(index));
        actions.Children.Add(showBtn);
        actions.Children.Add(delBtn);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = _panelAltBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13, 10, 11, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = grid
        };
        card.MouseEnter += (_, _) =>
        {
            card.BorderBrush = _accentBrush;
            actions.Opacity = 1.0;
        };
        card.MouseLeave += (_, _) =>
        {
            card.BorderBrush = _borderBrush;
            actions.Opacity = 0.25;
        };
        return card;
    }

    private void AddFromInputs()
    {
        var rawQuote = _quoteInput.Text.Trim();
        var rawSource = _sourceInput.Text.Trim();
        if (rawQuote.Length == 0)
        {
            _statusText.Text = "请先输入句子内容";
            return;
        }

        HitokotoQuote quote;
        if (rawSource.Length > 0)
        {
            quote = new HitokotoQuote(rawQuote, rawSource, string.Empty);
        }
        else
        {
            quote = HitokotoClient.ParseLine(rawQuote) ?? new HitokotoQuote(rawQuote, string.Empty, string.Empty);
        }

        if (!HitokotoClient.AddCustomQuote(quote))
        {
            _statusText.Text = "这句已经存在了";
            return;
        }

        _quoteInput.Clear();
        _sourceInput.Clear();
        _statusText.Text = "已添加到自定义句库";
        ReloadList();
        _onQuotesChanged();
        _quoteInput.Focus();
    }

    private void DeleteAt(int index)
    {
        if (index < 0 || index >= _quotes.Count) return;
        _quotes.RemoveAt(index);
        HitokotoClient.SaveCustomQuotes(_quotes);
        _statusText.Text = "已删除";
        ReloadList();
        _onQuotesChanged();
    }

    private void OpenQuotesFile()
    {
        try
        {
            if (!File.Exists(HitokotoClient.CustomQuotesPath))
                HitokotoClient.SaveCustomQuotes([]);

            Process.Start(new ProcessStartInfo(HitokotoClient.CustomQuotesPath) { UseShellExecute = true });
            _statusText.Text = "保存文本后重开此窗刷新";
        }
        catch
        {
            _statusText.Text = "无法打开文本文件";
        }
    }

    private TextBox MakeInputBox(double fontSize) => new()
    {
        FontSize = fontSize,
        Foreground = _textBrush,
        CaretBrush = _accentBrush,
        Background = _bgBrush,
        BorderBrush = _borderBrush,
        BorderThickness = new Thickness(1),
        Padding = new Thickness(10, 7, 10, 7)
    };

    private Border MakeGhostButton(string label, Thickness padding, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = _textBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var b = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = _panelAltBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            Padding = padding,
            Cursor = Cursors.Hand,
            Child = tb
        };
        b.MouseEnter += (_, _) =>
        {
            b.Background = _accentSoftBrush;
            b.BorderBrush = _accentBrush;
        };
        b.MouseLeave += (_, _) =>
        {
            b.Background = _panelAltBrush;
            b.BorderBrush = _borderBrush;
        };
        b.MouseLeftButtonDown += (_, e) => e.Handled = true;
        b.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return b;
    }

    private Border MakeAccentButton(string label, Thickness padding, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _onAccentBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var b = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = _accentBrush,
            Padding = padding,
            Cursor = Cursors.Hand,
            Child = tb
        };
        b.MouseEnter += (_, _) => b.Opacity = 0.88;
        b.MouseLeave += (_, _) => b.Opacity = 1.0;
        b.MouseLeftButtonDown += (_, e) => e.Handled = true;
        b.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return b;
    }

    private static Brush Res(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush) return brush;
        var frozen = new SolidColorBrush(fallback);
        frozen.Freeze();
        return frozen;
    }
}
