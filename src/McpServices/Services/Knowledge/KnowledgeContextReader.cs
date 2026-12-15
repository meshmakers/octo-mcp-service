using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Options;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Services.Knowledge;

/// <summary>The scope of a knowledge context read (AB#11102), as the caller gave it; the AI service validates it.</summary>
public sealed record KnowledgeContextQuery(
    IReadOnlyList<string> Repositories,
    string? SoftwarePart,
    string? FeatureId,
    int? MaxChars,
    string? Team = null);

/// <summary>A knowledge context read the AI service refused or could not answer.</summary>
/// <param name="message">What failed; never carries the token.</param>
/// <param name="errorCode">InvalidArgument, Forbidden, Unsupported or Unavailable.</param>
public sealed class KnowledgeContextReadException(string message, string errorCode) : Exception(message)
{
    /// <summary>InvalidArgument (400), Forbidden (401/403), Unsupported (409) or Unavailable (anything else).</summary>
    public string ErrorCode { get; } = errorCode;
}

/// <summary>
///     Reads the knowledge context from the AI service (AB#11102): the one implementation of the selection lives there
///     (<c>GET {tenantId}/v1/knowledgeContext</c>), so <c>knowledge_context</c>, the prompt <c>team-context</c> and
///     Studio's preview return the same answer.
/// </summary>
public interface IKnowledgeContextReader
{
    /// <summary>Reads the context of <paramref name="query" /> in <paramref name="tenantId" /> with the caller's token.</summary>
    /// <exception cref="KnowledgeContextReadException">The AI service refused or could not answer.</exception>
    Task<KnowledgeContextResponse> ReadAsync(McpServer server, string tenantId, KnowledgeContextQuery query,
        CancellationToken cancellationToken);
}

/// <summary>
///     <see cref="IKnowledgeContextReader" /> over HTTP: the caller's own token for the tenant (the session token, or the
///     exchanged token of another tenant, AB#4338 - as every AI service tool), never a token of the MCP service, so the
///     AI service reads with the caller's roles and the tenant's data policies.
/// </summary>
public sealed class HttpKnowledgeContextReader(IHttpClientFactory httpClientFactory, IOptions<OctoServiceUrlOptions> urls)
    : IKnowledgeContextReader
{
    /// <summary>Name of the HttpClient.</summary>
    public const string HttpClientName = "ai-knowledge-context";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task<KnowledgeContextResponse> ReadAsync(McpServer server, string tenantId, KnowledgeContextQuery query,
        CancellationToken cancellationToken)
    {
        var baseUrl = urls.Value.AiServiceUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new KnowledgeContextReadException("OctoServiceUrls:AiServiceUrl is not configured.", "Unavailable");
        }

        var token = await McpSessionContext.ResolveAccessTokenAsync(server, tenantId);
        if (token.Error != null || token.AccessToken == null)
        {
            throw new KnowledgeContextReadException(token.Error ?? Constants.NotAuthenticatedError, "Forbidden");
        }

        using var client = httpClientFactory.CreateClient(HttpClientName);
        return await SendAsync(client, Uri(baseUrl, tenantId, query), token.AccessToken, cancellationToken);
    }

    /// <summary>
    ///     Sends the read with <paramref name="accessToken" /> and maps the answer: 200 with a JSON body is the context;
    ///     400 InvalidArgument, 401/403 Forbidden, 404 and 409 Unsupported, any other status, a transport failure or a body
    ///     that is no context Unavailable - always a <see cref="KnowledgeContextReadException" />, never another exception
    ///     (except a cancellation the caller asked for).
    /// </summary>
    internal static async Task<KnowledgeContextResponse> SendAsync(HttpClient client, Uri uri, string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<KnowledgeContextResponse>(Json, cancellationToken) ??
                       throw new KnowledgeContextReadException("The AI service sent no context.", "Unavailable");
            }

            var detail = await DetailAsync(response, cancellationToken);
            throw response.StatusCode switch
            {
                HttpStatusCode.BadRequest => new KnowledgeContextReadException(detail ?? "Invalid scope.", "InvalidArgument"),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new KnowledgeContextReadException(
                    detail ?? "The AI service refused the token for this tenant.", "Forbidden"),
                HttpStatusCode.Conflict => new KnowledgeContextReadException(
                    detail ?? "The tenant has no team knowledge.", "Unsupported"),
                HttpStatusCode.NotFound => new KnowledgeContextReadException(
                    "The AI service of this tenant has no knowledge context read yet (it needs the AB#11102 release).",
                    "Unsupported"),
                _ => new KnowledgeContextReadException(
                    $"The AI service answered {(int)response.StatusCode}; try again later.", "Unavailable")
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or NotSupportedException ||
                                   (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // A proxy answering HTML, a cut body or a timeout is no context: an error result, never an escaped exception.
            throw new KnowledgeContextReadException("The AI service cannot be reached or sent no context; try again later.",
                "Unavailable");
        }
    }

    /// <summary>The read's URL: <c>{base}/{tenantId}/v1/knowledgeContext?repositories=..&amp;...</c>, every value escaped.</summary>
    public static Uri Uri(string baseUrl, string tenantId, KnowledgeContextQuery query)
    {
        var sb = new StringBuilder(baseUrl.TrimEnd('/')).Append('/').Append(System.Uri.EscapeDataString(tenantId))
            .Append("/v1/knowledgeContext");
        var separator = '?';
        void Add(string name, string value)
        {
            sb.Append(separator).Append(name).Append('=').Append(System.Uri.EscapeDataString(value));
            separator = '&';
        }

        foreach (var repository in query.Repositories)
        {
            Add("repositories", repository);
        }

        if (!string.IsNullOrWhiteSpace(query.SoftwarePart))
        {
            Add("softwarePart", query.SoftwarePart);
        }

        if (!string.IsNullOrWhiteSpace(query.FeatureId))
        {
            Add("featureId", query.FeatureId);
        }

        if (!string.IsNullOrWhiteSpace(query.Team))
        {
            Add("team", query.Team);
        }

        if (query.MaxChars != null)
        {
            Add("maxChars", query.MaxChars.Value.ToString(CultureInfo.InvariantCulture));
        }

        return new Uri(sb.ToString());
    }

    private static async Task<string?> DetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String
                ? detail.GetString()
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
