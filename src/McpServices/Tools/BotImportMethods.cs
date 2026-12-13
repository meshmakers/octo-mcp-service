using System.Net;
using Meshmakers.Octo.Backend.McpServices.MethodClients.DataTransferObjects.System.Bot.v3;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>Outcome of a CK or RT model import through the bot's asynchronous import methods (AB#10950).</summary>
/// <param name="IsSuccess">The import job succeeded.</param>
/// <param name="JobId">The job id of the import (on success).</param>
/// <param name="OperationId">The operation id once the method accepted the call.</param>
/// <param name="ErrorCode">The declared error code of a refusal or failure, when the service sent one.</param>
/// <param name="ErrorMessage">The redacted error text (<see cref="ErrorTextRedactor.Redact" />).</param>
/// <param name="CompileFailure">
///     <c>CK_MODEL_COMPILE_FAILED</c> with the structured findings (the same as the REST 400), else <c>null</c>.
/// </param>
internal sealed record BotImportOutcome(
    bool IsSuccess,
    string? JobId,
    string? OperationId,
    string? ErrorCode,
    string? ErrorMessage,
    CkModelCompileFailedException? CompileFailure = null);

/// <summary>
///     AB#10950: runs <c>import_ck_model</c> and <c>import_runtime_model</c> through the asynchronous methods
///     <c>System.Bot/TenantRepository.ImportCk-1</c> / <c>ImportRt-1</c> (tus upload of the file to the bot, then the
///     method with the upload id, waited on <c>runtime.operations</c>) instead of the deprecated REST imports and the job
///     API. <c>null</c> means "use the REST import": the target is not the caller's home tenant
///     (<see cref="BotClientContext.HomeTenantClient" /> is <c>null</c>), the tenant's <c>System.Bot</c> lacks the methods
///     (<see cref="BotImportMethodCapability" />, checked before the upload) or no handler is live after the upload. The tools run their checks (AB#8568 knowledge check,
///     snapshot) before; the file given here is the checked snapshot.
/// </summary>
internal static class BotImportMethods
{
    internal const string DataModelManagementRequired = "DataModelManagementRequired";
    private const string MethodForbidden = "METHOD_FORBIDDEN";

    /// <summary>Imports a CK model file through <c>ImportCk-1</c>; <c>null</c> when the REST import has to run.</summary>
    public static Task<BotImportOutcome?> TryImportCkAsync(McpServer server, BotClientContext bot, string filePath,
        string fileName, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RunAsync(server, bot, filePath, timeout, (client, tusFileId) =>
                client.ImportCkAsync(tusFileId, fileName),
            result => result?.JobId, cancellationToken);

    /// <summary>Imports a runtime model file through <c>ImportRt-1</c>; <c>null</c> when the REST import has to run.</summary>
    public static Task<BotImportOutcome?> TryImportRtAsync(McpServer server, BotClientContext bot, string filePath,
        bool upsert, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        RunAsync(server, bot, filePath, timeout, (client, tusFileId) =>
                client.ImportRtAsync(tusFileId, upsert ? RtRtImportStrategyEnum.Upsert : RtRtImportStrategyEnum.InsertOnly),
            result => result?.JobId, cancellationToken);

    private static async Task<BotImportOutcome?> RunAsync<T>(McpServer server, BotClientContext bot, string filePath,
        TimeSpan timeout,
        Func<RtTenantRepositoryMethodClient, string,
            Task<Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods.CkMethodResult<
                Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods.CkOperationHandle<T>>>> start,
        Func<T?, string?> jobIdOf, CancellationToken cancellationToken)
    {
        if (bot.HomeTenantClient == null || bot.Client == null || string.IsNullOrWhiteSpace(bot.TenantId))
        {
            return null;
        }

        // Capability first (Odin 2026-12-13): a tenant whose System.Bot lacks the methods uses the REST import before
        // anything is uploaded. When the methods exist, a refused upload or call is returned; REST is not tried.
        if (!await BotImportMethodCapability.IsOfferedAsync(bot.HomeTenantClient))
        {
            return null;
        }

        string tusFileId;
        try
        {
            tusFileId = await bot.Client.UploadModelFileWithTusAsync(bot.TenantId, filePath,
                cancellationToken: cancellationToken);
        }
        catch (ServiceClientResultException ex) when (ex.HttpStatusCode == HttpStatusCode.Forbidden)
        {
            // The bot accepts a model upload with DataModelManagement (or TenantManagement); the caller has neither.
            return new BotImportOutcome(false, null, null, DataModelManagementRequired,
                ErrorTextRedactor.Redact($"The upload to the bot service was refused (403): {ex.Message}"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BotImportOutcome(false, null, null, null,
                ErrorTextRedactor.Redact($"The upload to the bot service failed: {ex.Message}"));
        }

        var outcome = await BotRepositoryMethodCall.RunAsync(server, bot.HomeTenantClient,
            client => start(client, tusFileId), timeout, cancellationToken);
        if (outcome.Unavailable)
        {
            // The upload expires on the bot by itself; the REST import uploads the file again.
            return null;
        }

        if (outcome.IsSuccess)
        {
            return new BotImportOutcome(true, jobIdOf(outcome.Value), outcome.OperationId, null, null);
        }

        var compileFailure = outcome.MethodError is { } error
            ? CkModelCompileFailedException.FromMethodError(error)
            : null;
        // METHOD_FORBIDDEN of ImportCk-1 / ImportRt-1 is the missing DataModelManagement role: the code the REST 403
        // returns (AB#8529), so a client handles both paths the same.
        var code = outcome.MethodError?.Code == MethodForbidden ? DataModelManagementRequired : outcome.MethodError?.Code;
        return new BotImportOutcome(false, null, outcome.OperationId, code, outcome.Error, compileFailure);
    }
}
