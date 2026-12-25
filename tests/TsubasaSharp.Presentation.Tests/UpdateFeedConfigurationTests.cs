using TsubasaSharp.Presentation;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class UpdateFeedConfigurationTests
{
    private const string DefaultFeedUrl = "https://releases.example.test/latest/update-feed.json";

    [Fact]
    public void DefaultStable_WithoutEnvironmentOverrides_UsesOfficialFeed()
    {
        UpdateFeedConfiguration configuration = UpdateFeedConfiguration.Resolve(null, null, DefaultFeedUrl);

        Assert.True(configuration.IsValid);
        Assert.Equal(UpdateFeedConfiguration.DefaultChannel, configuration.Channel);
        Assert.Equal(DefaultFeedUrl, configuration.FeedUrl);
        Assert.Equal(UpdateServiceError.None, configuration.Error);
    }

    [Fact]
    public void ExplicitFeedAndBetaChannel_AreAllowed()
    {
        UpdateFeedConfiguration configuration = UpdateFeedConfiguration.Resolve(
            " https://updates.example.test/beta/update-feed.json ",
            " beta ",
            DefaultFeedUrl);

        Assert.True(configuration.IsValid);
        Assert.Equal("beta", configuration.Channel);
        Assert.Equal("https://updates.example.test/beta/update-feed.json", configuration.FeedUrl);
        Assert.Equal(UpdateServiceError.None, configuration.Error);
    }

    [Fact]
    public void ExplicitFeedWithoutChannel_DefaultsToStable()
    {
        UpdateFeedConfiguration configuration = UpdateFeedConfiguration.Resolve(
            "https://updates.example.test/custom.json",
            "  ",
            DefaultFeedUrl);

        Assert.True(configuration.IsValid);
        Assert.Equal(UpdateFeedConfiguration.DefaultChannel, configuration.Channel);
        Assert.Equal("https://updates.example.test/custom.json", configuration.FeedUrl);
    }

    [Theory]
    [InlineData("beta")]
    [InlineData("nightly")]
    public void NonDefaultChannel_WithoutExplicitFeed_IsRejectedWithNoUsableFeedUrl(string channel)
    {
        UpdateFeedConfiguration configuration = UpdateFeedConfiguration.Resolve(null, channel, DefaultFeedUrl);

        Assert.False(configuration.IsValid);
        Assert.Equal(UpdateServiceError.ChannelRequiresFeed, configuration.Error);
        Assert.Equal(channel, configuration.Channel);
        Assert.Equal(string.Empty, configuration.FeedUrl);
    }

    [Theory]
    [InlineData("beta", "")]
    [InlineData("beta", "   ")]
    [InlineData("nightly", "\t")]
    public void NonDefaultChannel_WithBlankFeed_IsStillRejected(string channel, string feed)
    {
        UpdateFeedConfiguration configuration = UpdateFeedConfiguration.Resolve(feed, channel, DefaultFeedUrl);

        Assert.False(configuration.IsValid);
        Assert.Equal(UpdateServiceError.ChannelRequiresFeed, configuration.Error);
        Assert.Equal(string.Empty, configuration.FeedUrl);
    }
}
