using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 网页壁纸的自定义属性面板：按 project.json 的属性定义动态画表单，
/// 改动实时写盘并推给正在桌面跑的网页；文件和目录属性选完后走资产库或本地目录。
/// </summary>
public partial class WallpaperPropertiesWindow : Window
{
    private readonly RadioRuntime _runtime;
    private readonly string _resourcePath;
    private readonly string _storeKey;
    private readonly WeWebProject _project;
    private readonly Dictionary<string, string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FrameworkElement> _sections = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _applyTimer;
    private JsonObject _effective;
    private Panel? _targetPanel;
    private bool _closed;

    private WallpaperPropertiesWindow(RadioRuntime runtime, string resourcePath, WeWebProject project)
    {
        InitializeComponent();

        _runtime = runtime;
        _resourcePath = resourcePath;
        _storeKey = runtime.GetWallpaperPropertyStoreKey(resourcePath);
        _project = project;
        _effective = runtime.BuildEffectiveWallpaperProperties(resourcePath, project);
        _applyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _applyTimer.Tick += (_, _) => FlushPending();

        var title = string.IsNullOrWhiteSpace(project.Title)
            ? System.IO.Path.GetFileName(project.RootDirectory)
            : project.Title.Trim();
        ProjectText.Text = title;
        ProjectText.ToolTip = string.IsNullOrWhiteSpace(project.Description) ? title : project.Description;

        var meta = new List<string>();
        if (!string.IsNullOrWhiteSpace(project.Author)) meta.Add(project.Author.Trim());
        if (!string.IsNullOrWhiteSpace(project.Version))
        {
            var version = project.Version.Trim();
            meta.Add(version.StartsWith('v') || version.StartsWith('V') ? version : $"v{version}");
        }
        ProjectMeta.Text = string.Join(" · ", meta);
        ProjectMeta.Visibility = meta.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Title = $"壁纸设置 - {title}";

        Closed += OnClosed;
        _runtime.WallpaperPropertiesChanged += OnWallpaperPropertiesChanged;
        Rebuild();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _runtime.WallpaperPropertiesChanged -= OnWallpaperPropertiesChanged;
        FlushPending();
    }

    /// <summary>桌面页面改了属性，面板跟着刷新；页面和面板同时在动时先落盘面板的改动再重建。</summary>
    private void OnWallpaperPropertiesChanged(string storeKey)
    {
        if (_closed || !string.Equals(storeKey, _storeKey, StringComparison.OrdinalIgnoreCase)) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnWallpaperPropertiesChanged(storeKey));
            return;
        }
        if (_closed) return;

        _applyTimer.Stop();
        if (_pending.Count > 0) FlushPending();
        Rebuild();
    }

    public static void Show(Window? owner, RadioRuntime runtime, string resourcePath)
    {
        var project = runtime.TryLoadWeProject(resourcePath);
        if (project is null || !project.HasEditableProperties) return;

        var window = new WallpaperPropertiesWindow(runtime, resourcePath, project);
        if (owner is not null) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.ShowDialog();
    }

    private void Rebuild()
    {
        _effective = _runtime.BuildEffectiveWallpaperProperties(_resourcePath, _project);
        ContentPanel.Children.Clear();
        _sections.Clear();
        foreach (var definition in _project.Properties)
        {
            var section = new StackPanel();
            _targetPanel = section;
            AddDefinition(definition);
            _targetPanel = null;
            if (section.Children.Count == 0) continue;
            ContentPanel.Children.Add(section);
            if (!string.IsNullOrWhiteSpace(definition.Key))
                _sections[definition.Key] = section;
        }
        UpdateConditions();
    }

    private void AddControl(UIElement element)
    {
        if (_targetPanel is not null) _targetPanel.Children.Add(element);
        else ContentPanel.Children.Add(element);
    }

    /// <summary>按当前属性值刷新 condition 控制的分组显隐，别让无关设置项一直挤在面板里。</summary>
    private void UpdateConditions()
    {
        foreach (var definition in _project.Properties)
        {
            if (!_sections.TryGetValue(definition.Key, out var section)) continue;
            section.Visibility = WePropertyCondition.IsVisible(definition.Condition, _effective)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void AddDefinition(WePropertyDefinition definition)
    {
        switch (definition.Type)
        {
            case "title":
            case "group":
                if (!string.IsNullOrWhiteSpace(definition.Text) &&
                    !string.Equals(definition.Text, definition.Key, StringComparison.OrdinalIgnoreCase))
                    AddControl(new TextBlock
                    {
                        Text = definition.Text,
                        Style = (Style)FindResource("SectionTitle"),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 12, 0, 6)
                    });
                break;

            case "divider":
                AddControl(new Border
                {
                    Height = 1,
                    Background = (Brush)FindResource("BorderBrush"),
                    Margin = new Thickness(0, 10, 0, 10)
                });
                break;

            case "text":
                // 有些 WE 项目用空 text 属性当占位，文案解析失败时只剩键名，这种不显示。
                if (string.IsNullOrWhiteSpace(definition.Text) ||
                    string.Equals(definition.Text, definition.Key, StringComparison.OrdinalIgnoreCase))
                    break;
                AddControl(new TextBlock
                {
                    Text = definition.Text,
                    Style = (Style)FindResource("Caption"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 20,
                    Margin = new Thickness(0, 2, 0, 10)
                });
                break;

            case "groupend":
            case "image":
                break;

            case "directory":
                AddDirectory(definition);
                break;

            case "bool":
                AddBool(definition);
                break;
            case "slider":
                AddSlider(definition);
                break;
            case "color":
                AddColor(definition);
                break;
            case "combo":
                AddCombo(definition);
                break;
            case "textinput":
                AddTextInput(definition);
                break;
            case "file":
                AddFile(definition);
                break;
        }
    }

    private void AddBool(WePropertyDefinition definition)
    {
        var read = ReadValue(definition.Key);
        var current = read is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
        var check = new CheckBox
        {
            Content = new TextBlock { Text = definition.Text, TextWrapping = TextWrapping.Wrap },
            Style = (Style)FindResource("Check"),
            IsChecked = current,
            Margin = new Thickness(0, 2, 0, 10)
        };
        check.Checked += (_, _) => QueueSave(definition.Key, "true");
        check.Unchecked += (_, _) => QueueSave(definition.Key, "false");
        AddControl(check);
    }

    private void AddSlider(WePropertyDefinition definition)
    {
        var current = ReadDouble(ReadValue(definition.Key), definition.Min);
        var labelRow = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = definition.Text,
            Style = (Style)FindResource("Body"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var valueText = new TextBlock
        {
            Style = (Style)FindResource("Caption"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        Grid.SetColumn(valueText, 1);
        labelRow.Children.Add(label);
        labelRow.Children.Add(valueText);
        AddControl(labelRow);

        var decimals = Math.Clamp(definition.Decimals, 0, 4);
        var format = decimals == 0 ? "0" : "0." + new string('#', decimals);
        valueText.Text = current.ToString(format, CultureInfo.InvariantCulture);

        var min = Math.Min(definition.Min, definition.Max);
        var max = Math.Max(definition.Min, definition.Max);
        var slider = new Slider
        {
            Style = (Style)FindResource("SliderStyle"),
            Minimum = min,
            Maximum = max,
            Value = Math.Clamp(current, min, max),
            SmallChange = decimals == 0 ? 1 : Math.Pow(10, -decimals),
            LargeChange = Math.Max(1, (max - min) / 10d),
            IsSnapToTickEnabled = decimals == 0 && max - min >= 10,
            TickFrequency = 1,
            Margin = new Thickness(0, 0, 0, 12)
        };
        slider.ValueChanged += (_, args) =>
        {
            var value = Math.Round(args.NewValue, decimals);
            valueText.Text = value.ToString(format, CultureInfo.InvariantCulture);
            QueueSave(definition.Key, value.ToString(CultureInfo.InvariantCulture));
        };
        AddControl(slider);
    }

    private void AddColor(WePropertyDefinition definition)
    {
        var read = ReadValue(definition.Key);
        var raw = read is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var hasColor = WeColor.TryParse(raw, out var r, out var g, out var b);
        if (!hasColor) (r, g, b) = ((byte)255, (byte)255, (byte)255);

        var row = new Grid { Margin = new Thickness(0, 2, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = definition.Text,
            Style = (Style)FindResource("Body"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        row.Children.Add(label);

        var swatch = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(4),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromRgb(r, g, b)),
            VerticalAlignment = VerticalAlignment.Center
        };
        var hexText = new TextBlock
        {
            Text = WeColor.ToHex(r, g, b),
            Style = (Style)FindResource("Caption"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(swatch);
        content.Children.Add(hexText);

        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(10, 6, 10, 6),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "打开取色器"
        };
        button.Click += (_, _) =>
        {
            var picker = new ColorPickerWindow(WeColor.ToHex(r, g, b)) { Owner = this };
            if (picker.ShowDialog() != true) return;
            if (!WeColor.TryParse(picker.SelectedHex, out var pickedR, out var pickedG, out var pickedB)) return;
            (r, g, b) = (pickedR, pickedG, pickedB);
            swatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
            hexText.Text = WeColor.ToHex(r, g, b);
            QueueSave(definition.Key, JsonSerializer.Serialize(WeColor.Format(r, g, b)));
        };
        Grid.SetColumn(button, 1);
        row.Children.Add(button);
        AddControl(row);
    }

    private void AddCombo(WePropertyDefinition definition)
    {
        if (definition.Options.Count == 0) return;
        var current = ReadValue(definition.Key);
        var currentValue = ScalarString(current);

        var label = new TextBlock
        {
            Text = definition.Text,
            Style = (Style)FindResource("Body"),
            TextWrapping = TextWrapping.Wrap
        };
        AddControl(label);

        var combo = new ComboBox
        {
            Style = (Style)FindResource("Dropdown"),
            Margin = new Thickness(0, 5, 0, 12),
            ItemsSource = definition.Options.Select(option => option.Label).ToList()
        };
        var selected = -1;
        for (var index = 0; index < definition.Options.Count; index++)
        {
            if (string.Equals(definition.Options[index].Value, currentValue, StringComparison.Ordinal))
            {
                selected = index;
                break;
            }
        }
        if (selected < 0) selected = 0;
        combo.SelectedIndex = selected;
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0 && combo.SelectedIndex < definition.Options.Count)
                QueueSave(definition.Key, definition.Options[combo.SelectedIndex].RawJson);
        };
        AddControl(combo);
    }

    private void AddTextInput(WePropertyDefinition definition)
    {
        var current = ReadValue(definition.Key);
        var text = current is JsonValue value && value.TryGetValue<string>(out var stringValue)
            ? stringValue
            : ScalarString(current);

        var label = new TextBlock
        {
            Text = definition.Text,
            Style = (Style)FindResource("Body"),
            TextWrapping = TextWrapping.Wrap
        };
        AddControl(label);

        var box = new TextBox
        {
            Style = (Style)FindResource("InputBox"),
            Text = text,
            Margin = new Thickness(0, 5, 0, 12)
        };
        box.TextChanged += (_, _) =>
            QueueSave(definition.Key, JsonSerializer.Serialize(box.Text));
        AddControl(box);
    }

    private void AddFile(WePropertyDefinition definition)
    {
        var current = ReadValue(definition.Key);
        var url = current is JsonValue value && value.TryGetValue<string>(out var stringValue)
            ? stringValue
            : ScalarString(current);

        var label = new TextBlock
        {
            Text = definition.Text,
            Style = (Style)FindResource("Body"),
            TextWrapping = TextWrapping.Wrap
        };
        AddControl(label);

        var row = new Grid { Margin = new Thickness(0, 5, 0, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var status = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(url) ? "未选择文件" : System.IO.Path.GetFileName(url),
            Style = (Style)FindResource("Caption"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(status, 0);

        var pickBtn = new Button
        {
            Content = "选择文件",
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(pickBtn, 1);

        var clearBtn = new Button
        {
            Content = "清除",
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(6, 0, 0, 0),
            IsEnabled = !string.IsNullOrWhiteSpace(url)
        };
        Grid.SetColumn(clearBtn, 2);

        pickBtn.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = definition.Text,
                Filter = WebAssetStore.BuildDialogFilter("media")
            };
            if (dialog.ShowDialog(this) != true) return;
            var picked = WebAssetStore.ImportFile(dialog.FileName);
            if (picked is null) return;
            status.Text = picked.Name;
            clearBtn.IsEnabled = true;
            QueueSave(definition.Key, JsonSerializer.Serialize(picked.Url));
        };

        clearBtn.Click += (_, _) =>
        {
            status.Text = "未选择文件";
            clearBtn.IsEnabled = false;
            QueueSave(definition.Key, JsonSerializer.Serialize(string.Empty));
        };

        row.Children.Add(status);
        row.Children.Add(pickBtn);
        row.Children.Add(clearBtn);
        AddControl(row);
    }

    private void AddDirectory(WePropertyDefinition definition)
    {
        var current = ReadValue(definition.Key);
        var folder = current is JsonValue value && value.TryGetValue<string>(out var stringValue)
            ? stringValue
            : ScalarString(current);

        var label = new TextBlock
        {
            Text = definition.Text,
            Style = (Style)FindResource("Body"),
            TextWrapping = TextWrapping.Wrap
        };
        AddControl(label);

        var row = new Grid { Margin = new Thickness(0, 5, 0, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string FolderDisplay(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "未选择文件夹";
            var trimmed = path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            var name = System.IO.Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? path : name;
        }

        var status = new TextBlock
        {
            Text = FolderDisplay(folder),
            Style = (Style)FindResource("Caption"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = string.IsNullOrWhiteSpace(folder) ? null : folder
        };
        Grid.SetColumn(status, 0);

        var pickBtn = new Button
        {
            Content = "选择文件夹",
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetColumn(pickBtn, 1);

        var clearBtn = new Button
        {
            Content = "清除",
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(6, 0, 0, 0),
            IsEnabled = !string.IsNullOrWhiteSpace(folder)
        };
        Grid.SetColumn(clearBtn, 2);

        pickBtn.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = definition.Text
            };
            if (dialog.ShowDialog(this) != true) return;
            var picked = dialog.FolderName;
            if (string.IsNullOrWhiteSpace(picked)) return;
            status.Text = FolderDisplay(picked);
            status.ToolTip = picked;
            clearBtn.IsEnabled = true;
            QueueSave(definition.Key, JsonSerializer.Serialize(picked));
        };

        clearBtn.Click += (_, _) =>
        {
            status.Text = "未选择文件夹";
            status.ToolTip = null;
            clearBtn.IsEnabled = false;
            QueueSave(definition.Key, JsonSerializer.Serialize(string.Empty));
        };

        row.Children.Add(status);
        row.Children.Add(pickBtn);
        row.Children.Add(clearBtn);
        AddControl(row);
    }

    private JsonNode? ReadValue(string key) =>
        _effective.TryGetPropertyValue(key, out var node) && node is JsonObject definition
            ? definition["value"]?.DeepClone()
            : null;

    private static double ReadDouble(JsonNode? node, double fallback)
    {
        if (node is not JsonValue value) return fallback;
        if (value.TryGetValue<double>(out var number)) return number;
        return double.TryParse(ScalarString(node), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    private static string ScalarString(JsonNode? node)
    {
        if (node is not JsonValue value) return string.Empty;
        if (value.TryGetValue<string>(out var text)) return text;
        if (value.TryGetValue<bool>(out var flag)) return flag ? "true" : "false";
        if (value.TryGetValue<double>(out var number))
            return number.ToString(CultureInfo.InvariantCulture);
        return value.ToJsonString();
    }

    private void QueueSave(string key, string rawJson)
    {
        _pending[key] = rawJson;
        if (_effective[key] is JsonObject definition)
        {
            try { definition["value"] = JsonNode.Parse(rawJson); }
            catch (JsonException) { }
        }
        UpdateConditions();
        _applyTimer.Stop();
        _applyTimer.Start();
    }

    private void FlushPending()
    {
        _applyTimer.Stop();
        if (_pending.Count == 0) return;

        var entries = _pending.ToArray();
        _pending.Clear();
        foreach (var (key, rawJson) in entries)
            _runtime.SaveWallpaperProperty(_resourcePath, key, rawJson);
    }

    private void ResetClicked(object sender, RoutedEventArgs e)
    {
        _applyTimer.Stop();
        _pending.Clear();
        _runtime.ResetWallpaperProperties(_resourcePath);
        Rebuild();
    }

    private void DoneClicked(object sender, RoutedEventArgs e)
    {
        FlushPending();
        DialogResult = true;
        Close();
    }

    private void CloseClicked(object sender, RoutedEventArgs e)
    {
        FlushPending();
        Close();
    }
}