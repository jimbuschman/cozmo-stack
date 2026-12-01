namespace Cozmo.Bridge;

// Host-only per-call receipt. Cursor identity avoids tag reuse and concurrent callers.
internal sealed class ReplyReceipt(Action<long> acknowledge)
{
    private readonly object gate = new();
    private readonly HashSet<long> cursors = [];
    private bool delivered;
    internal bool Eligible { get; set; }

    internal void Record(long cursor)
    {
        lock (gate)
        {
            if (delivered) acknowledge(cursor);
            else cursors.Add(cursor);
        }
    }

    internal bool Contains(long cursor)
    {
        lock (gate) return cursors.Contains(cursor);
    }

    internal void Deliver()
    {
        if (!Eligible) return;
        lock (gate)
        {
            delivered = true;
            foreach (var cursor in cursors) acknowledge(cursor);
            cursors.Clear();
        }
    }
}
