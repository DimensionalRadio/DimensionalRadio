using System.Diagnostics;
using System.Windows;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 跨卡输出提示：渲染卡和显示器输出卡不是同一块时，DWM 每帧都要跨卡复制画面。
/// 只提示一次，用户关掉后按拓扑签名记下来，不再重复打扰。
/// </summary>
public partial class GpuAdapterWindow : Window
{
    private GpuAdapterWindow(GpuTopology topology)
    {
        InitializeComponent();

        var render = topology.RenderAdapter?.Name ?? "未知显卡";
        var targets = topology.ActiveTargets;
        var outputs = DescribeOutputs(targets);

        if (topology.HasDivergentDisplayGpus)
        {
            MessageText.Text =
                $"当前由 {render} 渲染，但{outputs}。" +
                "Windows 只能给整个进程选一张渲染卡，至少有一路要跨卡复制，壁纸和演出可能掉帧。";
            AdviceText.Text =
                "把壁纸和演出改到同一张显卡驱动的显示器，或把这些显示器接到同一张显卡；只改「图形设置」无法同时兼顾。";
        }
        else
        {
            var display = targets
                .Select(target => target.DisplayAdapter?.Name)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "未知显卡";

            var isOptimus = topology.Platform == GpuPlatformKind.Laptop && topology.IsStandardOptimusPath;
            MessageText.Text = isOptimus
                ? $"当前由 {render} 渲染，但{outputs}。" +
                  "这是 Optimus 的常见通路，Windows 需要把每一帧从独显复制到核显，壁纸和演出可能掉帧。"
                : $"当前由 {render} 渲染，但{outputs}。" +
                  "Windows 需要把每一帧从一张显卡复制到另一张，壁纸和演出可能掉帧。";

            if (isOptimus)
            {
                // 手动 MUX 的机器可以冷启动切独显直连；动态 MUX 不用重启；没有 MUX 的机器只能在图形设置里改用核显。
                AdviceText.Text =
                    $"如果这台机器有 MUX / 独显直连开关，切到独显直连（手动 MUX 需要重启）；没有的话，在「图形设置」里把「次元电台」指定为 {display} 可以去掉复制。";
            }
            else if (topology.Platform == GpuPlatformKind.Laptop)
            {
                AdviceText.Text = $"在「图形设置」里把「次元电台」指定为 {display}。";
            }
            else
            {
                AdviceText.Text = targets.Count > 1
                    ? $"把这几块显示器接到 {render} 的输出口；或在「图形设置」里把「次元电台」指定为 {display}。"
                    : $"把显示器接到 {render} 的输出口；或在「图形设置」里把「次元电台」指定为 {display}。";
            }
        }
    }

    /// <summary>按输出卡分组，例如「主显示器」和「显示器 2」由 NVIDIA GeForce RTX 4070 输出。</summary>
    private static string DescribeOutputs(IReadOnlyList<GpuRenderTarget> targets) =>
        string.Join("、", targets
            .GroupBy(target => target.DisplayAdapter?.PhysicalKey ?? string.Empty)
            .Select(group =>
            {
                var labels = string.Join("和", group.Select(target => $"「{target.Monitor.Label}」"));
                var display = group.First().DisplayAdapter?.Name ?? "未知显卡";
                return $"{labels}由 {display} 输出";
            }));

    public static void ShowNotice(Window? owner, GpuTopology topology)
    {
        var window = new GpuAdapterWindow(topology);

        if (owner is { IsVisible: true, WindowState: not WindowState.Minimized })
            window.Owner = owner;
        else
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        window.ShowDialog();
    }

    private void OpenSettingsClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:display-advancedgraphics") { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            RadioLog.Warn("打开 Windows 图形设置失败", exception);
        }

        Close();
    }

    private void DismissClicked(object sender, RoutedEventArgs e) => Close();
}
