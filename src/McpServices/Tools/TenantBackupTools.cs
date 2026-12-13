using System.ComponentModel;
using System.Net;
using Meshmakers.Octo.Backend.McpServices.MethodClients.DataTransferObjects.System.Bot.v3;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Routing;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using ModelContextProtocol.Server;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     Tenant backup tools — dump + restore via the Bot service. Mirrors octo-cli DumpTenant + RestoreTenant.
///     Both operations can move multi-GB files; uploads use the standard prepare_file_upload flow, downloads
///     produce a transfer id you fetch via GET /file-transfer/download with the id in the X-Transfer-Id header.
///     AB#10948: for the caller's home tenant the dump runs through the asynchronous CK method
///     <c>System.Bot/TenantRepository.Dump-1</c> (<see cref="BotRepositoryMethodCall" />, no poll of the deprecated job
///     status); another tenant and a service without the method use the job API as before. AB#10950: the restore of the
///     home tenant runs through <c>Restore-1</c> (tus upload, then the method) and reports the failed archives, rollups not
///     checked and warnings. While it replaces the home tenant the asset repository answers the operation poll with 404
///     "Tenant '&lt;id&gt;' does not exist."; the wait reads through exactly that answer, bounded in time
///     (<see cref="Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods.CkOperationWaitOptions.ReadFailureTolerance" />),
///     and the end still comes only from the operation.
/// </summary>
[McpServerToolType]
public sealed class TenantBackupTools
{
    /// <summary>Dump a tenant — starts the dump job, waits for completion, publishes the result as a download.</summary>
    [McpServerTool(Name = "dump_tenant")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Create a dump of a tenant's data and publish it as a downloadable .tar.gz file. Waits for the dump " +
        "job to complete (default 30 min) then registers the file for download. " +
        "GET /file-transfer/download with the transferId in the X-Transfer-Id header and the transferKey of the result in the X-Transfer-Key header (one use, a few minutes) or the bearer token of this connection to fetch. When includeArchiveData=true the backup also includes " +
        "all archives' CrateDB rows — the result is a larger '.octobak.zip' file instead of a plain .tar.gz. " +
        "Equivalent to octo-cli DumpTenant.")]
    public static async Task<FileDownloadResponse> DumpTenant(
        McpServer server,
        [Description("Tenant ID to dump.")] string targetTenantId,
        [Description("Optional file name for the download (default '{tenant}-dump.tar.gz').")] string? fileName = null,
        [Description(
            "Include all archives' CrateDB rows in the backup. When true the result is a larger '.octobak.zip' " +
            "file. Default false (plain .tar.gz, MongoDB only).")]
        bool includeArchiveData = false,
        [Description("Wait timeout in minutes (default 30).")] int waitTimeoutMinutes = 30,
        [Description("Calling/system tenant context. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(targetTenantId))
        {
            return new FileDownloadResponse
            {
                IsSuccess = false,
                ErrorMessage = "targetTenantId is required."
            };
        }

        var bot = await BotClientContext.TryBuildAsync(server, tenantId, targetTenantId);
        if (bot.Error != null)
        {
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = bot.Error };
        }

        try
        {
            string? jobId = null;
            if (bot.HomeTenantClient != null)
            {
                var outcome = await BotRepositoryMethodCall.RunAsync(server, bot.HomeTenantClient,
                    client => client.DumpAsync(includeArchiveData ? true : null),
                    TimeSpan.FromMinutes(waitTimeoutMinutes));
                if (!outcome.Unavailable)
                {
                    if (!outcome.IsSuccess)
                    {
                        return new FileDownloadResponse
                        {
                            IsSuccess = false, TenantId = bot.TenantId, ErrorMessage = outcome.Error
                        };
                    }

                    jobId = outcome.Value?.JobId;
                    if (string.IsNullOrWhiteSpace(jobId))
                    {
                        return new FileDownloadResponse
                        {
                            IsSuccess = false, TenantId = bot.TenantId,
                            ErrorMessage = $"The dump operation '{outcome.OperationId}' succeeded without a job id."
                        };
                    }
                }
            }

            if (jobId == null)
            {
                var startResponse = await bot.Client!.StartDumpRepositoryAsync(targetTenantId, includeArchiveData);
                await JobPollingHelper.WaitForJobAsync(bot.Client, startResponse.JobId,
                    TimeSpan.FromMinutes(waitTimeoutMinutes));
                jobId = startResponse.JobId;
            }

            var effectiveFileName = string.IsNullOrWhiteSpace(fileName)
                ? $"{targetTenantId}-dump.tar.gz"
                : fileName!;

            var store = server.Services!.GetRequiredService<IFileTransferStore>();
            var tempPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}_{effectiveFileName}");

            await bot.Client!.DownloadDumpToFileAsync(targetTenantId, jobId, tempPath);
            var handout = FileTransferHandout.RegisterDownload(server, store, tempPath, effectiveFileName);
            if (handout == null)
            {
                return new FileDownloadResponse { IsSuccess = false, TenantId = bot.TenantId, ErrorMessage = FileTransferHandout.OwnerRequiredError };
            }

            var downloadId = handout.TransferId;
            var size = new FileInfo(tempPath).Length;

            return new FileDownloadResponse
            {
                IsSuccess = true,
                TenantId = bot.TenantId,
                TransferId = downloadId,
                DownloadUrlPath = FileTransferRoutes.DownloadPath,
                TransferIdHeader = FileTransferRoutes.TransferIdHeader,
                TransferKey = handout.Key.Key,
                TransferKeyHeader = FileTransferRoutes.TransferKeyHeader,
                TransferKeyExpiresAtUtc = handout.Key.ExpiresAtUtc,
                FileName = effectiveFileName,
                SizeBytes = size,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30),
                Message =
                    $"Dump of tenant '{targetTenantId}' ready ({size:N0} bytes). " +
                    $"{FileTransferRoutes.DownloadInstruction(downloadId)} to fetch."
            };
        }
        catch (Exception ex)
        {
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = ErrorTextRedactor.Redact(ex.Message) };
        }
    }

    /// <summary>Restore a tenant from an uploaded dump. Destructive: requires confirm.</summary>
    [McpServerTool(Name = "restore_tenant")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Restore a tenant from an uploaded dump file. Call prepare_file_upload first, PUT the .tar.gz to the " +
        "returned URL, then invoke this tool with the transferId. DESTRUCTIVE — overwrites tenant data. " +
        "Requires confirm=true. Uses TUS resumable upload from server side. When restoreArchiveData=true the " +
        "archives' CrateDB rows are restored too (no-op on a plain .tar.gz that has none); archives whose " +
        "schema doesn't match the target are skipped and reported, and archives are restored to their " +
        "backed-up state. Equivalent to octo-cli RestoreTenant.")]
    public static async Task<JobStartedResponse> RestoreTenant(
        McpServer server,
        [Description("Transfer id from prepare_file_upload (the dump file).")] string transferId,
        [Description("Target tenant ID to restore into.")] string targetTenantId,
        [Description("Database name to restore.")] string databaseName,
        [Description("Optional original database name (when restoring under a different name).")]
        string? oldDatabaseName = null,
        [Description(
            "Restore the archives' CrateDB rows in addition to MongoDB data. No-op on a plain .tar.gz; " +
            "archives whose schema doesn't match the target are skipped and reported. Default false.")]
        bool restoreArchiveData = false,
        [Description("Must be true to actually restore.")] bool confirm = false,
        [Description("Wait timeout in minutes (default 30).")] int waitTimeoutMinutes = 30,
        [Description("Calling/system tenant context. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(transferId) ||
            string.IsNullOrWhiteSpace(targetTenantId) ||
            string.IsNullOrWhiteSpace(databaseName))
        {
            return new JobStartedResponse
            {
                IsSuccess = false,
                ErrorMessage = "transferId, targetTenantId and databaseName are required."
            };
        }

        if (!confirm)
        {
            return new JobStartedResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Refusing to restore tenant '{targetTenantId}' without confirm=true."
            };
        }

        var store = server.Services!.GetRequiredService<IFileTransferStore>();
        var upload = store.GetUpload(transferId, McpSessionContext.GetFileTransferOwner(server));
        if (upload == null)
        {
            return new JobStartedResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Upload '{transferId}' not found or expired."
            };
        }

        var bot = await BotClientContext.TryBuildAsync(server, tenantId, targetTenantId);
        if (bot.Error != null)
        {
            return new JobStartedResponse { IsSuccess = false, ErrorMessage = bot.Error };
        }

        var (viaMethod, stagedTusFileId) = await TryRestoreThroughMethodAsync(server, bot, upload.FilePath,
            targetTenantId, databaseName, oldDatabaseName, restoreArchiveData, TimeSpan.FromMinutes(waitTimeoutMinutes));
        if (viaMethod != null)
        {
            if (viaMethod.IsSuccess)
            {
                store.DeleteUpload(transferId);
            }

            return viaMethod;
        }

        try
        {
            // Without the method: the job API, with the upload the method path already made (a backup can be several GB).
            var startResponse = stagedTusFileId != null
                ? await bot.Client!.StartRestoreFromUploadAsync(targetTenantId, stagedTusFileId, databaseName,
                    oldDatabaseName, restoreArchiveData)
                : await bot.Client!.RestoreRepositoryWithTusAsync(
                    targetTenantId, databaseName, upload.FilePath, oldDatabaseName,
                    restoreArchiveData: restoreArchiveData);

            await JobPollingHelper.WaitForJobAsync(bot.Client, startResponse.JobId,
                TimeSpan.FromMinutes(waitTimeoutMinutes));

            // Success — clean up the upload buffer.
            store.DeleteUpload(transferId);

            return new JobStartedResponse
            {
                IsSuccess = true,
                TenantId = bot.TenantId,
                JobId = startResponse.JobId,
                Message =
                    $"Tenant '{targetTenantId}' restored from upload (job '{startResponse.JobId}'). " +
                    $"Database '{databaseName}'" +
                    (oldDatabaseName != null ? $" (old: '{oldDatabaseName}')" : string.Empty) + "."
            };
        }
        catch (Exception ex)
        {
            return new JobStartedResponse { IsSuccess = false, ErrorMessage = ErrorTextRedactor.Redact(ex.Message) };
        }
    }

    /// <summary>
    ///     AB#10950: restores the caller's home tenant through <c>Restore-1</c>. Returns no response when the job API has to
    ///     run: another tenant, a bot without the tenant tus route (404/405 on the upload; nothing staged) or a service
    ///     without the method (the staged upload id is returned, so the job API does not upload again). The wait tolerates
    ///     only the 404 "Tenant '&lt;targetTenantId&gt;' does not exist." of the restore window, bounded in time.
    /// </summary>
    private static async Task<(JobStartedResponse? Response, string? StagedTusFileId)> TryRestoreThroughMethodAsync(
        McpServer server, BotClientContext bot, string filePath, string targetTenantId, string databaseName,
        string? oldDatabaseName, bool restoreArchiveData, TimeSpan timeout)
    {
        if (bot.HomeTenantClient == null || bot.Client == null ||
            !string.Equals(bot.TenantId, targetTenantId, StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        string tusFileId;
        try
        {
            tusFileId = await bot.Client.UploadRestoreFileWithTusAsync(targetTenantId, databaseName, filePath,
                oldDatabaseName);
        }
        catch (ServiceClientResultException ex) when (ex.HttpStatusCode is HttpStatusCode.NotFound
                                                          or HttpStatusCode.MethodNotAllowed)
        {
            return (null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (new JobStartedResponse
            {
                IsSuccess = false,
                ErrorMessage = ErrorTextRedactor.Redact($"The upload to the bot service failed: {ex.Message}")
            }, null);
        }

        var outcome = await BotRepositoryMethodCall.RunAsync(server, bot.HomeTenantClient,
            client => client.RestoreAsync(tusFileId: tusFileId, databaseName: databaseName,
                oldDatabaseName: oldDatabaseName, restoreArchiveData: restoreArchiveData ? true : null),
            timeout,
            toleratedReadFailure: e => CkOperationReadFailures.IsTenantDoesNotExist(e, targetTenantId));
        if (outcome.Unavailable)
        {
            return (null, tusFileId);
        }

        if (!outcome.IsSuccess)
        {
            return (new JobStartedResponse
            {
                IsSuccess = false, TenantId = bot.TenantId, OperationId = outcome.OperationId,
                ErrorMessage = outcome.Error
            }, null);
        }

        var result = outcome.Value;
        return (new JobStartedResponse
        {
            IsSuccess = true,
            TenantId = bot.TenantId,
            JobId = result?.JobId,
            OperationId = outcome.OperationId,
            Message = $"Tenant '{targetTenantId}' restored from upload (operation '{outcome.OperationId}', job " +
                      $"'{result?.JobId}'). Database '{databaseName}'" +
                      (oldDatabaseName != null ? $" (old: '{oldDatabaseName}')" : string.Empty) + "." +
                      RestoreDetails(result)
        }, null);
    }

    /// <summary>What the job API reports beyond "succeeded": failed archives, rollups not checked, warnings (redacted).</summary>
    internal static string RestoreDetails(RtRepositoryRestoreResultRecordDto? result)
    {
        if (result == null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var archive in result.FailedArchives ?? [])
        {
            parts.Add($"Archive '{archive.ArchiveRtId}' failed: {archive.Reason ?? "no reason given"}");
        }

        foreach (var rollup in result.NotCheckedRollups ?? [])
        {
            parts.Add($"Rollup '{rollup.RollupRtId}' not checked{(rollup.IsBlocking == false ? " (info)" : string.Empty)} " +
                      $"[{rollup.Cause}]: {rollup.Reason ?? "no reason given"}");
        }

        foreach (var warning in result.Warnings ?? [])
        {
            parts.Add($"Warning: {warning}");
        }

        return parts.Count == 0 ? string.Empty : " " + ErrorTextRedactor.Redact(string.Join(" ", parts));
    }
}
