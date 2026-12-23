using System.Reflection;
using DimensionalRadio.Core.Plugins;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.Plugins.Tests;

/// <summary>加载器闸门靠读插件 DLL 引用的契约版本来判断，名字常量对不上真实插件就会静默放行。</summary>
public class PluginContractReferenceTests
{
    [Fact]
    public void 真实插件引用的契约程序集能被认出来()
    {
        var plugin = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "DimensionalRadio.Plugins.Bilibili.dll"));

        var required = plugin.GetReferencedAssemblies()
            .FirstOrDefault(item => string.Equals(item.Name, PluginLoader.ContractAssemblyName, StringComparison.OrdinalIgnoreCase))
            ?.Version;

        Assert.NotNull(required);
        Assert.Null(PluginLoader.DescribeSdkMismatch(required, typeof(IRadioPlugin).Assembly.GetName().Version!));
    }
}
