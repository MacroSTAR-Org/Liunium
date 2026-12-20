using Liunium.DmaEA;

namespace Liunium.Governance.Tests;

public sealed class AgentRuntimePolicyReportTests
{
    [Fact]
    public void EmbeddedBaselineMatchesTheShippedPolicyDocument() =>
        Assert.Equal(File.ReadAllText(AgentRuntimePolicyReport.BundledPath), AgentRuntimeBaseline.ReadEmbedded());
}
