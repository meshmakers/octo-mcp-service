using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Backend.McpServices.Models;

/// <summary>
///     Response for recursive association tree traversal
/// </summary>
public sealed class AssociationTreeResponse : ErrorResponse
{
    /// <summary>
    ///     The CK Role ID used for traversal
    /// </summary>
    public required string CkRoleId { get; init; }

    /// <summary>
    ///     The direction of traversal
    /// </summary>
    public required string Direction { get; init; }

    /// <summary>
    ///     Maximum depth of traversal
    /// </summary>
    public int MaxDepth { get; init; }

    /// <summary>
    ///     The tree nodes with their children
    /// </summary>
    public IList<AssociationTreeNode>? Nodes { get; init; }

    /// <summary>
    ///     Paging state of this result: applied skip and page size, whether more items may exist and the skip of the
    ///     next page (AB#8904).
    /// </summary>
    public QueryPagingInfo? Paging { get; init; }

    /// <summary>
    ///     The node budget of this call (AB#9101): most nodes (roots and children of every depth) it returns, the
    ///     configured <c>DynamicTools:MaxAssociationTreeNodes</c> or the caller's lower <c>maxNodes</c>.
    /// </summary>
    public int NodeBudget { get; init; }

    /// <summary>
    ///     Nodes in this result (roots and children of every depth).
    /// </summary>
    public int NodeCount { get; init; }

    /// <summary>
    ///     True when the node budget cut the tree, so children (or roots) may be missing: a page was shortened or children
    ///     were not read (the tool cannot know without a query whether an unread node has children). Nodes with
    ///     <c>childrenNotLoaded</c> true, and child pages with <c>hasMore</c> true, carry the continuation hint.
    /// </summary>
    public bool Truncated { get; init; }

    /// <summary>
    ///     How to continue a truncated tree; null when the tree is complete within the budget.
    /// </summary>
    public string? TruncationHint { get; init; }
}

/// <summary>
///     A node in the association tree with optional children
/// </summary>
public sealed class AssociationTreeNode
{
    /// <summary>
    ///     Runtime ID of this entity
    /// </summary>
    public required string RtId { get; init; }

    /// <summary>
    ///     CK Type ID of this entity
    /// </summary>
    public required string CkTypeId { get; init; }

    /// <summary>
    ///     Entity attributes (filtered by attributePaths if specified)
    /// </summary>
    public IList<RtEntityAttributeDto>? Attributes { get; init; }

    /// <summary>
    ///     Child nodes at the next depth level
    /// </summary>
    public IList<AssociationTreeNode>? Children { get; init; }

    /// <summary>
    ///     Paging state of the children of this node, one entry per target type of the role (AB#9101): every node whose
    ///     children were loaded carries it. Each target type is read with at most one page (default 100, maximum
    ///     1000); <c>hasMore</c> says whether more children of that type exist and the hint names the
    ///     <c>navigate_associations</c> call for the next page. Null when the children were not loaded (depth reached)
    ///     or the role has no target type.
    /// </summary>
    public IList<AssociationChildPaging>? ChildPaging { get; init; }

    /// <summary>
    ///     True when the node budget was used up before the children of at least one target type of this node were read
    ///     (AB#9101): <c>childPaging</c> then has, for each such target type, a block with <c>returnedCount</c> 0,
    ///     <c>nextSkip</c> 0 and the <c>navigate_associations</c> call that reads them.
    /// </summary>
    public bool? ChildrenNotLoaded { get; init; }
}

/// <summary>
///     Paging state of the children of one tree node for one target type of the role (AB#9101).
/// </summary>
public sealed class AssociationChildPaging
{
    /// <summary>
    ///     Target CK type id whose children this block describes (pass it as <c>targetTypeId</c> to
    ///     <c>navigate_associations</c>).
    /// </summary>
    public required string TargetCkTypeId { get; init; }

    /// <summary>
    ///     The paging block (AB#8904 shape): skip, take, maxTake, returnedCount, hasMore, nextSkip and hint.
    /// </summary>
    public required QueryPagingInfo Paging { get; init; }
}
