using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.Core.Plugins;

/// <summary>本地有、但拒绝加载的文件。要显示给用户看，不能悄悄跳过。</summary>
public sealed record RejectedPlugin(string FileName, string Reason);

/// <summary>加载结果：成功加载的插件，和被拒绝的文件。</summary>
public sealed record PluginLoadResult(IReadOnlyList<IRadioPlugin> Loaded, IReadOnlyList<RejectedPlugin> Rejected);

/// <summary>
/// 从目录里加载插件 DLL。
///
/// 两条规矩：
/// 1. **只加载登记过的文件**。本地 plugins 目录里放一个来路不明的 DLL 不会被执行 ——
///    文件名和 SHA-256 都要能和仓库清单对上，否则直接跳过。
/// 2. **插件坏了不能连累主程序**。加载失败、构造函数抛异常、契约版本对不上，都只记一条日志。
///
/// 契约程序集不从这里加载 —— 它由主程序自己带，插件包里不复制副本，避免一个类型两套定义。
/// </summary>
public static class PluginLoader
{
    public const string ContractAssemblyName = "DimensionalRadio.Plugin.Abstractions";

    /// <summary>宿主当前的契约版本：Abstractions.dll 自己程序集上打的声明。</summary>
    private static readonly int CurrentContract =
        typeof(IRadioPlugin).Assembly.GetCustomAttribute<PluginContractAttribute>()!.Version;

    /// <summary>宿主当前的 SDK 程序集版本。插件引用的契约程序集版本比它新，就说明用了宿主没有的 API。</summary>
    private static readonly Version CurrentSdkVersion =
        typeof(IRadioPlugin).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);

    /// <summary>已经挂过依赖解析的目录，避免反复订阅。</summary>
    private static readonly HashSet<string> Probed = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (IReadOnlyDictionary<string, IReadOnlySet<string>> Trusted, bool SkipVerification)> ProbePolicies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 插件跑在可回收的加载上下文里，这样卸载/更新前能先把它整个卸掉、放开文件句柄。
    /// 默认上下文加载了就卸不掉，删 DLL 会报 Access denied。
    /// </summary>
    private static AssemblyLoadContext? _context;

    private static AssemblyLoadContext Context =>
        _context ??= new AssemblyLoadContext("radio-plugins", isCollectible: true);

    /// <param name="directory">本地插件目录。</param>
    /// <param name="trusted">仓库登记过的「文件名 → SHA-256」。没在里面的文件一律不加载。</param>
    /// <summary>
    /// 卸掉整个插件上下文，放开所有插件文件的手柄。
    /// 卸载或覆盖插件之前必须先调这个，不然系统还锁着 DLL。
    /// </summary>
    public static void Unload()
    {
        if (_context is null) return;

        _context.Unload();
        _context = null;
        Probed.Clear();
        ProbePolicies.Clear();

        // 可回收上下文要等 GC 才真正释放文件句柄，收两轮把存活对象和终结队列都排干净。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <param name="exclude">待删清单里的路径，直接跳过。</param>
    /// <param name="skipVerification">开发者模式：true 时不对 SHA-256、不查登记，目录里的 DLL 都尝试加载。</param>
    public static PluginLoadResult LoadAll(string directory, IReadOnlyDictionary<string, IReadOnlySet<string>> trusted,
        IReadOnlySet<string>? exclude = null, bool skipVerification = false)
    {
        if (!Directory.Exists(directory)) return new PluginLoadResult([], []);

        directory = Path.GetFullPath(directory);
        EnsureDependencyProbe(directory, trusted, skipVerification);

        var plugins = new List<IRadioPlugin>();
        var seenPluginIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rejected = new List<RejectedPlugin>();
        var files = Directory.EnumerateFiles(directory, "*.dll").ToList();

        // 第一遍：处理登记过的插件，同时把它们 deps.json 里声明的依赖收集起来。
        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            var name = Path.GetFileNameWithoutExtension(file);

            if (string.Equals(name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase)) continue;
            if (exclude is not null && exclude.Contains(Path.GetFullPath(file))) continue;

            // 严格模式下没登记的直接拒；开发者模式放行，加载结果自担。
            if (!skipVerification && !trusted.ContainsKey(fileName)) continue;

            if (!skipVerification)
            {
                var expectedSet = trusted[fileName];
                using var hashStream = File.OpenRead(file);
                var actual = Convert.ToHexString(SHA256.HashData(hashStream)).ToLowerInvariant();

                if (!expectedSet.Contains(actual))
                {
                    // 用户看得懂的说法：文件对不上就是下错了或者被换过，重下就行。
                    rejected.Add(new RejectedPlugin(fileName, "核验错误，请重新下载"));
                    RadioLog.Warn($"插件 {fileName} 的 SHA-256 和仓库登记的对不上（实际 {actual}），拒绝加载");
                    continue;
                }
            }
            else
            {
                RadioLog.Warn($"开发者模式：{fileName} 跳过来源校验直接加载");
            }

            try
            {
                // 用字节流加载而不是按路径：旧上下文还钉着时，按路径加载可能解析回
                // 旧映像（实测同进程 Reload 装完新文件仍报旧版本）；流加载永远读当前盘上字节。
                using var stream = File.OpenRead(Path.GetFullPath(file));
                var assembly = Context.LoadFromStream(stream);
                RadioLog.Info($"[插件加载] {fileName} → 程序集 v{assembly.GetName().Version}");
                var pluginTypes = assembly.GetTypes()
                    .Where(type => !type.IsAbstract && !type.IsInterface && typeof(IRadioPlugin).IsAssignableFrom(type))
                    .ToArray();

                // 没有插件实现的 DLL 是插件带进来的依赖：加载进上下文备用就行，不参与契约核验。
                if (pluginTypes.Length == 0) continue;

                // 插件本体：契约版本读程序集声明，实例化之前就比对。对不上的 DLL 连构造函数都不碰 ——
                // 老插件在构造时用旧签名会炸出一堆 Method not found，用户看不懂也没意义。
                var declared = assembly.GetCustomAttribute<PluginContractAttribute>()?.Version;
                if (declared != CurrentContract)
                {
                    var reason = declared is null
                        ? $"缺少契约声明（契约 v{CurrentContract}），请用配套 SDK 重新构建"
                        : $"契约版本 v{declared} 与当前 v{CurrentContract} 不一致，禁止载入";
                    rejected.Add(new RejectedPlugin(fileName, reason));
                    RadioLog.Warn($"插件 {fileName} {reason}");
                    continue;
                }

                // 契约版本只管接口代数，管不了 SDK 有没有新 API：插件用了宿主这版还没有的类型时
                // 契约版本照样对得上，但要等首次调用才炸。引用的契约程序集版本比宿主新就在这里拦掉。
                var requiredSdk = assembly.GetReferencedAssemblies()
                    .FirstOrDefault(item => string.Equals(item.Name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase))
                    ?.Version;

                var sdkMismatch = DescribeSdkMismatch(requiredSdk, CurrentSdkVersion);
                if (sdkMismatch is not null)
                {
                    rejected.Add(new RejectedPlugin(fileName, sdkMismatch));
                    RadioLog.Warn($"插件 {fileName} {sdkMismatch}");
                    continue;
                }

                foreach (var type in pluginTypes)
                {
                    if (Activator.CreateInstance(type) is not IRadioPlugin plugin) continue;

                    // 插件 id 是设置、数据目录和停用名单的键：空 id 或撞 id 不能一起放进去，
                    // 不然两个插件会互相踩数据，出问题也分不清是谁。
                    if (string.IsNullOrWhiteSpace(plugin.Id) ||
                        plugin.Id is "." or ".." ||
                        plugin.Id != plugin.Id.Trim() ||
                        plugin.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    {
                        rejected.Add(new RejectedPlugin(fileName, $"插件 id“{plugin.Id}”不合法"));
                        RadioLog.Warn($"插件 {fileName} 的 id“{plugin.Id}”不合法，禁止载入");
                        continue;
                    }

                    if (!seenPluginIds.Add(plugin.Id))
                    {
                        rejected.Add(new RejectedPlugin(fileName, $"插件 id“{plugin.Id}”和已加载的插件重复"));
                        RadioLog.Warn($"插件 {fileName} 的 id“{plugin.Id}”重复，禁止载入");
                        continue;
                    }

                    plugins.Add(plugin);
                    RadioLog.Info($"已加载插件：{plugin.Name} v{plugin.Version}（{plugin.Id}，程序集 v{assembly.GetName().Version}）");
                }
            }
            catch (Exception exception)
            {
                rejected.Add(new RejectedPlugin(fileName, $"加载失败，禁止载入：{Describe(exception)}"));
                RadioLog.Warn($"插件加载失败：{file}", exception);
            }
        }

        if (skipVerification) return new PluginLoadResult(plugins, rejected);

        // 剩下的 DLL 一个都放行：插件本体、插件依赖，都要在仓库登记过。
        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            var name = Path.GetFileNameWithoutExtension(file);

            if (string.Equals(name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase)) continue;
            if (exclude is not null && exclude.Contains(Path.GetFullPath(file))) continue;
            if (trusted.ContainsKey(fileName)) continue;

            rejected.Add(new RejectedPlugin(fileName, "未在仓库登记，禁止载入"));
            RadioLog.Warn($"本地文件 {fileName} 未在仓库登记，禁止载入");
        }

        return new PluginLoadResult(plugins, rejected);
    }

    /// <summary>
    /// 插件编译时引用的 SDK 版本比宿主新，就说明它用了宿主这版还没有的 API。
    ///
    /// 契约版本只管接口代数：插件用了 1.5.0 才有的类型时契约版本照样对得上，
    /// 但要等首次调用才炸出一堆用户看不懂的异常。返回给用户看的一句话，能跑就返回 null。
    /// 插件要的比宿主旧不算问题 —— 契约程序集统一复用宿主那份。
    /// </summary>
    /// <param name="requiredSdk">插件引用的契约程序集版本，没有引用就是 null。</param>
    /// <param name="hostSdk">宿主当前的 SDK 程序集版本。</param>
    public static string? DescribeSdkMismatch(Version? requiredSdk, Version hostSdk) =>
        requiredSdk is null || requiredSdk <= hostSdk
            ? null
            : $"插件需要 SDK v{Show(requiredSdk)}，当前主程序只有 v{Show(hostSdk)}，请先升级主程序";

    /// <summary>版本号给人看时去掉多余的 .0 尾段，1.5.0.0 显示成 1.5.0。</summary>
    private static string Show(Version version) =>
        version.Revision is 0 or -1 ? version.ToString(3) : version.ToString();

    /// <summary>
    /// 挑一句能给用户看的报错。反射调用的异常外面套着壳（Message 是
    /// "target of an invocation" 这种没人看得懂的），真实原因要往里挖。
    /// </summary>
    private static string Describe(Exception exception) => exception switch
    {
        ReflectionTypeLoadException load => load.LoaderExceptions
            ?.FirstOrDefault(item => item is not null)?.Message ?? load.Message,
        TargetInvocationException { InnerException: not null } invoke => Describe(invoke.InnerException!),
        _ => exception.Message
    };

    /// <summary>
    /// 插件目录里的依赖（不是插件本体的 DLL）按需解析。
    /// 依赖的 SHA-256 照样在 LoadAll 里按 trust 表核验 —— 这里说的"不校验"是指不核契约：
    /// 第三方库身上没有插件契约声明，加载进上下文供解析用就行。
    /// </summary>
    private static void EnsureDependencyProbe(string directory, IReadOnlyDictionary<string, IReadOnlySet<string>> trusted, bool skipVerification)
    {
        ProbePolicies[directory] = (trusted, skipVerification);
        if (!Probed.Add(directory)) return;

        Context.Resolving += (context, name) =>
        {
            // 契约程序集统一复用主程序默认上下文里那份，兼容同契约下的 SDK 次版本差异。
            if (string.Equals(name.Name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase))
                return typeof(IRadioPlugin).Assembly;

            if (string.IsNullOrWhiteSpace(name.Name)) return null;

            var depFileName = name.Name + ".dll";
            var candidate = Path.GetFullPath(Path.Combine(directory, depFileName));
            if (!AppPaths.IsInside(directory, candidate) || !File.Exists(candidate)) return null;

            if (!ProbePolicies.TryGetValue(directory, out var policy)) return null;
            if (!policy.SkipVerification)
            {
                if (!policy.Trusted.TryGetValue(depFileName, out var expectedSet))
                {
                    RadioLog.Warn($"[插件依赖] {depFileName} 未在信任清单登记，拒绝加载");
                    return null;
                }

                using var hashStream = File.OpenRead(candidate);
                var actual = Convert.ToHexString(SHA256.HashData(hashStream)).ToLowerInvariant();
                if (!expectedSet.Contains(actual))
                {
                    RadioLog.Warn($"[插件依赖] {depFileName} 的 SHA-256 和仓库登记的对不上（实际 {actual}），拒绝加载");
                    return null;
                }
            }

            using var stream = File.OpenRead(candidate);
            return context.LoadFromStream(stream);
        };
    }
}
