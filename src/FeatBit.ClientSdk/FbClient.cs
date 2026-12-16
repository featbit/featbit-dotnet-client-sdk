using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FeatBit.Sdk.Client.ChangeTracker;
using FeatBit.Sdk.Client.Concurrent;
using FeatBit.Sdk.Client.DataSynchronizer;
using FeatBit.Sdk.Client.Evaluation;
using FeatBit.Sdk.Client.Internal;
using FeatBit.Sdk.Client.Model;
using FeatBit.Sdk.Client.Options;
using FeatBit.Sdk.Client.Store;
using FeatBit.Sdk.Client.Utils;
using Microsoft.Extensions.Logging;

namespace FeatBit.Sdk.Client
{
    public class FbClient : IFbClient
    {
        public bool Initialized => _dataSynchronizer.Initialized;

        /// <inheritdoc/>
        public DataSyncStatus DataSyncStatus => _dataSynchronizer.Status;

        /// <inheritdoc/>
        public event EventHandler<DataSyncStatusChangedEventArgs> DataSyncStatusChanged;

        private readonly FbOptions _options;
        private readonly IEvaluator _evaluator;
        private readonly IMemoryStore _store;
        private readonly ITrackInsight _trackInsight;
        private readonly IFlagTracker _flagTracker;
        private IDataSynchronizer _dataSynchronizer;
        private FbUser _user;
        private bool _secretVerified; // this client's secret has synced successfully before; survives IdentifyAsync, which replaces the synchronizer

        private readonly ILogger<FbClient> _logger;
        private readonly SemaphoreSlim _identifyLock = new SemaphoreSlim(1, 1); // one IdentifyAsync at a time
        private readonly object _stateLock = new object(); // guards swapping and disposing _dataSynchronizer
        private bool _disposed; // guarded by _stateLock

        // Status notifications are delivered in order on the thread pool, never while a caller holds a lock that a
        // subscriber might need (a subscriber may call IdentifyAsync and wait for it).
        private readonly object _notifyLock = new object();
        private Task _notifyTail = Task.CompletedTask;

        /// <inheritdoc/>
        public IFlagTracker FlagTracker => _flagTracker;

        /// <summary>
        /// Creates a new FbClient instance
        /// </summary>
        /// <param name="options">the client options</param>
        /// <param name="initialUser">the initial evaluation user; You specify this user at initialization time,
        /// and you can change it later with <see cref="IdentifyAsync(FbUser, TimeSpan?)"/>. All subsequent calls to evaluation
        /// methods like <see cref="BoolVariation(string, bool)"/> refer to the flag values for the current user.
        /// </param>
        public FbClient(FbOptions options, FbUser initialUser)
        {
            _options = options;
            _user = initialUser;
            _logger = _options.LoggerFactory.CreateLogger<FbClient>();

            _store = new DefaultMemoryStore(_options.Bootstrap);
            _evaluator = new Evaluator(_store);
            _flagTracker = new FlagTracker(_store, _logger);

            if (_options.Offline)
            {
                _trackInsight = new NoopTrackInsight();
                _dataSynchronizer = new NullDataSynchronizer();
            }
            else
            {
                _trackInsight = new TrackInsight(options);
                _dataSynchronizer = _options.DataSyncMode switch
                {
                    DataSyncMode.Polling => new PollingDataSynchronizer(_options, _user, _store),
                    _ => new NullDataSynchronizer()
                };
            }

            _dataSynchronizer.StatusChanged += OnSynchronizerStatusChanged;
        }

        private void OnSynchronizerStatusChanged(object sender, DataSyncStatusChangedEventArgs e)
            => RaiseDataSyncStatusChanged(e);

        private void RaiseDataSyncStatusChanged(DataSyncStatusChangedEventArgs e)
        {
            lock (_notifyLock)
            {
                _notifyTail = _notifyTail.ContinueWith(
                    _ => DeliverDataSyncStatusChanged(e),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default
                );
            }
        }

        private void DeliverDataSyncStatusChanged(DataSyncStatusChangedEventArgs e)
        {
            var handler = DataSyncStatusChanged;
            if (handler == null)
            {
                return;
            }

            // one delegate call per subscriber, so a throwing subscriber cannot hide the change from the others
            foreach (var subscriber in handler.GetInvocationList())
            {
                try
                {
                    ((EventHandler<DataSyncStatusChangedEventArgs>)subscriber)(this, e);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "A DataSyncStatusChanged handler threw an exception.");
                }
            }
        }

        /// <inheritdoc/>
        public async Task<bool> StartAsync(TimeSpan? startTimeout = null)
        {
            var timeout = startTimeout ?? TimeSpan.FromSeconds(3);

            _logger.LogInformation(
                "Waiting up to {StartWaitTime} milliseconds for FbClient to start...", timeout.TotalMilliseconds
            );

            try
            {
                var success = await _dataSynchronizer.StartAsync().WithTimeout(timeout).ConfigureAwait(false);
                if (success)
                {
                    _logger.LogInformation("FbClient successfully started");
                }

                return success;
            }
            catch (OperationCanceledException)
            {
                _logger.LogError(
                    "FbClient failed to start successfully within {StartWaitTime} milliseconds. " +
                    "This error usually indicates a connection issue with FeatBit or an invalid secret. " +
                    "Please double-check your secret and polling URI configuration.",
                    timeout.TotalMilliseconds
                );

                return false;
            }
        }

        /// <inheritdoc/>
        public async Task<bool> IdentifyAsync(FbUser user, TimeSpan? identifyTimeout = null)
        {
            var timeout = identifyTimeout ?? TimeSpan.FromSeconds(3);
            var waited = Stopwatch.StartNew();

            // Overlapping calls would each replace the synchronizer they read; the loser would be left polling
            // for its user with nothing owning (or able to stop) it. The last call to get the lock wins.
            // The timeout covers the wait for the lock too, and a call that times out here never changes the user.
            if (!await _identifyLock.WaitAsync(timeout).ConfigureAwait(false))
            {
                return false;
            }

            try
            {
                // what is left of the deadline; an infinite timeout stays infinite
                var remaining = timeout == Timeout.InfiniteTimeSpan
                    ? timeout
                    : TimeSpan.FromTicks(Math.Max(0, (timeout - waited.Elapsed).Ticks));
                return await IdentifyCoreAsync(user, remaining).ConfigureAwait(false);
            }
            finally
            {
                _identifyLock.Release();
            }
        }

        private IDataSynchronizer CreateSynchronizer()
        {
            // an offline client never talks to FeatBit, however often it identifies
            if (_options.Offline)
            {
                return new NullDataSynchronizer();
            }

            return _options.DataSyncMode switch
            {
                DataSyncMode.Polling => new PollingDataSynchronizer(_options, _user, _store, _secretVerified),
                _ => new NullDataSynchronizer()
            };
        }

        private async Task<bool> IdentifyCoreAsync(FbUser user, TimeSpan timeout)
        {
            IDataSynchronizer synchronizer;
            DataSyncStatusChangedEventArgs change = null;

            // synchronous and short: Dispose takes the same lock, so a client being disposed is never given a
            // new synchronizer (a call that was queued behind another one sees _disposed and gives up)
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return false;
                }

                _user = user;

                // dispose current data synchronizer and starts a new one
                var oldSynchronizer = _dataSynchronizer;
                var previousStatus = oldSynchronizer.Status; // read before Dispose turns it into Off
                _secretVerified |= oldSynchronizer is PollingDataSynchronizer && oldSynchronizer.Initialized;

                // hide the old synchronizer's final Off: subscribers see a single previous -> new transition
                oldSynchronizer.StatusChanged -= OnSynchronizerStatusChanged;
                oldSynchronizer.Dispose();

                synchronizer = _dataSynchronizer = CreateSynchronizer();
                synchronizer.StatusChanged += OnSynchronizerStatusChanged;

                if (previousStatus != synchronizer.Status)
                {
                    change = new DataSyncStatusChangedEventArgs(previousStatus, synchronizer.Status);
                }
            }

            // subscribers run outside the lock
            if (change != null)
            {
                RaiseDataSyncStatusChanged(change);
            }

            try
            {
                var success = await synchronizer.StartAsync().WithTimeout(timeout).ConfigureAwait(false);

                // track user insight
                var insight = new Insight(_user);
                _trackInsight.RunAsync(insight).Forget();

                return success;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        /// <inheritdoc/>
        public bool BoolVariation(string key, bool defaultValue = false)
            => EvaluateCore(key, defaultValue, ValueConverters.Bool).Value;

        /// <inheritdoc/>
        public EvalDetail<bool> BoolVariationDetail(string key, bool defaultValue = false)
            => EvaluateCore(key, defaultValue, ValueConverters.Bool);

        /// <inheritdoc/>
        public int IntVariation(string key, int defaultValue)
            => EvaluateCore(key, defaultValue, ValueConverters.Int).Value;

        /// <inheritdoc/>
        public EvalDetail<int> IntVariationDetail(string key, int defaultValue)
            => EvaluateCore(key, defaultValue, ValueConverters.Int);

        /// <inheritdoc/>
        public float FloatVariation(string key, float defaultValue)
            => EvaluateCore(key, defaultValue, ValueConverters.Float).Value;

        /// <inheritdoc/>
        public EvalDetail<float> FloatVariationDetail(string key, float defaultValue)
            => EvaluateCore(key, defaultValue, ValueConverters.Float);

        /// <inheritdoc/>
        public double DoubleVariation(string key, double defaultValue)
            => EvaluateCore(key, defaultValue, ValueConverters.Double).Value;

        /// <inheritdoc/>
        public EvalDetail<double> DoubleVariationDetail(string key, double defaultValue)
            => EvaluateCore(key, defaultValue, ValueConverters.Double);

        /// <inheritdoc/>
        public string StringVariation(string key, string defaultValue)
            => EvaluateCore(key, defaultValue, ValueConverters.String).Value;

        /// <inheritdoc/>
        public EvalDetail<string> StringVariationDetail(string key, string defaultValue)
            => EvaluateCore(key, defaultValue, ValueConverters.String);

        public IDictionary<string, FeatureFlag> AllFlags()
        {
            var flags = _store.GetAll();

            return flags.ToDictionary(x => x.Id, x => x);
        }

        private EvalDetail<TValue> EvaluateCore<TValue>(
            string key,
            TValue defaultValue,
            ValueConverter<TValue> converter)
        {
            // if the client is not ready and no bootstrap flags
            if (!Initialized && _options.Bootstrap.Length == 0)
            {
                // Flag evaluation before client initialized; always returning default value
                return new EvalDetail<TValue>("client not ready", defaultValue);
            }

            var (evalResult, featureFlag) = _evaluator.Evaluate(key);
            if (!evalResult.IsValid)
            {
                // error happened when evaluate flag, return default value 
                return new EvalDetail<TValue>(evalResult.Reason, defaultValue);
            }

            if (featureFlag.InsightsEnabled != false)
            {
                var insight = new Insight(_user, featureFlag);
                _trackInsight.RunAsync(insight).Forget();
            }

            return converter(evalResult.Value, out var typedValue)
                ? new EvalDetail<TValue>(evalResult.Reason, typedValue)
                // type mismatch, return default value
                : new EvalDetail<TValue>("type mismatch", defaultValue);
        }

        public void Dispose()
        {
            IDataSynchronizer synchronizer;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                synchronizer = _dataSynchronizer;
            }

            if (synchronizer != null)
            {
                // dispose first so subscribers receive the final Off, then detach
                synchronizer.Dispose();
                synchronizer.StatusChanged -= OnSynchronizerStatusChanged;
            }

            _flagTracker?.Dispose();
            _trackInsight?.Dispose();
        }
    }
}
