using System.IO;
using System.Text.Json;
using SystemAutorun.Cli;
using SystemAutorun.Core.Models;

namespace SystemAutorun.IntegrationTests;

public sealed class StartupAgentCommandTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BootRemovalRequiresConfirmationAndReportsWhetherAnythingChanged(bool removed)
    {
        var calls = 0;
        var cli = new CliApplication(_ => throw new InvalidOperationException(), uninstallBoot: () => { calls++; return removed; });
        using var result = new StringWriter();
        Assert.Equal(4, await cli.RunAsync(["startup", "boot", "uninstall"], TextReader.Null, TextWriter.Null, TextWriter.Null));
        Assert.Equal(2, await cli.RunAsync(["startup", "boot", "uninstall", "--root", "x", "--yes"], TextReader.Null, TextWriter.Null, TextWriter.Null));
        Assert.Equal(0, calls);
        Assert.Equal(0, await cli.RunAsync(["startup", "boot", "uninstall", "--yes", "--json"], TextReader.Null, result, TextWriter.Null));
        using var json = JsonDocument.Parse(result.ToString());
        Assert.Equal(removed, json.RootElement.GetProperty("data").GetProperty("removed").GetBoolean());
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ManagedInventoryIncludesBothActiveAndDisabledTrackedEntries()
    {
        var query = CliArguments.Parse(["startup", "list", "--state", "managed"]).StartupQuery();
        var entry = new StartupEntry("id", "Startup", "example", null, null, null, null, "origin", null, false, null, null, false, false, "task");
        Assert.True(query.Matches(entry));
        Assert.True(query.Matches(entry with { IsDisabled = true }));
        Assert.False(query.Matches(entry with { ManagedTask = null }));
    }

    [Theory]
    [InlineData("""{"target":"C:/example/missing.exe"}""", 0)]
    [InlineData("""{"target":"relative.exe"}""", 2)]
    [InlineData("""{"target":"C:/a.exe","target":"C:/b.exe"}""", 2)]
    public async Task OfflinePreviewChecksInputWithoutContactingAgent(string proposed, int expected)
    {
        var cli = new CliApplication(_ => throw new InvalidOperationException());
        using var input = new StringReader(proposed);
        using var output = new StringWriter();
        Assert.Equal(expected, await cli.RunAsync(["startup", "rebuild-preview", "--file", "-", "--json"], input, output, TextWriter.Null));
        if (expected == 0)
        {
            using var json = JsonDocument.Parse(output.ToString());
            Assert.Equal("not_checked", json.RootElement.GetProperty("data").GetProperty("targetAvailability").GetString());
        }
    }
}
