using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#10636: no log line of the MCP service names the caller's subject (<c>sub</c>): the agent mandate lines, the
///     confirmed-proposal line and the caller name the content guard logs. One test per line, for a user token (an
///     agent acting for a user) and for a client-credentials token.
/// </summary>
public class NoSubjectLogLineTests
{
    private const string Subject = "6600000000000000000000ff";

    private static readonly McpCallerPrincipal UserCaller =
        new(Subject, "octo-ai", "meshtest", ["Reader"], Actors: ["agent-polaris"], RunId: "run-1");

    private static readonly McpCallerPrincipal ServiceCaller = new(null, "billing-service", "meshtest", ["Writer"]);

    public static TheoryData<bool> Kinds => new() { true, false };

    private static (IServiceProvider Services, CapturingLoggerProvider Provider) Services()
    {
        var provider = new CapturingLoggerProvider();
        var services = new ServiceCollection()
            .AddLogging(b => b.ClearProviders().AddProvider(provider).SetMinimumLevel(LogLevel.Trace))
            .BuildServiceProvider();
        return (services, provider);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void MandateCheck_Allowed_NamesClients_NeverTheSubject(bool user)
    {
        var (services, provider) = Services();

        AgentMandateFilter.Log(services, user ? UserCaller : ServiceCaller, "knowledge_write",
            new AgentMandateDecision(true, null, null, "Polaris", "agent-polaris"));

        var line = provider.Lines.Should().ContainSingle().Subject;
        line.Should().NotContain(Subject).And.Contain("agent client agent-polaris")
            .And.Contain($"on behalf of a user {user}");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void MandateCheck_Refused_NamesClients_NeverTheSubject(bool user)
    {
        var (services, provider) = Services();

        AgentMandateFilter.Log(services, user ? UserCaller : ServiceCaller, "knowledge_write",
            AgentMandateDecision.Refuse("AGENT_TOOL_NOT_ALLOWED", "refused", "Polaris"));

        provider.Lines.Should().ContainSingle().Which.Should().NotContain(Subject)
            .And.Contain(user ? "presenting client octo-ai" : "presenting client billing-service");
    }

    [Fact]
    public void ConfirmedProposal_NamesClients_NeverTheSubject()
    {
        var (services, provider) = Services();

        AgentMandateFilter.LogPinned(services, UserCaller with { ProposalBinding = "proposal-1" }, "knowledge_write",
            new CallToolResult { IsError = false, Content = [new TextContentBlock { Text = "{}" }] });

        provider.Lines.Should().ContainSingle().Which.Should().NotContain(Subject)
            .And.Contain("agent client agent-polaris").And.Contain("presenting client octo-ai");
    }

    [Fact]
    public void MandateCheck_HostileClientId_IsNamedNone()
    {
        var (services, provider) = Services();

        AgentMandateFilter.Log(services, new McpCallerPrincipal(Subject, "evil'client\nforged", "meshtest", []),
            "knowledge_write", AgentMandateDecision.Refuse("AGENT_TOOL_NOT_ALLOWED", "refused"));

        provider.Lines.Should().ContainSingle().Which.Should().NotContain("evil").And.NotContain(Subject)
            .And.Contain("presenting client none");
    }

    [Fact]
    public void LogName_OfAUserToken_NamesTheClient_NeverTheSubject()
    {
        UserCaller.LogName.Should().Be("user token of client 'octo-ai'").And.NotContain(Subject);
    }

    [Fact]
    public void LogName_OfAClientCredentialsToken_NamesTheClient()
    {
        ServiceCaller.LogName.Should().Be("service token of client 'billing-service'");
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Lines);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(List<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => lines.Add(formatter(state, exception));
        }
    }
}
