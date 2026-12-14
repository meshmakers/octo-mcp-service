using System.Text.RegularExpressions;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#11110: every tool the server registers keeps a name that every MCP client can address. Clients prefix the tool
///     name with the server name the user chose (Claude Code: <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>, 27 characters
///     for <c>octomesh-prod1-aidev</c>) and some cap the whole name at 64 characters, so a tool name stays at
///     <see cref="MaxNameLength" />. The names come from the same registration as the host
///     (<see cref="McpServerSetup.WithOctoCapabilities" />), so a tool whose name the SDK derives is covered too.
/// </summary>
public sealed class ToolNameRulesTests : IDisposable
{
    /// <summary>64 characters minus the 27-character prefix <c>mcp__octomesh-prod1-aidev__</c>.</summary>
    private const int MaxNameLength = 37;

    /// <summary>
    ///     Names that are longer today. Renaming a tool breaks every client, agent mandate and document that names it,
    ///     so they are listed here and reported instead of renamed (AB#11110). The list must match exactly: a new
    ///     over-long name fails, and a rename must remove its entry.
    /// </summary>
    private static readonly string[] KnownOverLongNames = ["add_active_directory_identity_provider"];

    private static readonly Regex NamePattern = new("^[a-zA-Z0-9_-]+$", RegexOptions.CultureInvariant);

    private readonly ServiceProvider _services;

    public ToolNameRulesTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMcpServer(McpServerSetup.ConfigureOptions).WithOctoCapabilities();
        _services = services.BuildServiceProvider();
    }

    private IReadOnlyList<string> RegisteredNames() =>
        _services.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name).ToList();

    [Fact]
    public void RegisteredTools_AreMany_AndIncludeTheKnowledgeTools()
    {
        var names = RegisteredNames();

        names.Count.Should().BeGreaterThan(100, "the registration under test is the real one");
        names.Should().Contain(["knowledge_search", "knowledge_get"]);
    }

    [Fact]
    public void ToolNames_AreUnique()
    {
        RegisteredNames().Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void ToolNames_UseOnlyLettersDigitsUnderscoreAndHyphen()
    {
        RegisteredNames().Where(n => !NamePattern.IsMatch(n)).Should().BeEmpty();
    }

    [Fact]
    public void ToolNames_FitTheClientPrefix_ExceptTheKnownOverLongNames()
    {
        var overLong = RegisteredNames().Where(n => n.Length > MaxNameLength).Order(StringComparer.Ordinal).ToList();

        overLong.Should().Equal(KnownOverLongNames.Order(StringComparer.Ordinal),
            $"a tool name has at most {MaxNameLength} characters; an existing longer name is listed, never renamed here");
    }

    /// <summary>
    ///     octo-claude-pm agents address the knowledge tools of the user-scope server <c>octomesh-knowledge</c> (each
    ///     developer registers it; the plugin ships no OctoMesh server) as
    ///     <c>mcp__octomesh-knowledge__&lt;tool&gt;</c> (25-character prefix). The tools its agent definitions name must
    ///     stay within 64 characters with that prefix (AB#11110).
    /// </summary>
    [Fact]
    public void AgentKnowledgeTools_FitTheUserServerPrefix()
    {
        const string userServerPrefix = "mcp__octomesh-knowledge__";
        userServerPrefix.Length.Should().Be(25);
        var names = RegisteredNames();

        foreach (var tool in new[] { "knowledge_search", "knowledge_get" })
        {
            names.Should().Contain(tool);
            (userServerPrefix + tool).Length.Should().BeLessThanOrEqualTo(64, $"{tool} is named in octo-claude-pm agents");
        }
    }

    public void Dispose() => _services.Dispose();
}
