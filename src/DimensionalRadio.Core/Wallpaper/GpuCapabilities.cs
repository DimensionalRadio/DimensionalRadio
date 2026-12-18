using System.Globalization;
using Microsoft.Win32;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>
/// 通过 DXGI 枚举本机硬件显卡，并读取 NVIDIA 驱动版本，判断 RTX VSR / RTX HDR 与 Intel VSR 支持情况。
/// 只做轻量硬件与驱动门槛检测；若检测异常则默认放行，避免误伤可用设备。
/// </summary>
public sealed record GpuCapabilities(
    bool SupportsNvidiaVsr,
    bool SupportsNvidiaRtxHdr,
    bool SupportsIntelVsr,
    double? NvidiaDriverVersion,
    IReadOnlyList<string> AdapterNames)
{
    private const double MinDriverForVsr = 530.00;
    private const double MinDriverForRtxHdr = 551.23;

    private static readonly Lazy<GpuCapabilities> Cached = new(DetectCore);

    public static GpuCapabilities Current => Cached.Value;

    private static GpuCapabilities DetectCore()
    {
        var adapters = DxgiInterop.EnumerateAdapters()
            .Where(adapter => adapter.IsPhysicalGpu)
            .ToList();
        if (adapters.Count == 0)
            return new GpuCapabilities(true, true, true, null, []);

        var names = adapters.Select(adapter => adapter.Name).ToList();
        var hasNvidiaRtx = adapters.Any(adapter =>
            adapter.VendorId == GpuVendors.Nvidia &&
            adapter.Name.Contains("RTX", StringComparison.OrdinalIgnoreCase));
        var hasIntel = adapters.Any(adapter => adapter.VendorId == GpuVendors.Intel);

        var nvDriver = hasNvidiaRtx ? TryReadNvidiaDriverVersion() : null;
        var supportsVsr = hasNvidiaRtx && (nvDriver is null || nvDriver.Value >= MinDriverForVsr);
        var supportsHdr = hasNvidiaRtx && (nvDriver is null || nvDriver.Value >= MinDriverForRtxHdr);

        var driverText = nvDriver is double d ? d.ToString("0.00", CultureInfo.InvariantCulture) : "未知";
        RadioLog.Info($"显卡检测：[{string.Join(" / ", names)}]（NV 驱动 {driverText}）→ RTX_VSR={supportsVsr}, RTX_HDR={supportsHdr}, Intel_VSR={hasIntel}");
        return new GpuCapabilities(supportsVsr, supportsHdr, hasIntel, nvDriver, names);
    }

    /// <summary>
    /// 从注册表显示适配器类中读取 NVIDIA WDDM 驱动号（如 32.0.15.6636 → 566.36）。
    /// </summary>
    private static double? TryReadNvidiaDriverVersion()
    {
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (classKey is null) return null;

            double? best = null;
            foreach (var subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsDigit)) continue;
                using var sub = classKey.OpenSubKey(subName);
                if (sub is null) continue;

                var provider = sub.GetValue("ProviderName") as string;
                if (string.IsNullOrWhiteSpace(provider) ||
                    !provider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                    continue;

                var raw = sub.GetValue("DriverVersion") as string;
                var parsed = ParseNvidiaWddmVersion(raw);
                if (parsed is double v && (best is null || v > best.Value))
                    best = v;
            }

            return best;
        }
        catch
        {
            return null;
        }
    }

    private static double? ParseNvidiaWddmVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var parts = raw.Trim().Split('.');
        if (parts.Length < 4) return null;

        // WDDM 编码规则：32.0.15.6636 取后两段拼成 "156636" 的末五位 "56636" → 566.36。
        var tail = (parts[^2] + parts[^1].PadLeft(4, '0'));
        if (tail.Length < 5) return null;
        var last5 = tail[^5..];
        var formatted = $"{last5[..3]}.{last5[3..]}";
        return double.TryParse(formatted, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }
}
