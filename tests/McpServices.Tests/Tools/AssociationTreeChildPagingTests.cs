using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Options;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#9101: <c>get_association_tree</c> reads the children of every node in bounded pages. Without childTake each
///     association-target query (every depth, every target type of the role) runs with take = 100, childTake 1000 is
///     accepted, 1001 is refused before any engine query, every node whose children were loaded carries one paging
///     block per target type, the hint leads to <c>navigate_associations</c> for the rest, and maxDepth is bounded.
/// </summary>
public class AssociationTreeChildPagingTests : TestBase
{
    private const string MachineFullId = "Industry.Basic-2.6.0/Machine-1";
    private const string MachineRtCkId = "Industry.Basic/Machine";
    private const string SensorFullId = "Industry.Basic-2.6.0/Sensor-1";
    private const string SensorRtCkId = "Industry.Basic/Sensor";
    private const string Role = "System/ParentChild";

    private readonly CkTypeGraph _machine;
    private readonly Dictionary<(string Origin, string Target), List<RtEntity>> _children = [];
    private readonly List<(string Origin, string Target, int? Skip, int? Take)> _targetCalls = [];
    private int _rootCount = 2;

    /// <summary>Children per (origin, target type); the roots get this many, deeper nodes <see cref="_deepFanOut" />.</summary>
    private int _rootFanOut = 250;

    private int _deepFanOut = 3;

    public AssociationTreeChildPagingTests()
    {
        _machine = CkGraphTestBuilder.BuildType(MachineFullId, ("Name", AttributeValueTypesDto.String, null));
        var sensor = CkGraphTestBuilder.BuildType(SensorFullId, ("Name", AttributeValueTypesDto.String, null));
        // SetupTryGetRtCkType answers every id with one graph: the Machine (set last) is the type the tests read.
        foreach (var type in new[] { sensor, _machine })
        {
            MockCkCacheService.Setup(c => c.GetCkType(It.IsAny<string>(), type.CkTypeId)).Returns(type);
            MockCkCacheService.Setup(c => c.GetRtCkType(It.IsAny<string>(), type.CkTypeId.ToRtCkId())).Returns(type);
            CkGraphTestBuilder.SetupTryGetRtCkType(MockCkCacheService, type);
        }

        MockCkCacheService.Setup(c => c.GetCkTypes(It.IsAny<string>())).Returns([_machine, sensor]);

        // Machines have Machine children through System/ParentChild (inbound).
        AddInboundChildType(MachineFullId);

        MockTenantRepository
            .Setup(r => r.GetCkTypeGraphAsync(It.IsAny<RtCkId<CkTypeId>>()))
            .ReturnsAsync(_machine);
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync(() =>
            {
                var roots = Enumerable.Range(0, _rootCount).Select(_ => Entity(MachineRtCkId)).ToList();
                return new ResultSet<RtEntity>(roots, roots.Count, null, null);
            });
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync((IOctoSession _, RtEntityId id) =>
                new RtEntity { RtId = id.RtId, CkTypeId = _machine.CkTypeId.ToRtCkId() });
        MockTenantRepository
            .Setup(r => r.GetRtAssociationTargetsAsync(It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>(),
                It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtCkId<CkAssociationRoleId>>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<GraphDirections>(), It.IsAny<IReadOnlyList<OctoObjectId>?>(),
                It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync((IOctoSession _, OctoObjectId origin, RtCkId<CkTypeId> _, RtCkId<CkAssociationRoleId> _,
                RtCkId<CkTypeId> target, GraphDirections _, IReadOnlyList<OctoObjectId>? _, RtEntityQueryOptions _,
                int? skip, int? take) => Targets(origin.ToString(), target.ToString(), skip, take));
    }

    /// <summary>
    ///     Adds an inbound System/ParentChild association to the Machine whose children are of type
    ///     <paramref name="childFullId" />, in the shape the engine builds it: the association is declared on the child
    ///     type and pointing to the Machine, and its inbound graph lands on the Machine with OriginCkTypeId = the child
    ///     type and TargetCkTypeId = the Machine itself (InheritanceResolver, same constructor).
    /// </summary>
    private void AddInboundChildType(string childFullId) =>
        _machine.Associations.In.Owned.Add(new CkTypeAssociationGraph("Children", MultiplicitiesDto.N,
            new CkId<CkTypeId>(childFullId),
            new CkTypeAssociationDto
            {
                CkRoleId = new CkId<CkAssociationRoleId>("System-2.0.0/ParentChild-1"),
                TargetCkTypeId = _machine.CkTypeId
            }));

    private static RtEntity Entity(string rtCkTypeId) =>
        new() { RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>(rtCkTypeId) };

    private bool IsRoot(string origin) => !_children.Values.Any(list => list.Any(e => e.RtId.ToString() == origin));

    private ResultSet<RtEntity> Targets(string origin, string target, int? skip, int? take)
    {
        _targetCalls.Add((origin, target, skip, take));
        if (!_children.TryGetValue((origin, target), out var all))
        {
            var fanOut = IsRoot(origin) ? _rootFanOut : _deepFanOut;
            all = Enumerable.Range(0, fanOut).Select(_ => Entity(target)).ToList();
            _children[(origin, target)] = all;
        }

        IEnumerable<RtEntity> page = all;
        if (skip.HasValue)
        {
            page = page.Skip(skip.Value);
        }

        if (take.HasValue)
        {
            page = page.Take(take.Value);
        }

        return new ResultSet<RtEntity>(page.ToList(), all.Count, null, null);
    }

    private Task<AssociationTreeResponse> Tree(int maxDepth = 2, int? childTake = null, int? maxNodes = null) =>
        RuntimeEntityCrudTools.GetAssociationTree(MockServer.Object, MachineFullId, Role,
            CkTypeAssociationDirectionDto.Inbound, maxDepth: maxDepth, childTake: childTake, maxNodes: maxNodes);

    private void GivenNodeBudget(int maxNodes) =>
        TestServiceProvider.RegisterService(Options.Create(new DynamicToolOptions { MaxAssociationTreeNodes = maxNodes }));

    [Fact]
    public async Task NoChildTake_EveryChildQuery_RunsWithTake100_AtDepth1And2()
    {
        var result = await Tree();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        _targetCalls.Should().NotBeEmpty();
        _targetCalls.Should().OnlyContain(c => c.Take == 100 && c.Skip == 0);
        var rootIds = result.Nodes!.Select(n => n.RtId).ToHashSet();
        _targetCalls.Should().Contain(c => rootIds.Contains(c.Origin), "depth 1: the children of the roots");
        _targetCalls.Should().Contain(c => !rootIds.Contains(c.Origin), "depth 2: the children of the children");
        result.Nodes!.Should().OnlyContain(n => n.Children!.Count == 100);
    }

    [Fact]
    public async Task ChildTake1000_IsAccepted()
    {
        var result = await Tree(maxDepth: 1, childTake: 1000);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        _targetCalls.Should().OnlyContain(c => c.Take == 1000);
        result.Nodes![0].Children.Should().HaveCount(250);
        result.Nodes![0].ChildPaging![0].Paging.HasMore.Should().BeFalse();
        result.Nodes![0].ChildPaging![0].Paging.DefaultTakeApplied.Should().BeFalse();
    }

    [Fact]
    public async Task ChildTake1001_IsRefusedWithTheNamedLimit_AndNoEngineQueryRuns()
    {
        var result = await Tree(childTake: 1001);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("childTake 1001 exceeds the maximum of 1000");
        result.ErrorMessage.Should().Contain("navigate_associations");
        _targetCalls.Should().BeEmpty();
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.IsAny<RtSecurityContext>()), Times.Never);
    }

    [Fact]
    public async Task ChildTakeZero_IsRefused()
    {
        var result = await Tree(childTake: 0);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("childTake 0 is invalid");
        _targetCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task ConfiguredMaximumBelow1000_LimitsTheChildPage()
    {
        TestServiceProvider.RegisterService(Options.Create(new DynamicToolOptions
        {
            MaxQueryResultLimit = 50, DefaultQueryLimit = 20
        }));

        var refused = await Tree(childTake: 51);
        var defaulted = await Tree(maxDepth: 1);

        refused.ErrorMessage.Should().StartWith("childTake 51 exceeds the maximum of 50");
        defaulted.IsSuccess.Should().BeTrue(defaulted.ErrorMessage);
        _targetCalls.Should().OnlyContain(c => c.Take == 20);
        defaulted.Nodes![0].ChildPaging![0].Paging.MaxTake.Should().Be(50);
    }

    [Fact]
    public async Task EveryNodeWithLoadedChildren_CarriesAPagingBlock_HasMoreAndNextSkipPerNode()
    {
        var result = await Tree();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var root = result.Nodes![0];
        var rootPaging = root.ChildPaging.Should().ContainSingle().Subject;
        rootPaging.TargetCkTypeId.Should().Be(MachineRtCkId);
        rootPaging.Paging.Skip.Should().Be(0);
        rootPaging.Paging.Take.Should().Be(100);
        rootPaging.Paging.DefaultTakeApplied.Should().BeTrue();
        rootPaging.Paging.MaxTake.Should().Be(1000);
        rootPaging.Paging.ReturnedCount.Should().Be(100);
        rootPaging.Paging.HasMore.Should().BeTrue("the root has 250 children");
        rootPaging.Paging.NextSkip.Should().Be(100);
        rootPaging.Paging.Hint.Should().Contain("navigate_associations")
            .And.Contain($"rtId='{root.RtId}'")
            .And.Contain($"ckRoleId='{Role}'")
            .And.Contain("direction='Inbound'")
            .And.Contain($"targetTypeId='{MachineRtCkId}'")
            .And.Contain("skip=100")
            .And.Contain($"tenantId='{DefaultTestTenantId}'", "the call must also work on the tenantless endpoint");

        // Depth 1 nodes loaded their children (depth 2): 3 each, no more.
        var child = root.Children![0];
        var childPaging = child.ChildPaging.Should().ContainSingle().Subject.Paging;
        childPaging.ReturnedCount.Should().Be(3);
        childPaging.HasMore.Should().BeFalse();
        childPaging.NextSkip.Should().BeNull();
        childPaging.Hint.Should().BeNull();

        // Depth 2 nodes are at maxDepth: their children were not loaded, so they carry no block.
        child.Children!.Should().OnlyContain(g => g.ChildPaging == null && g.Children == null);
    }

    [Fact]
    public async Task EveryTargetTypeOfTheRole_IsPagedSeparately_WithItsOwnBlock()
    {
        AddInboundChildType(SensorFullId);

        var result = await Tree(maxDepth: 1);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var root = result.Nodes![0];
        root.ChildPaging!.Select(p => p.TargetCkTypeId).Should().BeEquivalentTo([MachineRtCkId, SensorRtCkId]);
        root.ChildPaging!.Should().OnlyContain(p => p.Paging.ReturnedCount == 100 && p.Paging.HasMore);
        root.Children.Should().HaveCount(200);
        _targetCalls.Where(c => c.Origin == root.RtId).Select(c => c.Target)
            .Should().BeEquivalentTo([MachineRtCkId, SensorRtCkId]);
        _targetCalls.Should().OnlyContain(c => c.Take == 100);
    }

    [Fact]
    public async Task InboundChildren_AreQueriedByTheirOriginType_NotByTheParentsOwnType()
    {
        // Regression (found on the lane stack): the engine stores an inbound association on the parent's type with
        // TargetCkTypeId = the parent's own type. Reading the children of that type returned none for every role whose
        // children are of another type; the children are of the association's origin type.
        _machine.Associations.In.Owned.Clear();
        AddInboundChildType(SensorFullId);

        var result = await Tree(maxDepth: 1);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var root = result.Nodes![0];
        _targetCalls.Where(c => c.Origin == root.RtId).Select(c => c.Target).Should().Equal(SensorRtCkId);
        root.ChildPaging!.Select(p => p.TargetCkTypeId).Should().Equal(SensorRtCkId);
        root.Children.Should().HaveCount(100).And.OnlyContain(c => c.CkTypeId == SensorRtCkId);
        root.ChildPaging![0].Paging.Hint.Should().Contain(SensorRtCkId);
    }

    [Fact]
    public async Task TheHint_WalksTheChildrenOfANode_ToTheEnd_EveryChildExactlyOnce()
    {
        _rootCount = 1;
        var tree = await Tree(maxDepth: 1);
        tree.IsSuccess.Should().BeTrue(tree.ErrorMessage);
        var root = tree.Nodes!.Single();
        var seen = root.Children!.Select(c => c.RtId).ToList();
        var paging = root.ChildPaging!.Single();

        var nextSkip = paging.Paging.NextSkip;
        while (nextSkip != null)
        {
            var page = await RuntimeEntityCrudTools.NavigateAssociations(MockServer.Object, root.CkTypeId, root.RtId,
                Role, CkTypeAssociationDirectionDto.Inbound, paging.TargetCkTypeId, skip: nextSkip,
                take: paging.Paging.Take);
            page.IsSuccess.Should().BeTrue(page.ErrorMessage);
            seen.AddRange(page.Entities!.Select(e => e.RtId.ToString()));
            nextSkip = page.Paging!.NextSkip;
        }

        var all = _children[(root.RtId, MachineRtCkId)].Select(e => e.RtId.ToString()).ToList();
        seen.Should().HaveCount(250).And.OnlyHaveUniqueItems();
        seen.Should().BeEquivalentTo(all);
    }

    [Fact]
    public async Task MaxDepthAboveTheMaximum_IsRefused_AndNoEngineQueryRuns()
    {
        var result = await Tree(maxDepth: 6);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("maxDepth 6 exceeds the maximum of 5");
        _targetCalls.Should().BeEmpty();
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.IsAny<RtSecurityContext>()), Times.Never);
    }

    [Fact]
    public async Task MaxDepth5_IsAccepted_AndNegativeDepthIsRefused()
    {
        _rootCount = 1;
        _rootFanOut = 1;
        _deepFanOut = 1;

        var five = await Tree(maxDepth: 5);
        var negative = await Tree(maxDepth: -1);

        five.IsSuccess.Should().BeTrue(five.ErrorMessage);
        var depth = 0;
        var node = five.Nodes!.Single();
        while (node.Children != null)
        {
            depth++;
            node = node.Children.Single();
        }

        depth.Should().Be(5);
        negative.IsSuccess.Should().BeFalse();
        negative.ErrorMessage.Should().Contain("maxDepth -1 is negative");
    }

    [Fact]
    public async Task ConfiguredMaximumDepth_IsEnforced()
    {
        TestServiceProvider.RegisterService(Options.Create(new DynamicToolOptions { MaxAssociationTreeDepth = 3 }));

        var result = await Tree(maxDepth: 4);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("maxDepth 4 exceeds the maximum of 3");
    }

    [Fact]
    public async Task MaxDepth0_ReturnsRootsOnly_WithoutChildQueries()
    {
        var result = await Tree(maxDepth: 0);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Nodes.Should().HaveCount(2).And.OnlyContain(n => n.Children == null && n.ChildPaging == null);
        _targetCalls.Should().BeEmpty();
        result.Paging.Should().NotBeNull("the root paging block of AB#8904 is unchanged");
    }

    [Fact]
    public async Task NodeBudget_ExactlyHit_ReturnsTheCompleteTree_NotTruncated()
    {
        // 2 roots + 2 x 100 children = 202 nodes.
        GivenNodeBudget(202);

        var result = await Tree(maxDepth: 1);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.NodeBudget.Should().Be(202);
        result.NodeCount.Should().Be(202);
        result.Truncated.Should().BeFalse();
        result.TruncationHint.Should().BeNull();
        _targetCalls.Should().HaveCount(2).And.OnlyContain(c => c.Take == 100);
        result.Nodes!.Should().OnlyContain(n => n.ChildrenNotLoaded == null && n.Children!.Count == 100);
    }

    [Fact]
    public async Task NodeBudget_ExceededMidLevel_ShortensThePage_AndTheHintContinuesThere()
    {
        // 2 roots, the first root's 100 children, then only 48 of the second root's.
        GivenNodeBudget(150);

        var result = await Tree(maxDepth: 1);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.NodeCount.Should().Be(150);
        result.Truncated.Should().BeTrue();
        result.TruncationHint.Should().Contain("150");
        _targetCalls.Select(c => c.Take).Should().Equal(100, 48);
        var second = result.Nodes![1];
        second.Children.Should().HaveCount(48);
        var block = second.ChildPaging!.Single().Paging;
        block.ReturnedCount.Should().Be(48);
        block.HasMore.Should().BeTrue();
        block.NextSkip.Should().Be(48);
        block.Hint.Should().Contain("navigate_associations").And.Contain($"rtId='{second.RtId}'").And.Contain("skip=48");
    }

    [Fact]
    public async Task NodeBudget_ExhaustedBeforeALevel_RunsNoFurtherChildQueries_AndLeavesAHintPerNode()
    {
        // 2 roots + the first root's 100 children use the budget up before depth 2 and the second root.
        GivenNodeBudget(102);

        var result = await Tree(maxDepth: 2);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.NodeCount.Should().Be(102);
        result.Truncated.Should().BeTrue();
        _targetCalls.Should().ContainSingle("only the first root's children were read");
        var first = result.Nodes![0];
        first.ChildrenNotLoaded.Should().BeNull();
        first.Children.Should().HaveCount(100).And.OnlyContain(c => c.ChildrenNotLoaded == true);
        var second = result.Nodes[1];
        second.ChildrenNotLoaded.Should().BeTrue();
        second.Children.Should().BeNull();
        var block = second.ChildPaging!.Single().Paging;
        block.ReturnedCount.Should().Be(0);
        block.HasMore.Should().BeTrue();
        block.NextSkip.Should().Be(0);
        block.Hint.Should().Contain("navigate_associations").And.Contain($"rtId='{second.RtId}'")
            .And.Contain("skip=0").And.Contain($"tenantId='{DefaultTestTenantId}'");
    }

    [Fact]
    public async Task MaxNodes_CanOnlyLowerTheConfiguredBudget()
    {
        GivenNodeBudget(150);

        var raised = await Tree(maxDepth: 1, maxNodes: 100_000);
        var lowered = await Tree(maxDepth: 1, maxNodes: 120);
        var refused = await Tree(maxDepth: 1, maxNodes: 0);

        raised.IsSuccess.Should().BeTrue(raised.ErrorMessage);
        raised.NodeBudget.Should().Be(150, "a caller value above the configured budget is clamped to it");
        raised.NodeCount.Should().Be(150);
        lowered.IsSuccess.Should().BeTrue(lowered.ErrorMessage);
        lowered.NodeBudget.Should().Be(120);
        lowered.NodeCount.Should().Be(120);
        refused.IsSuccess.Should().BeFalse();
        refused.ErrorMessage.Should().Contain("maxNodes 0");
    }

    [Fact]
    public void EffectiveNodeBudget_FallsBackTo5000_ForAnInvalidConfiguration()
    {
        new DynamicToolOptions().GetEffectiveMaxAssociationTreeNodes().Should().Be(5000);
        new DynamicToolOptions { MaxAssociationTreeNodes = 0 }.GetEffectiveMaxAssociationTreeNodes().Should().Be(5000);
        new DynamicToolOptions { MaxAssociationTreeNodes = 200_000 }.IsMaxAssociationTreeNodesValid().Should().BeFalse();
        new DynamicToolOptions { MaxAssociationTreeNodes = 200_000 }.GetEffectiveMaxAssociationTreeNodes().Should().Be(5000);
        new DynamicToolOptions { MaxAssociationTreeNodes = 20_000 }.GetEffectiveMaxAssociationTreeNodes().Should().Be(20_000);
    }

    [Fact]
    public void EffectiveDepthLimit_FallsBackTo5()
    {
        new DynamicToolOptions().GetEffectiveMaxAssociationTreeDepth().Should().Be(5);
        new DynamicToolOptions { MaxAssociationTreeDepth = 0 }.GetEffectiveMaxAssociationTreeDepth().Should().Be(5);
        new DynamicToolOptions { MaxAssociationTreeDepth = 8 }.GetEffectiveMaxAssociationTreeDepth().Should().Be(8);
    }
}
