using System.Net;
using System.Threading;
using System.Net.Sockets;
using FeatBit.Sdk.Client;
using FeatBit.Sdk.Client.DataSynchronizer;
using FeatBit.Sdk.Client.Model;
using FeatBit.Sdk.Client.Options;

namespace FeatBit.ClientSdk.Tests;

public class FbClientDataSyncTests
{
    /// <summary>Local stand-in for the evaluation server; the status code returned can be changed at any time.</summary>
    private sealed class FakeEvalServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private int _status = 200;
        private int _requests;

        public Uri Uri { get; }
        public int Requests => Volatile.Read(ref _requests);

        /// <summary>The body of every request, which identifies the user that polled.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Bodies { get; } = new();

        /// <summary>The path of every request.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Paths { get; } = new();

        /// <summary>While set, responses are held back until it is completed.</summary>
        public TaskCompletionSource<bool>? Gate { get; set; }
        public int Status { set => Volatile.Write(ref _status, value); }

        public FakeEvalServer()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Uri = new Uri($"http://localhost:{port}");
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Start();
            _ = Task.Run(Serve);
        }

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch
                {
                    return;
                }

                using (var reader = new StreamReader(ctx.Request.InputStream))
                {
                    Bodies.Enqueue(await reader.ReadToEndAsync());
                }

                Paths.Enqueue(ctx.Request.Url!.AbsolutePath);

                var gate = Gate;
                if (gate != null)
                {
                    await gate.Task;
                }

                Interlocked.Increment(ref _requests);
                var status = Volatile.Read(ref _status);
                ctx.Response.StatusCode = status;
                if (status == 200)
                {
                    var body = System.Text.Encoding.UTF8.GetBytes("{\"data\":{\"featureFlags\":[]}}");
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(body);
                }

                ctx.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }

    private static FbClient CreateClient(FakeEvalServer server, Action<FbOptionsBuilder>? configure = null)
    {
        var builder = new FbOptionsBuilder("secret")
            .Polling(server.Uri, TimeSpan.FromMilliseconds(20))
            .PollingRetry(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(40));
        configure?.Invoke(builder);
        var options = builder.Build();

        return new FbClient(options, FbUser.Builder("u").Build());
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

    private static List<DataSyncStatus> Record(FbClient client)
    {
        var statuses = new List<DataSyncStatus>();
        client.DataSyncStatusChanged += (_, e) =>
        {
            lock (statuses) statuses.Add(e.NewStatus);
        };
        return statuses;
    }

    private static List<(DataSyncStatus Old, DataSyncStatus New)> RecordTransitions(FbClient client)
    {
        var transitions = new List<(DataSyncStatus, DataSyncStatus)>();
        client.DataSyncStatusChanged += (_, e) =>
        {
            lock (transitions) transitions.Add((e.OldStatus, e.NewStatus));
        };
        return transitions;
    }

    // Notifications are delivered asynchronously: wait for the one from start-up before looking at later ones.
    private static async Task ForgetStartupTransition(List<(DataSyncStatus Old, DataSyncStatus New)> transitions)
    {
        await Eventually(() => { lock (transitions) { return transitions.Count > 0; } });
        lock (transitions) transitions.Clear();
    }

    private static DataSyncStatus[] Snapshot(List<DataSyncStatus> statuses)
    {
        lock (statuses) return statuses.ToArray();
    }

    [Fact]
    public async Task StartAsyncAgainAfterFatalStopResumesPolling()
    {
        using var server = new FakeEvalServer();
        server.Status = 401; // rejected before the first sync
        using var client = CreateClient(server);
        var statuses = Record(client);

        // first start: fatal, the app gets false, and the client reports Off
        Assert.False(await client.StartAsync(TimeSpan.FromSeconds(5)));
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Off);
        Assert.False(client.Initialized);

        // the SDK does not retry by itself
        var requests = server.Requests;
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.Equal(requests, server.Requests);

        // the server recovers; only an explicit second StartAsync resumes polling
        server.Status = 200;
        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));

        Assert.True(client.Initialized);
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Valid);
        await Eventually(() => server.Requests > requests + 2); // keeps polling afterwards

        await Eventually(() => Snapshot(statuses).Contains(DataSyncStatus.Valid));
        var seen = Snapshot(statuses);
        Assert.Equal(DataSyncStatus.Off, seen[0]);
        Assert.Contains(DataSyncStatus.Valid, seen);
    }

    [Fact]
    public async Task UnauthorizedAfterFirstSyncInterruptsThenRecoversWithoutRestart()
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server);
        var statuses = Record(client);

        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Valid);

        // the incident: valid secret, temporary 401s
        server.Status = 401;
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Interrupted);
        Assert.True(client.Initialized); // evaluations keep using the last known data

        // keeps retrying while rejected, and does not stop
        var requests = server.Requests;
        await Eventually(() => server.Requests > requests + 2);
        Assert.Equal(DataSyncStatus.Interrupted, client.DataSyncStatus);

        // server recovers; no StartAsync call needed
        server.Status = 200;
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Valid);

        await Eventually(() => Snapshot(statuses).Length >= 3);
        var seen = Snapshot(statuses);
        Assert.Equal(
            new[] { DataSyncStatus.Valid, DataSyncStatus.Interrupted, DataSyncStatus.Valid },
            seen
        );
    }

    [Fact]
    public async Task UnauthorizedBeforeFirstSyncKeepsRetryingWhenFailFastDisabled()
    {
        using var server = new FakeEvalServer();
        server.Status = 401; // rejected before the first sync
        using var client = CreateClient(server, b => b.FailFastOnUnauthorized(false));
        var statuses = Record(client);

        // no fatal stop: StartAsync just times out, and the client is still starting up
        Assert.False(await client.StartAsync(TimeSpan.FromMilliseconds(300)));
        Assert.Equal(DataSyncStatus.Initializing, client.DataSyncStatus);
        Assert.False(client.Initialized);

        // polling continues with backoff while rejected
        var requests = server.Requests;
        await Eventually(() => server.Requests > requests + 2);
        Assert.Equal(DataSyncStatus.Initializing, client.DataSyncStatus);

        // the server recovers; the client initializes by itself, no second StartAsync
        server.Status = 200;
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Valid);
        Assert.True(client.Initialized);

        // it never went Off or Interrupted on the way
        await Eventually(() => Snapshot(statuses).Length >= 1);
        Assert.Equal(new[] { DataSyncStatus.Valid }, Snapshot(statuses));
    }

    [Fact]
    public async Task IdentifyAsyncForwardsStatusEventsFromTheNewSynchronizer()
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server);
        var statuses = Record(client);
        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));
        await Eventually(() => Snapshot(statuses).Length >= 1); // start-up notification
        lock (statuses) statuses.Clear();

        Assert.True(await client.IdentifyAsync(FbUser.Builder("other").Build(), TimeSpan.FromSeconds(5)));
        await Eventually(() => Snapshot(statuses).Length >= 2);

        // old synchronizer's Off must not leak; the new one goes Initializing -> Valid
        Assert.Equal(new[] { DataSyncStatus.Initializing, DataSyncStatus.Valid }, Snapshot(statuses));

        // and the new synchronizer is the one reporting from now on
        server.Status = 503;
        await Eventually(() => Snapshot(statuses).LastOrDefault() == DataSyncStatus.Interrupted);
    }

    [Fact]
    public async Task IdentifyAsyncReportsTheRealPreviousStatus()
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server);
        var transitions = RecordTransitions(client);
        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Valid);
        await ForgetStartupTransition(transitions);

        Assert.True(await client.IdentifyAsync(FbUser.Builder("other").Build(), TimeSpan.FromSeconds(5)));
        await Eventually(() => { lock (transitions) { return transitions.Count >= 2; } });

        // Valid -> Initializing (not Off -> Initializing), then Initializing -> Valid
        lock (transitions)
        {
            Assert.Equal(
                new[]
                {
                    (DataSyncStatus.Valid, DataSyncStatus.Initializing),
                    (DataSyncStatus.Initializing, DataSyncStatus.Valid)
                },
                transitions
            );
        }
    }

    [Fact]
    public async Task UnauthorizedOnFirstPollAfterIdentifyIsTransient()
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server);
        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Valid);

        // same secret, new user, and the server answers 401 to the new user's first polls
        server.Status = 401;
        Assert.False(await client.IdentifyAsync(FbUser.Builder("other").Build(), TimeSpan.FromMilliseconds(300)));
        Assert.NotEqual(DataSyncStatus.Off, client.DataSyncStatus);

        var requests = server.Requests;
        await Eventually(() => server.Requests > requests + 2); // still polling, not stopped
        Assert.NotEqual(DataSyncStatus.Off, client.DataSyncStatus);

        // the server recovers and the new synchronizer loads flags by itself
        server.Status = 200;
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Valid);
        Assert.True(client.Initialized);
    }

    [Fact]
    public async Task DisposingTheClientNotifiesSubscribersOfOff()
    {
        using var server = new FakeEvalServer();
        var client = CreateClient(server);
        var transitions = RecordTransitions(client);
        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Valid);
        await ForgetStartupTransition(transitions);

        client.Dispose();

        await Eventually(() => { lock (transitions) { return transitions.Count > 0; } });
        lock (transitions)
        {
            Assert.Equal(new[] { (DataSyncStatus.Valid, DataSyncStatus.Off) }, transitions);
        }
    }

    [Fact]
    public async Task DisposedClientReportsOffAndStopsPolling()
    {
        using var server = new FakeEvalServer();
        var client = CreateClient(server);
        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));

        client.Dispose();

        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Off);
        await Task.Delay(100, TestContext.Current.CancellationToken); // let any in-flight request finish
        var requests = server.Requests;
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.Equal(requests, server.Requests);
    }

    [Fact]
    public async Task ConcurrentIdentifyLeavesOnlyOneSynchronizerPolling()
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server);
        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));

        // overlapping calls used to each replace the synchronizer they had read, orphaning one of them
        for (var round = 0; round < 5; round++)
        {
            var calls = Enumerable.Range(0, 4)
                .Select(i => Task.Run(() => client.IdentifyAsync(FbUser.Builder($"user-{round}-{i}").Build(), TimeSpan.FromSeconds(5))))
                .ToArray();
            await Task.WhenAll(calls);
        }

        // once the dust settles every request must come from the single current synchronizer
        await Task.Delay(100, TestContext.Current.CancellationToken);
        while (server.Bodies.TryDequeue(out _)) { }
        await Task.Delay(300, TestContext.Current.CancellationToken);

        var users = server.Bodies.Distinct().ToArray();
        Assert.True(server.Bodies.Count > 3, "expected the current synchronizer to keep polling");
        Assert.Single(users);
    }

    [Theory]
    [InlineData("featbit")]
    [InlineData("featbit/")]
    public async Task BaseUriPathIsKeptWithOrWithoutTrailingSlash(string path)
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server, b => b.Polling(new Uri(server.Uri, path), TimeSpan.FromMilliseconds(20)));

        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));

        Assert.All(server.Paths, p => Assert.Equal("/featbit/api/public/sdk/client/latest-all", p));
    }

    [Fact]
    public async Task IdentifyTimeoutAlsoCoversWaitingForAnotherIdentify()
    {
        using var server = new FakeEvalServer { Gate = new TaskCompletionSource<bool>() };
        using var client = CreateClient(server);

        // the first call holds the lock for its whole (long) timeout, because the server never answers
        var first = client.IdentifyAsync(FbUser.Builder("user-a").Build(), TimeSpan.FromSeconds(3));
        await Eventually(() => !server.Bodies.IsEmpty);

        var waited = System.Diagnostics.Stopwatch.StartNew();
        var second = await client.IdentifyAsync(FbUser.Builder("user-b").Build(), TimeSpan.FromMilliseconds(300));
        waited.Stop();

        Assert.False(second);
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(2), $"waited {waited.Elapsed}");

        server.Gate.SetResult(true);
        await first;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        // the call that timed out did not queue up to change the user later
        Assert.DoesNotContain(server.Bodies, body => body.Contains("user-b"));
    }

    [Fact]
    public async Task IdentifyQueuedBehindAnotherCallDoesNothingOnceTheClientIsDisposed()
    {
        using var server = new FakeEvalServer { Gate = new TaskCompletionSource<bool>() };
        var client = CreateClient(server);

        var first = client.IdentifyAsync(FbUser.Builder("user-a").Build(), TimeSpan.FromSeconds(10));
        await Eventually(() => !server.Bodies.IsEmpty);
        var queued = client.IdentifyAsync(FbUser.Builder("user-b").Build(), TimeSpan.FromSeconds(10));

        client.Dispose();

        // the queued call gives up at once instead of starting a synchronizer on a disposed client
        Assert.Same(queued, await Task.WhenAny(queued, Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken)));
        Assert.False(await queued);
        Assert.Equal(DataSyncStatus.Off, client.DataSyncStatus);

        server.Gate.SetResult(true);
        await first;
    }

    [Fact]
    public async Task ThrowingStatusSubscriberDoesNotHideChangesFromOthers()
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server);
        client.DataSyncStatusChanged += (_, _) => throw new InvalidOperationException("boom");
        var statuses = Record(client);

        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));

        await Eventually(() => Snapshot(statuses).Contains(DataSyncStatus.Valid));
    }

    [Fact]
    public async Task FlagChangeEventsStayInWriteOrder()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new FeatBit.Sdk.Client.Store.DefaultMemoryStore(Array.Empty<FeatureFlag>());
        var seen = new List<string>();
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        store.FlagValueChanged += (_, e) =>
        {
            lock (seen) seen.Add(e.NewValue);
            if (e.NewValue == "old")
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5), cancellationToken);
            }
        };

        store.Commit(new FeatureFlag { Id = "f", Variation = "old" });
        var first = Task.Run(store.Notify, cancellationToken);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), cancellationToken));

        // a newer write is announced by the thread already delivering, after the older one
        store.Commit(new FeatureFlag { Id = "f", Variation = "new" });
        store.Notify();
        release.Set();
        await first;

        lock (seen) Assert.Equal(new[] { "old", "new" }, seen);
    }

    [Fact]
    public async Task StatusSubscriberCanWaitForAnotherIdentify()
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server);
        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));

        var inner = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        client.DataSyncStatusChanged += (_, _) =>
        {
            if (!first) return;
            first = false;
            // blocks on a second identify from inside a notification raised by the first
            inner.TrySetResult(client.IdentifyAsync(FbUser.Builder("c").Build(), Timeout.InfiniteTimeSpan).GetAwaiter().GetResult());
        };

        var outer = client.IdentifyAsync(FbUser.Builder("b").Build(), TimeSpan.FromSeconds(5));

        Assert.Same(inner.Task, await Task.WhenAny(inner.Task, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)));
        Assert.True(await inner.Task);
        await outer;
    }

    [Fact]
    public async Task OfflineClientNeverPollsEvenAfterIdentify()
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server, b => b.Offline(true));

        Assert.True(await client.IdentifyAsync(FbUser.Builder("someone-else").Build()));
        await Task.Delay(150, TestContext.Current.CancellationToken);

        Assert.Equal(0, server.Requests);
        Assert.Equal(DataSyncStatus.Off, client.DataSyncStatus);
    }

    [Fact]
    public async Task IdentifyStartsOverUntilTheNewUserHasSynced()
    {
        using var server = new FakeEvalServer();
        using var client = CreateClient(server);
        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));

        // flag values depend on the user, so the previous user's data is not served while the new one is unknown
        server.Status = 503;
        Assert.False(await client.IdentifyAsync(FbUser.Builder("user-b").Build(), TimeSpan.FromMilliseconds(300)));
        Assert.False(client.Initialized);
        Assert.Equal(DataSyncStatus.Initializing, client.DataSyncStatus);

        server.Status = 200;
        await Eventually(() => client.DataSyncStatus == DataSyncStatus.Valid);
        Assert.True(client.Initialized);
    }

    [Fact]
    public async Task PollingUriSetDirectlyOnOptionsKeepsItsPath()
    {
        using var server = new FakeEvalServer();
        var options = new FbOptionsBuilder("secret").Polling(server.Uri, TimeSpan.FromMilliseconds(20)).Build();
        options.PollingUri = new Uri(server.Uri, "featbit"); // bypasses the builder
        using var client = new FbClient(options, FbUser.Builder("u").Build());

        Assert.True(await client.StartAsync(TimeSpan.FromSeconds(5)));

        Assert.All(server.Paths, p => Assert.Equal("/featbit/api/public/sdk/client/latest-all", p));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5000)]
    public void PollingIntervalSetDirectlyOnOptionsIsRejected(int milliseconds)
    {
        var options = new FbOptionsBuilder("secret").Polling(new Uri("http://localhost:5100")).Build();
        options.PollingInterval = TimeSpan.FromMilliseconds(milliseconds); // bypasses the builder

        Assert.Throws<ArgumentOutOfRangeException>(() => new FbClient(options, FbUser.Builder("u").Build()));
    }

    [Fact]
    public async Task InfiniteIdentifyTimeoutWaitsForTheSync()
    {
        using var server = new FakeEvalServer { Gate = new TaskCompletionSource<bool>() };
        using var client = CreateClient(server);

        var identify = client.IdentifyAsync(FbUser.Builder("user-a").Build(), Timeout.InfiniteTimeSpan);
        await Eventually(() => !server.Bodies.IsEmpty);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.False(identify.IsCompleted); // it used to give up at once, as if the timeout were zero

        server.Gate.SetResult(true);
        Assert.True(await identify);
    }
}
