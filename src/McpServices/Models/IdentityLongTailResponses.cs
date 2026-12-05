using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Backend.McpServices.Models;

/// <summary>Common envelope for identity-long-tail tool responses (API resources/scopes/secrets, etc.).</summary>
public class IdentityLongTailResponse
{
    /// <summary>True when the underlying service call succeeded.</summary>
    public bool IsSuccess { get; set; }

    /// <summary>Error message when <see cref="IsSuccess"/> is false.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Optional human-readable status message.</summary>
    public string? Message { get; set; }

    /// <summary>Tenant the operation was executed against.</summary>
    public string? TenantId { get; set; }
}

/// <summary>List of API resources response.</summary>
public class GetApiResourcesResponse : IdentityLongTailResponse
{
    /// <summary>API resources.</summary>
    public List<ApiResourceDto> ApiResources { get; set; } = [];

    /// <summary>Total count.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Single API-resource response.</summary>
public class ApiResourceResponse : IdentityLongTailResponse
{
    /// <summary>Name of the API resource that was operated on.</summary>
    public string? Name { get; set; }
}

/// <summary>List of API scopes response.</summary>
public class GetApiScopesResponse : IdentityLongTailResponse
{
    /// <summary>API scopes.</summary>
    public List<ApiScopeDto> ApiScopes { get; set; } = [];

    /// <summary>Total count.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Single API-scope response.</summary>
public class ApiScopeResponse : IdentityLongTailResponse
{
    /// <summary>Name of the API scope that was operated on.</summary>
    public string? Name { get; set; }
}

/// <summary>List of API secrets response.</summary>
public class GetApiSecretsResponse : IdentityLongTailResponse
{
    /// <summary>API secrets.</summary>
    public List<ApiSecretDto> ApiSecrets { get; set; } = [];

    /// <summary>Total count.</summary>
    public int TotalCount { get; set; }

    /// <summary>Owner identifier (client id or api-resource name) the secrets belong to.</summary>
    public string? OwnerId { get; set; }
}

/// <summary>Single API-secret response.</summary>
public class ApiSecretResponse : IdentityLongTailResponse
{
    /// <summary>Owner identifier (client id or api-resource name).</summary>
    public string? OwnerId { get; set; }

    /// <summary>
    ///     The handle of the secret the operation targeted, when the call named it by a handle. Never the clear text and
    ///     never the stored value.
    /// </summary>
    public string? SecretValue { get; set; }

    /// <summary>
    ///     The clear-text secret the server generated. Only set by the create tools, shown once - the
    ///     server keeps just the hash.
    /// </summary>
    public string? ClearTextSecret { get; set; }
}

/// <summary>List of email-domain group rules response.</summary>
public class GetEmailDomainGroupRulesResponse : IdentityLongTailResponse
{
    /// <summary>Rules.</summary>
    public List<EmailDomainGroupRuleDto> Rules { get; set; } = [];

    /// <summary>Total count.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Single email-domain group rule response.</summary>
public class EmailDomainGroupRuleResponse : IdentityLongTailResponse
{
    /// <summary>Runtime id of the rule that was operated on.</summary>
    public string? RtId { get; set; }

    /// <summary>Full rule payload when applicable (Get operations).</summary>
    public EmailDomainGroupRuleDto? Rule { get; set; }
}

/// <summary>List of external-tenant user mappings response.</summary>
public class GetExternalTenantUserMappingsResponse : IdentityLongTailResponse
{
    /// <summary>Mappings.</summary>
    public List<ExternalTenantUserMappingDto> Mappings { get; set; } = [];

    /// <summary>Total count.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Single external-tenant user mapping response.</summary>
public class ExternalTenantUserMappingResponse : IdentityLongTailResponse
{
    /// <summary>Runtime id of the mapping that was operated on.</summary>
    public string? RtId { get; set; }

    /// <summary>Full mapping payload when applicable (create: the mapping as stored, with group names).</summary>
    public ExternalTenantUserMappingDto? Mapping { get; set; }

    /// <summary>
    ///     Problem code of a refused call (AB#8346), e.g. <c>SourceTenantNotPermitted</c>, <c>UnknownGroup</c>,
    ///     <c>ExternalTenantUserMappingAlreadyExists</c>; <c>null</c> on success or for errors without a code.
    /// </summary>
    public string? ErrorCode { get; set; }
}

/// <summary>Result of <c>lookup_source_tenant_user</c> (AB#8346).</summary>
public class SourceUserLookupResponse : IdentityLongTailResponse
{
    /// <summary>The user found (no e-mail address); <c>null</c> when nothing was found or the call failed.</summary>
    public SourceUserLookupResultDto? User { get; set; }

    /// <summary>
    ///     Problem code of an unsuccessful lookup: <c>SourceUserNotFound</c> for every negative case,
    ///     <c>SourceUserLookupRateLimited</c> when the lookup limit is exceeded.
    /// </summary>
    public string? ErrorCode { get; set; }

    /// <summary>Seconds to wait before the next lookup, when rate-limited.</summary>
    public int? RetryAfterSeconds { get; set; }
}

/// <summary>Allow-list of a tenant as a source of sibling-tenant grants (AB#8346, identity AB#8345).</summary>
public class CrossTenantGrantPermissionsResponse : IdentityLongTailResponse
{
    /// <summary>The permitted target tenant ids as stored; empty means nobody.</summary>
    public List<string> TargetTenantIds { get; set; } = [];

    /// <summary>Set only: tenants added by the call.</summary>
    public List<string>? Added { get; set; }

    /// <summary>Set only: tenants removed by the call.</summary>
    public List<string>? Removed { get; set; }
}

/// <summary>List of admin-provisioning mappings response.</summary>
public class GetAdminProvisioningMappingsResponse : IdentityLongTailResponse
{
    /// <summary>Target tenant the mappings belong to.</summary>
    public string? TargetTenantId { get; set; }

    /// <summary>Mappings.</summary>
    public List<ExternalTenantUserMappingDto> Mappings { get; set; } = [];

    /// <summary>Total count.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Single admin-provisioning response.</summary>
public class AdminProvisioningResponse : IdentityLongTailResponse
{
    /// <summary>Target tenant the operation acted on.</summary>
    public string? TargetTenantId { get; set; }

    /// <summary>
    /// provision_current_user_as_admin: source tenant of the mapping that was written (the home tenant of the
    /// calling user, also when the session is scoped to an intermediate tenant).
    /// </summary>
    public string? SourceTenantId { get; set; }

    /// <summary>provision_current_user_as_admin: source user id of the mapping that was written.</summary>
    public string? SourceUserId { get; set; }

    /// <summary>provision_current_user_as_admin: source user name of the mapping that was written.</summary>
    public string? SourceUserName { get; set; }

    /// <summary>
    ///     AB#10080: identity refused the caller's token as expired (<c>METHOD_FORBIDDEN</c>, reason <c>token-expired</c>).
    ///     Internal and not serialized: <c>create_tenant starter=true</c> refreshes the session token on it instead of
    ///     retrying with the same token.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool TokenExpired { get; set; }
}
