using System.Globalization;
using System.Threading.Channels;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Services.Infrastructure.Services;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>What the communication controller reports about a workload after a deploy (read as the system).</summary>
/// <param name="DeploymentState">The workload's <c>DeploymentState</c> (0 Undeployed, 1 Pending, 2 Deployed, 3 Error, ...).</param>
/// <param name="LastSuccessfulStatusAt">When the operator last reported it Deployed (UTC), or null.</param>
/// <param name="DeployedChartVersion">The chart version helm installed (System.Communication 4.23), or null.</param>
/// <param name="ChartName">The workload's <c>ChartName</c>.</param>
/// <param name="StatusMessage">The workload's status message (an operator error), or null.</param>
internal sealed record WorkloadDeployReport(int DeploymentState, DateTimeOffset? LastSuccessfulStatusAt,
    string? DeployedChartVersion, string? ChartName, string? StatusMessage);

/// <summary>Reads the deploy report of a workload; null when it does not exist.</summary>
internal delegate Task<WorkloadDeployReport?> WorkloadDeployReportReader(string tenantId, string rtId, string ckTypeId,
    CancellationToken cancellationToken);

/// <summary>
///     AB#10273 (Tyr's condition 2): records in the ActionRecord of a confirmed <c>deploy_workload</c> the chart version
///     the Communication Operator actually installed - for the data app with an empty ChartVersion ("the newest chart")
///     the only record of what ran. The deploy is asynchronous (the confirm returns once the controller dispatched it),
///     so the recorder waits in the background, at most <see cref="Timeout" />, for the operator's report that is newer
///     than the confirm: <c>Deployed</c> with <c>LastSuccessfulStatusAt</c> after the confirm and a
///     <c>DeployedChartVersion</c> (written by the controller from the operator's report), or <c>Error</c>. It then
///     writes <see cref="ProposalPayload.InstalledChartVersion" /> and an outcome summary onto the executed record. A
///     report older than the confirm never counts (that is the previous deploy). Without a report in time the record
///     says so; nothing is guessed.
/// </summary>
internal interface IAgentDeployOutcomeRecorder
{
    /// <summary>Queues the confirmed deploy of a workload; never throws, never blocks the confirm.</summary>
    void Track(string tenantId, string proposalId, string workloadRtId, string workloadCkTypeId,
        DateTimeOffset confirmedAt);
}

internal sealed class AgentDeployOutcomeRecorder(
    IAgentProposalStore store,
    WorkloadDeployReportReader readReport,
    TimeProvider? timeProvider = null,
    ILogger<AgentDeployOutcomeRecorder>? logger = null,
    TimeSpan? pollInterval = null) : BackgroundService, IAgentDeployOutcomeRecorder
{
    /// <summary>The only workload type whose deploy report carries the installed chart version (the controller writes
    ///     DeployedChartVersion and LastSuccessfulStatusAt for Applications).</summary>
    internal const string ApplicationType = "System.Communication/Application";

    /// <summary>At most this many deploys are waited for at the same time; the queue holds the rest.</summary>
    internal const int MaxConcurrentWaits = 32;

    /// <summary>Longest chart name taken into the outcome summary.</summary>
    internal const int MaxChartNameLength = 100;

    private readonly TimeSpan _pollInterval = pollInterval ?? PollInterval;
    private readonly SemaphoreSlim _waits = new(MaxConcurrentWaits);

    /// <summary>How long the recorder waits for the operator's report.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    /// <summary>How often it reads the workload while waiting.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>Longest chart version text taken over (a SemVer version is far shorter).</summary>
    internal const int MaxVersionLength = 128;

    private const int Deployed = 2;
    private const int Error = 3;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    // FullMode.Wait: TryWrite answers false when the queue is full, so a dropped deploy is logged, never silently lost.
    private readonly Channel<TrackedDeploy> _queue = Channel.CreateBounded<TrackedDeploy>(
        new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    internal sealed record TrackedDeploy(string TenantId, string ProposalId, string WorkloadRtId, string WorkloadCkTypeId,
        DateTimeOffset ConfirmedAt);

    /// <inheritdoc />
    public void Track(string tenantId, string proposalId, string workloadRtId, string workloadCkTypeId,
        DateTimeOffset confirmedAt)
    {
        if (!_queue.Writer.TryWrite(new TrackedDeploy(tenantId, proposalId, workloadRtId, workloadCkTypeId, confirmedAt)))
        {
            logger?.LogWarning(
                "The installed chart version of confirmed proposal {ProposalId} (tenant {TenantId}) is not recorded: queue full",
                proposalId, tenantId);
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Several deploys may wait at the same time, at most MaxConcurrentWaits; each waits on its own.
        await foreach (var deploy in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            await _waits.WaitAsync(stoppingToken);
            _ = Task.Run(async () =>
            {
                try
                {
                    await RecordSafelyAsync(deploy, stoppingToken);
                }
                finally
                {
                    _waits.Release();
                }
            }, CancellationToken.None);
        }
    }

    private async Task RecordSafelyAsync(TrackedDeploy deploy, CancellationToken cancellationToken)
    {
        try
        {
            await RecordAsync(deploy, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown: the record keeps "Executed".
        }
        catch (Exception ex)
        {
            logger?.LogError(ex,
                "The installed chart version of confirmed proposal {ProposalId} (tenant {TenantId}) could not be recorded",
                deploy.ProposalId, deploy.TenantId);
        }
    }

    /// <summary>Waits for the operator's report of this deploy and writes it onto the record. Internal for tests.</summary>
    internal async Task RecordAsync(TrackedDeploy deploy, CancellationToken cancellationToken)
    {
        var deadline = deploy.ConfirmedAt + Timeout;
        string? version = null;
        string summary;
        var readFailed = false;
        while (true)
        {
            WorkloadDeployReport? report = null;
            var read = false;
            try
            {
                report = await readReport(deploy.TenantId, deploy.WorkloadRtId, deploy.WorkloadCkTypeId,
                    cancellationToken);
                read = true;
                // Only a failure of the last read can be blamed for the missing version.
                readFailed = false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One failed read (a database hiccup) does not end the wait; the deadline does.
                readFailed = true;
                logger?.LogWarning(ex,
                    "Reading workload {WorkloadRtId} for the installed chart version of proposal {ProposalId} failed; retrying",
                    deploy.WorkloadRtId, deploy.ProposalId);
            }

            var outcome = read ? Judge(report, deploy.ConfirmedAt) : null;
            if (outcome != null)
            {
                (version, summary) = outcome.Value;
                break;
            }

            if (_time.GetUtcNow() >= deadline)
            {
                summary = readFailed
                    ? $"{AgentProposals.ExecutedSummary}; the installed chart version could not be read within " +
                      $"{(int)Timeout.TotalSeconds} s"
                    : $"{AgentProposals.ExecutedSummary}; the operator reported no installed chart version within " +
                      $"{(int)Timeout.TotalSeconds} s";
                break;
            }

            await Task.Delay(_pollInterval, _time, cancellationToken);
        }

        await SaveAsync(deploy, version, summary, cancellationToken);
    }

    /// <summary>
    ///     The outcome a report shows for a deploy confirmed at <paramref name="confirmedAt" />, or null while it shows
    ///     none yet. Internal for tests.
    /// </summary>
    internal static (string? Version, string Summary)? Judge(WorkloadDeployReport? report, DateTimeOffset confirmedAt)
    {
        if (report == null)
        {
            return (null, $"{AgentProposals.ExecutedSummary}; the workload does not exist any more");
        }

        if (report.DeploymentState == Error)
        {
            return (null, $"{AgentProposals.ExecutedSummary}; the operator reported Error, nothing was installed");
        }

        // Only a Deployed report newer than the confirm belongs to this deploy; an older one is the previous deploy.
        if (report.DeploymentState != Deployed || report.LastSuccessfulStatusAt is not { } at || at < confirmedAt)
        {
            return null;
        }

        var version = report.DeployedChartVersion?.Trim();
        if (string.IsNullOrEmpty(version) || version.Length > MaxVersionLength || version.Any(char.IsControl))
        {
            return (null, $"{AgentProposals.ExecutedSummary}; Deployed, but the operator reported no installed chart version");
        }

        var name = report.ChartName?.Trim();
        var chart = string.IsNullOrEmpty(name) || name.Length > MaxChartNameLength || name.Any(char.IsControl)
            ? "chart"
            : $"chart {name}";
        return (version, $"{AgentProposals.ExecutedSummary}; installed {chart} {version}");
    }

    private async Task SaveAsync(TrackedDeploy deploy, string? version, string summary,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var stored = await store.GetAsync(deploy.TenantId, deploy.ProposalId, cancellationToken);
            if (stored?.Payload == null || stored.Status != AgentProposals.StatusExecuted)
            {
                return;
            }

            var payload = stored.Payload with { InstalledChartVersion = version, OutcomeSummary = summary };
            if (await store.TryUpdateAsync(deploy.TenantId, deploy.ProposalId, stored.RtVersion,
                    AgentProposals.StatusExecuted, payload, null, cancellationToken))
            {
                return;
            }
        }

        logger?.LogWarning(
            "The installed chart version of confirmed proposal {ProposalId} (tenant {TenantId}) was not saved after retries",
            deploy.ProposalId, deploy.TenantId);
    }

    /// <summary>The reader of the running service: the workload read as the system from the tenant's repository.</summary>
    internal static WorkloadDeployReportReader SystemReader(ISystemContext systemContext) =>
        async (tenantId, rtId, ckTypeId, _) =>
        {
            if (!OctoObjectId.TryParse(rtId, out var id))
            {
                return null;
            }

            var repository = await systemContext.FindTenantRepositoryAsync(tenantId);
            using var session = await repository.GetSessionAsync(RtSecurityContext.System);
            var entity = await repository.GetRtEntityByRtIdAsync(session,
                new RtEntityId(new RtCkId<CkTypeId>(ckTypeId), id));
            if (entity == null)
            {
                return null;
            }

            return new WorkloadDeployReport(
                AgentModel.ToInt(entity.GetAttributeValueOrDefault("DeploymentState")),
                ToTime(entity.GetAttributeValueOrDefault("LastSuccessfulStatusAt")),
                entity.GetAttributeValueOrDefault("DeployedChartVersion") as string,
                entity.GetAttributeValueOrDefault("ChartName") as string,
                entity.GetAttributeValueOrDefault("StatusMessage") as string);
        };

    private static DateTimeOffset? ToTime(object? value) => value switch
    {
        DateTimeOffset offset => offset,
        DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)),
        string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
            out var parsed) => parsed,
        _ => null
    };
}
