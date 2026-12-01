using DiscordSupportBot.DataBase.FundSeason;
using DiscordSupportBot.Interaction.Fund.Service;
using Microsoft.Data.Sqlite;

namespace DiscordSupportBot.Tests;

public class FundSeasonStoreTests : IDisposable
{
    readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"FundSeasonTests-{Guid.NewGuid():N}.db");
    readonly FundSeasonStore _store;

    public FundSeasonStoreTests()
    {
        _store = new FundSeasonStore(_dbPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(_dbPath + suffix);
    }

    static int Lying => (int)FundService.FundType.Lying;
    static int Dizzy => (int)FundService.FundType.Dizzy;

    [Fact]
    public void SaveSnapshot_Twice_KeepsFirstWrite()
    {
        Assert.True(_store.SaveSnapshot(1, Lying, "2026-11", [(1UL, 100L, 1), (2UL, 50L, 2)]));

        Assert.False(_store.SaveSnapshot(1, Lying, "2026-11", [(1UL, 999L, 1)]));

        var entries = _store.GetSnapshot(1, Lying, "2026-11");
        Assert.Equal(2, entries.Count);
        Assert.Equal(100, entries[0].Score);
        Assert.Equal(50, entries[1].Score);
    }

    [Fact]
    public void SaveSnapshot_Empty_DoesNotDeleteExistingRows()
    {
        Assert.True(_store.SaveSnapshot(1, Lying, "2026-11", [(1UL, 100L, 1)]));

        Assert.False(_store.SaveSnapshot(1, Lying, "2026-11", []));

        Assert.Single(_store.GetSnapshot(1, Lying, "2026-11"));
    }

    [Fact]
    public void SaveSnapshot_WhenInsertFails_RollsBackAndAllowsRetry()
    {
        // 同一個使用者出現兩次會撞主鍵，整批要回滾
        Assert.ThrowsAny<SqliteException>(() =>
            _store.SaveSnapshot(1, Lying, "2026-11", [(1UL, 100L, 1), (1UL, 200L, 2)]));

        Assert.Empty(_store.GetSnapshot(1, Lying, "2026-11"));

        Assert.True(_store.SaveSnapshot(1, Lying, "2026-11", [(1UL, 100L, 1)]));
        Assert.Single(_store.GetSnapshot(1, Lying, "2026-11"));
    }

    [Fact]
    public void GetSnapshot_OrdersByRank()
    {
        _store.SaveSnapshot(1, Lying, "2026-11", [(3UL, 10L, 2), (1UL, 999L, 1), (2UL, 500L, 3)]);

        var entries = _store.GetSnapshot(1, Lying, "2026-11");

        Assert.Equal(new ulong[] { 1, 3, 2 }, entries.Select(x => x.UserId));
        Assert.Equal(new[] { 1, 2, 3 }, entries.Select(x => x.Rank));
    }

    [Fact]
    public void GetUserHistory_ReturnsNewestFirstAndRespectsLimit()
    {
        _store.SaveSnapshot(1, Lying, "2026-09", [(7UL, 100L, 1)]);
        _store.SaveSnapshot(1, Lying, "2026-10", [(7UL, 200L, 2)]);
        _store.SaveSnapshot(1, Lying, "2026-11", [(7UL, 300L, 3)]);

        var history = _store.GetUserHistory(1, 7, Lying, 2);

        Assert.Equal(new[] { "2026-11", "2026-10" }, history.Select(x => x.SeasonKey));
        Assert.Equal(300, history[0].Score);
        Assert.Equal(3, history[0].Rank);
    }

    [Fact]
    public void GetUserHistory_IgnoresOtherUsersFundTypesAndGuilds()
    {
        _store.SaveSnapshot(1, Lying, "2026-11", [(7UL, 300L, 1), (8UL, 200L, 2)]);
        _store.SaveSnapshot(1, Dizzy, "2026-11", [(7UL, 999L, 1)]);
        _store.SaveSnapshot(2, Lying, "2026-11", [(7UL, 777L, 1)]);

        var history = Assert.Single(_store.GetUserHistory(1, 7, Lying, 25));

        Assert.Equal(300, history.Score);
    }

    [Fact]
    public void GetSeasonKeys_ReturnsDistinctSeasonsDescending()
    {
        _store.SaveSnapshot(1, Lying, "2026-10", [(1UL, 10L, 1)]);
        _store.SaveSnapshot(1, Lying, "2026-11", [(1UL, 10L, 1)]);
        _store.SaveSnapshot(1, Dizzy, "2026-11", [(1UL, 10L, 1)]);

        Assert.Equal(new[] { "2026-11", "2026-10" }, _store.GetSeasonKeys(1));
        Assert.Equal(new[] { "2026-11" }, _store.GetSeasonKeys(1, 1));
    }

    [Fact]
    public void Reads_WithoutDatabaseFile_ReturnEmptyAndDoNotCreateIt()
    {
        Assert.Empty(_store.GetSnapshot(1, Lying, "2026-11"));
        Assert.Empty(_store.GetUserHistory(1, 7, Lying, 25));
        Assert.Empty(_store.GetSeasonKeys(1));
        Assert.False(File.Exists(_dbPath));
    }
}

public class FundSeasonKeyTests
{
    [Theory]
    [InlineData(2026, 12, 1, "2026-11")]
    [InlineData(2027, 1, 1, "2026-12")]
    public void GetSeasonKey_UsesPreviousMonth(int year, int month, int day, string expected)
    {
        Assert.Equal(expected, FundService.GetSeasonKey(new DateTime(year, month, day)));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("2026-11", false)]
    [InlineData("2026-10", true)]
    public void ShouldCatchUp_ComparesWithPreviousMonth(string? lastResetSeason, bool expected)
    {
        Assert.Equal(expected, FundService.ShouldCatchUp(lastResetSeason!, new DateTime(2026, 12, 15)));
    }

    [Fact]
    public void GetSeasonKey_CrossesYear()
    {
        Assert.Equal("2026-12", FundService.GetSeasonKey(new DateTime(2027, 1, 1)));
    }

    [Fact]
    public void GetScheduledDueAt_ToleratesEarlyFire()
    {
        Assert.Equal(new DateTime(2026, 12, 1), FundService.GetScheduledDueAt(new DateTime(2026, 12, 1, 0, 0, 0)));
        Assert.Equal(new DateTime(2026, 12, 1), FundService.GetScheduledDueAt(new DateTime(2026, 11, 30, 23, 59, 59, 900)));
        Assert.Equal(new DateTime(2026, 12, 1), FundService.GetScheduledDueAt(new DateTime(2026, 12, 20)));
    }

    [Fact]
    public void RankingsMatch_ComparesUserScoreAndRank()
    {
        List<FundSeasonEntry> stored =
        [
            new("2026-11", 1, 100, 1),
            new("2026-11", 2, 50, 2)
        ];

        Assert.True(FundService.RankingsMatch(stored, [(1UL, 100L, 1), (2UL, 50L, 2)]));
        Assert.False(FundService.RankingsMatch(stored, [(1UL, 100L, 1), (2UL, 51L, 2)]));
        Assert.False(FundService.RankingsMatch(stored, [(1UL, 100L, 1)]));
        Assert.False(FundService.RankingsMatch(stored, []));
    }

    [Fact]
    public void ShouldCatchUp_NewerSeason_DoesNotCatchUp()
    {
        Assert.False(FundService.ShouldCatchUp("2026-12", new DateTime(2026, 12, 15)));
    }

    [Fact]
    public void ShouldCatchUp_CrossesYear()
    {
        Assert.False(FundService.ShouldCatchUp("2026-12", new DateTime(2027, 1, 1)));
        Assert.True(FundService.ShouldCatchUp("2026-11", new DateTime(2027, 1, 1)));
    }

    [Theory]
    [InlineData("2026-11", true)]
    [InlineData("2026-01", true)]
    [InlineData("2026-13", false)]
    [InlineData("2026-1", false)]
    [InlineData("abcd-ef", false)]
    public void IsValidSeasonKey_OnlyAcceptsYearMonth(string value, bool expected)
    {
        Assert.Equal(expected, FundService.IsValidSeasonKey(value));
    }

    [Fact]
    public void TryParseLeaderboardKey_ParsesEnumNameAndGuild()
    {
        Assert.True(FundService.TryParseLeaderboardKey(
            "SupportBot:Fund:Leaderboard:Lying:463657254105645056",
            out var fundType,
            out var guildId));

        Assert.Equal(FundService.FundType.Lying, fundType);
        Assert.Equal(463657254105645056UL, guildId);
    }

    [Theory]
    [InlineData("SupportBot:Fund:Leaderboard:5:1")]
    [InlineData("SupportBot:Fund:Leaderboard:Lying,Dizzy:1")]
    [InlineData("SupportBot:Fund:Leaderboard:Lying:notanumber")]
    [InlineData("SupportBot:Fund:Leaderboard:Lying")]
    [InlineData("SupportBot:Fund:Archive:2026-11:Lying:1")]
    public void TryParseLeaderboardKey_RejectsInvalidKeys(string key)
    {
        Assert.False(FundService.TryParseLeaderboardKey(key, out _, out _));
    }

    [Fact]
    public void TryParseArchiveKey_ParsesSeason()
    {
        Assert.True(FundService.TryParseArchiveKey(
            "SupportBot:Fund:Archive:2026-11:Dizzy:42",
            out var seasonKey,
            out var fundType,
            out var guildId));

        Assert.Equal("2026-11", seasonKey);
        Assert.Equal(FundService.FundType.Dizzy, fundType);
        Assert.Equal(42UL, guildId);
    }

    [Theory]
    [InlineData("SupportBot:Fund:Archive:2026-13:Lying:1")]
    [InlineData("SupportBot:Fund:Archive:2026-11:Lying")]
    [InlineData("SupportBot:Fund:Leaderboard:Lying:1")]
    public void TryParseArchiveKey_RejectsInvalidKeys(string key)
    {
        Assert.False(FundService.TryParseArchiveKey(key, out _, out _, out _));
    }
}
