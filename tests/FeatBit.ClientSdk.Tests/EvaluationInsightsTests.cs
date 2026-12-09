using System.Reflection;
using System.Text.Json;
using FeatBit.Sdk.Client;
using FeatBit.Sdk.Client.Internal;
using FeatBit.Sdk.Client.Model;
using FeatBit.Sdk.Client.Options;

namespace FeatBit.ClientSdk.Tests;

public class EvaluationInsightsTests
{
    [Theory]
    [InlineData(",\"insightsEnabled\":false", false, 0)]
    [InlineData(",\"insightsEnabled\":true", true, 2)]
    [InlineData("", null, 2)]
    [InlineData(",\"insightsEnabled\":null", null, 2)]
    public void EvaluationEventsRespectRemoteInsightsEnabledMetadata(string metadata, bool? enabled, int eventCount)
    {
        var json = "{\"id\":\"flag\",\"variation\":\"true\",\"variationId\":\"on\"," +
                   "\"variationType\":\"boolean\",\"matchReason\":\"rule match\"" + metadata + "}";
        var flag = JsonSerializer.Deserialize<FeatureFlag>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(enabled, flag.InsightsEnabled);

        var options = new FbOptionsBuilder().Offline(true).Bootstrap(new[] { flag }).Build();
        using var client = new FbClient(options, FbUser.Builder("user").Build());
        var tracker = new RecordingInsightTracker();
        // Replace the offline sink to observe events without making network requests.
        typeof(FbClient).GetField("_trackInsight", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(client, tracker);

        Assert.True(client.BoolVariation("flag"));
        var detail = client.BoolVariationDetail("flag");
        Assert.True(detail.Value);
        Assert.Equal("rule match", detail.Reason);
        Assert.Equal(eventCount, tracker.Insights.Count);
        Assert.All(tracker.Insights, insight =>
        {
            var variation = Assert.Single(insight.Variations);
            Assert.Equal("flag", variation.FeatureFlagKey);
        });
    }

    private sealed class RecordingInsightTracker : ITrackInsight
    {
        public List<Insight> Insights { get; } = new();

        public Task RunAsync(Insight insight)
        {
            Insights.Add(insight);
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
