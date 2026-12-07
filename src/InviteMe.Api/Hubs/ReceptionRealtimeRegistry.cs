namespace InviteMe.Api.Hubs;

// Matches the application's existing single-process drag/presence deployment model.
public sealed class ReceptionRealtimeRegistry
{
    private readonly object gate = new();
    private readonly Dictionary<string, HashSet<string>> members = [];
    private readonly HashSet<string> closed = [];
    private readonly Dictionary<(Guid WeddingId, Guid UserId, string ConnectionId), HashSet<string>> coHostGroups = [];

    public void Track(Guid weddingId, Guid userId, string connectionId, string group)
    {
        lock (gate)
        {
            var key = (weddingId, userId, connectionId);
            if (!coHostGroups.TryGetValue(key, out var groups)) coHostGroups[key] = groups = [];
            groups.Add(group);
        }
    }

    public IReadOnlyList<(string ConnectionId, string Group)> RemoveCoHost(Guid weddingId, Guid userId)
    {
        lock (gate)
        {
            var keys = coHostGroups.Keys.Where(k => k.WeddingId == weddingId && k.UserId == userId).ToArray();
            var groups = keys.SelectMany(k => coHostGroups[k].Select(g => (k.ConnectionId, g))).ToArray();
            foreach (var key in keys) coHostGroups.Remove(key);
            return groups;
        }
    }

    public IReadOnlyList<(Guid WeddingId, string ConnectionId, string Group)> RemoveUser(Guid userId)
    {
        lock (gate)
        {
            var keys = coHostGroups.Keys.Where(k => k.UserId == userId).ToArray();
            var groups = keys.SelectMany(k => coHostGroups[k].Select(g => (k.WeddingId, k.ConnectionId, g))).ToArray();
            foreach (var key in keys) coHostGroups.Remove(key);
            foreach (var (_, connectionId, group) in groups)
                if (members.TryGetValue(group, out var set)) set.Remove(connectionId);
            return groups;
        }
    }

    public IReadOnlyList<string> RemoveConnection(Guid weddingId, string connectionId)
    {
        lock (gate)
        {
            var keys = coHostGroups.Keys.Where(k => k.WeddingId == weddingId && k.ConnectionId == connectionId).ToArray();
            var groups = keys.SelectMany(k => coHostGroups[k]).Distinct().ToArray();
            foreach (var key in keys) coHostGroups.Remove(key);
            foreach (var group in groups)
                if (members.TryGetValue(group, out var set)) set.Remove(connectionId);
            return groups;
        }
    }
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
        lock (gate)
        {
            foreach (var connections in members.Values) connections.Remove(connection);
            foreach (var key in coHostGroups.Keys.Where(k => k.ConnectionId == connection).ToArray())
                coHostGroups.Remove(key);
        }
    }
}
