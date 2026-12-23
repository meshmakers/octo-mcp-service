using System.Text;

namespace McpServices.Tests.Services;

/// <summary>Builds YAML documents that nest a leaf inside a given number of mappings and sequences.</summary>
internal static class NestedYaml
{
    /// <summary>
    ///     <paramref name="depth" /> collections around <paramref name="leaf" />. Forms: <c>flow-map</c>, <c>flow-seq</c>,
    ///     <c>flow-mixed</c>, <c>block-map</c>, <c>block-seq</c>, <c>block-mixed</c> and <c>flow-key</c> (every mapping
    ///     is the key of the one around it).
    /// </summary>
    public static string Build(string form, int depth, string leaf) => form switch
    {
        "flow-map" => Repeat("{a: ", depth) + leaf + Repeat("}", depth),
        "flow-seq" => Repeat("[", depth) + leaf + Repeat("]", depth),
        "flow-mixed" => (depth % 2 == 0 ? "" : "[") + Repeat("{a: [", depth / 2) + leaf + Repeat("]}", depth / 2) +
                        (depth % 2 == 0 ? "" : "]"),
        "flow-key" => Repeat("{? ", depth) + leaf + Repeat(" : y}", depth),
        "block-map" => BlockMap(depth, leaf),
        "block-seq" => Repeat("- ", depth) + leaf + "\n",
        "block-mixed" => BlockMixed(depth, leaf),
        _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
    };

    /// <summary>
    ///     A mapping of anchors in which every anchor nests the one before it: 1 + <paramref name="links" /> *
    ///     <paramref name="levelsPerLink" /> levels once the aliases are expanded, while the text itself nests only
    ///     1 + <paramref name="levelsPerLink" />.
    /// </summary>
    public static string AliasChain(int links, int levelsPerLink)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < links; i++)
        {
            sb.Append($"a{i}: &a{i} ").Append(Build("flow-seq", levelsPerLink, i == 0 ? "x" : $"*a{i - 1} ")).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>Nine levels of ten aliases each: about ten billion nodes once expanded.</summary>
    public static string AliasBomb() =>
        "a0: &a0 [x, x, x, x, x, x, x, x, x, x]\n" + string.Concat(Enumerable.Range(1, 9).Select(i =>
            $"a{i}: &a{i} [{string.Join(", ", Enumerable.Repeat($"*a{i - 1} ", 10))}]\n"));

    private static string BlockMap(int depth, string leaf)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            sb.Append(' ', i).Append("a:").Append(i == depth - 1 ? $" {leaf}" : "").Append('\n');
        }

        return sb.ToString();
    }

    // A sequence whose item is a mapping, repeated; an odd depth gets one more mapping at the root.
    private static string BlockMixed(int depth, string leaf)
    {
        var sb = new StringBuilder(depth % 2 == 0 ? "" : "r:\n");
        for (var i = 0; i < depth / 2; i++)
        {
            sb.Append(' ', 4 * i + 2).Append("- a:").Append(i == depth / 2 - 1 ? $" {leaf}" : "").Append('\n');
        }

        return sb.ToString();
    }

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
}
