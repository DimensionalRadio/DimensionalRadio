using System.Collections;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace DimensionalRadio.Plugins.RemoteControl;

internal static class RemoteNetworkDiagnostics
{
    internal sealed record LanCandidate(string Ip, string InterfaceName, bool HasGateway, bool IsVirtual);

    private static readonly string[] VirtualKeywords =
    [
        "virtual", "vmware", "hyper-v", "wsl", "vethernet", "docker",
        "tap", "tun", "tailscale", "zerotier", "clash", "bluetooth", "loopback"
    ];

    public static IReadOnlyList<LanCandidate> ListLanAddresses()
    {
        var list = new List<LanCandidate>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var props = ni.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(g.Address));
                var isVirtual = IsVirtualAdapter(ni.Name, ni.Description);

                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = addr.Address.ToString();
                    if (!IsPrivateIpv4(ip)) continue;

                    list.Add(new LanCandidate(ip, ni.Name, hasGateway, isVirtual));
                }
            }
        }
        catch { }

        return list
            .OrderBy(c => c.IsVirtual ? 1 : 0)
            .ThenByDescending(c => c.HasGateway)
            .ToArray();
    }

    public static string PickBestLanIpv4()
    {
        var candidates = ListLanAddresses();
        if (candidates.Count > 0) return candidates[0].Ip;

        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var addr in host.AddressList)
            {
                if (addr.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr))
                    return addr.ToString();
            }
        }
        catch { }

        return "127.0.0.1";
    }

    public static async Task<string> RunAsync(int port, bool serverRunning, string? lastError = null)
    {
        var sb = new StringBuilder();

        // 1. 服务与本机回环实测
        if (!serverRunning)
        {
            sb.AppendLine(!string.IsNullOrWhiteSpace(lastError)
                ? $"[异常] 端口 {port} 启动失败：{lastError}"
                : $"[异常] 端口 {port} 当前未在监听。");
        }
        else
        {
            var ok = await ProbeLoopbackAsync(port).ConfigureAwait(false);
            sb.AppendLine(ok
                ? $"[正常] 端口 {port} 本机监听正常（HTTP 200）。"
                : $"[异常] 端口 {port} 未响应，可能被其他程序占用或尚未启动完成。");
        }

        // 2. 局域网网卡与多 IP 检测
        var candidates = ListLanAddresses();
        var physical = candidates.Where(c => !c.IsVirtual).ToArray();
        if (physical.Length == 0 && candidates.Count == 0)
        {
            sb.AppendLine("[异常] 未检测到有效局域网 IPv4（仅本机 127.0.0.1，手机无法访问）。");
        }
        else if (physical.Length == 0)
        {
            sb.AppendLine($"[警告] 仅检测到虚拟网卡 IP（{candidates[0].Ip} · {candidates[0].InterfaceName}），请确认手机是否处于同一网段。");
        }
        else
        {
            var primary = physical[0];
            sb.AppendLine($"[正常] 局域网首选 IP：{primary.Ip}（{primary.InterfaceName}）。");
            if (physical.Length > 1)
            {
                var others = string.Join("、", physical.Skip(1).Select(c => $"{c.Ip}({c.InterfaceName})"));
                sb.AppendLine($"[提示] 存在多张物理网卡（{others}），手机需连到与首选 IP 同一网段的 Wi-Fi，若路由器开启“AP 隔离”也会导致设备互不可见。");
            }
        }

        // 3. Windows 防火墙与入站放行检测（只读 COM 接口，不依赖 netsh 本地化文本）
        var fwReport = await Task.Run(() => CheckFirewall(port)).ConfigureAwait(false);
        sb.Append(fwReport);

        return sb.ToString().TrimEnd();
    }

    private static async Task<bool> ProbeLoopbackAsync(int port)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var resp = await client.GetAsync($"http://127.0.0.1:{port}/manifest.json").ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static string CheckFirewall(int port)
    {
        object? comObj = null;
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type is null)
                return "[提示] 无法加载 Windows 防火墙接口，若无法连接请确认已放行 DimensionalRadio.exe。";

            comObj = Activator.CreateInstance(type);
            if (comObj is null)
                return "[提示] 无法初始化 Windows 防火墙接口。";

            var currentMask = Convert.ToInt32(GetProp(type, comObj, "CurrentProfileTypes") ?? 0);

            var activeProfiles = new List<(int Bit, string Name)>();
            if ((currentMask & 1) != 0) activeProfiles.Add((1, "域网络"));
            if ((currentMask & 2) != 0) activeProfiles.Add((2, "专用网络"));
            if ((currentMask & 4) != 0) activeProfiles.Add((4, "公用网络"));
            if (activeProfiles.Count == 0) activeProfiles.Add((4, "公用网络"));

            var enabledNames = new List<string>();
            var blockInbound = false;
            var activeMask = 0;

            foreach (var (bit, name) in activeProfiles)
            {
                activeMask |= bit;
                if (Convert.ToBoolean(GetProp(type, comObj, "FirewallEnabled", bit) ?? false))
                {
                    enabledNames.Add(name);
                    if (Convert.ToInt32(GetProp(type, comObj, "DefaultInboundAction", bit) ?? 0) == 0)
                        blockInbound = true;
                }
            }

            if (enabledNames.Count == 0)
            {
                var profileNames = string.Join(" / ", activeProfiles.Select(p => p.Name));
                return $"[正常] 当前网络（{profileNames}）防火墙已关闭，不会拦截局域网访问。";
            }

            var portStr = port.ToString();
            var hasAppRule = false;
            var hasPortRule = false;

            if (GetProp(type, comObj, "Rules") is IEnumerable rules)
            {
                foreach (var rule in rules)
                {
                    if (rule is null) continue;
                    try
                    {
                        var rt = rule.GetType();
                        if (!Convert.ToBoolean(GetProp(rt, rule, "Enabled") ?? false)) continue;
                        if (Convert.ToInt32(GetProp(rt, rule, "Direction") ?? 0) != 1 ||
                            Convert.ToInt32(GetProp(rt, rule, "Action") ?? 0) != 1) continue;

                        var ruleProfiles = Convert.ToInt32(GetProp(rt, rule, "Profiles") ?? 0);
                        if (ruleProfiles != 0x7FFFFFFF && (ruleProfiles & activeMask) == 0) continue;

                        var app = GetProp(rt, rule, "ApplicationName") as string;
                        var name = GetProp(rt, rule, "Name") as string;
                        if ((!string.IsNullOrEmpty(app) && app.Contains("DimensionalRadio", StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrEmpty(name) && name.Contains("DimensionalRadio", StringComparison.OrdinalIgnoreCase)))
                        {
                            hasAppRule = true;
                            break;
                        }

                        var localPorts = GetProp(rt, rule, "LocalPorts") as string;
                        if (!string.IsNullOrEmpty(localPorts) &&
                            (localPorts == "*" || localPorts.Split(',').Any(p => p.Trim() == portStr)))
                        {
                            hasPortRule = true;
                        }
                    }
                    catch { }
                }
            }

            var activeLabel = string.Join(" / ", enabledNames);
            if (hasAppRule || hasPortRule)
                return $"[正常] {activeLabel}防火墙已开启，且检测到入站放行规则（{(hasAppRule ? "DimensionalRadio" : $"端口 {port}")}）。";

            return blockInbound
                ? $"[警告] {activeLabel}防火墙已开启且默认阻止入站，未检测到 DimensionalRadio 或端口 {port} 的放行规则，手机可能无法连入。"
                : $"[提示] {activeLabel}防火墙已开启（未检测到端口 {port} 专属规则），若无法连接请放行 DimensionalRadio.exe。";
        }
        catch (Exception ex)
        {
            return $"[提示] 未能读取 Windows 防火墙状态（{ex.Message}），若手机连不上请确认已放行 DimensionalRadio 入站。";
        }
        finally
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
                Marshal.ReleaseComObject(comObj);
        }
    }

    private static object? GetProp(Type comType, object target, string name, params object[] args) =>
        comType.InvokeMember(name, BindingFlags.GetProperty, null, target, args.Length == 0 ? null : args);

    private static bool IsVirtualAdapter(string name, string description)
    {
        var combined = $"{name} {description}";
        foreach (var kw in VirtualKeywords)
            if (combined.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool IsPrivateIpv4(string ip)
    {
        if (ip.StartsWith("192.168.", StringComparison.Ordinal) || ip.StartsWith("10.", StringComparison.Ordinal))
            return true;

        if (ip.StartsWith("172.", StringComparison.Ordinal))
        {
            var secondDot = ip.IndexOf('.', 4);
            if (secondDot > 4 && int.TryParse(ip.AsSpan(4, secondDot - 4), out var second))
                return second is >= 16 and <= 31;
        }
        return false;
    }
}
