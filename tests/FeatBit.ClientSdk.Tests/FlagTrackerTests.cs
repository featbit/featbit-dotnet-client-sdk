using FeatBit.Sdk.Client.ChangeTracker;
using FeatBit.Sdk.Client.Model;
using FeatBit.Sdk.Client.Store;

namespace FeatBit.ClientSdk.Tests;

public class FlagTrackerTests
{
    void TestSubscriber(FlagValueChangedEvent theEvent)
    {
    }

    [Fact]
    public void DeduplicatedSubscriber()
    {
        var store = new DefaultMemoryStore(Array.Empty<FeatureFlag>());
        var tracker = new FlagTracker(store);

        for (var i = 0; i < 10; i++)
        {
            tracker.Subscribe(TestSubscriber);
        }

        Assert.Single(tracker.Subscribers);
    }

    [Fact]
    public void DeduplicateKeyedSubscriber()
    {
        var store = new DefaultMemoryStore(Array.Empty<FeatureFlag>());
        var tracker = new FlagTracker(store);

        for (var i = 0; i < 10; i++)
        {
            tracker.Subscribe("hello-world", TestSubscriber);
        }

        Assert.Single(tracker.KeyedSubscribers["hello-world"]);
    }

    [Fact]
    public void DeduplicateAnonymousSubscriber()
    {
        var store = new DefaultMemoryStore(Array.Empty<FeatureFlag>());
        var tracker = new FlagTracker(store);

        for (var i = 0; i < 10; i++)
        {
            tracker.Subscribe(changedEvent => { });
        }

        Assert.Single(tracker.Subscribers);
    }

    [Fact]
    public void DeduplicateAnonymousKeyedSubscriber()
    {
        var store = new DefaultMemoryStore(Array.Empty<FeatureFlag>());
        var tracker = new FlagTracker(store);

        for (var i = 0; i < 10; i++)
        {
            tracker.Subscribe("hello-world", changedEvent =>
            {
                Assert.Null(changedEvent.OldValue);
                Assert.Equal("true", changedEvent.NewValue);
                Assert.Equal("hello-world", changedEvent.Key);
            });
        }

        Assert.Single(tracker.KeyedSubscribers["hello-world"]);
    }

    private static FeatureFlag Flag(string id, string variation) => new() { Id = id, Variation = variation };

    [Fact]
    public void ThrowingSubscriberDoesNotStopOthersOrTheStore()
    {
        var store = new DefaultMemoryStore(Array.Empty<FeatureFlag>());
        using var tracker = new FlagTracker(store);
        var received = new List<string>();

        tracker.Subscribe(_ => throw new InvalidOperationException("boom"));
        tracker.Subscribe(e => received.Add("all:" + e.Key));
        tracker.Subscribe("f", _ => throw new InvalidOperationException("boom"));
        tracker.Subscribe("f", e => received.Add("keyed:" + e.Key));

        var ex = Record.Exception(() => store.Upsert(Flag("f", "a")));

        Assert.Null(ex);
        Assert.Equal(new[] { "all:f", "keyed:f" }, received);
    }

    [Fact]
    public void SubscribingWhileNotifyingDoesNotThrow()
    {
        var store = new DefaultMemoryStore(Array.Empty<FeatureFlag>());
        using var tracker = new FlagTracker(store);
        var late = 0;

        tracker.Subscribe(_ =>
        {
            tracker.Subscribe(_ => late++);
            tracker.Subscribe("f", _ => late++);
        });

        var ex = Record.Exception(() => store.Upsert(Flag("f", "a")));

        Assert.Null(ex);
    }

    [Fact]
    public async Task SubscribingFromAnotherThreadWhileFlagsChangeDoesNotThrow()
    {
        var store = new DefaultMemoryStore(Array.Empty<FeatureFlag>());
        using var tracker = new FlagTracker(store);
        var stop = false;

        var churn = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                void Noop(FlagValueChangedEvent _) { }
                tracker.Subscribe(Noop);
                tracker.Subscribe("f", Noop);
                tracker.Unsubscribe(Noop);
                tracker.Unsubscribe("f", Noop);
            }
        }, TestContext.Current.CancellationToken);

        var ex = Record.Exception(() =>
        {
            for (var i = 0; i < 20000; i++)
            {
                store.Upsert(Flag("f", i.ToString()));
            }
        });

        Volatile.Write(ref stop, true);
        await churn;

        Assert.Null(ex);
    }
}
