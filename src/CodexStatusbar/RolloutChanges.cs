namespace CodexStatusbar;

/// <summary>Watcher hints, not an event log. Polling the selected rollout remains authoritative.</summary>
internal sealed class RolloutChanges : IDisposable
{
    internal const int Capacity = 256;
    private readonly object _gate = new();
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private bool _needsDiscovery;
    private bool _disposed;

    public void Add(string path)
    {
        lock (_gate)
        {
            if (_disposed || _needsDiscovery) return;
            if (_paths.Count < Capacity || _paths.Contains(path))
            {
                _paths.Add(path);
            }
            else
            {
                _paths.Clear();
                _needsDiscovery = true;
            }
        }
    }

    public void RequireDiscovery()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _paths.Clear();
            _needsDiscovery = true;
        }
    }

    public (string[] Paths, bool NeedsDiscovery) Take()
    {
        lock (_gate)
        {
            var batch = (_paths.Count == 0 ? [] : _paths.ToArray(), _needsDiscovery);
            _paths.Clear();
            _needsDiscovery = false;
            return batch;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _paths.Clear();
            _needsDiscovery = false;
        }
    }
}
