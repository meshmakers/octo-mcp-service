using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     AB#10273: a <b>heuristic</b> check of a pipeline definition an agent deploys (<c>deploy_pipeline</c>) or imports
///     (<c>import_runtime_model</c>), enforced through a grant's <c>pipelineNodes</c> or <c>runtimeModel</c> constraint
///     (<see cref="AgentArgumentConstraints" />). It is defense in depth and closes nothing: <c>ApplyChanges@2</c> applies
///     update infos built at runtime from data paths, so a static look at the nodes cannot bind what a pipeline writes.
///     The control that closes the write is that the pipeline's service account cannot write System.Communication types
///     (AB#10274 criterion A). Refused, fail closed:
///     <list type="bullet">
///         <item>a definition that does not parse, nests deeper than <see cref="MaxDepth" /> or is empty;</item>
///         <item>a node type of <see cref="ForbiddenNodes" /> (deploys pipelines, runs code or MCP tools, reveals secrets,
///         provisions tenants), with or without <c>@version</c>, any casing;</item>
///         <item>any key or value that names the System.Communication model (<c>System.Communication/…</c> or
///         <c>System.Communication-&lt;version&gt;/…</c>, any casing): a write or a method call on its types, but also a
///         read - the heuristic does not tell them apart;</item>
///         <item>a cross-tenant target (<see cref="CrossTenantKeys" />);</item>
///         <item>a type, role or origin/target type taken from a data path (<see cref="DynamicTargetKeys" />).</item>
///     </list>
///     A YAML alias is followed once for mappings and sequences (each is visited at most once, so an alias cannot
///     multiply the work); a scalar is checked under every key it appears under, so an aliased node name is still
///     checked as a node type.
/// </summary>
internal static partial class PipelineNodeHeuristic
{
    /// <summary>Nested mappings and sequences read at most; a deeper definition is refused.</summary>
    internal const int MaxDepth = 64;

    /// <summary>Node types an agent's pipeline never uses (version suffix and casing ignored).</summary>
    internal static readonly HashSet<string> ForbiddenNodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DeployPipeline", "ExecuteCSharp", "McpToolCall", "RevealSecret", "GrafanaProvisionTenant",
        "GrafanaDeprovisionTenant", "WriteVerifiedCaller"
    };

    /// <summary>Keys that point a node at another tenant (ApplyChanges@2, GetRtEntitiesBy*).</summary>
    internal static readonly HashSet<string> CrossTenantKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "targetTenant", "targetTenants", "targetTenantId"
    };

    /// <summary>Keys that take the written type or role from the data instead of the definition.</summary>
    internal static readonly HashSet<string> DynamicTargetKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ckTypeIdPath", "originCkTypeIdPath", "targetCkTypeIdPath", "associationRoleIdPath"
    };

    /// <summary>The prefix of every message, so a refusal names the check as a heuristic.</summary>
    internal const string Prefix = "the heuristic pipeline node check refuses the definition";

    /// <summary>The reason the definition is refused, or null when the heuristic finds nothing.</summary>
    public static string? FindRefusal(string? definition)
    {
        if (string.IsNullOrWhiteSpace(definition))
        {
            return $"{Prefix}: it is empty";
        }

        var stream = new YamlStream();
        try
        {
            using var reader = new StringReader(definition);
            stream.Load(reader);
        }
        catch (YamlException)
        {
            return $"{Prefix}: it cannot be read as YAML or JSON";
        }

        if (stream.Documents.Count == 0)
        {
            return $"{Prefix}: it is empty";
        }

        var visited = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
        foreach (var document in stream.Documents)
        {
            var refusal = Visit(document.RootNode, null, 0, visited);
            if (refusal != null)
            {
                return refusal;
            }
        }

        return null;
    }

    private static string? Visit(YamlNode node, string? key, int depth, HashSet<YamlNode> visited)
    {
        // Only mappings and sequences are visited once (an alias cycle would never end). A scalar is checked under
        // every key it appears under: an alias "type: *n" of a scalar first seen under another key must still be
        // checked as a node type (AB#10273, Kassandra round 1).
        if (node is not YamlScalarNode && !visited.Add(node))
        {
            return null;
        }

        switch (node)
        {
            case YamlScalarNode scalar:
                return CheckScalar(key, scalar.Value);
            case YamlMappingNode mapping:
                if (depth >= MaxDepth)
                {
                    return $"{Prefix}: it is nested deeper than {MaxDepth} levels";
                }

                foreach (var (keyNode, valueNode) in mapping.Children)
                {
                    var name = (keyNode as YamlScalarNode)?.Value;
                    if (name == null)
                    {
                        return $"{Prefix}: it has a key that is not a plain value";
                    }

                    var keyRefusal = CheckKey(name);
                    if (keyRefusal != null)
                    {
                        return keyRefusal;
                    }

                    var refusal = Visit(valueNode, name, depth + 1, visited);
                    if (refusal != null)
                    {
                        return refusal;
                    }
                }

                return null;
            case YamlSequenceNode sequence:
                if (depth >= MaxDepth)
                {
                    return $"{Prefix}: it is nested deeper than {MaxDepth} levels";
                }

                foreach (var child in sequence.Children)
                {
                    var refusal = Visit(child, key, depth + 1, visited);
                    if (refusal != null)
                    {
                        return refusal;
                    }
                }

                return null;
            default:
                return null;
        }
    }

    private static string? CheckKey(string key)
    {
        if (CrossTenantKeys.Contains(key))
        {
            return $"{Prefix}: '{key}' targets another tenant";
        }

        if (DynamicTargetKeys.Contains(key))
        {
            return $"{Prefix}: '{key}' takes the written type or role from the data";
        }

        return NamesCommunication(key) ? $"{Prefix}: it names the System.Communication model ('{key}')" : null;
    }

    private static string? CheckScalar(string? key, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (string.Equals(key, "type", StringComparison.OrdinalIgnoreCase))
        {
            var at = value.IndexOf('@');
            var nodeName = (at < 0 ? value : value[..at]).Trim();
            if (ForbiddenNodes.Contains(nodeName))
            {
                return $"{Prefix}: the node '{value}' is not allowed for an agent's pipeline";
            }
        }

        return NamesCommunication(value) ? $"{Prefix}: it names the System.Communication model ('{Shorten(value)}')" : null;
    }

    private static bool NamesCommunication(string text) => CommunicationModel().IsMatch(text);

    private static string Shorten(string text) => text.Length > 80 ? text[..80] + "…" : text;

    // System.Communication/Type or System.Communication-4.20.0/Type-1, any casing, anywhere in the text.
    [GeneratedRegex(@"System\.Communication(-[0-9][^/\s]*)?\s*/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CommunicationModel();
}
