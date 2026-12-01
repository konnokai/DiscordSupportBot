using DiscordSupportBot.DataBase.FundSeason;
using DiscordSupportBot.Interaction.Fund.Service;
using Microsoft.Data.Sqlite;
using StackExchange.Redis;

namespace DiscordSupportBot.Tests;

/// <summary>
/// 本機 Redis 整合測試（DB 2）。預設不執行，避免 CI 或別台機器沒有 Redis。
/// 執行方式：<c>$env:RUN_FUND_RESET_IT="1"; dotnet test --filter "FullyQualifiedName~FundResetRedisIntegrationTests"</c>
/// 執行前會檢查 DB 2 沒有任何 SupportBot:Fund:* key，有就停手，不會動到現有資料。
/// </summary>
public class FundResetRedisIntegrationTests
{
    const string RedisOption = "127.0.0.1:6379,syncTimeout=3000";
    const ulong GuildId = 987654321012345678;
    const string NotifyChannelsKey = "SupportBot:Fund:NotifyChannels";
    const string MessageStateKey = "SupportBot:Fund:MessageState:123456789";
    const string LastResetSeasonKey = "SupportBot:Fund:LastResetSeason";

    static int Lying => (int)FundService.FundType.Lying;
    static int Dizzy => (int)FundService.FundType.Dizzy;

    [Fact]
    public async Task Reset_ArchivesLeaderboardsAndClearsLiveKeys()
    {
        if (Environment.GetEnvironmentVariable("RUN_FUND_RESET_IT") != "1")
            return;

        var dbPath = Program.GetDataFilePath("FundSeason.db");
        DeleteDatabaseFiles(dbPath);

        ConnectionMultiplexer? multiplexer = null;
        IDatabase? db = null;
        IServer? server = null;
        try
        {
            multiplexer = await ConnectionMultiplexer.ConnectAsync(RedisOption);
            db = multiplexer.GetDatabase(2);
            server = multiplexer.GetServer(multiplexer.GetEndPoints()[0]);

            // 保護：DB 2 不能有現成的基金資料，否則直接失敗，不刪任何 key
            Assert.Empty(server.Keys(database: 2, pattern: "SupportBot:Fund:*").ToArray());

            var lyingKey = FundService.GetFundLeaderboardRedisKey(FundService.FundType.Lying, GuildId);
            var dizzyKey = FundService.GetFundLeaderboardRedisKey(FundService.FundType.Dizzy, GuildId);
            var lyingArchive = FundService.GetArchiveKey("2026-11", FundService.FundType.Lying, GuildId);
            var dizzyArchive = FundService.GetArchiveKey("2026-11", FundService.FundType.Dizzy, GuildId);

            await db.SortedSetAddAsync(lyingKey, "111", 500);
            await db.SortedSetAddAsync(lyingKey, "222", 1500);
            await db.SortedSetAddAsync(dizzyKey, "111", 42);
            await db.SetAddAsync(NotifyChannelsKey, "333");
            await db.StringSetAsync(MessageStateKey, "{}");

            RedisConnection.RedisDb = db;
            RedisConnection.RedisServer = server;

            var (deleted, channels) = await FundService.ResetAllLeaderboardsAsync(new DateTime(2026, 12, 1));

            Assert.Equal(2, deleted);
            Assert.Equal(new ulong[] { 333 }, channels);

            Assert.False(await db.KeyExistsAsync(lyingKey));
            Assert.False(await db.KeyExistsAsync(dizzyKey));
            Assert.False(await db.KeyExistsAsync(lyingArchive));
            Assert.False(await db.KeyExistsAsync(dizzyArchive));
            Assert.False(await db.KeyExistsAsync(NotifyChannelsKey));
            Assert.False(await db.KeyExistsAsync(MessageStateKey));
            Assert.Equal("2026-11", (await db.StringGetAsync(LastResetSeasonKey)).ToString());

            var lyingSnapshot = FundSeasonStore.Default.GetSnapshot(GuildId, Lying, "2026-11");
            Assert.Equal(2, lyingSnapshot.Count);
            Assert.Equal(1500L, lyingSnapshot[0].Score);
            Assert.Equal(1, lyingSnapshot[0].Rank);
            Assert.Equal(222UL, lyingSnapshot[0].UserId);
            Assert.Equal(111UL, lyingSnapshot[1].UserId);
            Assert.Equal(2, lyingSnapshot[1].Rank);

            var history = Assert.Single(FundSeasonStore.Default.GetUserHistory(GuildId, 111, Lying, 24));
            Assert.Equal("2026-11", history.SeasonKey);
            Assert.Equal(500L, history.Score);
            Assert.Equal(2, history.Rank);

            Assert.Single(FundSeasonStore.Default.GetSnapshot(GuildId, Dizzy, "2026-11"));

            // 重跑不能覆蓋已寫好的賽季；內容不一樣的封存要保留，不能刪
            await db.SortedSetAddAsync(lyingKey, "222", 9999);
            var (deletedAgain, _) = await FundService.ResetAllLeaderboardsAsync(new DateTime(2026, 12, 1));
            Assert.Equal(0, deletedAgain);
            Assert.True(await db.KeyExistsAsync(lyingArchive));
            Assert.Equal(1500L, Assert.Single(FundSeasonStore.Default.GetSnapshot(GuildId, Lying, "2026-11"), x => x.Rank == 1).Score);
        }
        finally
        {
            if (db != null)
            {
                await db.KeyDeleteAsync([
                    FundService.GetFundLeaderboardRedisKey(FundService.FundType.Lying, GuildId),
                    FundService.GetFundLeaderboardRedisKey(FundService.FundType.Dizzy, GuildId),
                    FundService.GetArchiveKey("2026-11", FundService.FundType.Lying, GuildId),
                    FundService.GetArchiveKey("2026-11", FundService.FundType.Dizzy, GuildId),
                    NotifyChannelsKey,
                    MessageStateKey,
                    LastResetSeasonKey]);
            }

            multiplexer?.Dispose();
            DeleteDatabaseFiles(dbPath);
        }
    }

    static void DeleteDatabaseFiles(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(dbPath + suffix);
    }
}
