using Shubbak.Core.Layouts;
using Shubbak.Core.Tree;

namespace Shubbak.Core.Wm;

/// <summary>One live layout edit. Node ids, unlike handles or app matchers, never identify a replacement window.</summary>
internal sealed class LayoutCheckpoint
{
    private readonly record struct Entry(NodeId Id, ILayout? Layout, int Children, double Ratio, bool Tiled);
    private readonly List<Entry> _tree = [];
    internal string? Operation { get; set; }
    internal long Gesture { get; set; }
    internal Guid Revision { get; set; }

    internal void Capture(WorkspaceNode workspace)
    {
        _tree.Clear();
        Append(workspace);
    }

    private void Append(Node node)
    {
        _tree.Add(new(node.Id, (node as ContainerNode)?.Layout, node.Children.Count, node.SizeRatio,
            node is WindowNode { IsTiled: true }));
        for (int i = 0; i < node.Children.Count; i++) Append(node.Children[i]);
    }

    internal bool Matches(WorkspaceNode workspace, bool geometry)
    {
        int index = 0;
        return Visit(workspace, ref index, geometry) && index == _tree.Count;
    }

    private bool Visit(Node node, ref int index, bool geometry)
    {
        if (index >= _tree.Count) return false;
        Entry entry = _tree[index++];
        if (((!geometry || entry.Layout is null) && entry.Id != node.Id) || entry.Children != node.Children.Count) return false;
        if (geometry && (entry.Layout != (node as ContainerNode)?.Layout || Math.Abs(entry.Ratio - node.SizeRatio) > 1e-12)) return false;
        for (int i = 0; i < entry.Children; i++)
            if (!Visit(node.Children[i], ref index, geometry)) return false;
        return true;
    }

    internal bool Restore(WorkspaceNode workspace)
    {
        int index = 0;
        if (Matches(workspace, geometry: false))
        {
            // Resize, cycle and equalise keep the topology. Keep its actual containers too.
            ApplyGeometry(workspace, ref index);
            return true;
        }

        var live = workspace.DescendantWindows().ToDictionary(w => w.Id);
        Dictionary<NodeId, WindowNode> matched = [];
        foreach (Entry entry in _tree)
            if (entry.Layout is null && live.TryGetValue(entry.Id, out var window) && window.IsTiled == entry.Tiled)
                matched.Add(entry.Id, window);
        if (matched.Count == 0 && _tree.Count > 1) return false;

        foreach (WindowNode window in matched.Values) TreeOps.Detach(window);
        Entry root = _tree[index++];
        workspace.Layout = root.Layout!;
        RebuildChildren(workspace, root.Children, matched, ref index);
        return true;
    }

    private void ApplyGeometry(Node node, ref int index)
    {
        Entry entry = _tree[index++];
        node.SizeRatio = entry.Ratio;
        if (node is not ContainerNode container) return;
        container.Layout = entry.Layout!;
        for (int i = 0; i < container.Count; i++) ApplyGeometry(container.Children[i], ref index);
    }

    private void RebuildChildren(ContainerNode parent, int count, Dictionary<NodeId, WindowNode> matched, ref int index)
    {
        // Only the root can already contain children: arrivals, or windows whose tiling state changed.
        int kept = parent.Count;
        Span<double> shares = count + kept <= 32 ? stackalloc double[count + kept] : new double[count + kept];
        for (int i = 0; i < kept; i++) shares[count + i] = parent.Children[i].SizeRatio;
        int placed = 0;
        double total = 0;
        for (int i = 0; i < count; i++)
        {
            Entry entry = _tree[index++];
            Node child;
            if (entry.Layout is { } layout)
            {
                var container = new ContainerNode(layout);
                RebuildChildren(container, entry.Children, matched, ref index);
                if (container.Count == 0) continue;
                child = container;
                if (container.Count == 1 && entry.Children > 1)
                {
                    child = container.Children[0];
                    container.Remove(child);
                }
            }
            else if (matched.TryGetValue(entry.Id, out var window)) child = window;
            else continue;
            parent.Insert(placed, child);
            shares[placed++] = entry.Ratio;
            total += entry.Ratio;
        }
        if (placed == 0) return;
        double part = (double)placed / parent.Count;
        for (int i = 0; i < placed; i++) shares[i] *= part / total;
        for (int i = 0; i < kept; i++) shares[placed + i] = shares[count + i] * (1 - part);
        parent.SetRatios(shares[..parent.Count]);
    }
}
