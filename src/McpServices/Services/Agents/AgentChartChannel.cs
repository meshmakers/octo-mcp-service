using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     AB#10273 (Tyr's conditions on the data app's dev channel): the chart channel check of the <c>chartChannel</c> part of
///     an entity constraint (<see cref="AgentArgumentConstraints" />). The pinned workload's single linked Helm repository
///     must name one of exactly two channel URLs, compared after normalisation; an empty chart version ("the newest chart")
///     is admitted only on the dev channel, a release channel needs an exact pinned version. Invariant: the builder can
///     deploy only a chart of meshmakers' own two public chart channels, and on a release tenant only the version a person
///     pinned. Fails closed on everything it cannot read.
/// </summary>
internal static partial class AgentChartChannel
{
    /// <summary>The dev channel: the newest main build of every chart (main-latest tenants such as test-2).</summary>
    internal const string DevRepositoryUrl = "https://meshmakers.github.io/helm-chart-build/";

    /// <summary>The release channel of the tenant-app charts (release tenants).</summary>
    internal const string ReleaseRepositoryUrl = "https://meshmakers.github.io/apps/";

    /// <summary>
    ///     Normalises a Helm repository URL for the exact comparison with the two channel URLs, or returns null when the
    ///     text is no plain https URL. Normalised: the scheme and host to lower case, a missing trailing slash of the path
    ///     added. Refused (null): another scheme, userinfo, an explicit port, a query or fragment (also empty ones), any
    ///     percent-encoding, backslash, whitespace, control or non-ASCII character (so no Unicode case folding such as the
    ///     Kelvin sign can turn another spelling into the host), and empty, <c>.</c> or <c>..</c> path segments.
    ///     The path keeps its case. The result is compared ordinally, so any other host or path differs.
    /// </summary>
    internal static string? NormalizeRepositoryUrl(string? text)
    {
        if (string.IsNullOrEmpty(text) ||
            text.Any(c => c > '\u007e' || char.IsWhiteSpace(c) || char.IsControl(c) ||
                              c is '\\' or '%' or '?' or '#' or '@'))
        {
            return null;
        }

        const string scheme = "https://";
        if (!text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = text[scheme.Length..];
        var slash = rest.IndexOf('/');
        var authority = slash < 0 ? rest : rest[..slash];
        var path = slash < 0 ? "/" : rest[slash..];

        // The authority is a bare DNS host: no port (also not ":443"), no userinfo (refused above), no IP literal.
        if (authority.Length == 0 || authority.Contains(':') || authority.Contains('[') ||
            !Uri.TryCreate(scheme + authority + "/", UriKind.Absolute, out var uri) ||
            uri.HostNameType != UriHostNameType.Dns ||
            !string.Equals(uri.Host, authority, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!path.EndsWith('/'))
        {
            path += "/";
        }

        var segments = path.Split('/');
        // segments[0] is the empty text before the leading slash, the last one the empty text after the trailing slash.
        if (segments.Skip(1).SkipLast(1).Any(s => s.Length == 0 || s is "." or ".."))
        {
            return null;
        }

        return scheme + authority.ToLowerInvariant() + path;
    }

    /// <summary>The channel of a repository URL: "dev", "release", or null for every other URL.</summary>
    internal static string? ChannelOf(string? repositoryUrl) => NormalizeRepositoryUrl(repositoryUrl) switch
    {
        DevRepositoryUrl => "dev",
        ReleaseRepositoryUrl => "release",
        _ => null
    };

    /// <summary>
    ///     The reason the chart version does not fit the channel, or null. An empty (or whitespace) version means "the
    ///     newest chart" to the controller and operator; it is admitted only on the dev channel. A pinned version must be
    ///     one exact SemVer 2 version (no range, no constraint such as <c>&gt;=1.0.0</c> or <c>~3.5</c>, no <c>v</c>
    ///     prefix, no whitespace), on both channels.
    /// </summary>
    internal static string? CheckVersion(string channel, string? chartVersion)
    {
        if (string.IsNullOrWhiteSpace(chartVersion))
        {
            return channel == "dev"
                ? null
                : "its ChartVersion is empty, which means the newest chart; on the release channel a pinned version is " +
                  "required";
        }

        return ExactVersion().IsMatch(chartVersion)
            ? null
            : "its ChartVersion is not one exact version (a range or constraint would select a chart nobody pinned)";
    }

    [GeneratedRegex(@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?(\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExactVersion();
}
