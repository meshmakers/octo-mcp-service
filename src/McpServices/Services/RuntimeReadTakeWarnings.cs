using System.Globalization;
using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     AB#8911: warnings (never errors) of <c>validate_pipeline_definition</c> for runtime-read nodes whose total the
///     mesh adapter's read cap may cut or, in mode Enforce, refuse: <c>GetRtEntitiesByType@1</c> (read by type, not by
///     <c>ckInterfaceId</c>) and <c>GetQueryById@1</c> without <c>take</c>, with a negative <c>take</c> (the cap counts it as
///     no take) or with a <c>take</c> above the recommended page size. <c>GetRtEntitiesByWellKnownName@1</c> is not
///     capped (its read is bounded by the names it resolves) and gets no warning. A definition with such a node stays valid and still deploys.
/// </summary>
public static class RuntimeReadTakeWarnings
{
    /// <summary>The recommended largest take of one node read (the adapter's default <c>RuntimeReadGuard:MaxTake</c>).</summary>
    public const int RecommendedMaxTake = 1000;

    /// <summary>The stable code of the warning.</summary>
    public const string Code = "RUNTIME_READ_WITHOUT_TAKE";

    private static readonly HashSet<string> CappedReadNodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "GetRtEntitiesByType@1", "GetQueryById@1"
    };

    /// <summary>The warnings of a parsed definition, in document order, with the JSON pointer of each node.</summary>
    public static List<PipelineDefinitionWarning> Find(JsonNode? definition)
    {
        var warnings = new List<PipelineDefinitionWarning>();
        if (definition is JsonObject root)
        {
            foreach (var list in new[] { "triggers", "transformations", "nodes" })
            {
                Visit(Property(root, list), "/" + list, warnings);
            }
        }

        return warnings;
    }

    private static void Visit(JsonNode? list, string path, List<PipelineDefinitionWarning> warnings)
    {
        if (list is not JsonArray array)
        {
            return;
        }

        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject node)
            {
                continue;
            }

            var nodePath = path + "/" + i.ToString(CultureInfo.InvariantCulture);
            Check(node, nodePath, warnings);
            Visit(Property(node, "transformations"), nodePath + "/transformations", warnings);
            if (Property(node, "cases") is JsonArray cases)
            {
                for (var c = 0; c < cases.Count; c++)
                {
                    if (cases[c] is JsonObject switchCase)
                    {
                        Visit(Property(switchCase, "transformations"),
                            nodePath + "/cases/" + c.ToString(CultureInfo.InvariantCulture) + "/transformations",
                            warnings);
                    }
                }

                Visit(Property(node, "default"), nodePath + "/default", warnings);
            }
        }
    }

    private static void Check(JsonObject node, string path, List<PipelineDefinitionWarning> warnings)
    {
        if (Property(node, "type") is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var type) ||
            !CappedReadNodes.Contains(type))
        {
            return;
        }

        // An interface read requires take (at most 1000) already; the schema and the node refuse it without.
        if (string.Equals(type, "GetRtEntitiesByType@1", StringComparison.OrdinalIgnoreCase) &&
            Property(node, "ckInterfaceId") is JsonValue)
        {
            return;
        }

        var take = Property(node, "take");
        if (take is null)
        {
            warnings.Add(new PipelineDefinitionWarning(path, type, Code,
                $"{type} reads without take. The adapter reads the whole result today; an operator may cap it " +
                $"(RuntimeReadGuard:DefaultTake) or refuse it (mode Enforce, RUNTIME_READ_UNBOUNDED). Set a take of at " +
                $"most {RecommendedMaxTake} and page with skip."));
            return;
        }

        if (take is JsonValue negative && negative.TryGetValue<long>(out var below) && below < 0)
        {
            warnings.Add(new PipelineDefinitionWarning(path, type, Code,
                $"{type} reads with a negative take ({below.ToString(CultureInfo.InvariantCulture)}), which counts as " +
                "no take: an operator may cap it (RuntimeReadGuard:DefaultTake) or refuse it (mode Enforce, " +
                $"RUNTIME_READ_UNBOUNDED). Set a take of at most {RecommendedMaxTake} and page with skip."));
            return;
        }

        if (take is JsonValue value && value.TryGetValue<long>(out var number) && number > RecommendedMaxTake)
        {
            warnings.Add(new PipelineDefinitionWarning(path, type, Code,
                $"{type} reads with take {number.ToString(CultureInfo.InvariantCulture)}, above the recommended page " +
                $"size {RecommendedMaxTake}. An operator may cut it (RuntimeReadGuard:MaxResultTake) or refuse it " +
                "(mode Enforce, RUNTIME_READ_UNBOUNDED). Page with skip and a take of at most the page size."));
        }
    }

    private static JsonNode? Property(JsonObject obj, string name) =>
        obj.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>A warning of <c>validate_pipeline_definition</c>: the definition stays valid.</summary>
/// <param name="Path">JSON pointer of the node, e.g. <c>/transformations/2</c>.</param>
/// <param name="NodeType">The node type.</param>
/// <param name="Code">The stable code.</param>
/// <param name="Message">What to change.</param>
public sealed record PipelineDefinitionWarning(string Path, string NodeType, string Code, string Message);
