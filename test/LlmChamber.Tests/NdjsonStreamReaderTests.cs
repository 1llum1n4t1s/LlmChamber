using System.Text;
using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

public sealed class NdjsonStreamReaderTests
{
    [Fact]
    public async Task ReadLinesAsync_SkipsEmptyAndWhitespaceLines()
    {
        using var reader = new StreamReader(
            new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}\n\n   \n{\"b\":2}\n\n")), Encoding.UTF8);
        var lines = new List<string>();

        await foreach (string line in NdjsonStreamReader.ReadLinesAsync(reader, TestContext.Current.CancellationToken))
        {
            lines.Add(line);
        }

        Assert.Equal(["{\"a\":1}", "{\"b\":2}"], lines);
    }
}
