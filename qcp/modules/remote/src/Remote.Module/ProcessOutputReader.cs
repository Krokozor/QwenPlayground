using System.Text;

namespace Remote.Module;

/// <summary>
/// Capped reader for a process's redirected output (shell tool, bug B4). Keeps at most
/// <c>maxBytes</c> of text but DRAINS the rest of the stream: a reader that simply stops would
/// fill the pipe buffer and block the child process forever. Pure logic — unit tested.
/// </summary>
internal static class ProcessOutputReader
{
    /// <summary>Captured output: the kept text and whether it was cut at the cap.</summary>
    internal readonly record struct Captured(string Text, bool Truncated);

    /// <summary>
    /// Reads <paramref name="reader"/> to EOF, keeping at most <c>maxBytes</c> chars
    /// (chars, not bytes — the text is already decoded; the cap bounds memory, which is what
    /// matters). The remainder of the stream is drained and discarded.
    /// </summary>
    internal static async Task<Captured> ReadCappedAsync(StreamReader reader, int maxBytes)
    {
        var capture = new CappedCapture(maxBytes);
        return await capture.RunAsync(reader);
    }

    /// <summary>
    /// A capped capture that is OBSERVABLE MID-FLIGHT: <see cref="RunAsync"/> reads to EOF
    /// (or faults), while <see cref="Snapshot"/> can be called at any time to get what has
    /// been captured so far. Needed for bughunt iter-3 H1: after a process exits NORMALLY,
    /// a background grandchild may still hold the output pipe open, so EOF never arrives —
    /// the shell handler cannot wait for it forever (that would block the connection's
    /// request queue for good). It waits a bounded deadline, then snapshots the partial
    /// output and answers. The snapshot is consistent (lock-guarded) and never throws.
    /// </summary>
    internal sealed class CappedCapture
    {
        private readonly object _lock = new();
        private readonly int _maxBytes;
        private readonly StringBuilder _sb = new();
        private int _kept;
        private bool _truncated;

        public CappedCapture(int maxBytes)
        {
            _maxBytes = maxBytes <= 0 ? 1024 * 1024 : maxBytes;
        }

        /// <summary>What has been captured so far (safe to call while <see cref="RunAsync"/> runs).</summary>
        public Captured Snapshot()
        {
            lock (_lock)
            {
                return new Captured(_sb.ToString(), _truncated);
            }
        }

        /// <summary>
        /// Reads the stream to EOF, keeping at most the cap and draining the rest. Returns the
        /// final snapshot. Faults (closed/disposed stream) propagate — the caller decides whether
        /// a faulted reader matters (the shell handler snapshots anyway).
        /// </summary>
        public async Task<Captured> RunAsync(StreamReader reader)
        {
            var buf = new char[8192];
            while (true)
            {
                int n = await reader.ReadAsync(buf.AsMemory());
                if (n <= 0) break; // EOF
                lock (_lock)
                {
                    int room = _maxBytes - _kept;
                    if (room > 0)
                    {
                        int take = Math.Min(n, room);
                        _sb.Append(buf, 0, take);
                        _kept += take;
                        if (take < n) _truncated = true; // this chunk overflowed the cap
                    }
                    else
                    {
                        _truncated = true; // everything from here on is discarded (but drained)
                    }
                }
            }
            return Snapshot();
        }
    }
}
