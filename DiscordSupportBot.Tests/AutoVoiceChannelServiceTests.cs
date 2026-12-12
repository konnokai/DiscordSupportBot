using DiscordSupportBot.Interaction.AutoVoiceChannel.Services;

namespace DiscordSupportBot.Tests;

public class AutoVoiceChannelServiceTests
{
    [Fact]
    public void DecideCleanup_ReturnsExpected()
    {
        // 未追蹤的同名空房、自動語音大廳、未連線、仍有人：都不刪
        Assert.Equal(AutoVoiceChannelService.VoiceChannelCleanupAction.Keep,
            AutoVoiceChannelService.DecideCleanup(false, false, true, true, true));
        Assert.Equal(AutoVoiceChannelService.VoiceChannelCleanupAction.Keep,
            AutoVoiceChannelService.DecideCleanup(true, true, true, true, true));
        Assert.Equal(AutoVoiceChannelService.VoiceChannelCleanupAction.Keep,
            AutoVoiceChannelService.DecideCleanup(true, false, false, true, true));
        Assert.Equal(AutoVoiceChannelService.VoiceChannelCleanupAction.Keep,
            AutoVoiceChannelService.DecideCleanup(true, false, true, true, false));
        // Socket cache 查不到：不能直接刪，先用 REST 確認是否存在
        Assert.Equal(AutoVoiceChannelService.VoiceChannelCleanupAction.VerifyViaRest,
            AutoVoiceChannelService.DecideCleanup(true, false, true, false, false));
        // 已追蹤且確實無人：刪
        Assert.Equal(AutoVoiceChannelService.VoiceChannelCleanupAction.Delete,
            AutoVoiceChannelService.DecideCleanup(true, false, true, true, true));
    }

    [Fact]
    public void MergeTrackedIds_KeepsMemoryIdsMissingFromRedis()
    {
        var tracked = new HashSet<ulong> { 1, 2 };

        AutoVoiceChannelService.MergeTrackedIds(tracked, Array.Empty<ulong>());

        Assert.True(tracked.SetEquals(new ulong[] { 1, 2 }));
    }

    [Fact]
    public void MergeTrackedIds_AddsRedisIdsToMemory()
    {
        var tracked = new HashSet<ulong> { 1, 2 };

        AutoVoiceChannelService.MergeTrackedIds(tracked, new ulong[] { 2, 3 });

        Assert.True(tracked.SetEquals(new ulong[] { 1, 2, 3 }));
    }

    [Theory]
    [InlineData((ulong)5, (ulong)5, true)]
    [InlineData((ulong)5, (ulong)6, false)]
    [InlineData((ulong)5, null, false)]
    [InlineData(null, null, false)]
    public void ShouldSkipImmediateDelete_OnlyForMoveTarget(ulong? previousId, ulong? moveTargetId, bool expected)
    {
        Assert.Equal(expected, AutoVoiceChannelService.ShouldSkipImmediateDelete(previousId, moveTargetId));
    }

    [Theory]
    [InlineData(false, (ulong)5, (ulong)5, (ulong)5, true)]
    [InlineData(true, (ulong)5, (ulong)5, (ulong)5, false)]
    [InlineData(false, (ulong)0, (ulong)5, (ulong)5, false)]
    [InlineData(false, (ulong)5, (ulong)5, null, false)]
    [InlineData(false, (ulong)5, (ulong)6, (ulong)5, false)]
    [InlineData(false, (ulong)5, null, null, false)]
    public void ShouldAutoCreate_OnlyWhenLatestStateIsEnabledLobby(
        bool isBot, ulong lobbyChannelId, ulong? afterChannelId, ulong? latestChannelId, bool expected)
    {
        Assert.Equal(expected, AutoVoiceChannelService.ShouldAutoCreate(
            isBot, lobbyChannelId, afterChannelId, latestChannelId));
    }

    [Fact]
    public void IsRecentMoveProtected_WithinWindowOnlyForMoveTarget()
    {
        var movedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.True(AutoVoiceChannelService.IsRecentMoveProtected(7, 7, movedAt, movedAt.AddSeconds(1)));
        Assert.False(AutoVoiceChannelService.IsRecentMoveProtected(7, 7, movedAt, movedAt.AddSeconds(2)));
        Assert.False(AutoVoiceChannelService.IsRecentMoveProtected(7, 7, movedAt, movedAt.AddSeconds(3)));
        Assert.False(AutoVoiceChannelService.IsRecentMoveProtected(8, 7, movedAt, movedAt.AddSeconds(1)));
        Assert.False(AutoVoiceChannelService.IsRecentMoveProtected(7, null, movedAt, movedAt.AddSeconds(1)));
    }

    [Fact]
    public void FindMissingTrackedIds_OnlyIdsMissingFromRedis()
    {
        var tracked = new HashSet<ulong> { 1, 2, 3 };

        Assert.True(AutoVoiceChannelService.FindMissingTrackedIds(tracked, new HashSet<ulong> { 2 })
            .ToHashSet().SetEquals(new ulong[] { 1, 3 }));
        Assert.Empty(AutoVoiceChannelService.FindMissingTrackedIds(tracked, new HashSet<ulong> { 1, 2, 3, 4 }));
    }
}
