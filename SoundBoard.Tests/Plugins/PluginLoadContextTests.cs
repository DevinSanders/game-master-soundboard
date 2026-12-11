using System.Reflection;
using SoundBoard.Core.Plugins;
using SoundBoard.PluginApi;

namespace SoundBoard.Tests.Plugins;

/// <summary>
/// Regression tests for <see cref="PluginLoadContext"/> host-contract binding.
/// </summary>
public class PluginLoadContextTests
{
    [Fact]
    public void LoadFromAssemblyName_HigherVersionHostContract_BindsToHostLoadedAssembly()
    {
        var context = new PluginLoadContext(typeof(PluginLoadContextTests).Assembly.Location);
        try
        {
            var loaded = context.LoadFromAssemblyName(new AssemblyName("SoundBoard.PluginApi, Version=99.0.0.0"));
            loaded.Should().BeSameAs(typeof(IPlugin).Assembly);
        }
        finally
        {
            context.Unload();
        }
    }
}
