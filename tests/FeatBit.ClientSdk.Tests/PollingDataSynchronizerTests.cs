using FeatBit.Sdk.Client.DataSynchronizer;
using FeatBit.Sdk.Client.Internal;
using FeatBit.Sdk.Client.Model;
using FeatBit.Sdk.Client.Options;
using FeatBit.Sdk.Client.Store;

namespace FeatBit.ClientSdk.Tests;

public class PollingDataSynchronizerTests
{
    private sealed class FakeGetUserFlags : IGetUserFlags
    {
        private readonly Queue<Func<GetUserFlagsResponse>> _script = new();
        private readonly Func<GetUserFlagsResponse> _fallback;

        public int Calls;
        public bool Disposed;

        /// <summary>The timestamp passed on each call, in order.</summary>
        public readonly System.Collections.Concurrent.ConcurrentQueue<long> Timestamps = new();

        /// <summary>When set, RunAsync does not return until the gate is released.</summary>
        public TaskCompletionSource<bool>? Gate;

        public FakeGetUserFlags(Func<GetUserFlagsResponse> fallback) => _fallback = fallback;

        public FakeGetUserFlags Then(GetUserFlagsResponse response)
        {
            _script.Enqueue(() => response);
            return this;
        }

        public async Task<GetUserFlagsResponse> RunAsync(long timestamp)
        {
            Timestamps.Enqueue(timestamp);
            Interlocked.Increment(ref Calls);
            var gate = Gate;
            if (gate != null)
            {
                await gate.Task;
            }

            var next = _script.Count > 0 ? _script.Dequeue() : _fallback;
            return next();
        }

        public void Dispose() => Disposed = true;
    }

    private static readonly GetUserFlagsResponse Ok = GetUserFlagsResponse.Ok(Array.Empty<FeatureFlag>());
    private static readonly GetUserFlagsResponse Unauthorized = GetUserFlagsResponse.Error(401);

    private static PollingDataSynchronizer Create(
        FakeGetUserFlags api,
        Action<FbOptionsBuilder>? configure = null,
        IMemoryStore? store = null,
        bool fastRetry = true)
    {
        var builder = new FbOptionsBuilder("secret")
            .Polling(new Uri("http://localhost:5100"), TimeSpan.FromMilliseconds(20));
        if (fastRetry)
        {
            builder.PollingRetry(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(40));
        }

        configure?.Invoke(builder);

        return new PollingDataSynchronizer(
            builder.Build(),
            FbUser.Builder("u").Build(),
            store ?? new DefaultMemoryStore(Array.Empty<FeatureFlag>()),
            api
        );
    }

    private static GetUserFlagsResponse Flags(params (string Id, long Timestamp)[] flags) =>
        GetUserFlagsResponse.Ok(flags.Select(f => new FeatureFlag { Id = f.Id, Variation = "v", Timestamp = f.Timestamp }).ToArray());

    /// <summary>A store whose first Upsert fails, like a misbehaving custom store would.</summary>
    private sealed class FailsOnceStore : IMemoryStore
    {
        private readonly DefaultMemoryStore _inner = new(Array.Empty<FeatureFlag>());
        private int _failed;

        public FeatureFlag Get(string id) => _inner.Get(id);
        public ICollection<FeatureFlag> GetAll() => _inner.GetAll();

        public void Upsert(FeatureFlag flag)
        {
            if (Interlocked.Exchange(ref _failed, 1) == 0)
            {
                throw new InvalidOperationException("store failure");
            }

            _inner.Upsert(flag);
        }

        public event EventHandler<FlagValueChangedEvent> FlagValueChanged
        {
            add => _inner.FlagValueChanged += value;
            remove => _inner.FlagValueChanged -= value;
        }
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not met in time");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task UnauthorizedBeforeFirstSyncIsFatalButHttpClientSurvives()
    {
        var api = new FakeGetUserFlags(() => Unauthorized);
        using var sync = Create(api);

        Assert.False(await sync.StartAsync());
        await Eventually(() => sync.Status == DataSyncStatus.Off);

        Assert.False(sync.Initialized);
        Assert.False(api.Disposed);
        var calls = api.Calls;
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(calls, api.Calls); // loop really stopped
    }

    [Fact]
    public async Task UnauthorizedAfterFirstSyncIsTransientAndPollingContinues()
    {
        var api = new FakeGetUserFlags(() => Ok).Then(Ok).Then(Unauthorized).Then(Unauthorized);
        using var sync = Create(api);
        var statuses = new List<DataSyncStatus>();
        sync.StatusChanged += (_, e) => { lock (statuses) statuses.Add(e.NewStatus); };

        Assert.True(await sync.StartAsync());
        await Eventually(() => api.Calls >= 5);
        await Eventually(() => sync.Status == DataSyncStatus.Valid);

        lock (statuses)
        {
            Assert.Equal(
                new[] { DataSyncStatus.Valid, DataSyncStatus.Interrupted, DataSyncStatus.Valid },
                statuses.Take(3)
            );
        }

        Assert.False(api.Disposed);
    }

    [Fact]
    public async Task StartAsyncResumesAfterFatalStop()
    {
        var api = new FakeGetUserFlags(() => Ok).Then(Unauthorized);
        using var sync = Create(api);

        Assert.False(await sync.StartAsync());
        await Eventually(() => sync.Status == DataSyncStatus.Off);

        Assert.True(await sync.StartAsync());
        Assert.True(sync.Initialized);
        Assert.Equal(DataSyncStatus.Valid, sync.Status);
    }

    [Fact]
    public async Task FailFastCanBeDisabled()
    {
        var api = new FakeGetUserFlags(() => Ok).Then(Unauthorized).Then(Unauthorized);
        using var sync = Create(api, b => b.FailFastOnUnauthorized(false));

        Assert.True(await sync.StartAsync());
        Assert.True(api.Calls >= 3);
    }

    [Fact]
    public async Task StartAsyncWhileRunningSharesPendingStart()
    {
        var api = new FakeGetUserFlags(() => Ok) { Gate = new TaskCompletionSource<bool>() };
        using var sync = Create(api);

        // the first response is held back, so the start is still pending for both calls
        var first = sync.StartAsync();
        var second = sync.StartAsync();

        Assert.Same(first, second);
        Assert.False(first.IsCompleted);
        Assert.Equal(1, api.Calls); // a single polling loop, a single request in flight

        api.Gate.SetResult(true);

        Assert.True(await first);
        Assert.True(await second);
    }

    [Fact]
    public async Task UnauthorizedIsTransientWhenSecretWasVerifiedBefore()
    {
        // e.g. after IdentifyAsync: a fresh synchronizer with no flags loaded yet, but the same secret already synced
        var api = new FakeGetUserFlags(() => Ok).Then(Unauthorized).Then(Unauthorized);
        var options = new FbOptionsBuilder("secret")
            .Polling(new Uri("http://localhost:5100"), TimeSpan.FromMilliseconds(20))
            .PollingRetry(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(40))
            .Build();
        using var sync = new PollingDataSynchronizer(
            options,
            FbUser.Builder("u").Build(),
            new DefaultMemoryStore(Array.Empty<FeatureFlag>()),
            api,
            secretVerified: true
        );

        Assert.True(await sync.StartAsync());
        Assert.True(api.Calls >= 3);
        Assert.Equal(DataSyncStatus.Valid, sync.Status);
    }

    [Fact]
    public async Task DisposeStopsPollingAndReportsOff()
    {
        var api = new FakeGetUserFlags(() => Ok);
        var sync = Create(api);
        Assert.True(await sync.StartAsync());

        sync.Dispose();

        Assert.Equal(DataSyncStatus.Off, sync.Status);
        Assert.True(api.Disposed);
        Assert.False(await sync.StartAsync());
    }

    [Fact]
    public async Task ServerErrorsBeforeFirstSyncKeepInitializingAndRetry()
    {
        var api = new FakeGetUserFlags(() => Ok)
            .Then(GetUserFlagsResponse.Error(503))
            .Then(GetUserFlagsResponse.Error(503));
        using var sync = Create(api);

        Assert.True(await sync.StartAsync());
        Assert.True(api.Calls >= 3);
        Assert.Equal(DataSyncStatus.Valid, sync.Status);
    }

    [Fact]
    public async Task PollCursorFollowsServerFlagTimestamps()
    {
        // the cursor comes from the server's own clock, never from the client's
        var api = new FakeGetUserFlags(() => Ok)
            .Then(Flags(("a", 1000), ("b", 900)))
            .Then(Flags(("c", 2500)))
            .Then(Ok); // nothing changed: the cursor stays where it was
        using var sync = Create(api);

        Assert.True(await sync.StartAsync());
        await Eventually(() => api.Calls >= 5);

        Assert.Equal(new long[] { 0, 1000, 2500, 2500, 2500 }, api.Timestamps.Take(5));
    }

    [Fact]
    public async Task CursorDoesNotAdvanceWhenStoringFlagsFails()
    {
        var store = new FailsOnceStore();
        // a real server answers the repeated request with the same batch again
        var api = new FakeGetUserFlags(() => Ok).Then(Flags(("a", 1000))).Then(Flags(("a", 1000)));
        using var sync = Create(api, store: store);

        Assert.True(await sync.StartAsync());

        // the failed batch is asked for again (cursor still 0), and this time it is stored
        Assert.Equal(new long[] { 0, 0 }, api.Timestamps.Take(2));
        Assert.NotNull(store.Get("a"));
    }

    [Fact]
    public async Task ThrowingStatusSubscriberDoesNotHideChangesFromOthers()
    {
        var api = new FakeGetUserFlags(() => Ok);
        using var sync = Create(api);
        sync.StatusChanged += (_, _) => throw new InvalidOperationException("boom");
        var statuses = new List<DataSyncStatus>();
        sync.StatusChanged += (_, e) => { lock (statuses) statuses.Add(e.NewStatus); };

        Assert.True(await sync.StartAsync());

        lock (statuses) Assert.Contains(DataSyncStatus.Valid, statuses);
    }

    [Fact]
    public async Task PollingIntervalBeyondTheDelayLimitDoesNotEndTheLoop()
    {
        // Task.Delay cannot wait this long; it used to throw and take the polling loop (and the data sync) down
        var api = new FakeGetUserFlags(() => Ok);
        using var sync = Create(api, b => b.Polling(new Uri("http://localhost:5100"), TimeSpan.FromDays(60)));

        Assert.True(await sync.StartAsync());
        await Task.Delay(150, TestContext.Current.CancellationToken);

        Assert.Equal(DataSyncStatus.Valid, sync.Status);
    }

    [Fact]
    public async Task DefaultRetryDelaysAreNeverLongerThanThePollingInterval()
    {
        // no PollingRetry: the default 2 second backoff would otherwise be 100 times the 20 ms polling interval
        var api = new FakeGetUserFlags(() => GetUserFlagsResponse.Error(503));
        using var sync = Create(api, fastRetry: false);

        _ = sync.StartAsync();

        await Eventually(() => api.Calls >= 10);
    }

    [Fact]
    public async Task RetryDelaysSetWithPollingRetryAreUsedAsTheyAre()
    {
        var api = new FakeGetUserFlags(() => GetUserFlagsResponse.Error(503));
        using var sync = Create(api, b => b.PollingRetry(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)), fastRetry: false);

        _ = sync.StartAsync();
        await Eventually(() => api.Calls >= 1);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.Equal(1, api.Calls); // the next try is 1 to 2 seconds away, not 20 ms
    }

    [Fact]
    public async Task RetryDelaysSetDirectlyOnOptionsAreUsedAsTheyAre()
    {
        var api = new FakeGetUserFlags(() => GetUserFlagsResponse.Error(503));
        var options = new FbOptionsBuilder("secret").Polling(new Uri("http://localhost:5100"), TimeSpan.FromMilliseconds(20)).Build();
        options.RetryInitialDelay = TimeSpan.FromSeconds(2);
        options.RetryMaxDelay = TimeSpan.FromSeconds(2);
        using var sync = new PollingDataSynchronizer(
            options, FbUser.Builder("u").Build(), new DefaultMemoryStore(Array.Empty<FeatureFlag>()), api
        );

        _ = sync.StartAsync();
        await Eventually(() => api.Calls >= 1);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.Equal(1, api.Calls);
    }
}
