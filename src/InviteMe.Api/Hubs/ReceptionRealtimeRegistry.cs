namespace InviteMe.Api.Hubs;

// Matches the application's existing single-process drag/presence deployment model.
public sealed class ReceptionRealtimeRegistry
{
    private readonly object gate = new();
    private readonly Dictionary<string, HashSet<string>> members = [];
    private readonly HashSet<string> closed = [];
    public bool Join(string group, string connection)
    {
        lock (gate)
        {
            if (closed.Contains(group)) return false;
            if (!members.TryGetValue(group, out var connections)) members[group] = connections = [];
            connections.Add(connection); return true;
        }
    }
    public IReadOnlyList<string> Close(string group)
    {
        lock (gate) { closed.Add(group); return members.TryGetValue(group, out var connections) ? connections.ToArray() : []; }
    }
    public bool IsClosed(string group) { lock (gate) return closed.Contains(group); }
    public void Forget(string connection)
    {
        lock (gate) foreach (var connections in members.Values) connections.Remove(connection);
    }
}
