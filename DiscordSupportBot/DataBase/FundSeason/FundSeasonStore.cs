using Dapper;
using Microsoft.Data.Sqlite;

namespace DiscordSupportBot.DataBase.FundSeason
{
    internal sealed record FundSeasonEntry(string SeasonKey, ulong UserId, long Score, int Rank);

    /// <summary>
    /// 基金賽季歷史。跟 ActivityStore 一樣由 Dapper 管，每個伺服器一張表，一人一列，不進 EF。
    /// </summary>
    class FundSeasonStore
    {
        public static FundSeasonStore Default { get; } = new(Program.GetDataFilePath("FundSeason.db"));

        readonly string _dbPath;
        readonly string _connectString;

        public FundSeasonStore(string dbPath)
        {
            _dbPath = dbPath;
            _connectString = "Data Source=" + dbPath;
        }

        /// <summary>
        /// 一個賽季的一種基金只寫一次。回 false 代表已經有資料，這次跳過；空集合永遠不寫也不刪。
        /// </summary>
        public bool SaveSnapshot(ulong gid, int fundType, string seasonKey, IReadOnlyList<(ulong UserId, long Score, int Rank)> rankings)
        {
            if (rankings.Count == 0)
                return false;

            using var cn = new SqliteConnection(_connectString);
            cn.Open();
            using var tx = cn.BeginTransaction();

            var table = GetTableName(gid);
            cn.Execute(CreateTableSql(table), transaction: tx);
            cn.Execute(CreateUserIndexSql(table), transaction: tx);

            var existing = cn.ExecuteScalar<long>(
                $"SELECT COUNT(*) FROM \"{table}\" WHERE \"SeasonKey\" = @seasonKey AND \"FundType\" = @fundType",
                new { seasonKey, fundType },
                tx);
            if (existing > 0)
            {
                // 之前已經寫成功，重試或誤標的封存不能蓋掉歷史
                tx.Rollback();
                return false;
            }

            cn.Execute(
                $"INSERT INTO \"{table}\" (\"SeasonKey\", \"FundType\", \"UserId\", \"Score\", \"Rank\") VALUES (@SeasonKey, @FundType, @UserId, @Score, @Rank)",
                rankings.Select(x => new { SeasonKey = seasonKey, FundType = fundType, UserId = (long)x.UserId, x.Score, x.Rank }),
                tx);
            tx.Commit();
            return true;
        }

        public List<FundSeasonEntry> GetSnapshot(ulong gid, int fundType, string seasonKey)
        {
            if (!File.Exists(_dbPath))
                return [];

            var table = GetTableName(gid);
            try
            {
                using var cn = new SqliteConnection(_connectString);
                if (!TableExists(cn, table))
                    return [];

                return cn.Query<(long UserId, long Score, long Rank)>(
                    $"SELECT \"UserId\", \"Score\", \"Rank\" FROM \"{table}\" WHERE \"SeasonKey\" = @seasonKey AND \"FundType\" = @fundType ORDER BY \"Rank\"",
                    new { seasonKey, fundType })
                    .Select(x => new FundSeasonEntry(seasonKey, (ulong)x.UserId, x.Score, (int)x.Rank))
                    .ToList();
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"讀取 {Path.GetFileName(_dbPath)} 的 {seasonKey}/{fundType} 排行榜失敗");
                return [];
            }
        }

        public List<FundSeasonEntry> GetUserHistory(ulong gid, ulong userId, int fundType, int limit)
        {
            if (!File.Exists(_dbPath))
                return [];

            var table = GetTableName(gid);
            try
            {
                using var cn = new SqliteConnection(_connectString);
                if (!TableExists(cn, table))
                    return [];

                return cn.Query<(string SeasonKey, long Score, long Rank)>(
                    $"SELECT \"SeasonKey\", \"Score\", \"Rank\" FROM \"{table}\" WHERE \"UserId\" = @userId AND \"FundType\" = @fundType ORDER BY \"SeasonKey\" DESC LIMIT @limit",
                    new { userId = (long)userId, fundType, limit })
                    .Select(x => new FundSeasonEntry(x.SeasonKey, userId, x.Score, (int)x.Rank))
                    .ToList();
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"讀取 {Path.GetFileName(_dbPath)} 的 {userId}/{fundType} 歷屆成績失敗");
                return [];
            }
        }

        public List<string> GetSeasonKeys(ulong gid, int limit = 25)
        {
            if (!File.Exists(_dbPath))
                return [];

            var table = GetTableName(gid);
            try
            {
                using var cn = new SqliteConnection(_connectString);
                if (!TableExists(cn, table))
                    return [];

                return cn.Query<string>(
                    $"SELECT DISTINCT \"SeasonKey\" FROM \"{table}\" ORDER BY \"SeasonKey\" DESC LIMIT @limit",
                    new { limit })
                    .ToList();
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"讀取 {Path.GetFileName(_dbPath)} 的賽季清單失敗");
                return [];
            }
        }

        static string GetTableName(ulong gid) => gid.ToString();

        static string CreateTableSql(string table) => $"""
            CREATE TABLE IF NOT EXISTS "{table}" (
              "SeasonKey" TEXT,
              "FundType"  INT,
              "UserId"    BIGINT,
              "Score"     BIGINT,
              "Rank"      INT,
              PRIMARY KEY("SeasonKey", "FundType", "UserId")
            )
            """;

        static string CreateUserIndexSql(string table)
            => $"CREATE INDEX IF NOT EXISTS \"IX_{table}_User\" ON \"{table}\"(\"UserId\", \"FundType\", \"SeasonKey\")";

        static bool TableExists(SqliteConnection cn, string table)
            => cn.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name",
                new { name = table }) > 0;
    }
}
