using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     The one way this service loads caller- or tenant-supplied YAML, for itself (<see cref="Load(string)" />) and before
///     it hands the text to a serializer (<see cref="Check" />). The text is scanned first
///     (<see cref="PipelineDefinitionLimits.ScanYaml" />), so a document that nests too deep, expands to too many nodes or
///     uses a recursive or forward alias is refused before it is loaded, with the limit in the message. Fails closed:
///     whatever the library still throws becomes a refusal, never an exception a caller has to know. YamlDotNet reports
///     its own depth limit as an <see cref="InvalidOperationException" />, not as a <see cref="YamlException" />.
/// </summary>
/// <remarks>
///     A check and a later reader must see the same text. <see cref="Load(string)" /> cannot hand a changed text on, so
///     it refuses a text with a byte order mark or an unpaired surrogate. <see cref="Check" /> returns the text to read:
///     as a reader of the UTF-8 bytes sees it, without one leading mark; a further mark is refused.
/// </remarks>
internal static class BoundedYamlLoader
{
    /// <summary>The refusal of a text the library cannot load; for a parse error the position follows.</summary>
    internal const string Unreadable = "it cannot be read as YAML or JSON";

    private const char ByteOrderMark = '\uFEFF';

    /// <summary>Loads <paramref name="text" />; exactly one of the two results is set.</summary>
    public static (YamlStream? Stream, string? Refusal) Load(string text) =>
        Load(text, PipelineDefinitionLimits.MaxExpandedYamlNodes, PipelineDefinitionLimits.MaxDocumentDepth);

    /// <summary>
    ///     Checks <paramref name="text" /> for a caller that reads it with a serializer. Returns the text to read, which
    ///     is exactly the checked one, or the refusal. Never read the original text instead.
    /// </summary>
    public static (string? Text, string? Refusal) Check(string text)
    {
        var normalized = Normalize(text);
        var (_, refusal) = Load(normalized);
        return refusal == null ? (normalized, null) : (null, refusal);
    }

    /// <summary>Loads with other limits; tests only.</summary>
    internal static (YamlStream? Stream, string? Refusal) Load(string text, long maxNodes, int maxDepth)
    {
        try
        {
            if (text.Contains(ByteOrderMark))
            {
                return (null, "it holds a byte order mark");
            }

            if (!string.Equals(text, Normalize(text), StringComparison.Ordinal))
            {
                return (null, "it holds an unpaired surrogate character");
            }

            if (PipelineDefinitionLimits.ScanYaml(text, maxNodes, maxDepth).Refusal is { } refusal)
            {
                return (null, refusal);
            }

            var stream = new YamlStream();
            using var reader = new StringReader(text);
            stream.Load(reader);
            return (stream, null);
        }
        catch (YamlException ex)
        {
            // The position only: the message of the library may quote the text.
            return (null, $"{Unreadable} (line {ex.Start.Line}, column {ex.Start.Column})");
        }
        catch (Exception)
        {
            // A check that cannot read its input refuses it, whatever the library throws.
            return (null, Unreadable);
        }
    }

    // The text as a reader of its UTF-8 bytes sees it: an unpaired surrogate becomes the replacement character, one
    // leading byte order mark is skipped.
    private static string Normalize(string text)
    {
        var decoded = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
        return decoded.StartsWith(ByteOrderMark) ? decoded[1..] : decoded;
    }
}
