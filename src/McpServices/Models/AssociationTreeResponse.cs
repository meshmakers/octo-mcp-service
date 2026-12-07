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
