using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#10273 (Tyr's condition 2): a confirmed deploy_workload records in its ActionRecord the chart version the
///     operator actually installed. Invariant: the recorded version is the one of THIS deploy - only a Deployed report
///     newer than the confirm counts, an older one is the previous deploy; nothing is guessed when no report comes.
/// </summary>
public class AgentDeployOutcomeRecorderTests
{
    private static readonly DateTimeOffset Confirmed = DateTimeOffset.Parse("2026-12-01T22:00:00Z");

    private static WorkloadDeployReport Deployed(DateTimeOffset at, string? version = "0.1.261201005") =>
        new(2, at, version, "octo-mesh-demo-app", null);

    [Fact]
    public void DeployedAfterTheConfirm_RecordsTheInstalledVersion()
    {
        var outcome = AgentDeployOutcomeRecorder.Judge(Deployed(Confirmed.AddSeconds(11)), Confirmed);

        outcome.Should().NotBeNull();
        outcome!.Value.Version.Should().Be("0.1.261201005");
        outcome.Value.Summary.Should().Be("Executed; installed chart octo-mesh-demo-app 0.1.261201005");
    }

    [Fact]
    public void DeployedBeforeTheConfirm_IsThePreviousDeploy_AndDoesNotCount()
    {
        AgentDeployOutcomeRecorder.Judge(Deployed(Confirmed.AddMinutes(-5), "3.5.89"), Confirmed).Should()
            .BeNull("the report of the previous deploy must never be recorded as this one's");
    }

    [Theory]
    [InlineData(0)] // Undeployed
    [InlineData(1)] // Pending
    public void NotYetDeployed_WaitsFurther(int state)
    {
        AgentDeployOutcomeRecorder.Judge(new WorkloadDeployReport(state, null, null, "octo-mesh-demo-app", null),
            Confirmed).Should().BeNull();
    }

    [Fact]
    public void Error_RecordsNoVersion()
    {
        var outcome = AgentDeployOutcomeRecorder.Judge(
            new WorkloadDeployReport(3, null, "0.1.1", "octo-mesh-demo-app", "chart not found"), Confirmed);

        outcome!.Value.Version.Should().BeNull("a failed deploy installed nothing");
        outcome.Value.Summary.Should().Contain("Error");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("1.0.0\nInjected: line")]
    public void DeployedWithoutAUsableVersion_SaysSo(string? version)
    {
        var outcome = AgentDeployOutcomeRecorder.Judge(Deployed(Confirmed.AddSeconds(3), version), Confirmed);

        outcome!.Value.Version.Should().BeNull();
        outcome.Value.Summary.Should().Contain("no installed chart version");
    }

    [Fact]
    public void OverlongVersion_IsNotTakenOver()
    {
        var outcome = AgentDeployOutcomeRecorder.Judge(
            Deployed(Confirmed.AddSeconds(3), new string('1', AgentDeployOutcomeRecorder.MaxVersionLength + 1)),
            Confirmed);

        outcome!.Value.Version.Should().BeNull();
    }

    [Fact]
    public void WorkloadGone_EndsTheWait()
    {
        AgentDeployOutcomeRecorder.Judge(null, Confirmed)!.Value.Summary.Should().Contain("does not exist");
    }
}
