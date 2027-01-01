using System.Text;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     The one way a tool turns a file name that a caller (or a backend answer) supplies into a name and a path on the
///     server's disk. Invariant: a server-side temporary file a tool creates for a transfer always lies directly in
///     <see cref="Path.GetTempPath" />, whatever name the caller passes. Every tool that builds a temporary file from a
///     supplied name uses <see cref="Sanitize" /> for the name it shows and hands out, and <see cref="TempPathFor" />
///     for the path.
/// </summary>
internal static class SafeFileName
{
    /// <summary>Name used when neither the supplied name nor the fallback leaves a usable name.</summary>
    public const string DefaultName = "download.bin";

    /// <summary>
    ///     Reduces <paramref name="name" /> to a bare file name: only the part after the last directory separator of
    ///     either kind (<c>/</c> or <c>\</c>, on every platform), every character that is invalid in a file name on
    ///     any supported platform (also <c>:</c> and control characters) replaced by <c>_</c>, surrounding white space
    ///     and trailing dots removed. A name that is empty, white space or only dots afterwards falls back to
    ///     <paramref name="fallback" />, which is reduced the same way, and then to <see cref="DefaultName" />.
    /// </summary>
    public static string Sanitize(string? name, string? fallback = null)
    {
        return Reduce(name) ?? Reduce(fallback) ?? DefaultName;
    }

    /// <summary>
    ///     A fresh path directly in <see cref="Path.GetTempPath" /> for <paramref name="fileName" /> (reduced with
    ///     <see cref="Sanitize" /> again, so the call is safe with any input). Throws when the resolved path would not
    ///     lie directly in the temporary directory (defence in depth).
    /// </summary>
    public static string TempPathFor(string fileName)
    {
        var root = Path.GetFullPath(Path.GetTempPath());
        var path = Path.GetFullPath(Path.Combine(root, $"{Guid.NewGuid():N}_{Sanitize(fileName)}"));
        EnsureDirectlyUnder(path, root);
        return path;
    }

    /// <summary>
    ///     Throws <see cref="InvalidOperationException" /> unless the full form of <paramref name="path" /> lies
    ///     directly in the directory <paramref name="root" /> (not the directory itself, not a subdirectory).
    /// </summary>
    internal static void EnsureDirectlyUnder(string path, string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(fullPath);
        if (parent == null || Path.GetFileName(fullPath).Length == 0 || !string.Equals(Path.TrimEndingDirectorySeparator(parent), fullRoot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The temporary file path does not lie in the temporary directory.");
        }
    }

    private static string? Reduce(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var lastSeparator = name.LastIndexOfAny(['/', '\\']);
        var segment = lastSeparator >= 0 ? name[(lastSeparator + 1)..] : name;

        var builder = new StringBuilder(segment.Length);
        foreach (var c in segment)
        {
            builder.Append(IsInvalid(c) ? '_' : c);
        }

        var clean = builder.ToString().Trim().TrimEnd('.', ' ');
        return clean.Length == 0 || clean.All(c => c == '.') ? null : clean;
    }

    private static bool IsInvalid(char c) =>
        char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ||
        Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0;
}
