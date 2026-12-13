using System.ComponentModel;
using Meshmakers.Octo.Backend.McpServices.MethodClients.DataTransferObjects.System.Bot.v3;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Routing;
using Meshmakers.Octo.Backend.McpServices.Services;
using ModelContextProtocol.Server;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     Tenant backup tools — dump + restore via the Bot service. Mirrors octo-cli DumpTenant + RestoreTenant.
///     Both operations can move multi-GB files; uploads use the standard prepare_file_upload flow, downloads
///     produce a transfer id you fetch via GET /file-transfer/download with the id in the X-Transfer-Id header.
///     AB#10948: for the caller's home tenant both run through the asynchronous CK methods
///     <c>System.Bot/TenantRepository.Dump-1</c> / <c>Restore-1</c> (<see cref="BotRepositoryMethodCall" />, no poll of the
///     deprecated job status); another tenant and a service without the method use the job API as before.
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
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = ex.Message };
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

        try
        {
            // Upload once; the method and the job API both start from the tus upload id.
            var tusFileId = await bot.Client!.UploadRestoreFileWithTusAsync(targetTenantId, databaseName,
                upload.FilePath, oldDatabaseName);

            string? jobId = null;
            var detail = string.Empty;
            if (bot.HomeTenantClient != null)
            {
                var outcome = await BotRepositoryMethodCall.RunAsync(server, bot.HomeTenantClient,
                    client => client.RestoreAsync(tusFileId, databaseName, oldDatabaseName,
                        restoreArchiveData ? true : null),
                    TimeSpan.FromMinutes(waitTimeoutMinutes));
                if (!outcome.Unavailable)
                {
                    if (!outcome.IsSuccess)
                    {
                        return new JobStartedResponse
                        {
                            IsSuccess = false, TenantId = bot.TenantId, ErrorMessage = outcome.Error
                        };
                    }

                    jobId = outcome.Value?.JobId ?? string.Empty;
                    detail = DescribeRestoreResult(outcome.Value);
                    if (outcome.Value?.FailedArchiveCount > 0)
                    {
                        return new JobStartedResponse
                        {
                            IsSuccess = false, TenantId = bot.TenantId, JobId = jobId,
                            ErrorMessage = $"Tenant '{targetTenantId}' restored with failed archives; the tenant is not fully restored.{detail}"
                        };
                    }
                }
            }

            if (jobId == null)
            {
                var startResponse = await bot.Client.StartRestoreFromUploadAsync(targetTenantId, tusFileId,
                    databaseName, oldDatabaseName, restoreArchiveData);
                await JobPollingHelper.WaitForJobAsync(bot.Client, startResponse.JobId,
                    TimeSpan.FromMinutes(waitTimeoutMinutes));
                jobId = startResponse.JobId;
            }

            // Success — clean up the upload buffer.
            store.DeleteUpload(transferId);

            return new JobStartedResponse
            {
                IsSuccess = true,
                TenantId = bot.TenantId,
                JobId = jobId,
                Message =
                    $"Tenant '{targetTenantId}' restored from upload (job '{jobId}'). " +
                    $"Database '{databaseName}'" +
                    (oldDatabaseName != null ? $" (old: '{oldDatabaseName}')" : string.Empty) + "." + detail
            };
        }
        catch (Exception ex)
        {
            return new JobStartedResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>The counts of a Restore-1 result and what to do about them (AB#10948).</summary>
    internal static string DescribeRestoreResult(RtRepositoryRestoreResultRecordDto? result)
    {
        if (result == null)
        {
            return string.Empty;
        }

        var text = $" Archives: {result.ArchiveCount ?? 0}, failed: {result.FailedArchiveCount ?? 0}, secrets to re-enter: {result.SecretsToReEnterCount ?? 0}.";
        if (result.ClearCacheRequired == true)
        {
            text += " The services may not have set the restored tenant up: run ClearCache for the tenant.";
        }

        return text;
    }
}
