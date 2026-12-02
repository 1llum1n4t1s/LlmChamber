using Xunit;

namespace LlmChamber.Tests;

public sealed class LlmChamberFactoryTests
{
    [Fact]
    public void Create_InvokesTheConfigureCallback()
    {
        bool invoked = false;

        using ILocalLlm llm = LlmChamberFactory.Create(_ => invoked = true);

        Assert.True(invoked);
    }
}
