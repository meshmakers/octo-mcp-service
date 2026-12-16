using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Backend.McpServices.Services.Knowledge;

/// <summary>
///     AB#11101 (System.Ai 4.30.0, Feature AB#11017): the team knowledge of a page or version - scope (team, person,
///     repositories, software part, Feature), review date and evidence (commits, work items). Values are stored
///     normalised (see <see cref="KnowledgeTeamScope" />), so a scope filter is an exact comparison in the database.
/// </summary>
internal sealed record KnowledgeTeamMeta(
    string? Team,
    string? Person,
    IReadOnlyList<string> Repositories,
    string? SoftwarePart,
    string? Feature,
    DateTime? ReviewBy,
    IReadOnlyList<string> Commits,
    IReadOnlyList<string> WorkItems)
{
    public static readonly KnowledgeTeamMeta Empty = new(null, null, [], null, null, null, [], []);

    /// <summary>True when the page is scoped to a team, person, repository, software part or Feature.</summary>
    public bool HasScope => !string.IsNullOrEmpty(Team) || !string.IsNullOrEmpty(Person) || Repositories.Count > 0 ||
                            !string.IsNullOrEmpty(SoftwarePart) || !string.IsNullOrEmpty(Feature);

    public bool HasEvidence => Commits.Count > 0 || WorkItems.Count > 0;

    /// <summary>True when nothing of the team knowledge is set.</summary>
    public bool IsEmpty => !HasScope && !HasEvidence && ReviewBy == null;
}

/// <summary>The scope filters of <c>knowledge_search</c> (normalised; <c>null</c> = no filter).</summary>
internal sealed record KnowledgeScopeFilter(
    string? Team,
    string? Person,
    string? Repository,
    string? SoftwarePart,
    string? Feature)
{
    public bool IsEmpty => Team == null && Person == null && Repository == null && SoftwarePart == null && Feature == null;

    /// <summary>True when the page's team knowledge matches every filter that is set.</summary>
    public bool Matches(KnowledgeTeamMeta meta) =>
        (Team == null || meta.Team == Team) &&
        (Person == null || meta.Person == Person) &&
        (Repository == null || meta.Repositories.Contains(Repository, StringComparer.Ordinal)) &&
        (SoftwarePart == null || meta.SoftwarePart == SoftwarePart) &&
        (Feature == null || meta.Feature == Feature);

    /// <summary>The same filters as database field filters (AnyEq on the repository list, Equals on the rest).</summary>
    public void ApplyTo(RtEntityQueryOptions options)
    {
        if (Team != null)
        {
            options.Field(KnowledgeTeamScope.TeamAttribute, FieldFilterOperator.Equals, Team);
        }

        if (Person != null)
        {
            options.Field(KnowledgeTeamScope.PersonAttribute, FieldFilterOperator.Equals, Person);
        }

        if (Repository != null)
        {
            options.Field(KnowledgeTeamScope.RepositoriesAttribute, FieldFilterOperator.AnyEq, Repository);
        }

        if (SoftwarePart != null)
        {
            options.Field(KnowledgeTeamScope.SoftwarePartAttribute, FieldFilterOperator.Equals, SoftwarePart);
        }

        if (Feature != null)
        {
            options.Field(KnowledgeTeamScope.FeatureAttribute, FieldFilterOperator.Equals, Feature);
        }
    }
}

/// <summary>
///     AB#11101: reading, writing, validating and normalising the team knowledge of knowledge pages. Normal forms: team
///     and software part are lower-case keys (letters and digits joined by single hyphens, "AI Platform" =
///     <c>ai-platform</c>); a person and a repository are lower-case names (letters, digits, '.', '_', '-', and '@' for a
///     person); a Feature and a work item are <c>AB#&lt;id&gt;</c>; a commit is 7 to 40 lower-case hex characters; the
///     review date is a UTC date. The scope never changes who reads a page (no read policy); it only selects pages.
/// </summary>
internal static partial class KnowledgeTeamScope
{
    public const string TeamAttribute = "ScopeTeam";
    public const string PersonAttribute = "ScopePerson";
    public const string RepositoriesAttribute = "ScopeRepositories";
    public const string SoftwarePartAttribute = "ScopeSoftwarePart";
    public const string FeatureAttribute = "ScopeFeature";
    public const string ReviewByAttribute = "ReviewBy";
    public const string CommitsAttribute = "EvidenceCommits";
    public const string WorkItemsAttribute = "EvidenceWorkItems";

    /// <summary>Days after the write that a scoped page written without reviewBy is reviewed (AC 2 of AB#11101).</summary>
    public const int DefaultReviewDays = 90;

    /// <summary>Latest review date: at most this many days ahead.</summary>
    public const int MaxReviewDays = 3 * 366;

    /// <summary>Most entries of one list (repositories, commits, work items).</summary>
    public const int MaxListEntries = 20;

    /// <summary>Longest key or name.</summary>
    public const int MaxNameLength = 100;

    /// <summary>The message of a tenant whose System.Ai has no team knowledge.</summary>
    public const string UnsupportedMessage =
        "Scope, reviewBy and evidence need System.Ai 4.30.0 on this tenant (the AI service imports it on its next start).";

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9._@-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PersonPattern();

    [GeneratedRegex("^(?:AB#)?([0-9]{1,9})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex WorkItemPattern();

    [GeneratedRegex("^[0-9a-f]{7,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex CommitPattern();

    /// <summary>True when the tenant's page type has the team knowledge attributes (System.Ai 4.30.0).</summary>
    public static bool IsSupported(IEnumerable<string> pageAttributeNames) =>
        pageAttributeNames.Contains(TeamAttribute, StringComparer.Ordinal);

    public static KnowledgeTeamMeta Read(RtEntity entity) => new(
        NullIfEmpty(entity.GetAttributeStringValueOrDefault(TeamAttribute)),
        NullIfEmpty(entity.GetAttributeStringValueOrDefault(PersonAttribute)),
        Strings(entity, RepositoriesAttribute),
        NullIfEmpty(entity.GetAttributeStringValueOrDefault(SoftwarePartAttribute)),
        NullIfEmpty(entity.GetAttributeStringValueOrDefault(FeatureAttribute)),
        ToDate(entity.GetAttributeValueOrDefault(ReviewByAttribute)),
        Strings(entity, CommitsAttribute),
        Strings(entity, WorkItemsAttribute));

    /// <summary>
    ///     Writes every team attribute (an unset key as "", an unset list as [], an unset review date as null). Used for a
    ///     page update (partial: the values written replace the stored ones) and for every new version.
    /// </summary>
    public static void Write(RtEntity entity, KnowledgeTeamMeta meta)
    {
        entity.SetAttributeValue(TeamAttribute, AttributeValueTypesDto.String, meta.Team ?? string.Empty);
        entity.SetAttributeValue(PersonAttribute, AttributeValueTypesDto.String, meta.Person ?? string.Empty);
        entity.SetAttributeValue(RepositoriesAttribute, AttributeValueTypesDto.StringArray, meta.Repositories.ToList());
        entity.SetAttributeValue(SoftwarePartAttribute, AttributeValueTypesDto.String, meta.SoftwarePart ?? string.Empty);
        entity.SetAttributeValue(FeatureAttribute, AttributeValueTypesDto.String, meta.Feature ?? string.Empty);
        // AB#11105: an unset review date is written as null, so a write that removes it clears the stored one.
        entity.SetAttributeValue(ReviewByAttribute, AttributeValueTypesDto.DateTime, meta.ReviewBy);

        entity.SetAttributeValue(CommitsAttribute, AttributeValueTypesDto.StringArray, meta.Commits.ToList());
        entity.SetAttributeValue(WorkItemsAttribute, AttributeValueTypesDto.StringArray, meta.WorkItems.ToList());
    }

    /// <summary>
    ///     A team or software part key: lower case, every run of other characters than letters and digits becomes one
    ///     hyphen ("Studio &amp; UX" = <c>studio-ux</c>). Null for null; an error for a value without a letter or digit.
    /// </summary>
    public static string? Key(string? value, string field, out string? error)
    {
        error = null;
        if (value == null)
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var c in value.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var key = builder.ToString().TrimEnd('-');
        if (value.Trim().Length == 0)
        {
            return string.Empty;
        }

        if (key.Length == 0 || key.Length > MaxNameLength)
        {
            error = $"{field} is not a valid key: letters and digits, at most {MaxNameLength} characters (e.g. 'ai-platform').";
        }

        return key;
    }

    public static string? Person(string? value, out string? error) =>
        Name(value, "scopePerson", PersonPattern(), "letters, digits, '.', '_', '-', '@'", out error);

    public static string? Repository(string? value, string field, out string? error) =>
        Name(value, field, RepositoryPattern(), "letters, digits, '.', '_', '-'", out error);

    /// <summary>A Feature or work item reference: <c>AB#123</c> or <c>123</c> become <c>AB#123</c>.</summary>
    public static string? WorkItem(string? value, string field, out string? error)
    {
        error = null;
        if (value == null)
        {
            return null;
        }

        if (value.Trim().Length == 0)
        {
            return string.Empty;
        }

        var match = WorkItemPattern().Match(value.Trim());
        if (!match.Success || long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) == 0)
        {
            error = $"{field} is not a work item reference: use AB#<id>, e.g. AB#11017.";
            return null;
        }

        return "AB#" + long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Normalises a list; null keeps the stored list. An empty entry or more than 20 entries is an error. Error messages
    ///     of this class never repeat the given value: it may hold a secret the content guard has not seen yet.
    /// </summary>
    public static List<string>? List(List<string>? values, string field, Func<string, string?> normalise,
        out string? error)
    {
        error = null;
        if (values == null)
        {
            return null;
        }

        if (values.Count > MaxListEntries)
        {
            error = $"{field} holds {values.Count} entries; at most {MaxListEntries}.";
            return null;
        }

        var result = new List<string>();
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            var normalised = string.IsNullOrWhiteSpace(value) ? null : normalise(value);
            if (string.IsNullOrEmpty(normalised))
            {
                // AB#11101: the message names the position, never the value (it may hold a secret).
                error = $"{field} has an invalid entry at position {index + 1}.";
                return null;
            }

            if (!result.Contains(normalised, StringComparer.Ordinal))
            {
                result.Add(normalised);
            }
        }

        return result;
    }

    public static string? Commit(string value) =>
        CommitPattern().IsMatch(value.Trim().ToLowerInvariant()) ? value.Trim().ToLowerInvariant() : null;

    /// <summary>
    ///     The review date (YYYY-MM-DD) as a UTC date; null keeps the stored one. Not before <paramref name="today" />
    ///     and at most <see cref="MaxReviewDays" /> days ahead.
    /// </summary>
    public static DateTime? ReviewBy(string? value, DateTime today, out string? error)
    {
        error = null;
        if (value == null)
        {
            return null;
        }

        if (!DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
        {
            error = "reviewBy is not a date: use YYYY-MM-DD.";
            return null;
        }

        date = DateTime.SpecifyKind(date.Date, DateTimeKind.Utc);
        if (date < today.Date)
        {
            error = "reviewBy is in the past: give a date from today on.";
            return null;
        }

        if (date > today.Date.AddDays(MaxReviewDays))
        {
            error = "reviewBy is more than three years ahead.";
            return null;
        }

        return date;
    }

    private static string? Name(string? value, string field, Regex pattern, string allowed, out string? error)
    {
        error = null;
        if (value == null)
        {
            return null;
        }

        var name = value.Trim().ToLowerInvariant();
        if (name.Length == 0)
        {
            return string.Empty;
        }

        if (name.Length > MaxNameLength || !pattern.IsMatch(name))
        {
            error = $"{field} is not a valid name: {allowed}, at most {MaxNameLength} characters.";
            return null;
        }

        return name;
    }

    private static IReadOnlyList<string> Strings(RtEntity entity, string attribute) =>
        entity.GetAttributeValueOrDefault(attribute) is System.Collections.IEnumerable values and not string
            ? values.Cast<object?>().Select(v => v?.ToString()).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!)
                .ToList()
            : [];

    private static DateTime? ToDate(object? value) => value switch
    {
        DateTime d => d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d.ToUniversalTime(),
        DateTimeOffset o => o.UtcDateTime,
        string s when DateTime.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) => parsed,
        _ => null
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
