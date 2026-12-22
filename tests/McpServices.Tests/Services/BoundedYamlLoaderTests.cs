using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace McpServices.Tests.Services;

/// <summary>
///     The one YAML load of the agent checks and the depth limit it shares with <c>validate_pipeline_definition</c>.
///     Invariant: the own scan refuses every document the YAML library would refuse for its depth (its limit differs by
///     version), and nothing the library throws leaves the loader.
/// </summary>
public class BoundedYamlLoaderTests
{
    private const int Limit = PipelineDefinitionLimits.MaxDocumentDepth;

    /// <summary>Every form with a value innermost (<c>x</c>) and with an empty collection innermost.</summary>
    public static TheoryData<string, string> Forms()
    {
        var data = new TheoryData<string, string>();
        foreach (var form in new[]
                 { "flow-map", "flow-seq", "flow-mixed", "flow-key", "block-map", "block-seq", "block-mixed" })
        {
            data.Add(form, "x");
            data.Add(form, "[]");
            data.Add(form, "{}");
        }

        return data;
    }

    // The empty collection is a level itself.
    private static string Nested(string form, int levels, string leaf) =>
        NestedYaml.Build(form, leaf == "x" ? levels : levels - 1, leaf);

    [Fact]
    public void Limit_IsTheDepthEveryLibraryVersionLoads() => Limit.Should().Be(99);

    [Theory]
    [MemberData(nameof(Forms))]
    public void Load_AtTheLimit_Loads(string form, string leaf)
    {
        var yaml = Nested(form, Limit, leaf);

        var (stream, refusal) = BoundedYamlLoader.Load(yaml);

        refusal.Should().BeNull("the library loads what the scan admits");
        stream!.Documents.Should().ContainSingle();
        PipelineDefinitionLimits.CheckText(yaml).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public void Load_AboveTheLimit_IsRefusedByTheOwnScan(string form, string leaf)
    {
        foreach (var levels in new[] { Limit + 1, Limit + 2, 1_000 })
        {
            var yaml = Nested(form, levels, leaf);

            var (stream, refusal) = BoundedYamlLoader.Load(yaml);

            stream.Should().BeNull();
            refusal.Should().Contain($"the limit is {Limit}", "{0} levels are refused with the own error", levels);
            PipelineDefinitionLimits.CheckText(yaml).Should().Be(refusal);
        }
    }

    [Theory]
    [InlineData("flow-map")]
    [InlineData("flow-seq")]
    public void Load_FarAboveTheLimit_IsRefused(string form)
    {
        BoundedYamlLoader.Load(NestedYaml.Build(form, 50_000, "x")).Refusal.Should().Contain($"the limit is {Limit}");
    }

    // The library counts an alias as one node whatever it expands to, so only the own scan sees the depth of a chain.
    [Theory]
    [InlineData(2, 49, true)] // 1 + 2 * 49 = 99 levels
    [InlineData(98, 1, true)] // 99
    [InlineData(3, 33, false)] // 100
    [InlineData(99, 1, false)] // 100
    [InlineData(3_000, 1, false)]
    public void Load_AliasChain_IsCountedExpanded(int links, int levelsPerLink, bool admitted)
    {
        var yaml = NestedYaml.AliasChain(links, levelsPerLink);

        var (stream, refusal) = BoundedYamlLoader.Load(yaml);

        (stream != null).Should().Be(admitted);
        if (admitted)
        {
            refusal.Should().BeNull();
        }
        else
        {
            refusal.Should().Contain($"the limit is {Limit}");
        }

        PipelineDefinitionLimits.CheckText(yaml).Should().Be(refusal);
    }

    [Theory]
    [InlineData(97, true)] // the root mapping, the key's mapping and the 97 levels of the anchor: 99
    [InlineData(98, false)]
    public void Load_AliasAsAMappingKey_IsCountedExpanded(int anchorLevels, bool admitted)
    {
        var yaml = $"a: &a {NestedYaml.Build("flow-seq", anchorLevels, "x")}\nb: {{? *a : y}}\n";

        (BoundedYamlLoader.Load(yaml).Stream != null).Should().Be(admitted);
    }

    [Fact]
    public void Load_AliasOfAScalarAtTheLimit_Loads() =>
        BoundedYamlLoader.Load($"v: &v x\nd: {NestedYaml.Build("flow-seq", Limit - 1, "*v ")}\n").Refusal.Should().BeNull();

    [Theory]
    [InlineData("a: &a [*a ]\n")] // recursive
    [InlineData("&a {? *a : x}\n")] // recursive, as a mapping key
    [InlineData("a: *b\nb: &b x\n")] // before its anchor
    [InlineData("a: &a x\n---\nb: *a\n")] // anchor of another document
    public void Load_AliasWithoutACompleteAnchor_IsRefused(string yaml)
    {
        BoundedYamlLoader.Load(yaml).Refusal.Should().Contain("refers to an anchor that is not defined");
    }

    [Fact]
    public void Load_AliasBomb_IsRefused()
    {
        BoundedYamlLoader.Load(NestedYaml.AliasBomb()).Refusal.Should()
            .Contain($"the limit is {PipelineDefinitionLimits.MaxExpandedYamlNodes}");
    }

    [Theory]
    [InlineData("a: [unclosed\n")]
    [InlineData("a: 1\na: 2\n")]
    [InlineData("...\n?")] // the scanner throws an InvalidOperationException
    [InlineData(": [\n@")] // the parser throws an InvalidOperationException
    [InlineData("!!]")] // the tag parser throws an ArgumentException
    public void Load_WhatTheLibraryCannotRead_IsRefused(string yaml)
    {
        var (stream, refusal) = BoundedYamlLoader.Load(yaml);

        stream.Should().BeNull();
        refusal.Should().StartWith(BoundedYamlLoader.Unreadable).And.NotContain(yaml);
        PipelineDefinitionLimits.CheckText(yaml).Should().BeNull("the parser reports a malformed text, not the limits");
    }

    [Theory]
    [InlineData("\uFEFFimage: x\n")]
    [InlineData("a: 1\n\uFEFFimage: x\n")]
    [InlineData("a: 1\n---\n\uFEFFimage: x\n")]
    public void Load_TextAnotherReaderMaySeeDifferently_IsRefused(string yaml)
    {
        // Load returns no text, so the caller's text is read later as it is.
        var (stream, refusal) = BoundedYamlLoader.Load(yaml);

        stream.Should().BeNull();
        refusal.Should().StartWith("it holds");
    }

    [Fact]
    public void Load_UnpairedSurrogate_IsRefused() =>
        // Not as InlineData: attribute strings are stored as UTF-8, which already replaces the character.
        BoundedYamlLoader.Load("a: b\uD800\n").Refusal.Should().Contain("surrogate");

    [Theory]
    [InlineData("\uFEFF\uFEFFimage: x\n")]
    [InlineData("\uFEFFa: 1\n\uFEFFimage: x\n")]
    public void Check_FurtherByteOrderMark_IsRefused(string yaml)
    {
        var (text, refusal) = BoundedYamlLoader.Check(yaml);

        text.Should().BeNull();
        refusal.Should().Contain("byte order mark");
    }

    [Fact]
    public void Check_ReturnsTheTextAReaderOfItsBytesSees()
    {
        BoundedYamlLoader.Check("\uFEFFa: b\uD800\n").Should().Be(("a: b\uFFFD\n", (string?)null));
        BoundedYamlLoader.Check(NestedYaml.Build("flow-map", Limit + 1, "x")).Text.Should().BeNull();
    }

    [Fact]
    public void Load_DepthErrorOfTheLibrary_IsARefusalAndNoException()
    {
        // The safety net behind the scan: with the own limit out of the way the library decides. Since 18.1.2 it
        // refuses this depth with an InvalidOperationException, older versions load it.
        var yaml = NestedYaml.Build("flow-map", 150, "x");
        var libraryRefuses = Record.Exception(() => new YamlStream().Load(new StringReader(yaml))) != null;

        var (stream, refusal) = BoundedYamlLoader.Load(yaml, long.MaxValue, int.MaxValue);

        refusal.Should().Be(libraryRefuses ? BoundedYamlLoader.Unreadable : null);
        (stream == null).Should().Be(libraryRefuses);
    }
}
