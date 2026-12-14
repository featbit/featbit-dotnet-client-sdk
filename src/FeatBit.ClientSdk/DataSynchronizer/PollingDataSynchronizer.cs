using System;
using System.Threading;
using System.Threading.Tasks;
using FeatBit.Sdk.Client.Internal;
using FeatBit.Sdk.Client.Model;
using FeatBit.Sdk.Client.Options;
using FeatBit.Sdk.Client.Store;
using FeatBit.Sdk.Client.Utils;
using Microsoft.Extensions.Logging;

namespace FeatBit.Sdk.Client.DataSynchronizer
{
    internal sealed class PollingDataSynchronizer : IDataSynchronizer
    {
        private enum PollOutcome
        {
            Success,
            Failure,
            Fatal
        }

        private readonly object _lock = new object();

        // Makes each store write atomic with respect to Dispose, so a replaced synchronizer cannot overwrite
        // flags written by its replacement. Always taken before _lock, never while holding it.
        private readonly object _commitLock = new object();

        private readonly TimeSpan _pollingInterval;
        private readonly TimeSpan _retryInitialDelay;
        private readonly TimeSpan _retryMaxDelay;
        private readonly bool _failFastOnUnauthorized;
        private readonly bool _secretVerified;
        private readonly IGetUserFlags _getUserFlags;
        private readonly string _userKey;
        private readonly IMemoryStore _store;
        private readonly ILogger<PollingDataSynchronizer> _logger;
        private readonly Random _random = new Random();

        // guarded by _lock
        private TaskCompletionSource<bool> _startTask;
        private CancellationTokenSource _canceller; // non-null while the polling loop is running
        private bool _disposed;
        private bool _initialized;
        private DataSyncStatus _status = DataSyncStatus.Initializing;

        // only touched by the (single) polling loop
        private long _timestamp;
        private int _consecutiveFailures;

        public bool Initialized
        {
            get
            {
                lock (_lock)
                {
                    return _initialized;
                }
            }
        }

        public DataSyncStatus Status
        {
            get
            {
                lock (_lock)
                {
                    return _status;
                }
            }
        }

        public event EventHandler<DataSyncStatusChangedEventArgs> StatusChanged;

        /// <param name="secretVerified">true if the client's secret has already synced successfully (for example
        /// before <c>IdentifyAsync</c> replaced the synchronizer), so a 401 is never treated as a wrong secret.</param>
        public PollingDataSynchronizer(FbOptions options, FbUser user, IMemoryStore store, bool secretVerified = false)
            : this(options, user, store, new GetUserFlags(options, user), secretVerified)
        {
        }

        internal PollingDataSynchronizer(
            FbOptions options,
            FbUser user,
            IMemoryStore store,
            IGetUserFlags getUserFlags,
            bool secretVerified = false)
        {
            _secretVerified = secretVerified;
            _pollingInterval = ValidDelay(options.PollingInterval, nameof(options.PollingInterval));
            _retryInitialDelay = ValidDelay(options.RetryInitialDelay, nameof(options.RetryInitialDelay));
            _retryMaxDelay = ValidDelay(options.RetryMaxDelay, nameof(options.RetryMaxDelay));
            if (_retryMaxDelay < _retryInitialDelay)
            {
                _retryMaxDelay = _retryInitialDelay;
            }

            // the default backoff must not make a failed poll wait longer than a successful one would
            if (!options.RetryConfigured)
            {
                _retryMaxDelay = Min(_retryMaxDelay, _pollingInterval);
                _retryInitialDelay = Min(_retryInitialDelay, _retryMaxDelay);
            }
            _failFastOnUnauthorized = options.FailFastOnUnauthorized;

            _userKey = user.Key;
            _store = store;
            _timestamp = 0;
            _getUserFlags = getUserFlags;

            _logger = options.LoggerFactory.CreateLogger<PollingDataSynchronizer>();
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        // FbOptions can be changed after the builder validated it, and Task.Delay throws for a negative value or
        // one beyond int.MaxValue milliseconds (the limit on .NET Framework), which would end the polling loop.
        private static TimeSpan ValidDelay(TimeSpan value, string name)
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(name, value, "must be greater than zero");
            }

            var max = TimeSpan.FromMilliseconds(int.MaxValue);
            return value > max ? max : value;
        }

        public Task<bool> StartAsync()
        {
            CancellationTokenSource canceller;
            DataSyncStatus? changedFrom = null;
            DataSyncStatus changedTo = default;
            Task<bool> startTask;

            lock (_lock)
            {
                if (_disposed)
                {
                    return Task.FromResult(false);
                }

                // already running: share the pending (or completed) start
                if (_canceller != null)
                {
                    return _startTask.Task;
                }

                // (re)start after the loop stopped
                _startTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_initialized)
                {
                    _startTask.SetResult(true);
                }

                canceller = _canceller = new CancellationTokenSource();
                startTask = _startTask.Task;
                _consecutiveFailures = 0;

                var target = _initialized ? DataSyncStatus.Interrupted : DataSyncStatus.Initializing;
                if (_status != target)
                {
                    changedFrom = _status;
                    changedTo = target;
                    _status = target;
                }
            }

            if (changedFrom.HasValue)
            {
                RaiseStatusChanged(changedFrom.Value, changedTo);
            }

            RunLoopAsync(canceller).Forget();
            return startTask;
        }

        private async Task RunLoopAsync(CancellationTokenSource canceller)
        {
            var token = canceller.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var outcome = await SafePollAsync(token).ConfigureAwait(false);
                    if (outcome == PollOutcome.Fatal || token.IsCancellationRequested)
                    {
                        break;
                    }

                    TimeSpan delay;
                    if (outcome == PollOutcome.Success)
                    {
                        _consecutiveFailures = 0;
                        delay = _pollingInterval;
                    }
                    else
                    {
                        delay = NextRetryDelay();
                    }

                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Waiting {Delay}s before the next poll.", delay.TotalSeconds);
                    }

                    try
                    {
                        await Task.Delay(delay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Polling loop terminated unexpectedly.");
            }
            finally
            {
                OnLoopStopped(canceller);
            }
        }

        private void OnLoopStopped(CancellationTokenSource canceller)
        {
            DataSyncStatus oldStatus;
            var changed = false;

            lock (_lock)
            {
                if (ReferenceEquals(_canceller, canceller))
                {
                    _canceller = null;
                }

                // if polling stopped without ever initializing, release anyone waiting on StartAsync
                _startTask.TrySetResult(_initialized);

                oldStatus = _status;
                if (_status != DataSyncStatus.Off)
                {
                    _status = DataSyncStatus.Off;
                    changed = true;
                }
            }

            canceller.Dispose();

            if (changed)
            {
                RaiseStatusChanged(oldStatus, DataSyncStatus.Off);
            }
        }

        private TimeSpan NextRetryDelay()
        {
            _consecutiveFailures++;

            var exponent = Math.Min(_consecutiveFailures - 1, 20);
            var millis = Math.Min(
                _retryInitialDelay.TotalMilliseconds * Math.Pow(2, exponent),
                _retryMaxDelay.TotalMilliseconds
            );

            // jitter in [50%, 100%] so that many clients do not retry in lockstep
            return TimeSpan.FromMilliseconds(millis * (0.5 + _random.NextDouble() * 0.5));
        }

        private async Task<PollOutcome> SafePollAsync(CancellationToken token)
        {
            try
            {
                var response = await _getUserFlags.RunAsync(_timestamp).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                {
                    // disposed while the request was in flight; discard the result
                    return PollOutcome.Failure;
                }

                if (response.IsError)
                {
                    return HandleErrorResponse(response.StatusCode);
                }

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Polling data at {Time:u} received {Count} new flags.",
                        DateTime.UtcNow,
                        response.Flags.Length
                    );
                }

                var flags = response.Flags;

                // Read the server timestamps before storing anything: flag subscribers run during Upsert and
                // could otherwise change the timestamps of the shared flag objects.
                var latest = _timestamp;
                for (var i = 0; i < flags.Length; i++)
                {
                    latest = Math.Max(latest, flags[i].Timestamp);
                }

                for (var i = 0; i < flags.Length; i++)
                {
                    // Only the write holds _commitLock. Subscribers are application code and run outside of it, since
                    // they may call back into the client (Dispose, IdentifyAsync) while Dispose waits for the lock.
                    FlagValueChangedEvent theEvent = null;
                    lock (_commitLock)
                    {
                        // disposed (for example replaced by IdentifyAsync) while the batch was in progress
                        if (IsDisposed)
                        {
                            return PollOutcome.Failure;
                        }

                        if (_store is DefaultMemoryStore memoryStore)
                        {
                            theEvent = memoryStore.Commit(flags[i]);
                        }
                        else
                        {
                            // a custom store raises its own events
                            _store.Upsert(flags[i]);
                        }
                    }

                    (_store as DefaultMemoryStore)?.Notify(theEvent);
                }

                // Advance only once the whole batch is stored: if anything above throws, the next poll asks for
                // the same changes again instead of skipping them. The cursor is the newest flag update reported
                // by the server (the server returns flags updated strictly after it), so client clock skew
                // cannot hide an update. With no flags, or a server that does not send timestamps, it stays put
                // and the next poll repeats the same request (a full sync, in the no-timestamp case).
                _timestamp = latest;

                MarkSynced();
                return PollOutcome.Success;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                {
                    return PollOutcome.Failure;
                }

                _logger.LogError(ex, "Exception occurred while polling data.");
                SetStatus(DataSyncStatus.Interrupted, onlyIfInitialized: true);
                return PollOutcome.Failure;
            }
        }

        private PollOutcome HandleErrorResponse(int statusCode)
        {
            // flags already loaded, or the secret proven by an earlier synchronizer (IdentifyAsync creates a new one)
            var synced = Initialized || _secretVerified;

            if (statusCode == 401 && _failFastOnUnauthorized && !synced)
            {
                _logger.LogError(
                    "Polling data synchronizer encountered fatal HTTP error {StatusCode} before the first " +
                    "successful sync; the secret is probably invalid. Stop polling. " +
                    "Call StartAsync again to resume.",
                    statusCode
                );
                return PollOutcome.Fatal;
            }

            if (statusCode == 401 && synced)
            {
                _logger.LogWarning(
                    "Polling data synchronizer received HTTP {StatusCode}. " +
                    "This client has synchronized with the same configuration before, so the rejection is " +
                    "treated as transient and polling will continue with backoff.",
                    statusCode
                );
            }
            else if (statusCode == 401)
            {
                _logger.LogWarning(
                    "Polling data synchronizer received HTTP {StatusCode}; fail-fast is disabled, " +
                    "so polling will continue with backoff.",
                    statusCode
                );
            }
            else
            {
                _logger.LogWarning(
                    "Polling data synchronizer encountered transient HTTP error {StatusCode}.",
                    statusCode
                );
            }

            SetStatus(DataSyncStatus.Interrupted, onlyIfInitialized: true);
            return PollOutcome.Failure;
        }

        private bool IsDisposed
        {
            get
            {
                lock (_lock)
                {
                    return _disposed;
                }
            }
        }

        private void MarkSynced()
        {
            TaskCompletionSource<bool> toComplete = null;
            var firstSync = false;

            lock (_lock)
            {
                if (!_initialized)
                {
                    _initialized = true;
                    firstSync = true;
                    toComplete = _startTask;
                }
            }

            SetStatus(DataSyncStatus.Valid);

            if (firstSync)
            {
                toComplete.TrySetResult(true);
                _logger.LogInformation("Polling data synchronizer initialized for user {UserId}.", _userKey);
            }
        }

        // Interrupted only makes sense once data has been received; before that the status stays Initializing.
        private void SetStatus(DataSyncStatus status, bool onlyIfInitialized = false)
        {
            DataSyncStatus oldStatus;

            lock (_lock)
            {
                if (_disposed || _status == status || (onlyIfInitialized && !_initialized))
                {
                    return;
                }

                oldStatus = _status;
                _status = status;
            }

            RaiseStatusChanged(oldStatus, status);
        }

        private void RaiseStatusChanged(DataSyncStatus oldStatus, DataSyncStatus newStatus)
        {
            var handler = StatusChanged;
            if (handler == null)
            {
                return;
            }

            var args = new DataSyncStatusChangedEventArgs(oldStatus, newStatus);
            foreach (var subscriber in handler.GetInvocationList())
            {
                try
                {
                    ((EventHandler<DataSyncStatusChangedEventArgs>)subscriber)(this, args);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "A DataSyncStatusChanged handler threw an exception.");
                }
            }
        }

        public void Dispose()
        {
            CancellationTokenSource canceller;
            DataSyncStatus oldStatus;
            var changed = false;

            // wait for a store write in progress, so none starts after Dispose returns
            lock (_commitLock)
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                canceller = _canceller;

                // let a pending StartAsync caller finish instead of waiting for its timeout
                _startTask?.TrySetResult(_initialized);

                oldStatus = _status;
                if (_status != DataSyncStatus.Off)
                {
                    _status = DataSyncStatus.Off;
                    changed = true;
                }

                // cancel under the lock: the loop only disposes the source after clearing _canceller under it
                canceller?.Cancel();
            }

            _getUserFlags.Dispose();

            if (changed)
            {
                RaiseStatusChanged(oldStatus, DataSyncStatus.Off);
            }
        }
    }
}
