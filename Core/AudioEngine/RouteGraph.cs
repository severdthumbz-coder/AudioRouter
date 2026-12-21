namespace AudioRouter.Core.AudioEngine;

/// <summary>
/// Loopback capture of a device includes everything played on it, so every running mirror or surround setup is a
/// set of "source -> target" links. A cycle in those links feeds audio back into itself and keeps getting louder.
/// </summary>
public static class RouteGraph
{
    /// <summary>True when sending <paramref name="sourceId"/> to <paramref name="targetIds"/> would let its audio
    /// come back to it through the <paramref name="running"/> links.</summary>
    public static bool WouldLoop(string sourceId, IEnumerable<string> targetIds,
                                 IEnumerable<(string Source, IEnumerable<string> Targets)> running)
    {
        var next = new Dictionary<string, List<string>>();
        foreach (var (src, targets) in running)
        {
            if (!next.TryGetValue(src, out var list)) next[src] = list = new();
            list.AddRange(targets);
        }

        var stack = new Stack<string>(targetIds);
        var seen = new HashSet<string>();
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            if (d == sourceId) return true;
            if (seen.Add(d) && next.TryGetValue(d, out var outs))
                foreach (var o in outs) stack.Push(o);
        }
        return false;
    }
}
