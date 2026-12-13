using GraphQL;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     AB#10950: decides by capability, before anything is uploaded, whether <c>import_ck_model</c> /
///     <c>import_runtime_model</c> run through <c>System.Bot/TenantRepository.ImportCk-1</c> / <c>ImportRt-1</c> or through
///     the REST import. The methods exist from <c>System.Bot</c> <see cref="FirstVersion" /> on; a tenant with an older
///     <c>System.Bot</c> (an older bot service) uses the REST import. The decision never depends on an HTTP status: when
///     the method exists, a refused upload or call is returned and the REST import is not tried (Odin 2026-12-13).
/// </summary>
internal static class BotImportMethodCapability
{
    /// <summary>The first <c>System.Bot</c> version that declares <c>ImportCk-1</c> and <c>ImportRt-1</c>.</summary>
    public static readonly Version FirstVersion = new(3, 10, 0);

    private const string ModelName = "System.Bot";

    internal const string Query = @"
      query getSystemBotModel {
        constructionKit {
          models(first: 1000) {
            items {
              id {
                name
                fullName
              }
            }
          }
        }
      }";

    /// <summary>
    ///     True when the tenant's <c>System.Bot</c> declares the import methods. A schema that cannot answer the query
    ///     (an older asset repository) or any failed read (GraphQL error, HTTP failure, network) means no import methods: the REST import runs, as before.
    /// </summary>
    public static async Task<bool> IsOfferedAsync(ITenantClient tenantClient)
    {
        QlItemsContainer<CkModelDto>? models;
        try
        {
            models = await tenantClient.SendQueryAsync<CkModelDto>(new GraphQLRequest { Query = Query });
        }
        catch (Exception ex) when (IsFailedRead(ex))
        {
            // Any failed read (GraphQL error, HTTP 401/403/5xx, network, HTTP timeout) takes the REST path. REST enforces
            // its own role gate, so this never widens access (Odin 2026-12-13).
            return false;
        }

        var version = (models?.Items ?? [])
            .Where(m => string.Equals(m.Id?.Name, ModelName, StringComparison.Ordinal))
            .Select(m => ParseVersion(m.Id!.FullName))
            .Where(v => v != null)
            .Max();
        return version != null && version >= FirstVersion;
    }

    /// <summary>Every exception of the read except a cancellation that is not an HTTP timeout.</summary>
    internal static bool IsFailedRead(Exception ex) =>
        ex is not OperationCanceledException || ex is TaskCanceledException { InnerException: TimeoutException };

    /// <summary>The version of a full model name such as <c>System.Bot-3.10.0</c>; <c>null</c> when it has none.</summary>
    internal static Version? ParseVersion(string? fullName)
    {
        if (string.IsNullOrEmpty(fullName) || !fullName.StartsWith(ModelName + "-", StringComparison.Ordinal))
        {
            return null;
        }

        var text = fullName[(ModelName.Length + 1)..];
        var preRelease = text.IndexOfAny(['-', '+']);
        return Version.TryParse(preRelease < 0 ? text : text[..preRelease], out var version) ? version : null;
    }

    internal sealed class CkModelDto
    {
        public CkModelIdDto? Id { get; set; }
    }

    internal sealed class CkModelIdDto
    {
        public string? Name { get; set; }
        public string? FullName { get; set; }
    }
}
