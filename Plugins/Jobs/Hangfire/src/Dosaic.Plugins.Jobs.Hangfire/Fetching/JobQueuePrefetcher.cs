using System.Diagnostics;
using Hangfire.Storage;

namespace Dosaic.Plugins.Jobs.Hangfire.Fetching
{
    /// <summary>
    ///     Fetches several queued jobs per round trip and hands them to the workers one by one.
    ///     Hangfire's stock PostgreSQL queue issues one <c>UPDATE ... LIMIT 1</c> per job, which becomes the
    ///     bottleneck once a queue is used at message bus volume.
    /// </summary>
    internal sealed class JobQueuePrefetcher : IDisposable
    {
        private readonly IJobQueueClient _client;
        private readonly PrefetchSettings _settings;
        private readonly Queue<PrefetchedQueueEntry> _buffer = new();

        private static readonly TimeSpan _minimumWait = TimeSpan.FromMilliseconds(1);

        /// <summary>
        ///     Guards <see cref="_buffer" /> and <see cref="_nextPollAt" /> against the workers and the keep-alive
        ///     timer. Waiting workers sleep on it with <see cref="Monitor.Wait(object, TimeSpan)" />.
        /// </summary>
        private readonly object _gate = new();

        /// <summary><see cref="Stopwatch" /> timestamp before which the queue is not asked again; 0 = ask now.</summary>
        private long _nextPollAt;

        /// <summary><see cref="Stopwatch" /> timestamp at which the last round trip started.</summary>
        private long _lastPollStartedAt;

        /// <summary>Whether the last round trip threw; the schedule is then binding for every worker.</summary>
        private bool _lastPollFailed;

        /// <summary>
        ///     Buffered entries are already marked as fetched but not yet owned by a
        ///     <see cref="PrefetchedJob" />, so nothing else would renew their invisibility window.
        /// </summary>
        private readonly Timer _bufferKeepAliveTimer;

        private bool _disposed;

        public JobQueuePrefetcher(IJobQueueClient client, PrefetchSettings settings)
        {
            _client = client;
            _settings = settings;
            if (settings.SlidingKeepAliveInterval.HasValue && settings.PrefetchCount > 1)
                _bufferKeepAliveTimer = new Timer(_ => KeepBufferAlive(), null,
                    settings.SlidingKeepAliveInterval.Value, settings.SlidingKeepAliveInterval.Value);
        }

        /// <summary>
        ///     Hands out the next job. The workers of a queue share one poll schedule: after a round trip came
        ///     back empty, nobody asks the database again before <see cref="PrefetchSettings.PollInterval" /> has
        ///     passed, so an idle queue costs one query per interval and server instead of one per worker. A round
        ///     trip that found jobs reopens the schedule and wakes the waiting workers, so a backlog is drained
        ///     as fast as before. A worker coming back from a job asks once on its own, see
        ///     <see cref="NotPolledSince" />.
        /// </summary>
        public IFetchedJob Fetch(string[] queues, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var calledAt = Stopwatch.GetTimestamp();
                using var wakeOnCancel = cancellationToken.Register(WakeWaitingWorkersInBackground);
                return new PrefetchedJob(_client, Next(queues, calledAt, cancellationToken),
                    _settings.SlidingKeepAliveInterval);
            }
            catch (OperationCanceledException)
            {
                // the server is going down - hand everything we claimed but never dispatched back to the queue
                ReleaseBuffer();
                throw;
            }
        }

        private PrefetchedQueueEntry Next(string[] queues, long calledAt, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_buffer.TryDequeue(out var buffered)) return buffered;
                    var now = Stopwatch.GetTimestamp();
                    if (!_disposed && (now >= _nextPollAt || NotPolledSince(calledAt)))
                    {
                        if (FillBuffer(queues)) continue;
                        now = Stopwatch.GetTimestamp();
                    }

                    var wait = _disposed ? _settings.PollInterval : Stopwatch.GetElapsedTime(now, _nextPollAt);
                    Monitor.Wait(_gate, wait < _minimumWait ? _minimumWait : wait);
                }
            }
        }

        /// <summary>
        ///     Whether no round trip has started since the worker called <see cref="Fetch" />. A worker coming back
        ///     from a job then asks at once instead of waiting behind the shared schedule: the job may have
        ///     enqueued its successor or a continuation, which an earlier empty round trip could not see. Idle
        ///     workers stay inside <see cref="Next" />, so they are not affected. Not while the database is
        ///     failing, so an outage is still asked once per interval.
        /// </summary>
        private bool NotPolledSince(long calledAt) => !_lastPollFailed && _lastPollStartedAt < calledAt;

        /// <summary>Runs under <see cref="_gate" />, so at most one round trip per prefetcher is in flight.</summary>
        private bool FillBuffer(string[] queues)
        {
            _lastPollStartedAt = Stopwatch.GetTimestamp();
            IReadOnlyList<PrefetchedQueueEntry> entries;
            try
            {
                entries = _client.Fetch(queues, _settings.PrefetchCount, _settings.InvisibilityTimeout);
            }
            catch
            {
                // a failing database is not asked again by every waiting worker at once either; the interval
                // counts from the end of the round trip, which may itself have run into a timeout
                _lastPollFailed = true;
                _nextPollAt = Stopwatch.GetTimestamp() + PollIntervalTicks;
                throw;
            }

            _lastPollFailed = false;
            if (entries.Count == 0)
            {
                _nextPollAt = Stopwatch.GetTimestamp() + PollIntervalTicks;
                return false;
            }

            foreach (var entry in entries) _buffer.Enqueue(entry);
            // the queue had work, so there may be more: let the next free worker ask right away
            _nextPollAt = 0;
            Monitor.PulseAll(_gate);
            return true;
        }

        private long PollIntervalTicks => (long)(_settings.PollInterval.TotalSeconds * Stopwatch.Frequency);

        /// <summary>
        ///     Runs on the thread pool, not on the thread that cancels the token: a round trip in flight holds
        ///     <see cref="_gate" />, and <see cref="CancellationTokenSource.Cancel()" /> should not wait for it.
        /// </summary>
        private void WakeWaitingWorkersInBackground() =>
            ThreadPool.UnsafeQueueUserWorkItem(static gate =>
            {
                lock (gate) Monitor.PulseAll(gate);
            }, _gate, preferLocal: false);

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }

            StopTimer();
            ReleaseBuffer();
        }

        private void KeepBufferAlive()
        {
            lock (_gate)
            {
                if (_buffer.Count == 0) return;
                var buffered = _buffer.ToArray();
                var renewed = _client.KeepAlive(buffered);
                _buffer.Clear();
                foreach (var entry in buffered)
                {
                    // missing from the result means another server took the fetch over - forget the entry
                    if (!renewed.TryGetValue(entry.QueueEntryId, out var fetchedAt)) continue;
                    entry.FetchedAt = fetchedAt;
                    _buffer.Enqueue(entry);
                }
            }
        }

        private void ReleaseBuffer()
        {
            lock (_gate)
            {
                while (_buffer.TryDequeue(out var entry))
                    _client.Requeue(entry.QueueEntryId, entry.FetchedAt);
            }
        }

        private void StopTimer()
        {
            if (_bufferKeepAliveTimer is null) return;
            using var stopped = new ManualResetEvent(false);
            if (_bufferKeepAliveTimer.Dispose(stopped)) stopped.WaitOne();
        }
    }

    internal sealed class PrefetchSettings
    {
        public int PrefetchCount { get; init; } = 1;
        public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
        public TimeSpan InvisibilityTimeout { get; init; } = TimeSpan.FromMinutes(30);
        public TimeSpan? SlidingKeepAliveInterval { get; init; }
    }
}
