using System.Security.Claims;
using System.Text.Json;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     AB#5550: reads the <c>act</c> ("actor") claim of a validated token into the list of client ids that acted, so the
///     mandate check (<c>AgentMandateGuard</c>) can apply the mandate of an agent named there.
///     <para>
///     Identity issues <c>act</c> as a flat string, the actor's <c>client_id</c> (on-behalf-of delegation, run-scoped
///     agent delegation, agent exchange, impersonation). RFC 8693 also allows a JSON object
///     (<c>{"sub": "...", "act": {...}}</c>) whose nested <c>act</c> names the earlier actors; the JWT bearer handler
///     hands such a value over as JSON text. Both forms are read; the outermost actor comes first.
///     </para>
///     <para>
///     Fail closed: more than one <c>act</c> claim, an empty value, a value with other characters than a client id has, a JSON value that
///     is no object, an object without a string <c>client_id</c> or <c>sub</c>, a nested <c>act</c> that is no object,
///     or a chain deeper than <see cref="MaxDepth" /> is malformed. A malformed <c>act</c> is never read as "no act".
///     </para>
/// </summary>
internal static class ActorChain
{
    /// <summary>The JWT claim type of the actor (RFC 8693 §4.1).</summary>
    public const string ActClaimType = "act";

    /// <summary>The run claim of a run-scoped agent token (octo-identity-services <c>AgentRunConstants</c>).</summary>
    public const string RunClaimType = "octo_run";

    /// <summary>AB#8480: the claim of a confirm token, <c>&lt;proposal id&gt;:&lt;payload hash&gt;</c>.</summary>
    public const string ProposalClaimType = "octo_proposal";

    /// <summary>The deepest actor chain that is read; deeper chains are malformed.</summary>
    public const int MaxDepth = 8;

    private const int MaxIdLength = 200;

    /// <summary>Parses the <c>act</c> claims of one token.</summary>
    /// <param name="actClaims">Every claim of type <see cref="ActClaimType" /> of the principal.</param>
    /// <returns>The actor client ids (outermost first) and whether the claim is malformed.</returns>
    public static (string[] Actors, bool Malformed) Parse(IReadOnlyList<Claim> actClaims)
    {
        if (actClaims.Count == 0)
        {
            return ([], false);
        }

        if (actClaims.Count > 1)
        {
            return ([], true);
        }

        var value = actClaims[0].Value;
        var looksLikeJson = actClaims[0].ValueType == "JSON" || value.TrimStart().StartsWith('{');
        if (!looksLikeJson)
        {
            return IsValidId(value) ? ([value], false) : ([], true);
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            var actors = new List<string>();
            return ReadObject(document.RootElement, actors, 1) ? (actors.ToArray(), false) : ([], true);
        }
        catch (JsonException)
        {
            return ([], true);
        }
    }

    private static bool ReadObject(JsonElement element, List<string> actors, int depth)
    {
        if (depth > MaxDepth || element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var id = StringProperty(element, "client_id") ?? StringProperty(element, "sub");
        if (!IsValidId(id))
        {
            return false;
        }

        actors.Add(id!);
        if (!element.TryGetProperty(ActClaimType, out var nested))
        {
            return true;
        }

        return ReadObject(nested, actors, depth + 1);
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    /// <summary>A client id or subject: 1-200 characters out of letters, digits and <c>- _ . : @</c>.</summary>
    private static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxIdLength &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '@');
}
