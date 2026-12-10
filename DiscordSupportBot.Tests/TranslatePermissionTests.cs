using Discord;
using DiscordSupportBot.Interaction.Translate.Service;
using System.Collections.Concurrent;

namespace DiscordSupportBot.Tests;

public class TranslatePermissionTests
{
    [Theory]
    [InlineData(false, false, false, false, false, false, false, BotPermissionState.Unknown, "")]
    [InlineData(false, false, false, true, true, true, true, BotPermissionState.Unknown, "")]
    [InlineData(true, true, false, true, true, true, true, BotPermissionState.Unknown, "")]
    [InlineData(true, false, false, true, true, true, false, BotPermissionState.Ok, "")]
    [InlineData(true, false, false, false, true, true, false, BotPermissionState.Missing, "查看頻道")]
    [InlineData(true, false, false, true, false, true, false, BotPermissionState.Missing, "讀取歷史訊息")]
    [InlineData(true, false, false, true, true, false, false, BotPermissionState.Missing, "發送訊息")]
    [InlineData(true, false, true, true, true, false, true, BotPermissionState.Ok, "")]
    [InlineData(true, false, true, true, true, true, false, BotPermissionState.Missing, "在討論串發送訊息")]
    [InlineData(true, false, false, false, false, false, false, BotPermissionState.Missing, "查看頻道、讀取歷史訊息、發送訊息")]
    public void EvaluateBotPermissions_ReturnsExpectedState(
        bool cacheAvailable,
        bool isTimedOut,
        bool isThread,
        bool viewChannel,
        bool readMessageHistory,
        bool sendMessages,
        bool sendMessagesInThreads,
        BotPermissionState expectedState,
        string expectedMissing)
    {
        var (state, missing) = TranslateService.EvaluateBotPermissions(
            cacheAvailable, isTimedOut, isThread, viewChannel, readMessageHistory, sendMessages, sendMessagesInThreads);

        Assert.Equal(expectedState, state);
        Assert.Equal(expectedMissing, string.Join("、", missing));
    }

    [Theory]
    [InlineData(DiscordErrorCode.InsufficientPermissions, false, true)]
    [InlineData(DiscordErrorCode.InsufficientPermissions, true, false)]
    [InlineData(DiscordErrorCode.MissingPermissions, false, true)]
    [InlineData(DiscordErrorCode.MissingPermissions, true, false)]
    [InlineData(DiscordErrorCode.UnknownChannel, false, false)]
    [InlineData(null, false, false)]
    public void ShouldRemoveOnHttpError_OnlyPermissionCodesWithoutTimeout(DiscordErrorCode? code, bool timedOut, bool expected)
    {
        Assert.Equal(expected, TranslateService.ShouldRemoveOnHttpError(code, timedOut));
    }

    [Fact]
    public void TryRemoveChannel_StaleState_DoesNotRemoveReopenedChannel()
    {
        var channels = new ConcurrentDictionary<ulong, TranslateService.ChannelState>();
        var current = new TranslateService.ChannelState(1, DateTimeOffset.UtcNow);
        var stale = new TranslateService.ChannelState(1, current.EnabledAt.AddMinutes(-1));
        channels[10] = current;

        Assert.False(TranslateService.TryRemoveChannel(channels, 10, stale));
        Assert.Same(current, channels[10]);

        Assert.True(TranslateService.TryRemoveChannel(channels, 10, current));
        Assert.Empty(channels);
    }

    [Fact]
    public void TryResolveChannelState_ThreadWithoutOwnConfig_InheritsParent()
    {
        var parent = new TranslateService.ChannelState(1, DateTimeOffset.UtcNow);
        var channels = new ConcurrentDictionary<ulong, TranslateService.ChannelState>
        {
            [10] = parent
        };

        Assert.True(TranslateService.TryResolveChannelState(channels, 20, 10, out var resolved));
        Assert.Same(parent, resolved);
    }

    [Fact]
    public void TryResolveChannelState_DisabledParentConfig_IsNotInherited()
    {
        var channels = new ConcurrentDictionary<ulong, TranslateService.ChannelState>
        {
            [10] = new(1, DateTimeOffset.UtcNow, true)
        };

        Assert.False(TranslateService.TryResolveChannelState(channels, 20, 10, out _));
    }

    [Fact]
    public void TryResolveChannelState_NoDirectOrParentConfig_ReturnsFalse()
    {
        var channels = new ConcurrentDictionary<ulong, TranslateService.ChannelState>
        {
            [10] = new(1, DateTimeOffset.UtcNow)
        };

        Assert.False(TranslateService.TryResolveChannelState(channels, 20, 11, out _));
        Assert.False(TranslateService.TryResolveChannelState(channels, 20, null, out _));
    }

    [Fact]
    public void TryResolveChannelState_OwnConfigWinsOverParent()
    {
        var own = new TranslateService.ChannelState(1, DateTimeOffset.UtcNow);
        var parent = new TranslateService.ChannelState(1, DateTimeOffset.UtcNow.AddMinutes(1));
        var channels = new ConcurrentDictionary<ulong, TranslateService.ChannelState>
        {
            [10] = parent,
            [20] = own
        };

        Assert.True(TranslateService.TryResolveChannelState(channels, 20, 10, out var resolved));
        Assert.Same(own, resolved);
    }

    [Fact]
    public void TryResolveChannelState_ThreadOptOut_WinsOverEnabledParent()
    {
        var channels = new ConcurrentDictionary<ulong, TranslateService.ChannelState>
        {
            [10] = new(1, DateTimeOffset.UtcNow),
            [20] = new(1, DateTimeOffset.UtcNow, true)
        };

        Assert.False(TranslateService.TryResolveChannelState(channels, 20, 10, out _));
    }

    [Theory]
    [InlineData(true, true, ToggleAction.WriteDisabledConfig)]
    [InlineData(true, false, ToggleAction.RemoveConfig)]
    [InlineData(false, true, ToggleAction.RemoveConfig)]
    [InlineData(false, false, ToggleAction.WriteEnabledConfig)]
    public void DecideToggleAction_ReturnsExpected(bool isEnabled, bool parentEnabled, ToggleAction expected)
    {
        Assert.Equal(expected, TranslateService.DecideToggleAction(isEnabled, parentEnabled));
    }

    [Fact]
    public void HasOwnChannelConfig_ThreadInheritingParent_ReturnsFalse()
    {
        var channels = new ConcurrentDictionary<ulong, TranslateService.ChannelState>
        {
            [10] = new(1, DateTimeOffset.UtcNow)
        };

        Assert.True(TranslateService.HasOwnChannelConfig(channels, 10));
        Assert.False(TranslateService.HasOwnChannelConfig(channels, 20));
    }

    [Fact]
    public void TryRemoveChannel_InheritedThreadState_LeavesParent()
    {
        var parentState = new TranslateService.ChannelState(1, DateTimeOffset.UtcNow);
        var channels = new ConcurrentDictionary<ulong, TranslateService.ChannelState>
        {
            [10] = parentState
        };

        Assert.False(TranslateService.TryRemoveChannel(channels, 20, parentState));
        Assert.Same(parentState, channels[10]);
    }

    [Fact]
    public void TryRemoveChannel_NullExpected_RemovesWhateverIsThere()
    {
        var channels = new ConcurrentDictionary<ulong, TranslateService.ChannelState>
        {
            [10] = new(1, DateTimeOffset.UtcNow)
        };

        Assert.True(TranslateService.TryRemoveChannel(channels, 10, null));
        Assert.Empty(channels);
        Assert.False(TranslateService.TryRemoveChannel(channels, 10, null));
    }
}
