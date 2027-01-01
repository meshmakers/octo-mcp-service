using FluentAssertions;
using McpServices.Tests.Tools;
using Meshmakers.Octo.Backend.McpServices.Services;
using Xunit;

namespace McpServices.Tests.Services;

public class SafeFileNameTests
{
    [Theory]
    [MemberData(nameof(SuppliedFileNameCases.All), MemberType = typeof(SuppliedFileNameCases))]
    public void Sanitize_ReducesToBareName(string input, string? expected)
    {
        SafeFileName.Sanitize(input, "fallback.zip").Should().Be(expected ?? "fallback.zip");
    }

    [Theory]
    [MemberData(nameof(SuppliedFileNameCases.All), MemberType = typeof(SuppliedFileNameCases))]
    public void TempPathFor_StaysDirectlyInTempDirectory(string input, string? expected)
    {
        var path = SafeFileName.TempPathFor(input);

        SuppliedFileNameCases.AssertDirectlyInTempWithName(path, expected ?? SafeFileName.DefaultName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../")]
    public void Sanitize_UnusableNameAndFallback_UsesDefaultName(string? fallback)
    {
        SafeFileName.Sanitize("  ", fallback).Should().Be(SafeFileName.DefaultName);
    }

    [Fact]
    public void Sanitize_FallbackIsReducedToo()
    {
        SafeFileName.Sanitize(null, "a/../../t-dump.tar.gz").Should().Be("t-dump.tar.gz");
    }

    [Fact]
    public void Sanitize_KeepsOrdinaryName()
    {
        SafeFileName.Sanitize("my-backup.tar.gz").Should().Be("my-backup.tar.gz");
    }

    [Theory]
    [InlineData("sub/f.txt")]
    [InlineData("../f.txt")]
    [InlineData("")]
    public void EnsureDirectlyUnder_PathOutsideOrNotDirectlyInRoot_Throws(string relative)
    {
        var root = Path.GetFullPath(Path.GetTempPath());

        var act = () => SafeFileName.EnsureDirectlyUnder(Path.Combine(root, relative), root);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void EnsureDirectlyUnder_FileDirectlyInRoot_Passes()
    {
        var root = Path.GetFullPath(Path.GetTempPath());

        var act = () => SafeFileName.EnsureDirectlyUnder(Path.Combine(root, "f.txt"), root);

        act.Should().NotThrow();
    }
}
