using System.Collections.Generic;

namespace Rupture.Dismemberment.Classes.HeadWounds;

/// <summary>
/// Small bounded pool of head-wound result workspaces. One workspace holds several megabytes of list capacity plus its
/// union scratch, so geometry jobs rent one instead of allocating. Unused captures are donated on return; captures never
/// rent, because a corpse retains its winning capture. The main thread and the "RPT Geometry" worker both use it, hence
/// the lock. A workspace may only be returned once no thread can still read it; instances beyond the cap are dropped to
/// the GC. Rented instances keep stale data: <c>CopySource</c> and generation overwrite everything a result reads.
/// </summary>
internal static class HeadWoundWorkspacePool
{
    private const int MaximumPooled = 4;
    private static readonly object Gate = new object();
    private static readonly Stack<ProceduralHeadWoundWorkspace> Free = new Stack<ProceduralHeadWoundWorkspace>(MaximumPooled);

    internal static ProceduralHeadWoundWorkspace Rent()
    {
        lock (Gate)
        {
            if (Free.Count != 0) return Free.Pop();
        }
        return new ProceduralHeadWoundWorkspace();
    }

    internal static void Return(ProceduralHeadWoundWorkspace workspace)
    {
        if (workspace == null) return;
        lock (Gate)
        {
            // A double return would hand one instance to two users.
            if (Free.Count >= MaximumPooled || Free.Contains(workspace)) return;
            Free.Push(workspace);
        }
    }

    /// <summary>Drops every pooled instance at raid teardown so no memory is held across raids.</summary>
    internal static void Clear()
    {
        lock (Gate) Free.Clear();
    }
}
