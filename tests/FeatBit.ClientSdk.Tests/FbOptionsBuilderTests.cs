using FeatBit.Sdk.Client.Options;

namespace FeatBit.ClientSdk.Tests;

public class FbOptionsBuilderTests
{
    [Theory]
    [InlineData("http://host/featbit", "http://host/featbit/")]
    [InlineData("http://host/featbit/", "http://host/featbit/")]
    [InlineData("http://host", "http://host/")]
    [InlineData("http://host/a/b", "http://host/a/b/")]
    public void BaseUrisEndWithASlash(string given, string expected)
    {
        var options = new FbOptionsBuilder("secret")
            .Polling(new Uri(given))
            .Event(new Uri(given))
            .Build();

        Assert.Equal(expected, options.PollingUri.AbsoluteUri);
        Assert.Equal(expected, options.EventUri.AbsoluteUri);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-5000)]
    public void PollingIntervalMustBePositive(int milliseconds)
    {
        var builder = new FbOptionsBuilder("secret");

        Assert.Throws<ArgumentOutOfRangeException>(
            () => builder.Polling(new Uri("http://host"), TimeSpan.FromMilliseconds(milliseconds))
        );
    }

    [Fact]
    public void PollingIntervalIsOptional()
    {
        var options = new FbOptionsBuilder("secret").Polling(new Uri("http://host")).Build();

        Assert.True(options.PollingInterval > TimeSpan.Zero);
    }

    [Fact]
    public void NullUrisAreRejected()
    {
        var builder = new FbOptionsBuilder("secret");

        Assert.Throws<ArgumentNullException>(() => builder.Polling(null!));
        Assert.Throws<ArgumentNullException>(() => builder.Event(null!));
    }
}
