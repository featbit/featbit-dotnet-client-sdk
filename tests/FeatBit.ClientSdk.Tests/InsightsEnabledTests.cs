using System.Reflection;
using System.Text.Json;
using FeatBit.Sdk.Client;
using FeatBit.Sdk.Client.Internal;
using FeatBit.Sdk.Client.Model;
using FeatBit.Sdk.Client.Options;

namespace FeatBit.ClientSdk.Tests;

public class InsightsEnabledTests
{
    private sealed class CountingTrackInsight : ITrackInsight
    {
        public int Calls;

        public Task RunAsync(Insight insight)
        {
            Interlocked.Increment(ref Calls);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    private static FeatureFlag Flag(string id, bool? insightsEnabled = null)
    {
        var flag = new FeatureFlag { Id = id, Variation = "true", VariationType = "boolean", MatchReason = "fall through" };
        if (insightsEnabled.HasValue)
        {
            flag.InsightsEnabled = insightsEnabled.Value;
        }

        return flag;
    }

    private static (FbClient Client, CountingTrackInsight Tracker) CreateClient(params FeatureFlag[] flags)
    {
        var options = new FbOptionsBuilder("secret")
            .Polling(new Uri("http://localhost:5100"))
            .Bootstrap(flags)
            .Build();
        var client = new FbClient(options, FbUser.Builder("u").Build());

        // FbClient builds its own TrackInsight, so swap in a counter to observe it
        var tracker = new CountingTrackInsight();
        var field = typeof(FbClient).GetField("_trackInsight", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((IDisposable)field.GetValue(client)!).Dispose();
        field.SetValue(client, tracker);

        return (client, tracker);
    }

    [Fact]
    public void EvaluationOfAFlagWithInsightsDisabledIsNotTracked()
    {
        var (client, tracker) = CreateClient(Flag("quiet", insightsEnabled: false), Flag("loud", insightsEnabled: true));
        using var _ = client;

        Assert.True(client.BoolVariation("quiet"));
        Assert.Equal(0, tracker.Calls);

        Assert.True(client.BoolVariation("loud"));
        Assert.Equal(1, tracker.Calls);
    }

    [Fact]
    public void InsightsAreEnabledByDefault()
    {
        var (client, tracker) = CreateClient(Flag("default"));
        using var _ = client;

        client.BoolVariation("default");

        Assert.Equal(1, tracker.Calls);
    }

    [Theory]
    [InlineData("{\"id\":\"f\",\"insightsEnabled\":false}", false)]
    [InlineData("{\"id\":\"f\",\"insightsEnabled\":true}", true)]
    [InlineData("{\"id\":\"f\"}", null)] // a server that does not send the setting
    [InlineData("{\"id\":\"f\",\"insightsEnabled\":null}", null)]
    public void ServerValueIsRead(string json, bool? expected)
    {
        var flag = JsonSerializer.Deserialize<FeatureFlag>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(expected, flag!.InsightsEnabled);
    }

    [Fact]
    public async Task StartTimeoutIsLoggedInMilliseconds()
    {
        var log = new ErrorCapture();
        var options = new FbOptionsBuilder("secret")
            .Polling(new Uri("http://localhost:1")) // nothing listens here, so the start cannot complete
            .LoggerFactory(log)
            .Build();
        using var client = new FbClient(options, FbUser.Builder("u").Build());

        Assert.False(await client.StartAsync(TimeSpan.FromMilliseconds(250)));

        // failed polls are logged at Error level too, depending on how fast the OS refuses the connection
        string message;
        lock (log.Errors) message = Assert.Single(log.Errors, e => e.Contains("failed to start successfully"));
        Assert.Contains("within 250 milliseconds", message);
        Assert.DoesNotContain("StreamingUri", message);
    }
}
