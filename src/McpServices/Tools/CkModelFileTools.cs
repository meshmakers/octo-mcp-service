using System.ComponentModel;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Routing;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Services.Infrastructure.Services;
using ModelContextProtocol.Server;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     File-based CK model + runtime model import/export tools. Mirrors octo-cli
///     ImportConstructionKitModel, ImportRuntimeModel, ExportRtByQuery, ExportRtByDeepGraph.
///     Imports wait for the job synchronously (default 10 min); exports also wait, then publish the file via
///     the file-transfer download endpoint.
/// </summary>
[McpServerToolType]
public sealed class CkModelFileTools
{
    /// <summary>
    ///     Import a Construction Kit model: compiled (YAML, JSON, or zipped variant) or the source ConstructionKit/ folder
    ///     (compiled by the asset repository). The draft is an upload (<paramref name="transferId" />) or, for MCP-only
    ///     clients, inline (<paramref name="files" />) in the form <c>validate_ck_model</c> accepts.
    /// </summary>
    [McpServerTool(Name = "import_ck_model")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Import a CK model into the target tenant. Pass the draft in exactly one way, the same two ways " +
        "validate_ck_model accepts: inline as files (name/content pairs, names relative to ConstructionKit/, e.g. " +
        "ckModel.yaml, types/pump.yaml; or one compiled model file), up to 1 MiB (1048576 bytes of UTF-8 content) " +
        "and 2000 files - the default for clients without an HTTP client; or, for larger drafts, call " +
        "prepare_file_upload, PUT the file to the returned URL and pass the transferId. An inline draft over the " +
        "limit is refused with errorCode InlineDraftTooLarge (message 148). Accepted content: (1) a single compiled " +
        "YAML built by the CK MSBuild task (typically at bin/<config>/net11.0/octo-ck-libraries/<Project>/" +
        "out/ck-<modelname>-<major>.yaml) — this is the easiest path from a `dotnet build` of a CK project; " +
        "(2) a single compiled JSON in the same catalog format as ~/.octo/local-catalog files; (3) a zip " +
        "of such a compiled model (upload only); (4) the source ConstructionKit/ folder (the folder with " +
        "ckModel.yaml; inline as its files, or uploaded as a zip) — the same draft validate_ck_model accepts: it " +
        "is compiled the same way and the compiled model is imported; compile errors fail the call before " +
        "anything is queued, with errorCode CK_MODEL_COMPILE_FAILED and the findings validate_ck_model reports in " +
        "errors/warnings (messageNumber, file relative to ConstructionKit/, elementPath, message). A draft that " +
        "holds ckModel.yaml is always treated as source. Validate a draft with validate_ck_model first. " +
        "The model's `dependencies` must already be loaded in the target " +
        "tenant or the job fails — for service-managed deps (System.Communication / StreamData / Reporting " +
        "/ UI / Ai) use enable_<feature> tools, for catalog deps use import_ck_from_catalog. " +
        "Equivalent to octo-cli ImportConstructionKitModel. " +
        "Requires the tenant role DataModelManagement (AB#8529); without it the call fails with ErrorCode " +
        "DataModelManagementRequired.")]
    public static async Task<CkModelImportResponse> ImportCkModel(
        McpServer server,
        [Description("Transfer id from prepare_file_upload (file name ending .zip, .yaml or .json). Omit when the " +
                     "draft is passed inline.")]
        string? transferId = null,
        [Description("Inline draft: the files of the ConstructionKit/ folder as name/content pairs (or one compiled " +
                     "model file). At most 1 MiB of content and 2000 files. Omit when a transferId is passed.")]
        List<CkDraftFileDto>? files = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null,
        [Description("Wait timeout in minutes (default 10).")] int waitTimeoutMinutes = 10)
    {
        var hasUpload = !string.IsNullOrWhiteSpace(transferId);
        var hasFiles = files is { Count: > 0 };
        if (hasUpload == hasFiles)
        {
            return new CkModelImportResponse
            {
                IsSuccess = false,
                ErrorMessage = hasUpload
                    ? "Pass the draft in exactly one way: transferId or files."
                    : "transferId is required, or pass the draft inline as files."
            };
        }

        IFileTransferStore? store = null;
        string filePath;
        string? uploadFileName = null;
        if (hasUpload)
        {
            store = server.Services!.GetRequiredService<IFileTransferStore>();
            var upload = store.GetUpload(transferId!, McpSessionContext.GetFileTransferOwner(server));
            if (upload == null)
            {
                return new CkModelImportResponse
                {
                    IsSuccess = false,
                    ErrorMessage = $"Upload '{transferId}' not found or expired."
                };
            }

            filePath = upload.FilePath;
            uploadFileName = upload.FileName;
        }
        else
        {
            filePath = string.Empty; // staged below, after the authentication check
        }

        // Authentication before an inline draft is staged, so an unauthenticated call writes nothing.
        var asset = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (asset.Error != null)
        {
            return new CkModelImportResponse { IsSuccess = false, ErrorMessage = asset.Error };
        }

        string? inlinePath = null;
        try
        {
            if (!hasUpload)
            {
                var staged = CkDraftInlinePackager.Stage(files!, "import_ck_model");
                if (staged.FilePath == null)
                {
                    return new CkModelImportResponse
                    {
                        IsSuccess = false,
                        ErrorCode = staged.ErrorCode,
                        ErrorMessage = staged.ErrorMessage,
                        Errors = staged.Finding == null ? [] : [staged.Finding]
                    };
                }

                filePath = inlinePath = staged.FilePath;
            }

            var bot = await BotClientContext.TryBuildAsync(server, tenantId, null, methodsForResolvedTenant: true);
            if (bot.Error != null)
            {
                return new CkModelImportResponse { IsSuccess = false, ErrorMessage = bot.Error };
            }

            // AB#10950: ImportCk-1 first; the REST import only when the method cannot run (older bot, other tenant).
            var viaMethod = await BotImportMethods.TryImportCkAsync(server, bot, filePath,
                uploadFileName ?? Path.GetFileName(filePath),
                TimeSpan.FromMinutes(waitTimeoutMinutes));
            if (viaMethod != null)
            {
                if (viaMethod.IsSuccess && hasUpload)
                {
                    store!.DeleteUpload(transferId!);
                }

                return ToCkImportResponse(viaMethod, asset.TenantId);
            }

            try
            {
                var jobId = await asset.Client!.ImportCkModelAsync(asset.TenantId!, filePath);
                await JobPollingHelper.WaitForJobAsync(bot.Client!, jobId, TimeSpan.FromMinutes(waitTimeoutMinutes));

                // Successful → clean up the upload buffer (an inline draft is deleted below in any case).
                if (hasUpload)
                {
                    store!.DeleteUpload(transferId!);
                }

                return new CkModelImportResponse
                {
                    IsSuccess = true,
                    TenantId = asset.TenantId,
                    JobId = jobId,
                    Message = $"CK model import completed (job '{jobId}')."
                };
            }
            catch (Exception ex)
            {
                var problem = ServiceProblemMessage.From(ex);
                var response = new CkModelImportResponse
                {
                    IsSuccess = false,
                    ErrorMessage = problem.Message,
                    ErrorCode = problem.Code
                };
                if (CkModelCompileFindings.TryRead(ex, out var errors, out var warnings))
                {
                    response.Errors = errors;
                    response.Warnings = warnings;
                }

                return response;
            }
        }
        finally
        {
            // An inline draft lives only for this call; a refused upload is kept for a fix and a retry.
            CkDraftInlinePackager.TryDelete(inlinePath);
        }
    }

    /// <summary>
    ///     AB#10950: the answer of an import through <c>ImportCk-1</c>, with the compile findings of
    ///     <c>CK_MODEL_COMPILE_FAILED</c> in <c>errors</c>/<c>warnings</c> exactly as after the REST refusal.
    /// </summary>
    internal static CkModelImportResponse ToCkImportResponse(BotImportOutcome outcome, string? tenantId)
    {
        if (outcome.IsSuccess)
        {
            return new CkModelImportResponse
            {
                IsSuccess = true,
                TenantId = tenantId,
                JobId = outcome.JobId,
                Message = $"CK model import completed (job '{outcome.JobId}', operation '{outcome.OperationId}')."
            };
        }

        var response = new CkModelImportResponse
        {
            IsSuccess = false, TenantId = tenantId, ErrorCode = outcome.ErrorCode, ErrorMessage = outcome.ErrorMessage
        };
        if (outcome.CompileFailure is { } failed)
        {
            response.ErrorMessage = ErrorTextRedactor.Redact(failed.Detail ?? outcome.ErrorMessage ?? failed.Message);
            response.Errors = failed.Errors.ToList();
            response.Warnings = failed.Warnings.ToList();
        }

        return response;
    }

    /// <summary>
    ///     Import a runtime model: an uploaded file (YAML, JSON, or zipped variant; prepare_file_upload first) or, for
    ///     MCP-only clients such as agents, inline as <paramref name="content" /> (AB#10273).
    /// </summary>
    [McpServerTool(Name = "import_runtime_model")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Import a runtime model. Pass it in exactly one way: inline as content (the runtime model YAML, or JSON with " +
        "format 'json'), up to 1 MiB (1048576 bytes of UTF-8) - the way for clients without an HTTP client, such as " +
        "agents; or call prepare_file_upload, PUT the file to the returned URL and pass the transferId. Accepted " +
        "content: a single runtime model YAML (with `$schema: https://schemas.meshmakers.cloud/runtime-model.schema.json` " +
        "and an `entities:` list), the equivalent JSON, or (upload only) a zip containing one such file. importStrategy " +
        "controls whether existing entities are replaced ('Upsert') or rejected ('InsertOnly'). Equivalent " +
        "to octo-cli ImportRuntimeModel. A file that writes System.Ai KnowledgePage, KnowledgePageVersion (or a type derived from them) or the " +
        "knowledge associations (LinksTo, GeneratedFrom, VersionOf) is refused with error code " +
        "GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL and nothing is imported: write knowledge pages with the knowledge tools. " +
        ToolFormatExamples.RuntimeModelRules + ToolFormatExamples.RuntimeModel)]
    public static async Task<JobStartedResponse> ImportRuntimeModel(
        McpServer server,
        [Description("Transfer id from prepare_file_upload. Omit when the runtime model is passed inline as content.")]
        string? transferId = null,
        [Description("Import strategy: 'InsertOnly' or 'Upsert'.")] ImportStrategyDto importStrategy = ImportStrategyDto.InsertOnly,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null,
        [Description("Wait timeout in minutes (default 10).")] int waitTimeoutMinutes = 10,
        [Description("Inline runtime model (YAML, or JSON with format 'json'), at most 1 MiB. Omit when a transferId is " +
                     "passed.")]
        string? content = null,
        [Description("Format of the inline content: 'yaml' (default) or 'json'.")] string? format = null)
    {
        // AB#8568: knowledge pages, versions and their links are written only through the knowledge tools.
        var precheck = new ImportPrecheck(KnowledgeImportPrecheckAsync, KnowledgeImportCheckFailed);
        var opName = $"Runtime model import ({importStrategy})";

        Task<string> SdkCall(Sdk.ServiceClient.AssetRepositoryServices.System.IAssetServicesClient asset, string tid,
            string path) => asset.ImportRtModelAsync(tid, importStrategy, path);

        // AB#10950: ImportRt-1 on the checked snapshot first; the REST import only when the method cannot run.
        Task<BotImportOutcome?> MethodCall(BotClientContext bot, string path) =>
            BotImportMethods.TryImportRtAsync(server, bot, path, importStrategy == ImportStrategyDto.Upsert,
                TimeSpan.FromMinutes(waitTimeoutMinutes));

        var hasUpload = !string.IsNullOrWhiteSpace(transferId);
        var hasContent = !string.IsNullOrWhiteSpace(content);
        if (hasUpload == hasContent)
        {
            return new JobStartedResponse
            {
                IsSuccess = false,
                ErrorMessage = hasUpload
                    ? "Pass the runtime model in exactly one way: transferId or content."
                    : "transferId is required, or pass the runtime model inline as content."
            };
        }

        if (hasUpload)
        {
            return await RunImport(server, transferId!, tenantId, waitTimeoutMinutes, SdkCall, MethodCall, opName,
                precheck);
        }

        // AB#10273: inline content goes through the same check and import as an upload, from a private file of the call.
        var extension = (format ?? "yaml").Trim().ToLowerInvariant() switch
        {
            "yaml" or "yml" => ".yaml",
            "json" => ".json",
            _ => null
        };
        if (extension == null)
        {
            return new JobStartedResponse { IsSuccess = false, ErrorMessage = "format must be 'yaml' or 'json'." };
        }

        if (System.Text.Encoding.UTF8.GetByteCount(content!) > InlineRuntimeModelMaxBytes)
        {
            return new JobStartedResponse
            {
                IsSuccess = false,
                ErrorMessage = $"The inline runtime model is larger than {InlineRuntimeModelMaxBytes} bytes; upload it " +
                               "with prepare_file_upload instead."
            };
        }

        var asset = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (asset.Error != null)
        {
            return new JobStartedResponse { IsSuccess = false, ErrorMessage = asset.Error };
        }

        DirectoryInfo? directory = null;
        try
        {
            string path;
            try
            {
                directory = PrivateTempDirectory.Create(ImportSnapshotDirectoryPrefix);
                path = Path.Combine(directory.FullName, "inline" + extension);
                await File.WriteAllTextAsync(path, content);
            }
            catch (Exception ex)
            {
                server.Services?.GetService<ILoggerFactory>()?.CreateLogger<CkModelFileTools>()
                    .LogWarning(ex, "Inline runtime model for tenant {TenantId} could not be staged for the import check",
                        asset.TenantId);
                return precheck.Failed();
            }

            if (await precheck.CheckAsync(server, asset.TenantId!, path) is { } refusal)
            {
                return refusal;
            }

            var bot = await BotClientContext.TryBuildAsync(server, tenantId, null, methodsForResolvedTenant: true);
            if (bot.Error != null)
            {
                return new JobStartedResponse { IsSuccess = false, ErrorMessage = bot.Error };
            }

            if (await MethodCall(bot, path) is { } viaMethod)
            {
                return ToJobResponse(viaMethod, asset.TenantId, opName);
            }

            try
            {
                var jobId = await SdkCall(asset.Client!, asset.TenantId!, path);
                await JobPollingHelper.WaitForJobAsync(bot.Client!, jobId, TimeSpan.FromMinutes(waitTimeoutMinutes));
                return new JobStartedResponse
                {
                    IsSuccess = true,
                    TenantId = asset.TenantId,
                    JobId = jobId,
                    Message = $"{opName} completed (job '{jobId}')."
                };
            }
            catch (Exception ex)
            {
                var problem = ServiceProblemMessage.From(ex);
                return new JobStartedResponse { IsSuccess = false, ErrorMessage = problem.Message, ErrorCode = problem.Code };
            }
        }
        finally
        {
            if (directory != null)
            {
                PrivateTempDirectory.TryDelete(directory.FullName);
            }
        }
    }

    /// <summary>AB#10950: the answer of an import through an asynchronous bot method.</summary>
    internal static JobStartedResponse ToJobResponse(BotImportOutcome outcome, string? tenantId, string opName) =>
        outcome.IsSuccess
            ? new JobStartedResponse
            {
                IsSuccess = true, TenantId = tenantId, JobId = outcome.JobId,
                Message = $"{opName} completed (job '{outcome.JobId}', operation '{outcome.OperationId}')."
            }
            : new JobStartedResponse
            {
                IsSuccess = false, TenantId = tenantId, ErrorCode = outcome.ErrorCode, ErrorMessage = outcome.ErrorMessage
            };

    /// <summary>Inline runtime model content at most (UTF-8 bytes), as the inline CK model draft (AB#10273).</summary>
    internal const int InlineRuntimeModelMaxBytes = 1024 * 1024;

    /// <summary>
    ///     A check that runs on the uploaded file before it is sent to the service. <see cref="Failed" /> is the refusal
    ///     when the file cannot even be prepared for the check (fail closed).
    /// </summary>
    internal sealed record ImportPrecheck(
        Func<McpServer, string, string, Task<JobStartedResponse?>> CheckAsync,
        Func<JobStartedResponse> Failed);

    private static JobStartedResponse KnowledgeImportCheckFailed() => new()
    {
        IsSuccess = false,
        ErrorCode = KnowledgeWriteRefusal.Code,
        ErrorMessage = KnowledgeWriteRefusal.ImportCheckFailedMessage
    };

    /// <summary>
    ///     AB#8568: refuses a runtime model that writes knowledge pages, versions or their links, judged on the decoded
    ///     ids against the target tenant's CK types (<see cref="KnowledgeImportCheck" />). Fail closed: a file that cannot
    ///     be read or checked is refused with a generic message; the exception stays in the server log.
    /// </summary>
    internal static async Task<JobStartedResponse?> KnowledgeImportPrecheckAsync(McpServer server, string tenantId,
        string filePath)
    {
        string? refusal;
        try
        {
            var services = server.Services!;
            var ckCache = services.GetRequiredService<ICkCacheService>();
            var tenantRepository = await services.GetRequiredService<ITenantResolutionService>()
                .GetTenantRepositoryAsync(tenantId);
            await tenantRepository.LoadCacheForTenantAsync(ckCache);
            refusal = await new KnowledgeImportCheck(services.GetRequiredService<IRtJsonSerializer>(), ckCache,
                    tenantRepository.TenantId)
                .FindRefusalAsync(filePath);
        }
        catch (Exception ex)
        {
            server.Services?.GetService<ILoggerFactory>()?.CreateLogger<CkModelFileTools>()
                .LogWarning(ex, "Runtime model upload for tenant {TenantId} could not be checked for knowledge types",
                    tenantId);
            refusal = KnowledgeWriteRefusal.ImportCheckFailedMessage;
        }

        return refusal == null
            ? null
            : new JobStartedResponse { IsSuccess = false, ErrorCode = KnowledgeWriteRefusal.Code, ErrorMessage = refusal };
    }

    /// <summary>Export runtime entities matched by a query. Returns a downloadable file via downloadId.</summary>
    [McpServerTool(Name = "export_runtime_model_by_query")]
    [Description(
        "Export runtime entities matched by a query to a zip file. Waits for the export job to complete, then " +
        "returns a transferId — GET /file-transfer/download with the transferId in the X-Transfer-Id header and the transferKey of the result in the X-Transfer-Key header (one use, a few minutes) or the bearer token of this connection. Equivalent to " +
        "octo-cli ExportRtByQuery.")]
    public static async Task<FileDownloadResponse> ExportRuntimeModelByQuery(
        McpServer server,
        [Description("Query runtime ID identifying which entities to export.")] string queryId,
        [Description("Logical file name for the download (default 'export.zip').")] string fileName = "export.zip",
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null,
        [Description("Wait timeout in minutes (default 10).")] int waitTimeoutMinutes = 10)
    {
        if (string.IsNullOrWhiteSpace(queryId))
        {
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = "queryId is required." };
        }

        var asset = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (asset.Error != null)
        {
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = asset.Error };
        }

        var bot = await BotClientContext.TryBuildAsync(server, tenantId);
        if (bot.Error != null)
        {
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = bot.Error };
        }

        try
        {
            var jobId = await asset.Client!.ExportRtModelByQueryAsync(asset.TenantId!, new OctoObjectId(queryId));
            await JobPollingHelper.WaitForJobAsync(bot.Client!, jobId,
                TimeSpan.FromMinutes(waitTimeoutMinutes));

            return await PublishJobDownload(server, bot.Client!, asset.TenantId!, jobId, fileName,
                opName: $"Runtime export by query '{queryId}'");
        }
        catch (Exception ex)
        {
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Export the deep graph starting at given runtime ids of a given CK type.</summary>
    [McpServerTool(Name = "export_runtime_model_by_deep_graph")]
    [Description(
        "Export the deep graph starting from the given runtime IDs of a CK type to a zip file. Waits for the " +
        "export job, returns a transferId — GET /file-transfer/download with the transferId in the X-Transfer-Id header " +
        "and the transferKey of the result in the X-Transfer-Key header (one use, a few minutes) or the bearer token of this connection. Equivalent to octo-cli ExportRtByDeepGraph.")]
    public static async Task<FileDownloadResponse> ExportRuntimeModelByDeepGraph(
        McpServer server,
        [Description("List of starting runtime IDs.")] List<string> originRtIds,
        [Description("Construction Kit type ID of the starting entities (e.g. 'MyNs-1.0.0/MyType-1.0.0').")]
        string originCkTypeId,
        [Description("Logical file name for the download (default 'export.zip').")] string fileName = "export.zip",
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null,
        [Description("Wait timeout in minutes (default 10).")] int waitTimeoutMinutes = 10)
    {
        if (originRtIds == null || originRtIds.Count == 0 || string.IsNullOrWhiteSpace(originCkTypeId))
        {
            return new FileDownloadResponse
            {
                IsSuccess = false,
                ErrorMessage = "originRtIds (non-empty) and originCkTypeId are required."
            };
        }

        var asset = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (asset.Error != null)
        {
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = asset.Error };
        }

        var bot = await BotClientContext.TryBuildAsync(server, tenantId);
        if (bot.Error != null)
        {
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = bot.Error };
        }

        try
        {
            var ids = originRtIds.Select(s => new OctoObjectId(s)).ToList();
            var ckTypeId = new RtCkId<CkTypeId>(originCkTypeId);

            var jobId = await asset.Client!.ExportRtModelByDeepGraphAsync(asset.TenantId!, ids, ckTypeId);
            await JobPollingHelper.WaitForJobAsync(bot.Client!, jobId,
                TimeSpan.FromMinutes(waitTimeoutMinutes));

            return await PublishJobDownload(server, bot.Client!, asset.TenantId!, jobId, fileName,
                opName: $"Runtime export by deep graph ({originRtIds.Count} root(s))");
        }
        catch (Exception ex)
        {
            return new FileDownloadResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    private static async Task<JobStartedResponse> RunImport(
        McpServer server, string transferId, string? tenantId, int waitTimeoutMinutes,
        Func<Sdk.ServiceClient.AssetRepositoryServices.System.IAssetServicesClient, string, string, Task<string>> sdkCall,
        Func<BotClientContext, string, Task<BotImportOutcome?>> methodCall, string opName, ImportPrecheck precheck)
    {
        if (string.IsNullOrWhiteSpace(transferId))
        {
            return new JobStartedResponse { IsSuccess = false, ErrorMessage = "transferId is required." };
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

        var asset = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (asset.Error != null)
        {
            return new JobStartedResponse { IsSuccess = false, ErrorMessage = asset.Error };
        }

        // AB#8568 (CWE-367): the upload slot stays writable for a PUT that started before the upload completed, so the
        // check and the import never read the slot itself. Both run on one private snapshot the PUT route cannot reach.
        return await CheckAndImportSnapshotAsync(upload.FilePath, upload.FileName,
            path => precheck.CheckAsync(server, asset.TenantId!, path), ImportFileAsync,
            ex =>
            {
                server.Services?.GetService<ILoggerFactory>()?.CreateLogger<CkModelFileTools>()
                    .LogWarning(ex, "Upload for tenant {TenantId} could not be copied for the import check",
                        asset.TenantId);
                return precheck.Failed();
            });

        async Task<JobStartedResponse> ImportFileAsync(string filePath)
        {
            var bot = await BotClientContext.TryBuildAsync(server, tenantId, null, methodsForResolvedTenant: true);
            if (bot.Error != null)
            {
                return new JobStartedResponse { IsSuccess = false, ErrorMessage = bot.Error };
            }

            if (await methodCall(bot, filePath) is { } viaMethod)
            {
                if (viaMethod.IsSuccess)
                {
                    store.DeleteUpload(transferId);
                }

                return ToJobResponse(viaMethod, asset.TenantId, opName);
            }

            try
            {
                var jobId = await sdkCall(asset.Client!, asset.TenantId!, filePath);
                await JobPollingHelper.WaitForJobAsync(bot.Client!, jobId,
                    TimeSpan.FromMinutes(waitTimeoutMinutes));

                // Successful → cleanup upload buffer.
                store.DeleteUpload(transferId);

                return new JobStartedResponse
                {
                    IsSuccess = true,
                    TenantId = asset.TenantId,
                    JobId = jobId,
                    Message = $"{opName} completed (job '{jobId}')."
                };
            }
            catch (Exception ex)
            {
                var problem = ServiceProblemMessage.From(ex);
                return new JobStartedResponse { IsSuccess = false, ErrorMessage = problem.Message, ErrorCode = problem.Code };
            }
        }
    }

    /// <summary>Name prefix of the per-import snapshot directories in the temp path.</summary>
    internal const string ImportSnapshotDirectoryPrefix = "octo-mcp-import-";

    /// <summary>
    ///     AB#8568 (CWE-367): copies the completed upload to a private snapshot, runs <paramref name="check" /> and then
    ///     <paramref name="import" /> on that same snapshot. The snapshot lives in a fresh directory of its own with an
    ///     unpredictable name, created atomically and owner-only (<see cref="PrivateTempDirectory" />), and keeps the
    ///     upload's extension (the readers pick the format by it). The whole directory is deleted on every exit path. A
    ///     refusal keeps the upload (the caller may fix and re-upload; the buffer expires on its own). A directory that
    ///     cannot be created or verified, or a copy that fails, is refused through <paramref name="snapshotFailed" />,
    ///     never imported unchecked. <paramref name="createDirectory" /> replaces the directory creation; tests only.
    /// </summary>
    internal static async Task<JobStartedResponse> CheckAndImportSnapshotAsync(string uploadPath, string uploadFileName,
        Func<string, Task<JobStartedResponse?>> check, Func<string, Task<JobStartedResponse>> import,
        Func<Exception, JobStartedResponse> snapshotFailed, Func<DirectoryInfo>? createDirectory = null)
    {
        DirectoryInfo? directory = null;
        try
        {
            string snapshot;
            try
            {
                directory = createDirectory?.Invoke() ?? PrivateTempDirectory.Create(ImportSnapshotDirectoryPrefix);
                snapshot = Path.Combine(directory.FullName, "snapshot" + Path.GetExtension(uploadFileName));
                await using var source = new FileStream(uploadPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                await using var target = new FileStream(snapshot, SnapshotFileOptions());
                await source.CopyToAsync(target);
            }
            catch (Exception ex)
            {
                return snapshotFailed(ex);
            }

            // The check never throws (fail closed); a refusal stops here.
            if (await check(snapshot) is { } refusal)
            {
                return refusal;
            }

            return await import(snapshot);
        }
        finally
        {
            if (directory != null)
            {
                PrivateTempDirectory.TryDelete(directory.FullName);
            }
        }
    }

    private static FileStreamOptions SnapshotFileOptions()
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return options;
    }

    private static async Task<FileDownloadResponse> PublishJobDownload(
        McpServer server,
        Sdk.ServiceClient.BotServices.IBotServicesClient bot,
        string tenantId, string jobId, string fileName, string opName)
    {
        var store = server.Services!.GetRequiredService<IFileTransferStore>();

        fileName = SafeFileName.Sanitize(fileName, "export.zip");
        var tempPath = SafeFileName.TempPathFor(fileName);
        await bot.DownloadDumpToFileAsync(tenantId, jobId, tempPath);
        var handout = FileTransferHandout.RegisterDownload(server, store, tempPath, fileName);
        if (handout == null)
        {
            return new FileDownloadResponse { IsSuccess = false, TenantId = tenantId, ErrorMessage = FileTransferHandout.OwnerRequiredError };
        }

        var downloadId = handout.TransferId;
        var size = new FileInfo(tempPath).Length;

        return new FileDownloadResponse
        {
            IsSuccess = true,
            TenantId = tenantId,
            TransferId = downloadId,
            DownloadUrlPath = FileTransferRoutes.DownloadPath,
            TransferIdHeader = FileTransferRoutes.TransferIdHeader,
            TransferKey = handout.Key.Key,
            TransferKeyHeader = FileTransferRoutes.TransferKeyHeader,
            TransferKeyExpiresAtUtc = handout.Key.ExpiresAtUtc,
            FileName = fileName,
            SizeBytes = size,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30),
            Message =
                $"{opName} ready. {FileTransferRoutes.DownloadInstruction(downloadId)} to fetch ({size:N0} bytes)."
        };
    }
}
