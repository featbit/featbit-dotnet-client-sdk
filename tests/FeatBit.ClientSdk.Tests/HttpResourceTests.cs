using System.Reflection;
using FeatBit.Sdk.Client;
using FeatBit.Sdk.Client.Internal;
using FeatBit.Sdk.Client.Model;
using FeatBit.Sdk.Client.Options;
using Microsoft.Extensions.Logging;

namespace FeatBit.ClientSdk.Tests;

public class HttpResourceTests
{
    private static FbOptions Options(ILoggerFactory? loggerFactory = null)
    {
        var builder = new FbOptionsBuilder("secret").Event(new Uri("http://localhost:5100"));
        if (loggerFactory != null)
        {
            builder.LoggerFactory(loggerFactory);
        }

        return builder.Build();
    }

    private sealed class SpyHandler : HttpMessageHandler
    {
        public bool Disposed;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>Hands out a spy handler instead of a real one (the base class asks for it while constructing).</summary>
    private sealed class SpyHandlerTrackInsight : TrackInsight
    {
        public static SpyHandler? Handler;

        public SpyHandlerTrackInsight(FbOptions options) : base(options)
        {
        }

        protected override HttpMessageHandler CreateHandler() => Handler = new SpyHandler();
    }

    private sealed class TrackedContent : StringContent
    {
        public bool Disposed;

        public TrackedContent() : base("{}")
        {
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class RespondWithHandler : HttpMessageHandler
    {
        private readonly HttpContent _content;

        public RespondWithHandler(HttpContent content) => _content = content;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = _content });
    }

    /// <summary>Signals that a request arrived, then keeps it pending until it is cancelled.</summary>
    private sealed class HangingHandler : HttpMessageHandler
    {
        public readonly TaskCompletionSource<bool> Started = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Started.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new HttpRequestException("connection refused");
    }

    private sealed class SpyTrackInsight : ITrackInsight
    {
        public bool Disposed;

        public Task RunAsync(Insight insight) => Task.CompletedTask;

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void DisposingTheApiClientDisposesItsHandler()
    {
        var insight = new SpyHandlerTrackInsight(Options());
        Assert.False(SpyHandlerTrackInsight.Handler!.Disposed);

        insight.Dispose();

        Assert.True(SpyHandlerTrackInsight.Handler.Disposed);
    }

    [Fact]
    public async Task TrackInsightDisposesTheResponse()
    {
        var content = new TrackedContent();
        using var insight = new TrackInsight(
            Options(),
            _ => new HttpClient(new RespondWithHandler(content)) { BaseAddress = new Uri("http://localhost:5100/track") }
        );

        await insight.RunAsync(new Insight(FbUser.Builder("u").Build()));

        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task TrackingAfterDisposeIsNotReportedAsAnError()
    {
        var log = new ErrorCapture();
        var insight = new TrackInsight(Options(log));
        insight.Dispose();

        await insight.RunAsync(new Insight(FbUser.Builder("u").Build()));

        Assert.Empty(log.Errors);
    }

    [Fact]
    public void DisposingTheClientDisposesTrackInsight()
    {
        var options = new FbOptionsBuilder("secret").Polling(new Uri("http://localhost:5100")).Build();
        var client = new FbClient(options, FbUser.Builder("u").Build());

        // FbClient builds its own TrackInsight, so swap in a spy to observe it
        var spy = new SpyTrackInsight();
        var field = typeof(FbClient).GetField("_trackInsight", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((IDisposable)field.GetValue(client)!).Dispose();
        field.SetValue(client, spy);

        client.Dispose();

        Assert.True(spy.Disposed);
    }

    [Fact]
    public async Task DisposingWhileARequestIsPendingIsNotReportedAsAnError()
    {
        var log = new ErrorCapture();
        var handler = new HangingHandler();
        var insight = new TrackInsight(
            Options(log),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5100/track") }
        );

        var run = insight.RunAsync(new Insight(FbUser.Builder("u").Build()));
        await handler.Started.Task;

        insight.Dispose(); // cancels the request that is still pending
        await run;

        Assert.Empty(log.Errors);
    }

    [Fact]
    public async Task RequestFailuresBeforeDisposeAreStillReported()
    {
        var log = new ErrorCapture();
        using var insight = new TrackInsight(
            Options(log),
            _ => new HttpClient(new FailingHandler()) { BaseAddress = new Uri("http://localhost:5100/track") }
        );

        await insight.RunAsync(new Insight(FbUser.Builder("u").Build()));

        Assert.Single(log.Errors);
    }
}
