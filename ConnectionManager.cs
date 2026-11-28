namespace PocketAdmin;

public interface IConnectionManager
{
    Guid? ActiveId { get; }
    int Limit { get; }
    IReadOnlyList<Guid> SessionIds { get; }
    Task CloseAsync(Guid id);
}

internal sealed class ConnectionManager<T>(Func<ServerProfile, T> create, int limit = 3) : IConnectionManager
    where T : class, IAsyncDisposable
{
    private readonly Dictionary<Guid, T> sessions = new();
    private readonly HashSet<Guid> closing = [];
    public Guid? ActiveId { get; private set; }
    public int Limit { get; } = limit;
    public IReadOnlyList<Guid> SessionIds => sessions.Keys.ToArray();

    internal T Open(ServerProfile profile)
    {
        if (closing.Contains(profile.Id))
            throw new SshUserException(UiText.Get("Сеанс ещё закрывается."));
        if (sessions.TryGetValue(profile.Id, out var existing))
            return existing;
        if (sessions.Count >= Limit)
            throw new SshUserException(UiText.Format("Открыто {0} сеанса. Закройте один из них на экране «Серверы».", Limit));
        var session = create(profile);
        sessions.Add(profile.Id, session);
        return session;
    }

    internal T Activate(ServerProfile profile)
    {
        var session = Open(profile);
        ActiveId = profile.Id;
        return session;
    }

    internal T? Find(Guid id) => sessions.GetValueOrDefault(id);

    public async Task CloseAsync(Guid id)
    {
        if (!sessions.TryGetValue(id, out var session) || !closing.Add(id))
            return;
        if (ActiveId == id)
            ActiveId = null;
        try { await session.DisposeAsync(); }
        finally
        {
            sessions.Remove(id);
            closing.Remove(id);
        }
    }
}
