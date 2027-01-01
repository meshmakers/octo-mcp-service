using FluentAssertions;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     Supplied file names with directory parts, rooted or drive paths, empty names and invalid characters, and the
///     bare name each tool must reduce them to (<c>null</c> = the tool's default name). Shared by the tests of every
///     tool that creates a server-side temporary file from a supplied name.
/// </summary>
public static class SuppliedFileNameCases
{
    /// <summary>Input name, expected bare name (null: the tool's default).</summary>
    public static TheoryData<string, string?> All => new()
    {
        { "../x", "x" },
        { "a/../../x", "x" },
        { "/etc/x", "x" },
        { "..\\x", "x" },
        { "C:\\x", "x" },
        { "", null },
        { "   ", null },
        { "..", null },
        { "a<b>:c|d?.txt", "a_b__c_d_.txt" },
        { "nul\0name", "nul_name" },
    };

    /// <summary>
    ///     Asserts that <paramref name="path" /> lies directly in the temporary directory and ends with the expected
    ///     bare name.
    /// </summary>
    public static void AssertDirectlyInTempWithName(string? path, string expectedName)
    {
        path.Should().NotBeNull();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var full = Path.GetFullPath(path!);
        full.Should().StartWith(root + Path.DirectorySeparatorChar);
        Path.GetDirectoryName(full).Should().Be(root);
        Path.GetFileName(full).Should().EndWith("_" + expectedName);
    }
}
