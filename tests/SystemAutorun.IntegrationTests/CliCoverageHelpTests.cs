using SystemAutorun.Cli;
using Xunit;

namespace SystemAutorun.IntegrationTests;

public sealed class CliCoverageHelpTests
{
    [Fact]
    public void HelpDistinguishesImplementedGuiWiringFromRemainingBusinessGapsAndAcceptance()
    {
        var help = CliApplication.HelpText;
        Assert.DoesNotContain("GUI self migration", help);
        Assert.DoesNotContain("GUI shared log integration", help);
        Assert.Contains("GUI self, shared logs, remote RPC, alerts, auto-restart rules and startup disable/restore/rebuild", help);
        Assert.Contains("Remaining platform boundaries: system log provider adapters", help);
        Assert.Contains("Self registration cannot change Boot", help);
        Assert.Contains("vigil schema --json", help);
    }
}
