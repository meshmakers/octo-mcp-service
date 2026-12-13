using Meshmakers.Octo.Backend.McpServices.MethodClients.DataTransferObjects.System.Bot.v3;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>Outcome of a bot job that ran as an asynchronous <c>System.Bot/TenantRepository</c> method.</summary>
/// <param name="Unavailable">
///     The method is not offered (no live handler, or a schema without it): nothing was started, the tool uses the job API.
/// </param>
/// <param name="Value">The result of the operation on success.</param>
/// <param name="OperationId">The operation id once the call was accepted.</param>
/// <param name="Error">
///     The refusal as <c>CODE: message (params)</c>, or the failure of the call or the wait; always passed through
///     <see cref="ErrorTextRedactor.Redact" />. <c>null</c> on success or when unavailable.
/// </param>
/// <param name="MethodError">
///     AB#10950: the declared error of the start or the operation, when the service sent one, so a tool can read its
///     structured parameters (e.g. the compile findings of <c>CK_MODEL_COMPILE_FAILED</c>). Its texts are not redacted;
///     only structured members are read from it, never echoed whole.
/// </param>
internal sealed record BotMethodOutcome<T>(bool Unavailable, T? Value, string? OperationId, string? Error,
    CkMethodError? MethodError = null)
{
    /// <summary>The operation succeeded.</summary>
    public bool IsSuccess => !Unavailable && Error == null;
}

/// <summary>
///     AB#10948: runs dump and archive data export/import through the asynchronous CK methods of
///     <c>System.Bot/TenantRepository</c> (System.Bot 3.8) instead of the deprecated job API <c>system/v1/jobs</c>: the call
///     returns an operation handle and the wait reads <c>runtime.operations</c> on the tenant client, with no poll of the
///     job status; <c>restore_tenant</c> runs through <c>Restore-1</c> since AB#10950. The tools fall back to the job API only when
///     the method is unavailable (<see cref="IdentityMethodCall.IsMethodUnavailable" />) or the job's tenant is not the
///     caller's home tenant (<see cref="BotClientContext.HomeTenantClient" /> is <c>null</c>).
///     <para>
///         Invariant: every error text of an outcome passes <see cref="ErrorTextRedactor.Redact" /> - a declared error or
///         a platform refusal (e.g. <c>METHOD_FORBIDDEN</c>) of the start, a transport error of the start, and every failure
///         of the wait (declared error, refusal, query error, transport error). A server may echo the caller's bearer
///         token in a message (developer exception page, AB#8418). Only cancellation propagates.
///     </para>
/// </summary>
internal static class BotRepositoryMethodCall
{
    /// <summary>
    ///     Starts the method and waits for its operation, at most <paramref name="timeout" />, on the clock of the
    ///     server's <see cref="TimeProvider" /> (the system clock unless a test registers one).
    ///     <paramref name="toleratedReadFailure" /> (AB#10950, only the restore of the caller's home tenant) names the one
    ///     read failure the wait reads through, for at most <see cref="CkOperationWaitOptions.ReadFailureTolerance" />; the
    ///     end still comes only from the operation.
    /// </summary>
    internal static async Task<BotMethodOutcome<T>> RunAsync<T>(McpServer server, ITenantClient tenantClient,
        Func<RtTenantRepositoryMethodClient, Task<CkMethodResult<CkOperationHandle<T>>>> start, TimeSpan timeout,
        CancellationToken cancellationToken = default, Func<Exception, bool>? toleratedReadFailure = null)
    {
        var timeProvider = server.Services?.GetService<TimeProvider>() ?? TimeProvider.System;
        CkMethodResult<CkOperationHandle<T>> accepted;
        try
        {
            accepted = await start(new RtTenantRepositoryMethodClient(tenantClient));
        }
        catch (Exception ex) when (IdentityMethodCall.IsMethodUnavailable(ex))
        {
            return new BotMethodOutcome<T>(true, default, null, null);
        }
        catch (CkMethodCallException ex)
        {
            return new BotMethodOutcome<T>(false, default, null, Safe(IdentityMethodCall.Describe(ex.Error)),
                ex.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BotMethodOutcome<T>(false, default, null, Safe($"The method call failed: {ex.Message}"));
        }

        if (!accepted.IsSuccess)
        {
            return new BotMethodOutcome<T>(false, default, null, Safe(IdentityMethodCall.Describe(accepted.Error!)),
                accepted.Error);
        }

        var handle = accepted.Value!;
        try
        {
            var result = await new CkOperationsClient(tenantClient).WaitForOperationAsync(handle, null,
                new CkOperationWaitOptions
                {
                    Timeout = timeout, TimeProvider = timeProvider, ToleratedReadFailure = toleratedReadFailure
                }, cancellationToken);
            return result.IsSuccess
                ? new BotMethodOutcome<T>(false, result.Value, handle.OperationId, null)
                : new BotMethodOutcome<T>(false, default, handle.OperationId,
                    Safe(IdentityMethodCall.Describe(result.Error!)), result.Error);
        }
        catch (CkOperationWaitTimeoutException)
        {
            return new BotMethodOutcome<T>(false, default, handle.OperationId,
                $"Operation '{handle.OperationId}' did not complete within {timeout.TotalMinutes:N0} minutes; it keeps " +
                "running (octo-cli GetOperation reads it).");
        }
        catch (CkOperationReadFailureToleranceExceededException ex)
        {
            return new BotMethodOutcome<T>(false, default, handle.OperationId,
                $"Operation '{handle.OperationId}' could not be read for {ex.Tolerance.TotalMinutes:N0} minutes " +
                $"({Safe(ex.InnerException?.Message ?? string.Empty)}); its state is unknown (octo-cli GetOperation reads it).");
        }
        catch (CkOperationQueryException ex)
        {
            return new BotMethodOutcome<T>(false, default, handle.OperationId,
                $"Operation '{handle.OperationId}' could not be read: {Safe(IdentityMethodCall.Describe(ex.Error))}");
        }
        catch (CkMethodCallException ex)
        {
            return new BotMethodOutcome<T>(false, default, handle.OperationId, Safe(IdentityMethodCall.Describe(ex.Error)),
                ex.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BotMethodOutcome<T>(false, default, handle.OperationId,
                $"Operation '{handle.OperationId}' could not be read: {Safe(ex.Message)} It may still be running " +
                "(octo-cli GetOperation reads it).");
        }
    }

    private static string Safe(string text) => ErrorTextRedactor.Redact(text);
}
