namespace Nealytics.Engine.Infrastructure.Query;

using System;
using System.Collections.Generic;

public enum FilterGroupKind
{
    All,
    Any,
    None,
}

public sealed record FilterNode(
    FilterGroupKind? Group,
    QueryFilter? Leaf,
    IReadOnlyList<FilterNode> Children)
{
    public static FilterNode FromLeaf(QueryFilter filter) =>
        new(null, filter, Array.Empty<FilterNode>());

    public static FilterNode FromGroup(FilterGroupKind kind, IReadOnlyList<FilterNode> children) =>
        new(kind, null, children);

    public void CollectLeaves(List<QueryFilter> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (Leaf is QueryFilter leaf)
        {
            target.Add(leaf);
            return;
        }
        foreach (FilterNode child in Children)
        {
            child.CollectLeaves(target);
        }
    }

    public int LeafCount()
    {
        if (Leaf is not null)
        {
            return 1;
        }
        int total = 0;
        foreach (FilterNode child in Children)
        {
            total += child.LeafCount();
        }
        return total;
    }
}
