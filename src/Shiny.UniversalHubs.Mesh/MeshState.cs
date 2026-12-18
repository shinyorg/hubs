namespace Shiny.UniversalHubs;

/// <summary>
/// Keys seen lately, bounded by count and age - what stops a flood from going round forever
/// </summary>
internal sealed class SeenCache(int capacity, TimeSpan lifetime)
{
    readonly object gate = new();
    readonly Dictionary<string, DateTimeOffset> seen = new();
    readonly Queue<(string Key, DateTimeOffset At)> order = new();

    /// <summary>
    /// True the first time <paramref name="key"/> is seen (within its lifetime)
    /// </summary>
    public bool Add(string key, DateTimeOffset now)
    {
        lock (this.gate)
        {
            this.Prune(now);
            var added = this.seen.TryAdd(key, now);
            if (added)
                this.order.Enqueue((key, now));
            return added;
        }
    }

    void Prune(DateTimeOffset now)
    {
        while (this.order.Count > 0 && (this.order.Count > capacity || now - this.order.Peek().At > lifetime))
        {
            var (key, at) = this.order.Dequeue();
            if (this.seen.TryGetValue(key, out var current) && current == at)
                this.seen.Remove(key);
        }
    }
}


/// <summary>
/// The broadcasts this node has, kept for neighbours that link up later
/// </summary>
internal sealed class MeshStore(MeshOptions options)
{
    readonly object gate = new();
    readonly LinkedList<(MeshEnvelope Envelope, DateTimeOffset At)> items = new();
    readonly HashSet<string> ids = new();

    public void Add(MeshEnvelope envelope, DateTimeOffset now)
    {
        lock (this.gate)
        {
            if (this.ids.Add(envelope.Id))
                this.items.AddLast((envelope, now));
            this.Prune(now);
        }
    }

    /// <summary>
    /// What a neighbour whose newest per author is <paramref name="has"/> lacks, oldest first
    /// </summary>
    public List<MeshEnvelope> Missing(IReadOnlyDictionary<string, MeshSummaryEntry> has, DateTimeOffset now)
    {
        lock (this.gate)
        {
            this.Prune(now);
            return this.items
                .Select(x => x.Envelope)
                .Where(e => !has.TryGetValue(e.Origin, out var h) || e.Epoch > h.Epoch || (e.Epoch == h.Epoch && e.Sequence > h.Sequence))
                .OrderBy(e => e.Origin, StringComparer.Ordinal)
                .ThenBy(e => e.Epoch)
                .ThenBy(e => e.Sequence)
                .ToList();
        }
    }

    public void Prune(DateTimeOffset now)
    {
        lock (this.gate)
        {
            while (this.items.First is { } first && (this.items.Count > options.StoreCapacity || now - first.Value.At > options.StoreLifetime))
            {
                this.ids.Remove(first.Value.Envelope.Id);
                this.items.RemoveFirst();
            }
        }
    }
}


/// <summary>
/// Puts each author's messages back in order: a message that came early waits for the ones before it, for
/// <see cref="MeshOptions.OrderingWindow"/> at most. Broadcasts and direct messages are counted apart.
/// </summary>
internal sealed class MeshOrdering(TimeSpan window)
{
    sealed class Inbox
    {
        public long Epoch;
        public long Next;   // 0: not known yet - the first message heard waits, unless it is the author's first
        public readonly SortedDictionary<long, Func<Task>> Held = new();
        public DateTimeOffset? HeldSince;
    }

    readonly object gate = new();
    readonly Dictionary<(string Origin, bool Broadcast), Inbox> inboxes = new();


    /// <summary>
    /// What may be handed over now, in order
    /// </summary>
    public List<Func<Task>> Offer(string origin, bool broadcast, long epoch, long sequence, Func<Task> deliver, DateTimeOffset now)
    {
        var ready = new List<Func<Task>>();
        lock (this.gate)
        {
            if (!this.inboxes.TryGetValue((origin, broadcast), out var inbox))
            {
                inbox = new Inbox { Epoch = epoch };
                this.inboxes[(origin, broadcast)] = inbox;
            }

            if (epoch > inbox.Epoch)
            {
                // the author started again: what waited from before goes now, then counting starts over
                Release(inbox, ready);
                inbox.Epoch = epoch;
                inbox.Next = 0;
            }

            var current = epoch == inbox.Epoch;
            var fresh = current && (inbox.Next == 0 || sequence >= inbox.Next);
            if (fresh && (sequence == inbox.Next || (inbox.Next == 0 && sequence == 1)))
            {
                ready.Add(deliver);
                inbox.Next = sequence + 1;
                Drain(inbox, ready);
            }
            else if (fresh)
            {
                inbox.Held.TryAdd(sequence, deliver);
                inbox.HeldSince ??= now;
            }
        }
        return ready;
    }


    /// <summary>
    /// What waited past the window, in order - the gaps before it are given up on
    /// </summary>
    public List<Func<Task>> Expire(DateTimeOffset now)
    {
        var ready = new List<Func<Task>>();
        lock (this.gate)
        {
            foreach (var inbox in this.inboxes.Values.Where(x => x.HeldSince is { } since && now - since >= window))
                Release(inbox, ready);
        }
        return ready;
    }


    /// <summary>
    /// The newest broadcast handed over per author - what a neighbour need not send again
    /// </summary>
    public List<MeshSummaryEntry> Summary()
    {
        lock (this.gate)
        {
            return this.inboxes
                .Where(x => x.Key.Broadcast && x.Value.Next > 0)
                .Select(x => new MeshSummaryEntry(x.Key.Origin, x.Value.Epoch, x.Value.Next - 1))
                .ToList();
        }
    }


    static void Release(Inbox inbox, List<Func<Task>> ready)
    {
        if (inbox.Held.Count > 0)
        {
            ready.AddRange(inbox.Held.Values);
            inbox.Next = inbox.Held.Keys.Last() + 1;
            inbox.Held.Clear();
        }
        inbox.HeldSince = null;
    }


    static void Drain(Inbox inbox, List<Func<Task>> ready)
    {
        while (inbox.Held.Remove(inbox.Next, out var next))
        {
            ready.Add(next);
            inbox.Next++;
        }
        // anything still waiting has waited since now at the earliest
        inbox.HeldSince = inbox.Held.Count == 0 ? null : inbox.HeldSince;
    }
}


/// <summary>
/// The way to each node, learned from its traffic: the neighbour its messages came in through first, or over fewer hops
/// </summary>
internal sealed class MeshRoutes(TimeSpan lifetime)
{
    sealed record Route(string Via, int Hops, DateTimeOffset At, DateTimeOffset Heard);

    readonly object gate = new();
    readonly Dictionary<string, Route> routes = new();

    public void Learn(string nodeId, string via, int hops, DateTimeOffset now)
    {
        lock (this.gate)
        {
            var known = this.routes.GetValueOrDefault(nodeId);
            var better = known is null || hops < known.Hops || now - known.At > lifetime || (known.Via == via && hops <= known.Hops);
            if (better)
                this.routes[nodeId] = new Route(via, hops, now, now);
            else
                this.routes[nodeId] = known! with { Heard = now };
        }
    }

    /// <summary>
    /// The neighbour to send through, when a route is known and fresh
    /// </summary>
    public string? Via(string nodeId, DateTimeOffset now)
    {
        lock (this.gate)
            return this.routes.TryGetValue(nodeId, out var r) && now - r.At <= lifetime ? r.Via : null;
    }

    /// <summary>
    /// A neighbour is gone: no route goes through it any more
    /// </summary>
    public void Forget(string via)
    {
        lock (this.gate)
        {
            foreach (var key in this.routes.Where(x => x.Value.Via == via).Select(x => x.Key).ToList())
                this.routes.Remove(key);
        }
    }

    public List<MeshNodeInfo> Nodes(DateTimeOffset now)
    {
        lock (this.gate)
        {
            return this.routes
                .Where(x => now - x.Value.Heard <= lifetime)
                .Select(x => new MeshNodeInfo(x.Key, x.Value.Via, x.Value.Hops, x.Value.Heard))
                .OrderBy(x => x.Hops)
                .ThenBy(x => x.NodeId, StringComparer.Ordinal)
                .ToList();
        }
    }
}
