namespace Shiny.UniversalHubs;

/// <summary>
/// Runs around every call and stream of the hubs it is added to: to log, measure, or refuse them.
/// <code>
/// public class AuditFilter(ILogger&lt;AuditFilter&gt; logger) : IHubFilter
/// {
///     public async ValueTask Invoke(HubFilterContext context, HubFilterDelegate next)
///     {
///         logger.LogInformation("{Method} by {User}", context.Method, context.Client.UserId);
///         await next(context);
///     }
/// }
///
/// server.Filter&lt;AuditFilter&gt;();   // every hub
/// hub.Filter&lt;AuditFilter&gt;();      // one hub
/// </code>
/// There is one of it, so it must be thread safe. Filters run in the order they were added, the server's before the hub's.
/// Clients connecting, leaving and renaming themselves don't go through filters.
/// </summary>
public interface IHubFilter
{
    /// <summary>
    /// Call <paramref name="next"/> once to go on. It is done when the method is - for a stream, when the last item was sent.
    /// Throw to refuse the call: a <see cref="HubException"/>'s message reaches the client. A failure of the method comes out of
    /// <paramref name="next"/>. It can be replaced by throwing something else, but not hidden: the client is told either way.
    /// </summary>
    ValueTask Invoke(HubFilterContext context, HubFilterDelegate next);
}


/// <summary>
/// The rest of a call: the filters after this one, then the method
/// </summary>
public delegate ValueTask HubFilterDelegate(HubFilterContext context);


/// <summary>
/// The call a filter is running around. Its arguments aren't here: they are only read, with their own types, for the method.
/// </summary>
public sealed class HubFilterContext
{
    internal HubFilterContext(string hub, string method, bool isStream, HubConnectedClient client, IServiceProvider services, CancellationToken cancellationToken)
    {
        this.Hub = hub;
        this.Method = method;
        this.IsStream = isStream;
        this.Client = client;
        this.Services = services;
        this.CancellationToken = cancellationToken;
    }

    /// <summary>
    /// The hub's name - what clients ask for it by
    /// </summary>
    public string Hub { get; }

    /// <summary>
    /// The method as the client asked for it - there may be none of that name
    /// </summary>
    public string Method { get; }

    /// <summary>
    /// The method returns a stream of items
    /// </summary>
    public bool IsStream { get; }
    public HubConnectedClient Client { get; }

    /// <summary>
    /// Who is signed in, null for nobody
    /// </summary>
    public System.Security.Claims.ClaimsPrincipal? User => this.Client.User;

    /// <summary>
    /// The transport the client is on right now
    /// </summary>
    public IHubTransport? Transport => this.Client.Channel?.Transport;

    /// <summary>
    /// The call's own services, which the hub's constructor is filled from too
    /// </summary>
    public IServiceProvider Services { get; }

    /// <summary>
    /// The client gave up on the call, or is gone
    /// </summary>
    public CancellationToken CancellationToken { get; }
}


internal sealed class DelegateHubFilter(Func<HubFilterContext, HubFilterDelegate, ValueTask> filter) : IHubFilter
{
    public ValueTask Invoke(HubFilterContext context, HubFilterDelegate next) => filter(context, next);
}


/// <summary>
/// The filters of one hub. They are created with its first call: one may ask for the hub's own context, which needs the host.
/// </summary>
internal sealed class HubFilters(Func<IReadOnlyList<IHubFilter>> create)
{
    readonly Lazy<IReadOnlyList<IHubFilter>> filters = new(create, LazyThreadSafetyMode.PublicationOnly);


    /// <summary>
    /// Runs <paramref name="method"/> inside the filters. Done when both are, and it only succeeds when the method did.
    /// </summary>
    public async Task Run(HubFilterContext context, Func<Task> method)
    {
        Task? running = null;
        var called = 0;
        async ValueTask Last(HubFilterContext _)
        {
            if (Interlocked.Exchange(ref called, 1) == 1)
                throw new InvalidOperationException("A hub filter called next twice - a call runs once");
            running = method();
            await running.ConfigureAwait(false);
        }

        try
        {
            await this.Next(0, Last)(context).ConfigureAwait(false);
        }
        catch
        {
            // a filter that failed beside the method: the call's services live until the method is done with them
            if (running != null)
                await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        if (running == null)
            throw new HubRemoteException(HubRemoteException.NotAllowed, $"{context.Method} was refused");
        await running.ConfigureAwait(false);
    }


    HubFilterDelegate Next(int index, HubFilterDelegate last)
        => index == this.filters.Value.Count
            ? last
            : context => this.filters.Value[index].Invoke(context, this.Next(index + 1, last));


    /// <summary>
    /// The same around a stream: the filters go on once its last item was taken
    /// </summary>
    public async IAsyncEnumerable<byte[]> Stream(HubFilterContext context, Func<IAsyncEnumerable<byte[]>> method, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var filtering = this.Run(context, () =>
        {
            entered.TrySetResult();
            return over.Task;
        });
        IAsyncEnumerator<byte[]>? items = null;
        try
        {
            // the filters let it through, or are done with it
            await Task.WhenAny(entered.Task, filtering).ConfigureAwait(false);
            var more = entered.Task.IsCompleted;
            while (more)
            {
                try
                {
                    items ??= method().GetAsyncEnumerator(cancellationToken);
                    more = await items.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    over.TrySetException(ex);
                    more = false;
                }
                if (more)
                    yield return items!.Current;
            }
            over.TrySetResult();
            // throws what the method did, or what the filters made of it
            await filtering.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (items != null)
                    await items.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                // also when the client stopped taking items: the filters see the end before the call's services go
                over.TrySetResult();
                await filtering.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
