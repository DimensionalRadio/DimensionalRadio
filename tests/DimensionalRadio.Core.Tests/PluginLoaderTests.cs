using System.Reflection;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.Core.Tests;

/// <summary>
/// 插件引用的 SDK 版本比宿主新就得拦下：契约版本照样对得上，但要等用户播到那首歌才炸，
/// 那时候的报错没人看得懂。放行的前提是插件要的版本不高于宿主。
/// </summary>
public class PluginLoaderTests
{
    private static readonly Version Host = new(1, 5, 0, 0);

    [Fact]
    public void 没引用契约程序集时放行()
    {
        Assert.Null(PluginLoader.DescribeSdkMismatch(null, Host));
    }

    [Fact]
    public void 插件要的版本比宿主旧时放行()
    {
        Assert.Null(PluginLoader.DescribeSdkMismatch(new Version(1, 4, 1, 0), Host));
    }

    [Fact]
    public void 插件要的版本和宿主一样时放行()
    {
        Assert.Null(PluginLoader.DescribeSdkMismatch(new Version(1, 5, 0, 0), Host));
    }

    [Fact]
    public void 插件要的次版本更新时拦下并报出两边版本()
    {
        var reason = PluginLoader.DescribeSdkMismatch(new Version(1, 6, 0, 0), Host);

        Assert.NotNull(reason);
        Assert.Contains("1.6.0", reason);
        Assert.Contains("1.5.0", reason);
    }

    [Fact]
    public void 插件要的主版本更新时拦下()
    {
        Assert.NotNull(PluginLoader.DescribeSdkMismatch(new Version(2, 0, 0, 0), Host));
    }

    [Fact]
    public void 只有修订号更新也拦下()
    {
        // 保守处理：只要插件要的版本比宿主新就拦，宁可让用户升级主程序，也不放到运行时炸。
        Assert.NotNull(PluginLoader.DescribeSdkMismatch(new Version(1, 5, 0, 1), Host));
    }

    [Fact]
    public void 报错里的版本号去掉多余的零尾段()
    {
        var reason = PluginLoader.DescribeSdkMismatch(new Version(1, 5, 0, 0), new Version(1, 4, 1, 0));

        Assert.NotNull(reason);
        Assert.Contains("v1.5.0，", reason);
        Assert.Contains("v1.4.1", reason);
        Assert.DoesNotContain("1.5.0.0", reason);
    }

    [Fact]
    public void 真实插件引用的契约程序集能被认出来()
    {
        // 名字常量对不上真实引用的话，闸门会一直"找不到"从而静默放行，所以拿真 DLL 验一次。
        var plugin = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "DimensionalRadio.Plugins.Bilibili.dll"));

        var required = plugin.GetReferencedAssemblies()
            .FirstOrDefault(item => string.Equals(item.Name, PluginLoader.ContractAssemblyName, StringComparison.OrdinalIgnoreCase))
            ?.Version;

        Assert.NotNull(required);
        Assert.Null(PluginLoader.DescribeSdkMismatch(required, typeof(IRadioPlugin).Assembly.GetName().Version!));
    }
}
