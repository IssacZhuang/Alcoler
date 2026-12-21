using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using System.Threading.Channels;

namespace Alcoler.Kernel.Runtime;

public sealed class SessionEventSubscriber : IDisposable
{
    private readonly Action _dispose;

    internal SessionEventSubscriber(ChannelReader<SequencedEvent> reader, Action dispose)
    {
        Reader = reader;
        _dispose = dispose;
    }

    public ChannelReader<SequencedEvent> Reader { get; }

    public void Dispose() => _dispose();
}

public sealed class SessionEventStore
{
    // A turn that never seals (e.g. a hung tool call) streams transient events without end;
    // this cap bounds residency between turn-end evictions, halved on eviction so
    // compaction amortizes across bursts.
    internal const int MaxResidentTransientEvents = 2048;

    private readonly object _sync = new();
    private readonly List<SequencedEvent> _events = [];
    private readonly List<ChannelWriter<SequencedEvent>> _subscribers = [];
    private ChannelWriter<SequencedEvent>? _turnWriter;
    private List<SequencedEvent>? _pendingCompletion;
    private readonly TimeProvider _clock;
    private long _nextSequence = 1;
    private int _transientCount;

    public SessionEventStore(SessionId sessionId, TimeProvider clock)
    {
        SessionId = sessionId;
        _clock = clock;
    }

    public SessionId SessionId { get; }

    public long LastSequence { get { lock (_sync) return _nextSequence - 1; } }

    internal int TransientCount { get { lock (_sync) return _transientCount; } }

    public void AdvanceSequenceTo(long lastSequence)
    {
        lock (_sync)
        {
            if (_events.Count > 0 || _subscribers.Count > 0)
                throw new InvalidOperationException("Sequence must be restored before replay or subscription.");
            _nextSequence = Math.Max(_nextSequence, checked(lastSequence + 1));
        }
    }

    public SequencedEvent Append(SessionEvent sessionEvent, DateTimeOffset? occurredAt = null)
        => Append(sessionEvent, occurredAt, out _);

    internal void StartTurnFeed(ChannelWriter<SequencedEvent> writer)
    {
        lock (_sync)
            _turnWriter = writer;
    }

    internal void EndTurnFeed()
    {
        lock (_sync)
        {
            _turnWriter?.TryComplete();
            _turnWriter = null;
        }
    }

    // Live and replay subscribers must not see Idle before the terminal append and machine release.
    internal void BeginTurnCompletion()
    {
        lock (_sync)
            _pendingCompletion = [];
    }

    internal void PublishTurnCompletion()
    {
        lock (_sync)
        {
            if (_pendingCompletion is null)
                return;
            foreach (var item in _pendingCompletion)
                Publish(item);
            _pendingCompletion = null;
        }
    }

    internal SequencedEvent Append(SessionEvent sessionEvent, DateTimeOffset? occurredAt, out ValueTask delivery)
    {
        lock (_sync)
        {
            var sequenced = new SequencedEvent(_nextSequence++, SessionId, occurredAt ?? _clock.GetUtcNow(), sessionEvent);
            // Reserve delivery in sequence order. The producer waits outside the store lock.
            delivery = _turnWriter?.WriteAsync(sequenced) ?? ValueTask.CompletedTask;
            if (_pendingCompletion is null)
                Publish(sequenced);
            else
                _pendingCompletion.Add(sequenced);
            return sequenced;
        }
    }

    private void Publish(SequencedEvent sequenced)
    {
        _events.Add(sequenced);
        foreach (var writer in _subscribers)
            writer.TryWrite(sequenced);
        if (SessionEventRetention.IsTransient(sequenced.Event))
        {
            // Eviction runs after fan-out, so replay alone loses the in-flight preview.
            _transientCount++;
            if (_transientCount > MaxResidentTransientEvents)
                EvictOldestTransient(MaxResidentTransientEvents / 2);
        }
    }

    public SessionEventSubscriber Subscribe(long afterSequence)
    {
        var channel = Channel.CreateUnbounded<SequencedEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        lock (_sync)
        {
            _subscribers.Add(channel.Writer);
            // Replay must interleave with live appends under the lock, or a concurrent append
            // could reach the channel ahead of older replayed events.
            for (var index = FirstIndexAfter(afterSequence); index < _events.Count; index++)
            {
                channel.Writer.TryWrite(_events[index]);
            }
        }

        return new SessionEventSubscriber(channel.Reader, () =>
        {
            lock (_sync)
            {
                _subscribers.Remove(channel.Writer);
            }
            channel.Writer.TryComplete();
        });
    }

    public IReadOnlyList<SequencedEvent> EventsFrom(long afterSequence)
    {
        lock (_sync)
        {
            var start = FirstIndexAfter(afterSequence);
            return _events.GetRange(start, _events.Count - start);
        }
    }

    public IReadOnlyList<SequencedEvent> DurableEvents()
    {
        lock (_sync)
        {
            return _events.Where(e => !SessionEventRetention.IsTransient(e.Event)).ToList();
        }
    }

    // Turn-window retention: transient events lose value once their turn is sealed.
    public void EvictTransientOlderThan(DateTimeOffset cutoffUtc, long beforeSequence)
    {
        lock (_sync)
        {
            // Sequences below beforeSequence occupy a prefix of the list, so the scan can
            // stop at that bound instead of walking the whole log.
            var bound = FirstIndexAtOrAbove(beforeSequence);
            var write = 0;
            var evicted = 0;
            for (var read = 0; read < bound; read++)
            {
                var evt = _events[read];
                if (evt.OccurredAt < cutoffUtc && SessionEventRetention.IsTransient(evt.Event))
                {
                    evicted++;
                    continue;
                }
                if (write != read)
                    _events[write] = evt;
                write++;
            }
            if (write < bound)
                _events.RemoveRange(write, bound - write);
            _transientCount -= evicted;
        }
    }

    public void DropAll()
    {
        lock (_sync)
        {
            _events.Clear();
            _transientCount = 0;
            foreach (var subscriber in _subscribers)
            {
                subscriber.TryComplete();
            }
            _subscribers.Clear();
        }
    }

    // Sequences ascend with list order, so skipping the first transient entries
    // encountered drops the oldest ones; the rest shift down in place.
    private void EvictOldestTransient(int keepCount)
    {
        var toEvict = _transientCount - keepCount;
        var write = 0;
        for (var read = 0; read < _events.Count; read++)
        {
            if (toEvict > 0 && SessionEventRetention.IsTransient(_events[read].Event))
            {
                toEvict--;
                continue;
            }
            if (write != read)
                _events[write] = _events[read];
            write++;
        }
        if (write < _events.Count)
            _events.RemoveRange(write, _events.Count - write);
        _transientCount = keepCount;
    }

    // Sequences are appended strictly ascending, but transient eviction can leave gaps, so
    // slicing goes through a binary search instead of index arithmetic.
    private int FirstIndexAfter(long sequence) =>
        sequence == long.MaxValue ? _events.Count : FirstIndexAtOrAbove(sequence + 1);

    private int FirstIndexAtOrAbove(long sequence)
    {
        var low = 0;
        var high = _events.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_events[middle].Sequence < sequence)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }
}
