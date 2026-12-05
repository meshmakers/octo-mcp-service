using System.ComponentModel;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Backend.McpServices.MethodClients.DataTransferObjects.System.Identity.v3;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using ModelContextProtocol.Server;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     OAuth API secret management tools. Mirrors octo-cli ApiSecrets commands which exist in two parallel
///     variants — one for client secrets, one for API-resource secrets. Each variant has Get(list) / Create /
///     Update / Delete.
/// </summary>
[McpServerToolType]
public sealed class ApiSecretTools
{
    // ── Client secrets ──────────────────────────────────────────────────────

    /// <summary>List secrets attached to a client.</summary>
    [McpServerTool(Name = "get_client_secrets")]
    [Description("List the API secrets attached to a client. Equivalent to octo-cli GetApiSecretsClient.")]
    public static async Task<GetApiSecretsResponse> GetClientSecrets(
        McpServer server,
        [Description("Client ID.")] string clientId,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new GetApiSecretsResponse { IsSuccess = false, ErrorMessage = "clientId is required." };
        }

        var ctx = await IdentityClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new GetApiSecretsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var secrets = (await ctx.Client!.GetApiSecretsForClient(clientId)).Select(Listed).ToList();
            return new GetApiSecretsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                OwnerId = clientId,
                ApiSecrets = secrets,
                TotalCount = secrets.Count,
                Message = secrets.Count == 0
                    ? $"No secrets on client '{clientId}'."
                    : $"{secrets.Count} secret(s) on client '{clientId}'."
            };
        }
        catch (Exception ex)
        {
            return new GetApiSecretsResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Create a new secret for a client.</summary>
    [McpServerTool(Name = "create_client_secret")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Create a new API secret on a client. Requires confirm=true. Equivalent to octo-cli CreateApiSecretClient. The server generates " +
        "the secret (256 bit); the response carries the clear text ONCE in clearTextSecret - capture it, it cannot " +
        "be retrieved again. secretValue is null; to update or delete the secret, pass its clear text or its handle from " +
        "get_client_secrets. " +
        "Needs the tenant role SecretManagement (TenantManagement/UserManagement only while the cluster runs SecretManagementRoleEnforcement=Warn); a refused call returns METHOD_FORBIDDEN with the reason the identity service sends (e.g. requiredRole=SecretManagement).")]
    public static async Task<ApiSecretResponse> CreateClientSecret(
        McpServer server,
        [Description("Client ID.")] string clientId,
        [Description("Optional expiration date (UTC).")] DateTime? expirationDate = null,
        [Description("Optional description.")] string? description = null,
        [Description("Must be true to actually create the secret (the response carries it in clear text once).")]
        bool confirm = false,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = "clientId is required." };
        }

        if (!confirm)
        {
            return new ApiSecretResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Refusing to create a secret for client '{clientId}' without confirm=true."
            };
        }

        var ctx = await IdentityClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var outcome = await IdentityMethodCall.RunAsync(
                async () =>
                {
                    var call = await new RtClientMethodClient(ctx.TenantClient!).AddSecretAsync(await IdentityRtIds.ClientAsync(ctx, clientId),
                        description, expirationDate);
                    return call.IsSuccess
                        ? CkMethodResult<ApiSecretDto>.Success(call.InvocationId, GeneratedSecret(call.Value))
                        : CkMethodResult<ApiSecretDto>.Failure(call.Error!);
                },
                secretMethod: true);
            if (!outcome.IsSuccess)
            {
                return new ApiSecretResponse
                {
                    IsSuccess = false,
                    TenantId = ctx.TenantId,
                    ErrorMessage = IdentityMethodCall.SafeText(outcome.Error)
                };
            }

            var result = outcome.Value!;
            return new ApiSecretResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                OwnerId = clientId,
                SecretValue = null,
                ClearTextSecret = result.ValueClearText,
                Message = $"Secret created on client '{clientId}'. The clear text is in clearTextSecret and is " +
                          "not shown again. To update or delete the secret, pass its clear text or its handle from " +
                          "get_client_secrets."
            };
        }
        catch (Exception ex)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = IdentityMethodCall.SafeText(IdentityForbiddenMessage.Describe(ex)) };
        }
    }

    /// <summary>Update a client secret.</summary>
    [McpServerTool(Name = "update_client_secret")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Update a client secret. Equivalent to octo-cli UpdateApiSecretClient. " +
        "Needs the tenant role SecretManagement (TenantManagement/UserManagement only while the cluster runs SecretManagementRoleEnforcement=Warn); a refused call returns METHOD_FORBIDDEN with the reason the identity service sends (e.g. requiredRole=SecretManagement).")]
    public static async Task<ApiSecretResponse> UpdateClientSecret(
        McpServer server,
        [Description("Client ID.")] string clientId,
        [Description("SENSITIVE: sent only in the CK method call, never echoed in an error or message and never logged. The handle of the secret as the secret list returns it (field handle, valid for one hour; list again for a fresh one). The clear text of the secret is accepted too.")] string valueEncrypted,
        [Description("Optional new expiration date (UTC).")] DateTime? expirationDate = null,
        [Description("Optional new description.")] string? description = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(valueEncrypted))
        {
            return new ApiSecretResponse
            {
                IsSuccess = false,
                ErrorMessage = "clientId and valueEncrypted are required."
            };
        }

        var ctx = await IdentityClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var outcome = await IdentityMethodCall.RunAsync(
                async () => await new RtClientMethodClient(ctx.TenantClient!).UpdateSecretAsync(await IdentityRtIds.ClientAsync(ctx, clientId),
                    valueEncrypted, description, expirationDate),
                secretMethod: true);
            if (!outcome.IsSuccess)
            {
                return new ApiSecretResponse
                {
                    IsSuccess = false,
                    TenantId = ctx.TenantId,
                    ErrorMessage = IdentityMethodCall.SafeText(outcome.Error, valueEncrypted)
                };
            }

            return new ApiSecretResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                OwnerId = clientId,
                SecretValue = HandleOrNull(valueEncrypted),
                Message = $"Secret on client '{clientId}' updated."
            };
        }
        catch (Exception ex)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = IdentityMethodCall.SafeText(IdentityForbiddenMessage.Describe(ex), valueEncrypted) };
        }
    }

    /// <summary>Delete a client secret. Destructive: requires confirm=true.</summary>
    [McpServerTool(Name = "delete_client_secret")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Delete a client secret. DESTRUCTIVE — requires confirm=true. Equivalent to octo-cli " +
        "DeleteApiSecretClient. " +
        "Needs the tenant role SecretManagement (TenantManagement/UserManagement only while the cluster runs SecretManagementRoleEnforcement=Warn); a refused call returns METHOD_FORBIDDEN with the reason the identity service sends (e.g. requiredRole=SecretManagement).")]
    public static async Task<ApiSecretResponse> DeleteClientSecret(
        McpServer server,
        [Description("Client ID.")] string clientId,
        [Description("SENSITIVE: sent only in the CK method call, never echoed in an error or message and never logged. The handle of the secret as the secret list returns it (field handle, valid for one hour; list again for a fresh one). The clear text of the secret is accepted too.")] string valueEncrypted,
        [Description("Must be true to actually delete.")] bool confirm = false,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(valueEncrypted))
        {
            return new ApiSecretResponse
            {
                IsSuccess = false,
                ErrorMessage = "clientId and valueEncrypted are required."
            };
        }

        if (!confirm)
        {
            return new ApiSecretResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Refusing to delete secret on client '{clientId}' without confirm=true."
            };
        }

        var ctx = await IdentityClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var outcome = await IdentityMethodCall.RunAsync(
                async () => await new RtClientMethodClient(ctx.TenantClient!).RemoveSecretAsync(await IdentityRtIds.ClientAsync(ctx, clientId),
                    valueEncrypted),
                secretMethod: true);
            if (!outcome.IsSuccess)
            {
                return new ApiSecretResponse
                {
                    IsSuccess = false,
                    TenantId = ctx.TenantId,
                    ErrorMessage = IdentityMethodCall.SafeText(outcome.Error, valueEncrypted)
                };
            }

            return new ApiSecretResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                OwnerId = clientId,
                SecretValue = HandleOrNull(valueEncrypted),
                Message = $"Secret on client '{clientId}' deleted."
            };
        }
        catch (Exception ex)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = IdentityMethodCall.SafeText(IdentityForbiddenMessage.Describe(ex), valueEncrypted) };
        }
    }

    // ── API-resource secrets ────────────────────────────────────────────────

    /// <summary>List secrets attached to an API resource.</summary>
    [McpServerTool(Name = "get_api_resource_secrets")]
    [Description(
        "List the API secrets attached to an API resource. Equivalent to octo-cli GetApiSecretsApiResource.")]
    public static async Task<GetApiSecretsResponse> GetApiResourceSecrets(
        McpServer server,
        [Description("API resource name.")] string apiResourceName,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(apiResourceName))
        {
            return new GetApiSecretsResponse { IsSuccess = false, ErrorMessage = "apiResourceName is required." };
        }

        var ctx = await IdentityClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new GetApiSecretsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var secrets = (await ctx.Client!.GetApiSecretsForApiResource(apiResourceName)).Select(Listed).ToList();
            return new GetApiSecretsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                OwnerId = apiResourceName,
                ApiSecrets = secrets,
                TotalCount = secrets.Count
            };
        }
        catch (Exception ex)
        {
            return new GetApiSecretsResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Create a new secret for an API resource.</summary>
    [McpServerTool(Name = "create_api_resource_secret")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Create a new API secret on an API resource. Requires confirm=true. Equivalent to octo-cli CreateApiSecretApiResource. The " +
        "server generates the secret (256 bit); the response carries the clear text ONCE in clearTextSecret - " +
        "capture it, it cannot be retrieved again. secretValue is null; to update or delete the secret, pass its clear " +
        "text or its handle from get_api_resource_secrets. " +
        "Needs the tenant role SecretManagement (TenantManagement/UserManagement only while the cluster runs SecretManagementRoleEnforcement=Warn); a refused call returns METHOD_FORBIDDEN with the reason the identity service sends (e.g. requiredRole=SecretManagement).")]
    public static async Task<ApiSecretResponse> CreateApiResourceSecret(
        McpServer server,
        [Description("API resource name.")] string apiResourceName,
        [Description("Optional expiration date (UTC).")] DateTime? expirationDate = null,
        [Description("Optional description.")] string? description = null,
        [Description("Must be true to actually create the secret (the response carries it in clear text once).")]
        bool confirm = false,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(apiResourceName))
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = "apiResourceName is required." };
        }

        if (!confirm)
        {
            return new ApiSecretResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Refusing to create a secret for API resource '{apiResourceName}' without confirm=true."
            };
        }

        var ctx = await IdentityClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var outcome = await IdentityMethodCall.RunAsync(
                async () =>
                {
                    var call = await new RtApiResourceMethodClient(ctx.TenantClient!).AddSecretAsync(await IdentityRtIds.ApiResourceAsync(ctx, apiResourceName),
                        description, expirationDate);
                    return call.IsSuccess
                        ? CkMethodResult<ApiSecretDto>.Success(call.InvocationId, GeneratedSecret(call.Value))
                        : CkMethodResult<ApiSecretDto>.Failure(call.Error!);
                },
                secretMethod: true);
            if (!outcome.IsSuccess)
            {
                return new ApiSecretResponse
                {
                    IsSuccess = false,
                    TenantId = ctx.TenantId,
                    ErrorMessage = IdentityMethodCall.SafeText(outcome.Error)
                };
            }

            var result = outcome.Value!;
            return new ApiSecretResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                OwnerId = apiResourceName,
                SecretValue = null,
                ClearTextSecret = result.ValueClearText,
                Message = $"Secret created on API resource '{apiResourceName}'. The clear text is in clearTextSecret and is " +
                          "not shown again. To update or delete the secret, pass its clear text or its handle from " +
                          "get_api_resource_secrets."
            };
        }
        catch (Exception ex)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = IdentityMethodCall.SafeText(IdentityForbiddenMessage.Describe(ex)) };
        }
    }

    /// <summary>Update an API resource secret.</summary>
    [McpServerTool(Name = "update_api_resource_secret")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Update an API resource secret. Equivalent to octo-cli UpdateApiSecretApiResource. " +
        "Needs the tenant role SecretManagement (TenantManagement/UserManagement only while the cluster runs SecretManagementRoleEnforcement=Warn); a refused call returns METHOD_FORBIDDEN with the reason the identity service sends (e.g. requiredRole=SecretManagement).")]
    public static async Task<ApiSecretResponse> UpdateApiResourceSecret(
        McpServer server,
        [Description("API resource name.")] string apiResourceName,
        [Description("SENSITIVE: sent only in the CK method call, never echoed in an error or message and never logged. The handle of the secret as the secret list returns it (field handle, valid for one hour; list again for a fresh one). The clear text of the secret is accepted too.")] string valueEncrypted,
        [Description("Optional new expiration date (UTC).")] DateTime? expirationDate = null,
        [Description("Optional new description.")] string? description = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(apiResourceName) || string.IsNullOrWhiteSpace(valueEncrypted))
        {
            return new ApiSecretResponse
            {
                IsSuccess = false,
                ErrorMessage = "apiResourceName and valueEncrypted are required."
            };
        }

        var ctx = await IdentityClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var outcome = await IdentityMethodCall.RunAsync(
                async () => await new RtApiResourceMethodClient(ctx.TenantClient!).UpdateSecretAsync(await IdentityRtIds.ApiResourceAsync(ctx, apiResourceName),
                    valueEncrypted, description, expirationDate),
                secretMethod: true);
            if (!outcome.IsSuccess)
            {
                return new ApiSecretResponse
                {
                    IsSuccess = false,
                    TenantId = ctx.TenantId,
                    ErrorMessage = IdentityMethodCall.SafeText(outcome.Error, valueEncrypted)
                };
            }

            return new ApiSecretResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                OwnerId = apiResourceName,
                SecretValue = HandleOrNull(valueEncrypted),
                Message = $"Secret on API resource '{apiResourceName}' updated."
            };
        }
        catch (Exception ex)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = IdentityMethodCall.SafeText(IdentityForbiddenMessage.Describe(ex), valueEncrypted) };
        }
    }

    /// <summary>Delete an API resource secret. Destructive: requires confirm=true.</summary>
    [McpServerTool(Name = "delete_api_resource_secret")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Delete an API resource secret. DESTRUCTIVE — requires confirm=true. Equivalent to octo-cli " +
        "DeleteApiSecretApiResource. " +
        "Needs the tenant role SecretManagement (TenantManagement/UserManagement only while the cluster runs SecretManagementRoleEnforcement=Warn); a refused call returns METHOD_FORBIDDEN with the reason the identity service sends (e.g. requiredRole=SecretManagement).")]
    public static async Task<ApiSecretResponse> DeleteApiResourceSecret(
        McpServer server,
        [Description("API resource name.")] string apiResourceName,
        [Description("SENSITIVE: sent only in the CK method call, never echoed in an error or message and never logged. The handle of the secret as the secret list returns it (field handle, valid for one hour; list again for a fresh one). The clear text of the secret is accepted too.")] string valueEncrypted,
        [Description("Must be true to actually delete.")] bool confirm = false,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(apiResourceName) || string.IsNullOrWhiteSpace(valueEncrypted))
        {
            return new ApiSecretResponse
            {
                IsSuccess = false,
                ErrorMessage = "apiResourceName and valueEncrypted are required."
            };
        }

        if (!confirm)
        {
            return new ApiSecretResponse
            {
                IsSuccess = false,
                ErrorMessage =
                    $"Refusing to delete secret on API resource '{apiResourceName}' without confirm=true."
            };
        }

        var ctx = await IdentityClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var outcome = await IdentityMethodCall.RunAsync(
                async () => await new RtApiResourceMethodClient(ctx.TenantClient!).RemoveSecretAsync(await IdentityRtIds.ApiResourceAsync(ctx, apiResourceName),
                    valueEncrypted),
                secretMethod: true);
            if (!outcome.IsSuccess)
            {
                return new ApiSecretResponse
                {
                    IsSuccess = false,
                    TenantId = ctx.TenantId,
                    ErrorMessage = IdentityMethodCall.SafeText(outcome.Error, valueEncrypted)
                };
            }

            return new ApiSecretResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                OwnerId = apiResourceName,
                SecretValue = HandleOrNull(valueEncrypted),
                Message = $"Secret on API resource '{apiResourceName}' deleted."
            };
        }
        catch (Exception ex)
        {
            return new ApiSecretResponse { IsSuccess = false, ErrorMessage = IdentityMethodCall.SafeText(IdentityForbiddenMessage.Describe(ex), valueEncrypted) };
        }
    }

    /// <summary>
    ///     The generated secret of <c>AddSecret</c>: the clear text, shown once. The stored value (a hash of the clear text)
    ///     is not returned; the secret lists name a secret by an opaque handle instead.
    /// </summary>
    internal static ApiSecretDto GeneratedSecret(string? clearText) => new()
    {
        ValueClearText = clearText
    };

    /// <summary>
    ///     The reference a write tool echoes as <c>secretValue</c>: a handle (opaque, it names the secret only towards the
    ///     identity service), never the clear text a caller may have passed instead.
    /// </summary>
    internal static string? HandleOrNull(string? reference) =>
        reference != null && reference.StartsWith(SecretHandlePrefix, StringComparison.Ordinal) ? reference : null;

    /// <summary>
    ///     A listed secret as the list tools return it: handle, type, description and expiration. The stored value and a
    ///     clear text are dropped here, also when an identity service without handles still sends them.
    /// </summary>
    internal static ApiSecretDto Listed(ApiSecretDto secret) => new()
    {
        Handle = secret.Handle,
        Type = secret.Type,
        Description = secret.Description,
        ExpirationDate = secret.ExpirationDate
    };

    /// <summary>The prefix of the secret handles the identity service issues.</summary>
    internal const string SecretHandlePrefix = "osh1.";
}
