using System.Threading.Channels;

/// <summary>One publisher broadcasts shared market snapshots to independent observers.</summary>
public sealed class LivePricePublisher(LiveState state) : BackgroundService
{
    private readonly object gate = new();
    private readonly Dictionary<long, Channel<PriceBroadcast>> observers = [];
    private long nextId;

    /// <summary>Gets the number of connected observers; there is no configured listener cap.</summary>
    public int ListenerCount { get { lock (gate) return observers.Count; } }

    /// <summary>Subscribes an observer and immediately supplies the current market snapshot.</summary>
    /// <returns>A subscription to dispose when the observer disconnects.</returns>
    public PriceSubscription Subscribe()
    {
        lock (gate)
        {
            // Each observer owns its mailbox. A slow observer retains the newest full snapshot,
            // so it cannot block ingestion, other observers, or accumulate obsolete prices.
            var channel = Channel.CreateBounded<PriceBroadcast>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                AllowSynchronousContinuations = false
            });
            long id = ++nextId;
            observers.Add(id, channel);
            channel.Writer.TryWrite(CreateBroadcast());
            return new(channel.Reader, () => Unsubscribe(id));
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        long previousVersion = -1;
        var heartbeatAt = DateTimeOffset.MinValue;
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                lock (gate)
                {
                    var snapshot = state.ReadSnapshot();
                    var now = DateTimeOffset.UtcNow;
                    if (snapshot.Version == previousVersion && now < heartbeatAt) continue;
                    var broadcast = new PriceBroadcast(Guid.NewGuid().ToString("N"), now, snapshot);
                    foreach (var observer in observers.Values) observer.Writer.TryWrite(broadcast);
                    previousVersion = snapshot.Version;
                    heartbeatAt = now.AddSeconds(15);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                foreach (var observer in observers.Values) observer.Writer.TryComplete();
                observers.Clear();
            }
        }
    }

    private PriceBroadcast CreateBroadcast() => new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, state.ReadSnapshot());

    private void Unsubscribe(long id)
    {
        lock (gate) { if (observers.Remove(id, out var channel)) channel.Writer.TryComplete(); }
    }
}

/// <summary>One publication, shared across all currently subscribed observers.</summary>
/// <param name="Id">Publication identifier.</param>
/// <param name="SentAt">Publication creation time.</param>
/// <param name="Snapshot">Consistent full market state.</param>
public sealed record PriceBroadcast(string Id, DateTimeOffset SentAt, LiveSnapshot Snapshot);

/// <summary>An observer's event reader and automatic unsubscribe handle.</summary>
public sealed class PriceSubscription : IDisposable
{
    private Action? unsubscribe;
    internal PriceSubscription(ChannelReader<PriceBroadcast> reader, Action unsubscribe)
    {
        Reader = reader;
        this.unsubscribe = unsubscribe;
    }

    /// <summary>Gets publications for this observer only.</summary>
    public ChannelReader<PriceBroadcast> Reader { get; }

    /// <inheritdoc />
    public void Dispose() => Interlocked.Exchange(ref unsubscribe, null)?.Invoke();
}
