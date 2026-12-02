using LlmChamber.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LlmChamber.Tests;

public class DependencyInjectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddLlmChamber_ResolvesLocalLlmAndRuntimeManager_WithConfiguredOptions(bool configure)
    {
        var services = new ServiceCollection();
        if (configure)
            services.AddLlmChamber(opts => opts.DefaultModel = "configured-model");
        else
            services.AddLlmChamber(null);

        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.IsType<LocalLlm>(provider.GetRequiredService<ILocalLlm>());
        Assert.IsType<RuntimeManager>(provider.GetRequiredService<IRuntimeManager>());
        Assert.Same(provider.GetRequiredService<ILocalLlm>(), provider.GetRequiredService<ILocalLlm>());
        string expectedModel = configure ? "configured-model" : new LlmChamberOptions().DefaultModel;
        Assert.Equal(expectedModel, provider.GetRequiredService<IOptions<LlmChamberOptions>>().Value.DefaultModel);
    }
}
