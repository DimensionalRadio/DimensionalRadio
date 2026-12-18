using DimensionalRadio.Core.Plugins;

namespace DimensionalRadio.Core.Tests;

/// <summary>插件最低安全版本策略的解析与判定。</summary>
public class PluginSecurityPolicyTests
{
    [Fact]
    public void 低于最低版本的插件会被判定为必须更新()
    {
        var policy = PluginSecurityPolicy.Parse("""
            {
              "plugins": [
                { "id": "lyrics", "minVersion": "1.4.4", "reason": "修复歌词接口的输入校验问题" }
              ]
            }
            """);

        Assert.True(policy.IsBlocked("lyrics", "1.4.3"));
        Assert.True(policy.IsBlocked("LYRICS", "1.4.3"));
        Assert.False(policy.IsBlocked("lyrics", "1.4.4"));
        Assert.False(policy.IsBlocked("lyrics", "1.5.0"));
        Assert.False(policy.IsBlocked("bilibili", "1.0.0"));
    }

    [Fact]
    public void 读不到本地版本时按需要更新处理()
    {
        var policy = PluginSecurityPolicy.Parse("""
            { "plugins": [ { "id": "lyrics", "minVersion": "1.4.4", "reason": "安全修复" } ] }
            """);

        Assert.True(policy.IsBlocked("lyrics", null));
        Assert.True(policy.IsBlocked("lyrics", ""));
    }

    [Fact]
    public void 无法解析的最低版本不会误伤插件()
    {
        var policy = PluginSecurityPolicy.Parse("""
            { "plugins": [ { "id": "lyrics", "minVersion": "最新版", "reason": "笔误" } ] }
            """);

        Assert.Empty(policy.Rules);
        Assert.False(policy.IsBlocked("lyrics", "0.0.1"));
    }
}
