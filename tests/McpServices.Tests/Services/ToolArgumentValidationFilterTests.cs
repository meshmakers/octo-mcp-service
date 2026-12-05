using System.ComponentModel;
using System.IO.Pipelines;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#10573: a call without a required argument (provision_current_user_as_admin called with tenantId instead of
///     targetTenantId) returns a structured error that names the argument, instead of the binder's unhandled
///     ArgumentException; the tool never runs.
/// </summary>
public sealed class ToolArgumentValidationFilterTests
{
    private static JsonElement ProvisionCurrentUserSchema() =>
        McpServerTool.Create(typeof(AdminProvisioningTools).GetMethod(nameof(AdminProvisioningTools.ProvisionCurrentUser),
                BindingFlags.Public | BindingFlags.Static)!)
            .ProtocolTool.InputSchema;

    private static Dictionary<string, JsonElement> Args(object values) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(values))!;

    [Fact]
    public void ProvisionCurrentUser_WithTenantIdInsteadOfTargetTenantId_NamesTheMissingArgument()
    {
        var check = ToolArgumentValidationFilter.Check(ProvisionCurrentUserSchema(), Args(new { tenantId = "child1" }));

        check.Should().NotBeNull();
        check!.Missing.Should().Equal("targetTenantId");
        check.Unknown.Should().BeEmpty("tenantId is a declared (optional) argument of the tool");
    }

    [Fact]
    public void ProvisionCurrentUser_WithoutArgumentsOrWithANullTarget_NamesTheMissingArgument()
    {
        ToolArgumentValidationFilter.Check(ProvisionCurrentUserSchema(), null)!.Missing.Should().Equal("targetTenantId");
        ToolArgumentValidationFilter.Check(ProvisionCurrentUserSchema(), Args(new { targetTenantId = (string?)null }))!
            .Missing.Should().Equal("targetTenantId");
    }

    [Fact]
    public void ProvisionCurrentUser_WithTheTarget_PassesAndAnUnknownArgumentIsReported()
    {
        ToolArgumentValidationFilter.Check(ProvisionCurrentUserSchema(), Args(new { targetTenantId = "child1" }))
            .Should().BeNull();
        ToolArgumentValidationFilter.Check(ProvisionCurrentUserSchema(), Args(new { target = "child1" }))!
            .Unknown.Should().Equal("target");
    }

    [Fact]
    public void ErrorResult_IsAnErrorWithCodeMessageAndArguments()
    {
        var result = ToolArgumentValidationFilter.ErrorResult("provision_current_user_as_admin",
            new ArgumentCheck(["targetTenantId"], ["target"]));

        result.IsError.Should().BeTrue();
        using var json = JsonDocument.Parse(((TextContentBlock)result.Content.Single()).Text);
        json.RootElement.GetProperty("errorCode").GetString().Should().Be(ToolArgumentValidationFilter.MissingArgumentCode);
        json.RootElement.GetProperty("errorMessage").GetString().Should().Contain("targetTenantId").And.Contain("target");
        json.RootElement.GetProperty("missingArguments")[0].GetString().Should().Be("targetTenantId");
    }

    [Fact]
    public async Task ThroughAServer_AMissingRequiredArgument_IsAStructuredError_AndTheToolDoesNotRun()
    {
        var ran = 0;
        var tool = McpServerTool.Create(
            ([Description("Target tenant ID.")] string targetTenantId, string? tenantId = null) =>
            {
                Interlocked.Increment(ref ran);
                return "ok " + targetTenantId;
            }, new McpServerToolCreateOptions { Name = "probe" });

        var (withTarget, withoutTarget) = await CallAsync(tool,
            new Dictionary<string, object?> { ["targetTenantId"] = "child1" },
            new Dictionary<string, object?> { ["tenantId"] = "child1" });

        withTarget.IsError.Should().NotBe(true);
        withoutTarget.IsError.Should().BeTrue();
        ((TextContentBlock)withoutTarget.Content.Single()).Text.Should().Contain(ToolArgumentValidationFilter.MissingArgumentCode)
            .And.Contain("targetTenantId");
        ran.Should().Be(1, "only the complete call runs the tool");
    }

    private static async Task<(CallToolResult First, CallToolResult Second)> CallAsync(McpServerTool tool,
        Dictionary<string, object?> first, Dictionary<string, object?> second)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var options = new McpServerOptions { ToolCollection = [tool] };
        options.Filters.Request.CallToolFilters.Add(ToolArgumentValidationFilter.Filter);
        await using var server = McpServer.Create(
            new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()), options);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serverRun = server.RunAsync(cts.Token);

        CallToolResult a, b;
        await using (var client = await McpClient.CreateAsync(
                         new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
                         cancellationToken: cts.Token))
        {
            a = await client.CallToolAsync("probe", first, cancellationToken: cts.Token);
            b = await client.CallToolAsync("probe", second, cancellationToken: cts.Token);
        }

        await cts.CancelAsync();
        try
        {
            await serverRun;
        }
        catch (OperationCanceledException)
        {
        }

        return (a, b);
    }
}
