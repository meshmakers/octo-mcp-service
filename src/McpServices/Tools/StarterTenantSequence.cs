using Meshmakers.Octo.Backend.McpServices.MethodClients.DataTransferObjects.System.Communication.v4;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using System.Net;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     <c>create_tenant starter=true</c> (AB#9570, Feature AB#8452): leaves a new child tenant app-ready in one call -
///     create the tenant, provision the calling user as its administrator, install the starter blueprint
///     <c>System.Ai.Starter</c> (which brings System.Ai.Builder: the knowledge pages and the builder agent), wait until the
///     platform enabled Communication for it (AB#9578), make sure the default site and Mesh Adapter are deployed, enable
///     AI Services (by the platform, else by this call at once), apply the default LLM cap (<c>default_spend_cap</c>, AB#9572: only when the parent is the system tenant,
///     else skipped and the tenant stays at key source None) and check the ready state (<see cref="StarterReadyCheck" />,
///     AB#9573).
///     <para>
///     The blueprint goes in FIRST so the platform itself enables Communication for it: only then does the communication
///     controller deploy the default site and adapter (AB#8452, <c>StarterDeploymentService</c>). When the platform has not
///     enabled Communication within <see cref="EnableWaitAttempts" /> reads, <see cref="WaitDelay" /> apart, or
///     <see cref="PlatformEnableGrace" /> after the starter install, the sequence enables it itself (fallback); the controller then sees an enabled tenant and deploys nothing, so the step
///     <c>deploy_defaults</c> deploys what is still Undeployed. On the platform path <c>deploy_defaults</c> first waits for
///     the controller and deploys only what it left Undeployed. A tenant whose Communication was on when this call
///     installed the starter is never touched by <c>deploy_defaults</c>; a tenant whose starter was installed before
///     this call counts as a resumed starter tenant (the order of the two is not visible).
///     </para>
///     <para>
///     Every step first checks whether it is already done and is then <c>skipped</c>, so calling the tool again for the
///     same tenant after a failure completes the remaining steps without repeating finished ones. An existing tenant is
///     only resumed when an earlier starter call can have left it so (the caller reaches it, and the starter is installed
///     with no parked site, or it has only the platform's base blueprints (<see cref="BaseBlueprintNames" />) and
///     dependencies and no site, AB#10080); any other existing tenant fails at <c>create_tenant</c> with "exists". The
///     first failing step stops the sequence; the steps after it are <c>notRun</c>.
///     </para>
///     <para>
///     The call budget (AB#10080): MCP clients cancel a tool call after 60 s, so one call spends at most
///     <see cref="CallBudget" /> on its steps. A step starts only while its reserve (<see cref="StepReserve" />,
///     <see cref="InstallReserve" />) is left; otherwise the call returns a success with <c>inProgress</c>,
///     <c>nextStep</c> and the remaining steps <c>pending</c>, and the next call continues there. The sequence never waits
///     for a state one of its own later steps produces: it waits only for the platform's Communication enable (bounded by
///     attempts, the grace since the install and the budget), never for AI. A budget stop or a client cancel never falls
///     where the next call could not continue: <c>create_tenant</c> with <c>provision_admin</c>, and
///     the fallback enable of <c>enable_communication</c> with <c>deploy_defaults</c>, run as units that ignore the
///     request's cancellation (bounded by their attempts and the budget); the wait for Communication and the gaps between
///     the other steps take it. A resumed starter tenant whose Communication is on takes the platform path: deploy_defaults
///     waits for the controller until <see cref="PlatformEnableGrace" /> plus <see cref="ControllerDeployGrace" /> after the
///     install (a budget stop in that wait is progress, never an early deploy) and then deploys what is still Undeployed.
///     </para>
///     <para>
///     The session token (AB#10080): before anything is created (<see cref="EnsureFreshSessionAsync" />) and again before
///     <c>provision_admin</c> the caller's token must stay valid for <see cref="FreshTokenMargin" />; a stored session
///     token is refreshed when it does not, a token that came with the request is refused (only the MCP client can renew
///     it). A <c>token-expired</c> refusal of the provisioning refreshes the stored token once and retries; when it
///     cannot be refreshed, the step fails at once instead of retrying with the same token.
///     </para>
///     <para>
///     The steps in the child run with the caller's token for the child (RFC 8693 exchange), which identity issues only
///     for a user: the tool refuses a client-credentials caller before it creates anything (<see cref="RefusalFor" />).
///     </para>
/// </summary>
internal static class StarterTenantSequence
{
    /// <summary>Name of the starter blueprint the sequence installs.</summary>
    internal const string StarterBlueprintName = "System.Ai.Starter";

    internal const string CreateStep = "create_tenant";
    internal const string ProvisionStep = "provision_admin";
    internal const string CommunicationStep = "enable_communication";
    internal const string AiStep = "enable_ai";
    internal const string DeployStep = "deploy_defaults";
    internal const string SpendCapStep = "default_spend_cap";
    internal const string BlueprintStep = "install_blueprint";
    internal const string ReadyStep = "verify_ready";

    private static readonly string[] Steps =
        [CreateStep, ProvisionStep, BlueprintStep, CommunicationStep, DeployStep, AiStep, SpendCapStep, ReadyStep];

    /// <summary>
    ///     AB#10080: the blueprints the platform's services apply to every new child tenant on their own (service-managed,
    ///     by blueprint name, any version): platform services (System.UI.TenantCockpit, System.UI.EntityForms,
    ///     System.TenantMode) and identity (System.Identity.Bootstrap, System.Notification.Bootstrap). A fresh tenant
    ///     carries them before any caller acts, so for the resume guard they count as "no installation". Exact names, not
    ///     prefixes: any other blueprint (also a later service-managed one) makes the tenant not resumable (fail closed).
    /// </summary>
    internal static readonly IReadOnlySet<string> BaseBlueprintNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "System.UI.TenantCockpit", "System.UI.EntityForms", "System.TenantMode", "System.Identity.Bootstrap",
        "System.Notification.Bootstrap"
    };

    /// <summary>
    ///     AB#10080: how long the caller's token must stay valid before the sequence creates the tenant and before it
    ///     provisions the caller; a token that expires sooner is refreshed (stored session token) or refused (request
    ///     token).
    /// </summary>
    internal static TimeSpan FreshTokenMargin { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     Reads the ready state of the child with the caller's rights: null when ready, else what is missing. Tests
    ///     replace it; the default is <see cref="StarterReadyCheck.MissingAsync(McpServer, string)" />.
    /// </summary>
    internal static Func<McpServer, string, Task<string?>> ReadyProbe { get; set; } = StarterReadyCheck.MissingAsync;

    /// <summary>
    ///     Reads the deployment sites and workloads of the child with the caller's rights (the controller's view, AB#8452).
    ///     Tests replace it; the default is <see cref="StarterDefaults.ReadAsync(McpServer, string, CancellationToken)" />.
    /// </summary>
    internal static Func<McpServer, string, CancellationToken, Task<StarterDefaultsState>> DefaultsProbe { get; set; } =
        StarterDefaults.ReadAsync;

    /// <summary>
    ///     Identity sets a new tenant up asynchronously after the create: the admin provisioning and the token for the
    ///     child are retried this many times, <see cref="RetryDelay" /> apart.
    /// </summary>
    internal const int AccessAttempts = 15;

    /// <summary>Delay between two attempts to reach the new child; tests set it to zero.</summary>
    internal static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    ///     How often one call reads the tenant's features after the blueprint install before it enables Communication
    ///     itself (fallback); the wait also ends <see cref="PlatformEnableGrace" /> after the starter install and when the
    ///     call budget runs low.
    /// </summary>
    internal static int EnableWaitAttempts { get; set; } = 15;

    /// <summary>
    ///     AB#10080: how long after the starter install the platform gets to enable Communication before the sequence
    ///     enables it itself. Measured from the installation's <c>InstalledAt</c>, so the wait is bounded across calls: a
    ///     call that stops in the wait (budget) continues it, and the fallback runs at the latest on the call after the
    ///     grace is over.
    /// </summary>
    internal static TimeSpan PlatformEnableGrace { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    ///     How often one call of <c>deploy_defaults</c> reads the site and adapter on the platform path before it deploys
    ///     what the controller left Undeployed. The wait also ends <see cref="PlatformEnableGrace" /> plus
    ///     <see cref="ControllerDeployGrace" /> after the starter install; when only the budget ends it (less than
    ///     <see cref="DeployReserve" /> left), the call stops with progress and the next call waits on (AB#10080).
    /// </summary>
    internal static int DeployWaitAttempts { get; set; } = 20;

    /// <summary>
    ///     AB#10080: how long after the latest platform enable (the starter install plus <see cref="PlatformEnableGrace" />)
    ///     the controller gets to deploy the default site and adapter before <c>deploy_defaults</c> deploys what is still
    ///     Undeployed. Measured from <c>InstalledAt</c>, so the wait is bounded across calls.
    /// </summary>
    internal static TimeSpan ControllerDeployGrace { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    ///     AB#10256: how long after the starter install a default site with Communication still off counts as the normal
    ///     setup window (the platform creates the site before the tenant's features show Communication on), so a resume
    ///     goes on instead of refusing the tenant as parked. Generous against the platform's enable delay; an operator
    ///     who parks a tenant within it is not told apart (the resume then continues the starter setup).
    /// </summary>
    internal static TimeSpan StarterSetupWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Delay between two reads of a wait; tests set it to zero.</summary>
    internal static TimeSpan WaitDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    ///     AB#10080: the time one <c>create_tenant starter=true</c> call may spend on its steps. MCP clients give up on a
    ///     tool call after 60 s (and the server cancels the handler with it), so the call returns its progress well
    ///     before: a step starts only while its reserve is left, and a call that cannot start the next step returns
    ///     <c>inProgress</c> with <c>nextStep</c>; the next call continues there.
    /// </summary>
    internal static TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(35);

    /// <summary>
    ///     AB#10080: the budget a step needs left to start (one or a few platform calls). A step that started is never
    ///     cut off by the budget, so a call ends at most this long after <see cref="CallBudget" /> plus the slowest call.
    /// </summary>
    internal static TimeSpan StepReserve { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>AB#10080: the budget <c>install_blueprint</c> needs left to start (the install runs the longest).</summary>
    internal static TimeSpan InstallReserve { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>AB#10080: the budget <c>deploy_defaults</c> keeps for its deploy calls after the wait for the controller.</summary>
    internal static TimeSpan DeployReserve { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     AB#10080: the hard limit of the <c>create_tenant</c> + <c>provision_admin</c> unit, counted from the start of the
    ///     call. The unit only runs as the first step of a call that creates the tenant (a resumed tenant is already
    ///     reached, the guard never provisions into it), so the provisioning attempts may run a little past
    ///     <see cref="CallBudget" /> up to here - an interrupted provisioning cannot be resumed by the next call (the
    ///     caller would not reach the tenant) - while the call still returns within 45 s (one more attempt of about a
    ///     second after the limit). The next step then stops the call with progress.
    /// </summary>
    internal static TimeSpan ProvisionHardLimit { get; set; } = TimeSpan.FromSeconds(40);

    /// <summary>The clock of the budget and the grace; tests replace it.</summary>
    internal static TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    ///     The reason the starter cannot run for this caller, checked before anything is created; null when it can.
    /// </summary>
    internal static string? RefusalFor(McpServer server, bool scratch, string? starterBlueprintId = null)
    {
        if (!string.IsNullOrWhiteSpace(starterBlueprintId) && !IsStarter(starterBlueprintId))
        {
            return $"starterBlueprintId '{starterBlueprintId}' is not a {StarterBlueprintName} blueprint (expected " +
                   $"'{StarterBlueprintName}-<version>'). Nothing was created.";
        }

        if (scratch)
        {
            return "starter=true cannot be combined with scratch=true: a scratch tenant belongs to a client-credentials " +
                   "client, and the starter steps in the new tenant need a user session. Nothing was created.";
        }

        var caller = McpCallerPrincipal.FromServer(server);
        if (caller is not { IsUserPrincipal: true })
        {
            return "starter=true needs a user session: the steps in the new tenant (enable_communication, enable_ai, " +
                   "install_blueprint) run with the caller's token for that tenant, and identity exchanges only a user's " +
                   "token into a child tenant, not a client-credentials token. Nothing was created. Use a user MCP " +
                   "session, or create the tenant with octo-cli (Create, then EnableCommunication, EnableAi and " +
                   $"InstallBlueprint {StarterBlueprintName}-<version>) with a client of the new tenant.";
        }

        return null;
    }

    /// <summary>Runs the sequence and fills <paramref name="response" />.</summary>
    internal static async Task RunAsync(McpServer server, IAssetServicesClient parentAssetClient, string parentTenantId,
        string childTenantId, string database, string? starterBlueprintId, CreateTenantResponse response,
        CancellationToken cancellationToken = default, DateTimeOffset? callStartedAt = null)
    {
        var steps = new List<StarterStepDto>();
        var run = new RunState { StartedAt = callStartedAt ?? Clock.GetUtcNow() };

        string? outcome = null;
        try
        {
            outcome = await RunStepsAsync(server, parentAssetClient, parentTenantId, childTenantId, database,
                starterBlueprintId, steps, run, cancellationToken);
        }
        catch (BudgetUsedUpException budget)
        {
            // AB#10080: the call budget is used up before the next step; that is progress, not an error.
            FillProgress(response, steps, budget.NextStep, parentTenantId, childTenantId, run.Database ?? database);
            return;
        }
        catch (OperationCanceledException)
        {
            // The client gave up, or a call timed out (an HTTP client timeout is a TaskCanceledException without a
            // cancelled request): stop here and say where, so a later call resumes from that step.
            // The resume guidance comes from ResumeHint, which knows what the guard allows after this step.
            var next = Steps.First(s => steps.All(d => d.Step != s));
            run.Interrupted = true;
            steps.Add(Failed(next, cancellationToken.IsCancellationRequested
                ? "the request was cancelled before this step finished."
                : "a call of this step timed out."));
        }

        // Name every step, also those that never ran, so the caller sees the whole sequence.
        foreach (var step in Steps.Where(s => steps.All(d => d.Step != s)))
        {
            steps.Add(new StarterStepDto { Step = step, Outcome = "notRun", Detail = "an earlier step failed" });
        }

        response.StarterSteps = steps;
        response.ParentTenantId = parentTenantId;
        response.CreatedTenantId = childTenantId;
        response.Database = run.Database ?? database;

        var failed = steps.FirstOrDefault(s => s.Outcome == "failed");
        if (failed == null)
        {
            response.IsSuccess = true;
            var stepList = "Steps: " + string.Join(", ", steps.Select(s => $"{s.Step}={s.Outcome}")) + ".";
            // "app-ready" only with an open LLM gateway; otherwise the message says what is still closed.
            response.Message = run.CapOpen
                ? $"Tenant '{childTenantId}' is app-ready: {outcome ?? StarterBlueprintName} installed, Communication " +
                  $"and AI Services enabled, builder agent and knowledge base ready, {run.AdapterText}. " + stepList
                : $"Tenant '{childTenantId}' is set up but NOT app-ready for LLM use: {outcome ?? StarterBlueprintName} " +
                  "installed, Communication and AI Services enabled, builder agent and knowledge base ready, " +
                  $"{run.AdapterText}; but it has no central-key LLM cap above 0, so the LLM gateway stays closed until an " +
                  "AiBudgetAdmin sets one (set_ai_spend_cap). " + stepList;
            return;
        }

        response.IsSuccess = false;
        response.FailedStep = failed.Step;
        response.ErrorMessage = $"Step '{failed.Step}' failed for tenant '{childTenantId}': {failed.Detail}" +
                                ResumeHint(failed.Step, childTenantId, run.Interrupted);
    }

    /// <summary>
    ///     AB#10080: what the caller can do after a failed step - only what the resume guard (<see cref="NotResumableAsync" />)
    ///     allows. A failed <c>create_tenant</c> resumes nothing (its detail says why); after <c>provision_admin</c> the
    ///     caller may not reach the tenant yet, and the guard never provisions into an existing tenant, so the caller
    ///     provisions itself first. A <c>create_tenant</c> interrupted by a cancel or timeout may have created the tenant
    ///     (Kassandra round 1): then the same applies as after <c>provision_admin</c>.
    /// </summary>
    internal static string ResumeHint(string failedStep, string childTenantId, bool interrupted = false) =>
        failedStep switch
        {
            CreateStep when interrupted =>
                $" If the tenant was created, run provision_current_user_as_admin with targetTenantId='{childTenantId}', then call " +
                "create_tenant with starter=true again for the same tenant: it resumes from install_blueprint.",
            CreateStep => "",
            ProvisionStep => $" Run provision_current_user_as_admin with targetTenantId='{childTenantId}' (re-authenticate first when the " +
                             "token expired), then call create_tenant with starter=true again for the same tenant: it " +
                             "resumes from install_blueprint and skips the finished steps.",
            _ => " Call create_tenant with starter=true again for the same tenant to complete the remaining steps; " +
                 "finished steps are skipped."
        };

    /// <summary>
    ///     AB#10080: the progress result of a call whose budget ran out before <paramref name="nextStep" />: a success with
    ///     <c>inProgress</c> and <c>nextStep</c>, the finished steps as they are and the remaining ones <c>pending</c>.
    ///     A budget stop only happens before a step the resume guard lets the next call run (never between
    ///     <c>create_tenant</c> and <c>provision_admin</c>).
    /// </summary>
    private static void FillProgress(CreateTenantResponse response, List<StarterStepDto> steps, string nextStep,
        string parentTenantId, string childTenantId, string database)
    {
        foreach (var step in Steps.Where(s => steps.All(d => d.Step != s)))
        {
            steps.Add(new StarterStepDto
            {
                Step = step,
                Outcome = "pending",
                Detail = "runs on the next call (the call budget is used up)"
            });
        }

        response.StarterSteps = steps;
        response.ParentTenantId = parentTenantId;
        response.CreatedTenantId = childTenantId;
        response.Database = database;
        response.IsSuccess = true;
        response.InProgress = true;
        response.NextStep = nextStep;
        var finished = steps.Where(s => s.Outcome is "done" or "skipped").Select(s => s.Step).ToList();
        response.Message =
            $"Tenant '{childTenantId}' is being set up: {finished.Count} of {Steps.Length} steps finished " +
            $"({string.Join(", ", finished)}); this call stopped before '{nextStep}' to stay within the MCP call " +
            $"budget of {CallBudget.TotalSeconds:0} s. Call create_tenant with starter=true again for the same tenant " +
            $"to continue from '{nextStep}'; finished steps are skipped.";
    }

    /// <summary>
    ///     AB#10080: makes sure the caller's tokens stay valid for <see cref="FreshTokenMargin" />: the session (home) token
    ///     and the token for <paramref name="tenantId" /> (the parent the starter calls run in; an exchanged token when it
    ///     is not the home tenant). When one expires sooner, a stored session token is refreshed (also one the local clock
    ///     still holds valid) and the cached exchanged token of the tenant dropped; a token that came with the request (the
    ///     MCP client's bearer) cannot be renewed by the server and is refused. Returns null when the tokens are fresh
    ///     enough (or carry no readable expiry, or there is none: the caller reports "not authenticated" itself), else
    ///     the reason.
    /// </summary>
    internal static async Task<string?> EnsureFreshSessionAsync(McpServer server, string? tenantId,
        CancellationToken cancellationToken = default)
    {
        var tenant = ResolveTenantOrNull(server, tenantId);
        var expiresAt = await EarliestSoonExpiryAsync(server, tenant, cancellationToken);
        if (expiresAt == null)
        {
            return null;
        }

        // Only the cached exchanged token of the tenant may be near its end: exchange again before touching the home
        // token (Kassandra round 1).
        McpSessionContext.DropCachedTenantToken(server, tenant);
        expiresAt = await EarliestSoonExpiryAsync(server, tenant, cancellationToken);
        if (expiresAt == null)
        {
            return null;
        }

        var outcome = await McpSessionContext.ForceRefreshSessionAsync(server, tenant, cancellationToken);
        expiresAt = await EarliestSoonExpiryAsync(server, tenant, cancellationToken);
        if (expiresAt == null)
        {
            return null;
        }

        var when = expiresAt.Value <= DateTime.UtcNow ? $"expired at {expiresAt.Value:u}" : $"expires at {expiresAt.Value:u}";
        return $"the session's access token {when}, too soon for the starter steps (they need it for at least " +
               $"{FreshTokenMargin.TotalMinutes:0} min), and {NotRefreshedText(outcome)}";
    }

    /// <summary>
    ///     The earliest expiry within <see cref="FreshTokenMargin" /> of the home token and the token for
    ///     <paramref name="tenant" />; null when neither expires that soon (or none can be read).
    /// </summary>
    private static async Task<DateTime?> EarliestSoonExpiryAsync(McpServer server, string? tenant,
        CancellationToken cancellationToken)
    {
        var tokens = new List<string?> { (await McpSessionContext.ResolveAccessTokenAsync(server, cancellationToken)).AccessToken };
        if (!string.IsNullOrWhiteSpace(tenant))
        {
            tokens.Add((await McpSessionContext.ResolveAccessTokenAsync(server, tenant, cancellationToken)).AccessToken);
        }

        return tokens
            .Select(t => t == null ? null : JwtClaimReader.TryReadExpiry(t))
            .Where(at => at != null && at.Value - DateTime.UtcNow < FreshTokenMargin)
            .Min();
    }

    private static string? ResolveTenantOrNull(McpServer server, string? tenantId)
    {
        try
        {
            return server.Services?.GetService<ITenantResolutionService>()?.ResolveTenantId(tenantId) ?? tenantId;
        }
        catch (Exception)
        {
            // No route tenant: only the home token is checked.
            return tenantId;
        }
    }

    /// <summary>Why the server could not renew the token, and what the caller does.</summary>
    private static string NotRefreshedText(SessionRefreshOutcome outcome) => outcome switch
    {
        SessionRefreshOutcome.NotRefreshable =>
            "the MCP server cannot refresh it (the token came with the request, the server holds no refresh token for " +
            "it). Re-authenticate (reconnect the MCP client so it sends a fresh token, or run authenticate) and call again",
        SessionRefreshOutcome.Failed =>
            "the identity service refused to refresh it (the session expired). Re-authenticate (authenticate) and call again",
        _ => "even the refreshed token does not stay valid long enough; check the clocks of the MCP server and identity"
    };


    /// <summary>Runs the steps until one fails; returns the installed starter blueprint id when it got that far.</summary>
    private static async Task<string?> RunStepsAsync(McpServer server, IAssetServicesClient parentAssetClient,
        string parentTenantId, string childTenantId, string database, string? starterBlueprintId,
        List<StarterStepDto> steps, RunState run, CancellationToken cancellationToken)
    {
        // 1. Create the tenant, unless an earlier starter call did (then only a resumable tenant goes on).
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var children = await parentAssetClient.GetTenantsAsync();
            var existing = children?.FirstOrDefault(t =>
                string.Equals(t.TenantId, childTenantId, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                run.Database = existing.Database;
                var notResumable = await NotResumableAsync(server, childTenantId, cancellationToken);
                if (notResumable != null)
                {
                    steps.Add(Failed(CreateStep,
                        $"tenant '{childTenantId}' exists under '{parentTenantId}' and is not a starter tenant this " +
                        $"tool can resume: {notResumable}. Nothing was changed. Choose another childTenantId; to make " +
                        "an existing tenant app-ready, install the starter with install_blueprint and enable its " +
                        "capabilities by hand."));
                    return null;
                }

                steps.Add(Skipped(CreateStep,
                    $"tenant '{childTenantId}' (database '{existing.Database}') already exists under " +
                    $"'{parentTenantId}'; resumed as the tenant of an earlier starter call"));
            }
            else
            {
                await parentAssetClient.CreateTenantAsync(childTenantId, database);
                steps.Add(Done(CreateStep, $"tenant '{childTenantId}' (database '{database}') created under '{parentTenantId}'"));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(Failed(CreateStep, ex.Message));
            return null;
        }

        // 2. The caller must reach the child: provision it as administrator unless its token exchange already works.
        //    AB#10080: create and provision are one unit - a tenant created but not provisioned is resumable only after
        //    a manual provision_current_user_as_admin - so a client cancel does not stop it (its attempts are bounded).
        if (!await EnsureChildAccessAsync(server, parentTenantId, childTenantId, steps, run))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        run.EnsureCanStart(BlueprintStep, InstallReserve);
        var features = await Services.AssetClientContext.TryBuildAsync(server, childTenantId);
        if (features.Error != null)
        {
            steps.Add(Failed(BlueprintStep, features.Error));
            return null;
        }

        // What was enabled BEFORE the blueprint: a tenant that had Communication already keeps its sites as they are.
        TenantFeaturesStatusDto before;
        try
        {
            before = await features.Client!.GetTenantFeaturesStatusAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(Failed(BlueprintStep, $"the features of '{childTenantId}' could not be read: {ex.Message}"));
            return null;
        }

        var communicationOnAtStart = before.Communication?.TenantEnabled == true;

        // 3. The starter blueprint first, so the platform enables Communication for it (AB#9578) and the controller
        //    deploys the default site and adapter (AB#8452).
        var installed = await InstallStarterAsync(server, features.Client!, childTenantId, starterBlueprintId, steps);
        if (installed == null)
        {
            return null;
        }

        // 4. Wait for the platform to enable Communication - only Communication: the sequence never waits for a state one
        //    of its own later steps produces (AI Services, AB#10080). Also on a resumed call: the platform's enable of an
        //    earlier call's install may still be in flight, and a fallback enable then would race it. The wait is bounded
        //    by the grace since the install (across calls) and by the call budget; it ends at once when Communication is on.
        // AB#10080: Communication on when this call started counts as "before the starter" only when the starter goes in
        // during this call. The tool cannot see the order otherwise (the features carry no enable time): a tenant whose
        // starter was installed before this call - by an earlier starter call, or by hand on a tenant the resume guard
        // admits - is treated as a resumed starter tenant, so deploy_defaults takes the platform path there.
        var communicationBeforeStarter = communicationOnAtStart && !installed.BeforeThisCall;
        cancellationToken.ThrowIfCancellationRequested();
        if (!communicationBeforeStarter)
        {
            // No budget stop between the install and the two skips below for a tenant whose Communication was on before
            // the starter: the next call would see the starter as installed before it and take the platform path.
            run.EnsureCanStart(CommunicationStep, StepReserve);
        }

        var graceEnd = GraceEnd(installed);
        var (status, waitOver) = await WaitForCommunicationAsync(features.Client!, childTenantId, before, graceEnd, run,
            steps, cancellationToken);
        if (status == null)
        {
            return null;
        }

        if (status.Communication?.TenantEnabled != true && !communicationOnAtStart)
        {
            // Not enabled yet and the platform still has time: continue the wait on the next call. Otherwise the fallback
            // enable and deploy_defaults run as one unit below, so it must fit into this call.
            if (!waitOver)
            {
                throw new BudgetUsedUpException(CommunicationStep);
            }

            run.EnsureCanStart(CommunicationStep, StepReserve);
        }

        // 4+5. No client cancel and no budget stop falls between the fallback enable and deploy_defaults (AB#10080). A
        //    resumed starter tenant with Communication on takes the platform path, so a stop in the Communication wait
        //    or in the controller wait is continued by the next call.
        var communicationByPlatform =
            await EnsureCommunicationAsync(server, childTenantId, before, status, communicationBeforeStarter, steps);
        if (communicationByPlatform == null)
        {
            return null;
        }

        if (!await EnsureDefaultsDeployedAsync(server, childTenantId, communicationBeforeStarter,
                communicationByPlatform.Value, GraceEnd(installed, PlatformEnableGrace + ControllerDeployGrace), steps,
                run))
        {
            return null;
        }

        // 6. AI Services: enabled by the platform, else by this call at once (no wait, AB#10080).
        cancellationToken.ThrowIfCancellationRequested();
        run.EnsureCanStart(AiStep, StepReserve);
        if (!await EnsureAiAsync(server, features.Client!, childTenantId, before, status, steps))
        {
            return null;
        }

        // 7. The cluster's default LLM cap (AB#9572): only on the platform operator's path (parent = system tenant).
        cancellationToken.ThrowIfCancellationRequested();
        run.EnsureCanStart(SpendCapStep, StepReserve);
        if (!await ApplyDefaultSpendCapAsync(server, parentTenantId, childTenantId, steps, run))
        {
            return null;
        }

        // 8. Ready state, read with the caller's rights and never skipped (it changes nothing): builder agent, mandate,
        //    client and the app-index page, the default site and adapter, and the LLM cap of step 7.
        cancellationToken.ThrowIfCancellationRequested();
        run.EnsureCanStart(ReadyStep, StepReserve);
        await VerifyReadyAsync(server, childTenantId, installed.BlueprintId, steps, run, cancellationToken);
        return installed.BlueprintId;
    }

    /// <summary>
    ///     Invariant: an existing tenant is only resumed when an earlier <c>create_tenant starter=true</c> can have left it
    ///     so - the caller already reaches it (the caller is never provisioned into a tenant it did not just create), and
    ///     either the starter is installed and no site is parked (Communication on, no site yet, or the starter's setup
    ///     window of <see cref="IsStarterSetupWindow" />, AB#10256), or the tenant has no
    ///     blueprint installation besides the platform's base blueprints (<see cref="BaseBlueprintNames" />, AB#10080) and
    ///     dependencies, and no deployment site at all - what create_tenant leaves. A tenant parked with
    ///     disable_communication (sites kept, Communication off) outside the setup window and every other existing
    ///     tenant are refused. Returns null
    ///     when the tenant is resumable, else the reason; any read error refuses (fail closed).
    /// </summary>
    private static async Task<string?> NotResumableAsync(McpServer server, string childTenantId,
        CancellationToken cancellationToken)
    {
        var access = await McpSessionContext.ResolveAccessTokenAsync(server, childTenantId);
        if (access.AccessToken == null)
        {
            return "the caller has no access to it. If an earlier create_tenant starter=true of yours created it and " +
                   "failed at provision_admin, run provision_current_user_as_admin with targetTenantId set to this tenant and call again";
        }

        try
        {
            var asset = await Services.AssetClientContext.TryBuildAsync(server, childTenantId);
            if (asset.Error != null)
            {
                return $"it cannot be read ({asset.Error})";
            }

            var installations = (await asset.Client!.ListBlueprintInstallationsAsync(childTenantId)).ToList();
            var features = await asset.Client!.GetTenantFeaturesStatusAsync();
            var defaults = await DefaultsProbe(server, childTenantId, cancellationToken);
            var starter = installations.FirstOrDefault(i => IsStarter(i.BlueprintId));
            var starterInstalled = starter != null;
            var communicationOn = features.Communication?.TenantEnabled == true;

            if (starterInstalled && (communicationOn || defaults.SiteCount == 0 ||
                                     IsStarterSetupWindow(starter!, defaults)))
            {
                return null;
            }

            // The platform's base blueprints of every new tenant and dependencies only (e.g. System.Ai.Builder recorded by
            // a failed starter install) count as no installation (AB#10080).
            var foreign = installations.Where(i => !i.IsDependency && !IsBaseBlueprint(i.BlueprintId)).ToList();
            if (foreign.Count == 0 && defaults.SiteCount == 0)
            {
                return null;
            }

            return starterInstalled
                ? $"{StarterBlueprintName} is installed, but Communication is off while {defaults.SiteCount} " +
                  "deployment site(s) exist (parked with disable_communication)"
                : $"it has {foreign.Count} blueprint installation(s) besides the platform's base blueprints and without " +
                  $"{StarterBlueprintName} ({string.Join(", ", foreign.Select(i => i.BlueprintId).Take(5))}) and " +
                  $"{defaults.SiteCount} deployment site(s)";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"its state could not be read ({ex.Message})";
        }
    }

    /// <summary>
    ///     AB#10256: a starter tenant with sites while Communication still reads off is in the normal setup window, not
    ///     parked, when either (a) its only site is Pending or Deployed - disable_communication leaves the sites
    ///     Undeployed, so a site on its way out was never parked - or (b) the starter was installed less than
    ///     <see cref="StarterSetupWindow" /> ago: the platform's enable creates the default site before the tenant's
    ///     features show Communication on (seen on test-2 with about a minute between the two). An install without a
    ///     usable time, or one older than the window with only Undeployed sites, stays parked (fail closed).
    /// </summary>
    private static bool IsStarterSetupWindow(BlueprintInstallationDto starter, StarterDefaultsState defaults)
    {
        if (defaults.Site?.IsPendingOrDeployed == true)
        {
            return true;
        }

        // Only the fresh tenant's single default site; more sites inside the window stay a refusal.
        if (defaults.SiteCount != 1 || AsUtc(starter.InstalledAt) is not { } installedAt)
        {
            return false;
        }

        var age = Clock.GetUtcNow() - installedAt;
        return age >= -StarterSetupWindow && age <= StarterSetupWindow;
    }

    /// <summary>
    ///     Step <c>verify_ready</c> (AB#9573): fails when the builder seed is missing, or when the default site or adapter
    ///     is Undeployed or in Error (then no pipeline runs); its detail names the adapter state and the LLM cap state of
    ///     <c>default_spend_cap</c>. A tenant without the fresh shape keeps its sites as they are; the step names that and
    ///     does not judge them.
    /// </summary>
    private static async Task VerifyReadyAsync(McpServer server, string childTenantId, string installed,
        List<StarterStepDto> steps, RunState run, CancellationToken cancellationToken)
    {
        try
        {
            var missing = await ReadyProbe(server, childTenantId);
            if (missing != null)
            {
                steps.Add(Failed(ReadyStep, $"'{installed}' is installed but the tenant is not ready: {missing}. Install a " +
                                            "System.Ai.Starter 1.1 or later (it brings System.Ai.Builder 1.2 with the builder agent)."));
                return;
            }

            var defaults = await DefaultsProbe(server, childTenantId, cancellationToken);
            if (defaults.IsFreshShape)
            {
                var site = defaults.Site!;
                var adapter = defaults.Adapter!;
                if (!site.IsPendingOrDeployed || !adapter.IsPendingOrDeployed)
                {
                    steps.Add(Failed(ReadyStep,
                        $"site '{site.Name}' is {site.StateName} and adapter '{adapter.Name}' is {adapter.StateName}, so " +
                        "no pipeline runs. Deploy them by hand (the site's CK method Deploy, then deploy_workload for " +
                        $"the adapter) and call again. LLM cap: {run.CapText}."));
                    return;
                }

                run.AdapterText =
                    $"adapter '{adapter.Name}' {adapter.StateName} (Online once the operator has rolled it out)";
            }
            else
            {
                run.AdapterText = $"site and adapter not checked: the tenant has {defaults.ShapeText}";
            }

            steps.Add(Done(ReadyStep,
                $"builder agent enabled (mandate write mode Propose, client {StarterReadyCheck.ClientName}) and " +
                $"knowledge page 'app-index' present; {run.AdapterText}; LLM cap: {run.CapText}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(Failed(ReadyStep, ex.Message));
        }
    }

    /// <summary>
    ///     True when the existing cap lets LLM calls through: the central key with a monthly cap above 0. Any other key
    ///     source (None, or a source the gateway refuses) or a cap of 0 keeps the gateway closed.
    /// </summary>
    internal static bool IsGatewayOpen(StarterSpendCapResultDto result) =>
        string.Equals(result.KeySource, "CentralKey", StringComparison.OrdinalIgnoreCase) && result.CapMonthlyEur > 0;

    /// <summary>What a run learned on the way, for the database, the ready step and the final message.</summary>
    private sealed class RunState
    {
        /// <summary>Database of the existing tenant on a resumed call; null when this call created it.</summary>
        public string? Database { get; set; }

        /// <summary>
        ///     Whether the LLM gateway is open after <c>default_spend_cap</c>: a central-key cap above 0, created now or kept.
        /// </summary>
        public bool CapOpen { get; set; }

        /// <summary>The cap state in words, for the ready step.</summary>
        public string CapText { get; set; } = "not checked";

        /// <summary>The adapter state in words, for the final message.</summary>
        public string AdapterText { get; set; } = "adapter not checked";

        /// <summary>The run stopped on a cancel or timeout (the failed step may have taken effect).</summary>
        public bool Interrupted { get; set; }

        /// <summary>AB#10080: when the call started; the budget counts from here.</summary>
        public DateTimeOffset StartedAt { get; init; }

        /// <summary>What is left of <see cref="CallBudget" />.</summary>
        public TimeSpan Remaining => CallBudget - (Clock.GetUtcNow() - StartedAt);

        /// <summary>The time since the call started.</summary>
        public TimeSpan Elapsed => Clock.GetUtcNow() - StartedAt;

        /// <summary>Whether at least <paramref name="reserve" /> of the budget is left.</summary>
        public bool Allows(TimeSpan reserve) => Remaining >= reserve;

        /// <summary>Stops the call with its progress when less than <paramref name="reserve" /> is left for <paramref name="step" />.</summary>
        public void EnsureCanStart(string step, TimeSpan reserve)
        {
            if (!Allows(reserve))
            {
                throw new BudgetUsedUpException(step);
            }
        }
    }

    /// <summary>AB#10080: the call budget is used up before <see cref="NextStep" />; caught by <see cref="RunAsync" />.</summary>
    private sealed class BudgetUsedUpException(string nextStep)
        : Exception($"the call budget is used up before '{nextStep}'")
    {
        public string NextStep { get; } = nextStep;
    }

    /// <summary>The starter installation the run works with.</summary>
    /// <param name="BlueprintId">Its id, <c>System.Ai.Starter-&lt;version&gt;</c>.</param>
    /// <param name="InstalledAt">When it was installed (UTC); null when an earlier install recorded no usable time.</param>
    /// <param name="BeforeThisCall">The starter was installed when this call started (a resumed starter tenant).</param>
    private sealed record StarterInstall(string BlueprintId, DateTimeOffset? InstalledAt, bool BeforeThisCall);

    /// <summary>
    ///     AB#10080: until when the platform may still enable Communication for <paramref name="install" />: its install
    ///     time plus <see cref="PlatformEnableGrace" />. An install without a usable time (none recorded, or later than the
    ///     grace from now, a skewed clock) has no grace left, so the wait cannot repeat on every call.
    /// </summary>
    private static DateTimeOffset GraceEnd(StarterInstall install) => GraceEnd(install, PlatformEnableGrace);

    /// <summary>The install time plus <paramref name="grace" />, by the rule of <see cref="GraceEnd(StarterInstall)" />.</summary>
    private static DateTimeOffset GraceEnd(StarterInstall install, TimeSpan grace)
    {
        var now = Clock.GetUtcNow();
        return install.InstalledAt is { } at && at <= now + grace ? at + grace : now;
    }

    private static string GraceText => $"{PlatformEnableGrace.TotalSeconds:0} s";

    /// <summary>
    ///     After the install: reads the features until the platform enabled Communication (AB#9578), or
    ///     <see cref="EnableWaitAttempts" /> reads are used up, or <paramref name="graceEnd" /> passed, or the budget leaves
    ///     no room for one more read and the step after it. Returns the last read (null when a read failed) and whether the
    ///     platform's time is over (attempts or grace; false when only the budget ended the wait).
    /// </summary>
    private static async Task<(TenantFeaturesStatusDto? Status, bool WaitOver)> WaitForCommunicationAsync(
        IAssetServicesClient childAssetClient, string childTenantId, TenantFeaturesStatusDto before,
        DateTimeOffset graceEnd, RunState run, List<StarterStepDto> steps, CancellationToken cancellationToken)
    {
        var status = before;
        var attempt = 1;
        try
        {
            for (;
                 status.Communication?.TenantEnabled != true && attempt <= EnableWaitAttempts &&
                 Clock.GetUtcNow() < graceEnd && run.Allows(WaitDelay + StepReserve);
                 attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (WaitDelay > TimeSpan.Zero)
                {
                    await Task.Delay(WaitDelay, cancellationToken);
                }

                status = await childAssetClient.GetTenantFeaturesStatusAsync();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(Failed(CommunicationStep, $"the features of '{childTenantId}' could not be read: {ex.Message}"));
            return (null, false);
        }

        return (status, attempt > EnableWaitAttempts || Clock.GetUtcNow() >= graceEnd);
    }

    /// <summary>
    ///     Step <c>enable_communication</c>: <c>skipped</c> when it was on when this call started (before the starter
    ///     install, or - on a resumed starter tenant - after it), <c>done</c> "by the platform" when the platform enabled
    ///     it during the wait, else enabled by this call (fallback). Returns null when the step failed, else whether
    ///     deploy_defaults takes the platform path (the controller may deploy the defaults itself).
    /// </summary>
    private static async Task<bool?> EnsureCommunicationAsync(McpServer server, string childTenantId,
        TenantFeaturesStatusDto before, TenantFeaturesStatusDto status, bool communicationBeforeStarter,
        List<StarterStepDto> steps)
    {
        if (before.Communication?.TenantEnabled == true)
        {
            steps.Add(Skipped(CommunicationStep, communicationBeforeStarter
                ? "Communication was already enabled before the starter install"
                : "Communication was on and the starter was already installed when this call started (a resumed " +
                  "starter tenant; the order of the two is not visible)"));
            return !communicationBeforeStarter;
        }

        if (status.Communication?.TenantEnabled == true)
        {
            steps.Add(Done(CommunicationStep,
                "enabled by the platform for the starter blueprint (AB#9578); the controller deploys the default " +
                "site and adapter"));
            return true;
        }

        var communication = await CommunicationLifecycleTools.EnableCommunication(server, childTenantId);
        if (!communication.IsSuccess)
        {
            steps.Add(Failed(CommunicationStep, communication.ErrorMessage));
            return null;
        }

        steps.Add(Done(CommunicationStep,
            $"the platform had not enabled Communication within the wait (up to {GraceText} after the starter " +
            "install); enabled by this call (fallback). " +
            communication.Message));
        return false;
    }

    /// <summary>
    ///     Step <c>enable_ai</c>: <c>skipped</c> when AI Services were on when this call started, <c>done</c> "by the
    ///     platform" when the platform enabled them since (AB#9578), else enabled by this call at once. AB#10080: the
    ///     sequence never waits for the platform to enable AI - not every cluster does (test-2 does not), and enable_ai is
    ///     idempotent, so a platform enable landing at the same time does no harm.
    /// </summary>
    private static async Task<bool> EnsureAiAsync(McpServer server, IAssetServicesClient childAssetClient,
        string childTenantId, TenantFeaturesStatusDto before, TenantFeaturesStatusDto status,
        List<StarterStepDto> steps)
    {
        if (before.AiServices?.TenantEnabled == true)
        {
            steps.Add(Skipped(AiStep, "AI Services were already enabled when this call started"));
            return true;
        }

        try
        {
            if (status.AiServices?.TenantEnabled == true ||
                (await childAssetClient.GetTenantFeaturesStatusAsync()).AiServices?.TenantEnabled == true)
            {
                steps.Add(Done(AiStep, "enabled by the platform for the starter blueprint (AB#9578)"));
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(Failed(AiStep, $"the features of '{childTenantId}' could not be read: {ex.Message}"));
            return false;
        }

        var ai = await AiLifecycleTools.EnableAi(server, childTenantId);
        if (!ai.IsSuccess)
        {
            // AB#10245: the platform's enable (blueprint capability reconciler) can land between the read above and
            // this call; the AI service then answers "already enabled" (or failed while the platform's enable went
            // through). AI on is the goal of the step, so a failed call with AI on afterwards is no failure.
            if (await AiEnabledAfterAsync(childAssetClient))
            {
                steps.Add(Done(AiStep,
                    "enabled by the platform for the starter blueprint while this call enabled it (AB#9578); this " +
                    $"call's own enable answered: {ai.ErrorMessage}"));
                return true;
            }

            steps.Add(Failed(AiStep, ai.ErrorMessage));
            return false;
        }

        steps.Add(Done(AiStep,
            "AI Services were not enabled yet; enabled by this call (the sequence does not wait for the platform to " +
            "enable AI). " + ai.Message));
        return true;
    }

    /// <summary>Reads whether AI Services are on now; false when the read fails (the caller then reports its own error).</summary>
    private static async Task<bool> AiEnabledAfterAsync(IAssetServicesClient childAssetClient)
    {
        try
        {
            return (await childAssetClient.GetTenantFeaturesStatusAsync()).AiServices?.TenantEnabled == true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Step <c>deploy_defaults</c> (AB#8452). Invariant: it deploys only the shape of a fresh tenant, by the
    ///     controller's rule (exactly one Cloud site hosting exactly one workload, an adapter), only what is <c>Undeployed</c>, never undeploys, and never touches a
    ///     tenant whose Communication was on when this call installed the starter. On the platform path (also a resumed
    ///     starter tenant with Communication on, AB#10080) it first waits for the controller's own deploy until
    ///     <paramref name="controllerDeadline" /> and deploys only what is still Undeployed after it; when the budget ends
    ///     the wait first, the call stops with progress (never an early deploy beside the controller). On the fallback
    ///     path the controller deploys nothing, so it deploys at once. A repeated call finds both deployed and is
    ///     <c>skipped</c>.
    /// </summary>
    private static async Task<bool> EnsureDefaultsDeployedAsync(McpServer server, string childTenantId,
        bool communicationBeforeStarter, bool communicationByPlatform, DateTimeOffset controllerDeadline,
        List<StarterStepDto> steps, RunState run)
    {
        // AB#10080: no client cancel stops the step (enable_communication's fallback and the deploy belong together); the
        // wait is bounded by its attempts, the controller's deadline and the call budget.
        var noCancel = CancellationToken.None;
        if (communicationBeforeStarter)
        {
            steps.Add(Skipped(DeployStep,
                "Communication was already enabled before the starter install; its deployment sites and adapters are " +
                "left as they are"));
            return true;
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, childTenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            steps.Add(Failed(DeployStep, ctx.Error));
            return false;
        }

        try
        {
            var defaults = await DefaultsProbe(server, childTenantId, noCancel);
            var attempt = 1;
            for (;
                 communicationByPlatform && attempt <= DeployWaitAttempts && Clock.GetUtcNow() < controllerDeadline &&
                 run.Allows(WaitDelay + DeployReserve) && IsUndeployedFreshShape(defaults);
                 attempt++)
            {
                if (WaitDelay > TimeSpan.Zero)
                {
                    await Task.Delay(WaitDelay, noCancel);
                }

                defaults = await DefaultsProbe(server, childTenantId, noCancel);
            }

            // Only the budget ended the wait while the controller still has time: deploying now would race it.
            if (communicationByPlatform && IsUndeployedFreshShape(defaults) && attempt <= DeployWaitAttempts &&
                Clock.GetUtcNow() < controllerDeadline)
            {
                throw new BudgetUsedUpException(DeployStep);
            }

            // The controller's rule (StarterDeploymentService, AB#10273): one Cloud site with exactly one adapter and
            // otherwise only Undeployed applications seeded by a System.* blueprint.
            if (!defaults.IsFreshShape)
            {
                steps.Add(Skipped(DeployStep,
                    $"'{childTenantId}' has {defaults.ShapeText}, not the shape of a fresh tenant; nothing was deployed"));
                return true;
            }

            var site = defaults.Site!;
            var adapter = defaults.Adapter!;
            if (!site.IsUndeployed && !adapter.IsUndeployed)
            {
                steps.Add(Skipped(DeployStep,
                    $"site '{site.Name}' ({site.StateName}) and adapter '{adapter.Name}' ({adapter.StateName}) are " +
                    "already deployed" + (communicationByPlatform ? " by the platform" : "")));
                return true;
            }

            var deployed = new List<string>();
            if (site.IsUndeployed)
            {
                var outcome = await CommunicationMethodCall.RunAsync(() =>
                    new RtDeploymentSiteMethodClient(ctx.TenantClient!).DeployAsync(site.RtId));
                if (!outcome.IsSuccess)
                {
                    steps.Add(Failed(DeployStep, $"deploy of site '{site.Name}' failed: {outcome.Error}"));
                    return false;
                }

                deployed.Add($"site '{site.Name}'");
            }

            if (adapter.IsUndeployed)
            {
                var outcome = await CommunicationMethodCall.RunAsync(() =>
                    new RtAdapterMethodClient(ctx.TenantClient!).DeployAsync(adapter.RtId));
                if (!outcome.IsSuccess)
                {
                    steps.Add(Failed(DeployStep, $"deploy of adapter '{adapter.Name}' failed: {outcome.Error}"));
                    return false;
                }

                deployed.Add($"adapter '{adapter.Name}'");
            }

            steps.Add(Done(DeployStep,
                (communicationByPlatform
                    ? "the controller had not deployed them within the wait; "
                    : "Communication was enabled by this call, so the platform deploys nothing; ") +
                $"deployed {string.Join(" and ", deployed)} (one adapter pod for this tenant)"));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not BudgetUsedUpException)
        {
            steps.Add(Failed(DeployStep, ex.Message));
            return false;
        }
    }

    /// <summary>
    ///     Step <c>default_spend_cap</c> (AB#9572). Invariant: central-key LLM spend opens for a tenant only through the
    ///     platform (an <c>AiBudgetAdmin</c>, or once the starter default the AI service takes from cluster
    ///     configuration). So the step calls the AI service only when the parent is the system tenant, with the caller's
    ///     token for the system tenant and without an amount; the service checks the role <c>TenantManagement</c> again
    ///     and never changes an existing entry. Any other parent, an unknown system tenant id or a refusal of the service
    ///     (401/403) skip the step with the reason: the tenant stays at key source None and the gateway stays closed for
    ///     it (fail-safe). Other errors fail the step; a repeated call asks again (the service answers <c>exists</c>).
    /// </summary>
    private static async Task<bool> ApplyDefaultSpendCapAsync(McpServer server, string parentTenantId,
        string childTenantId, List<StarterStepDto> steps, RunState run)
    {
        run.CapText = "none, the LLM gateway stays closed (key source None)";
        var systemTenantId = server.Services?.GetService<IOptions<OctoSystemConfiguration>>()?.Value.SystemTenantId;
        if (string.IsNullOrWhiteSpace(systemTenantId) ||
            !string.Equals(parentTenantId, systemTenantId, StringComparison.OrdinalIgnoreCase))
        {
            steps.Add(Skipped(SpendCapStep,
                "only the platform operator creating the tenant in the system tenant gets the default LLM cap; parent " +
                $"'{parentTenantId}' is not the system tenant, so '{childTenantId}' stays at key source None (LLM " +
                "gateway closed) until an AiBudgetAdmin sets a cap."));
            return true;
        }

        var ai = await Services.AiClientContext.TryBuildAsync(server, systemTenantId);
        if (ai.Error != null)
        {
            steps.Add(Failed(SpendCapStep, ai.Error));
            return false;
        }

        try
        {
            var result = await ai.Client!.ApplyStarterDefaultSpendCapAsync(childTenantId);
            switch (result.Outcome)
            {
                case StarterSpendCapResultDto.Created:
                    run.CapOpen = true;
                    run.CapText = $"default cap created ({result.Message})";
                    steps.Add(Done(SpendCapStep, result.Message));
                    return true;
                case StarterSpendCapResultDto.Exists:
                    // The service keeps any existing entry, also an explicit None or a cap of 0: only a central-key cap
                    // above 0 opens the LLM gateway (docs/llm-gateway.md of octo-ai-services, gateway checks 2 and 4).
                    run.CapOpen = IsGatewayOpen(result);
                    run.CapText = run.CapOpen
                        ? $"a cap entry exists and was kept ({result.KeySource}, EUR {result.CapMonthlyEur} per month)"
                        : $"a cap entry exists and was kept, but it keeps the LLM gateway closed (key source " +
                          $"{result.KeySource}, EUR {result.CapMonthlyEur} per month); an AiBudgetAdmin sets a cap";
                    steps.Add(Skipped(SpendCapStep, result.Message));
                    return true;
                case StarterSpendCapResultDto.NotConfigured:
                    run.CapText = "none: the cluster has no default cap configured, the LLM gateway stays closed";
                    steps.Add(Skipped(SpendCapStep, result.Message));
                    return true;
                default:
                    steps.Add(Failed(SpendCapStep,
                        $"unexpected answer '{result.Outcome}' of the AI service: {result.Message}"));
                    return false;
            }
        }
        catch (ServiceClientResultException ex) when (ex.HttpStatusCode is HttpStatusCode.Forbidden
                                                          or HttpStatusCode.Unauthorized)
        {
            steps.Add(Skipped(SpendCapStep,
                $"the AI service refused the default cap for this caller ({(int)ex.HttpStatusCode}: it needs the role " +
                $"TenantManagement in the system tenant); '{childTenantId}' stays at key source None (LLM gateway " +
                "closed) until an AiBudgetAdmin sets a cap."));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(Failed(SpendCapStep, ex.Message));
            return false;
        }
    }

    private static async Task<bool> EnsureChildAccessAsync(McpServer server, string parentTenantId,
        string childTenantId, List<StarterStepDto> steps, RunState run)
    {
        // AB#10080: one unit with create_tenant (see RunStepsAsync): no client cancel; bounded by AccessAttempts and the
        // call budget.
        var noCancel = CancellationToken.None;
        var access = await McpSessionContext.ResolveAccessTokenAsync(server, childTenantId);
        if (access.AccessToken != null)
        {
            steps.Add(Skipped(ProvisionStep, $"the caller already has a token for '{childTenantId}'"));
            return true;
        }

        // AB#10080: the provisioning runs with the caller's token for the parent; it must not expire during the attempts.
        var stale = await EnsureFreshSessionAsync(server, parentTenantId, noCancel);
        if (stale != null)
        {
            steps.Add(Failed(ProvisionStep, stale + "."));
            return false;
        }

        string? lastError = null;
        var refreshed = false;
        var attempts = 0;
        for (var attempt = 1; attempt <= AccessAttempts; attempt++)
        {
            attempts = attempt;
            var provisioned = await AdminProvisioningTools.ProvisionCurrentUser(server, childTenantId, parentTenantId);
            if (provisioned.TokenExpired)
            {
                // Identity refused the token as expired: a retry with the same token cannot succeed. Refresh the stored
                // session token once and retry at once; a request token, a refused refresh or a token still expired
                // after the refresh (clock skew) fails at once.
                var outcome = refreshed
                    ? SessionRefreshOutcome.Failed
                    : await McpSessionContext.ForceRefreshSessionAsync(server, parentTenantId, noCancel);
                if (outcome == SessionRefreshOutcome.Refreshed)
                {
                    refreshed = true;
                    lastError = provisioned.ErrorMessage;
                    continue;
                }

                steps.Add(Failed(ProvisionStep,
                    $"identity refused the session's access token as expired (attempt {attempt}) and " +
                    (refreshed
                        ? "it was still refused after a refresh; check the clocks of the MCP server and identity, " +
                          "re-authenticate (authenticate) and call again"
                        : NotRefreshedText(outcome)) + "."));
                return false;
            }

            if (provisioned.IsSuccess)
            {
                access = await McpSessionContext.ResolveAccessTokenAsync(server, childTenantId);
                if (access.AccessToken != null)
                {
                    steps.Add(Done(ProvisionStep, provisioned.Message));
                    return true;
                }

                lastError = access.Error;
            }
            else
            {
                lastError = provisioned.ErrorMessage;
            }

            // AB#10080: the attempts end at the unit's hard limit, not at the call budget (the step cannot pause: the next
            // call would find a tenant the caller does not reach).
            if (attempt < AccessAttempts && run.Elapsed + RetryDelay >= ProvisionHardLimit)
            {
                break;
            }

            if (attempt < AccessAttempts && RetryDelay > TimeSpan.Zero)
            {
                await Task.Delay(RetryDelay, noCancel);
            }
        }

        steps.Add(Failed(ProvisionStep,
            $"the caller could not be made administrator of '{childTenantId}' or got no token for it " +
            $"({attempts} attempts): {lastError}"));
        return false;
    }

    private static async Task<StarterInstall?> InstallStarterAsync(McpServer server,
        IAssetServicesClient childAssetClient, string childTenantId, string? starterBlueprintId,
        List<StarterStepDto> steps)
    {
        try
        {
            var installed = (await childAssetClient.ListBlueprintInstallationsAsync(childTenantId))
                .FirstOrDefault(i => IsStarter(i.BlueprintId));
            if (installed != null)
            {
                steps.Add(Skipped(BlueprintStep, $"'{installed.BlueprintId}' is already installed"));
                return new StarterInstall(installed.BlueprintId, AsUtc(installed.InstalledAt), true);
            }

            var blueprintId = string.IsNullOrWhiteSpace(starterBlueprintId)
                ? await NewestStarterAsync(childAssetClient)
                : starterBlueprintId;
            if (blueprintId == null)
            {
                steps.Add(Failed(BlueprintStep,
                    $"no blueprint '{StarterBlueprintName}' in the blueprint catalogs of the tenant; refresh them with " +
                    "refresh_blueprint_catalogs or name one with starterBlueprintId."));
                return null;
            }

            var install = await BlueprintTools.InstallBlueprint(server, blueprintId, tenantId: childTenantId);
            if (!install.IsSuccess || install.Result?.Success != true)
            {
                steps.Add(Failed(BlueprintStep, install.ErrorMessage ?? install.Message));
                return null;
            }

            steps.Add(Done(BlueprintStep, install.Message));
            return new StarterInstall(blueprintId, Clock.GetUtcNow(), false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(Failed(BlueprintStep, ex.Message));
            return null;
        }
    }

    /// <summary>The newest <c>System.Ai.Starter</c> of all catalogs, as <c>System.Ai.Starter-&lt;version&gt;</c>.</summary>
    private static async Task<string?> NewestStarterAsync(IAssetServicesClient assetClient)
    {
        const int pageSize = 100;
        Version? newest = null;
        string? newestId = null;
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await assetClient.ListBlueprintsAsync(skip, pageSize);
            foreach (var item in page.Items.Where(i => string.Equals(i.Name, StarterBlueprintName, StringComparison.Ordinal)))
            {
                if (Version.TryParse(item.Version, out var version) && (newest == null || version > newest))
                {
                    newest = version;
                    newestId = $"{StarterBlueprintName}-{item.Version}";
                }
            }

            if (page.Items.Count < pageSize || skip + page.Items.Count >= page.TotalCount)
            {
                return newestId;
            }
        }
    }

    /// <summary>
    ///     An installation time as UTC; null when none was recorded. A time without a kind is read as UTC (the asset
    ///     repository stores UTC).
    /// </summary>
    private static DateTimeOffset? AsUtc(DateTime at) => at == default
        ? null
        : at.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(at),
            DateTimeKind.Local => new DateTimeOffset(at.ToUniversalTime()),
            _ => new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc))
        };

    /// <summary>The fresh shape by the controller's rule, with the site or the adapter still Undeployed.</summary>
    private static bool IsUndeployedFreshShape(StarterDefaultsState defaults) =>
        defaults.IsFreshShape && (defaults.Site!.IsUndeployed || defaults.Adapter!.IsUndeployed);

    /// <summary>A blueprint id (<c>Name-Version</c>) of <see cref="BaseBlueprintNames" />.</summary>
    private static bool IsBaseBlueprint(string? blueprintId)
    {
        if (string.IsNullOrEmpty(blueprintId))
        {
            return false;
        }

        // The name ends before the version: the first '-' followed by a digit (the names carry no '-'; a pre-release
        // version such as 1.0.0-preview.3 carries more).
        for (var i = 1; i + 1 < blueprintId.Length; i++)
        {
            if (blueprintId[i] == '-' && char.IsDigit(blueprintId[i + 1]))
            {
                return BaseBlueprintNames.Contains(blueprintId[..i]);
            }
        }

        return BaseBlueprintNames.Contains(blueprintId);
    }

    private static bool IsStarter(string? blueprintId) =>
        blueprintId != null &&
        (string.Equals(blueprintId, StarterBlueprintName, StringComparison.Ordinal) ||
         blueprintId.StartsWith(StarterBlueprintName + "-", StringComparison.Ordinal));

    private static StarterStepDto Done(string step, string? detail) =>
        new() { Step = step, Outcome = "done", Detail = detail };

    private static StarterStepDto Skipped(string step, string detail) =>
        new() { Step = step, Outcome = "skipped", Detail = detail };

    private static StarterStepDto Failed(string step, string? detail) =>
        new() { Step = step, Outcome = "failed", Detail = detail ?? "no reason given" };
}
