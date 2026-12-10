using DiscordSupportBot.DataBase;
using DiscordSupportBot.DataBase.Table;
using DiscordSupportBot.Interaction.Translate.Service;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DiscordSupportBot.Tests;

public class SupportContextMigrationTests
{
    [Fact]
    public void Migrate_CreatesSchemaAndRecordsTranslateMigration()
    {
        ResetDatabase();

        using var db = new SupportContext();
        db.Database.Migrate();

        Assert.Empty(db.ButtonRole);
        Assert.Empty(db.TranslateChannelConfig);
        Assert.Empty(db.TranslateTerm);
        Assert.Contains(db.Database.GetAppliedMigrations(), (x) => x.EndsWith("_AddTranslate", StringComparison.Ordinal));
        Assert.Contains(db.Database.GetAppliedMigrations(), (x) => x.EndsWith("_AddTranslateThreadOptOut", StringComparison.Ordinal));
        Assert.Contains("20261112112245_AddButtonRole", db.Database.GetAppliedMigrations());
    }

    [Fact]
    public void TranslateChannelConfig_IsDisabled_RoundTrips()
    {
        ResetDatabase();

        using (var db = new SupportContext())
            db.Database.Migrate();

        using (var db = new SupportContext())
        {
            db.TranslateChannelConfig.Add(new TranslateChannelConfig
            {
                GuildId = 1,
                ChannelId = 2,
                AddedAt = DateTime.UtcNow,
                IsDisabled = true
            });
            db.SaveChanges();
        }

        using (var db = new SupportContext())
            Assert.True(db.TranslateChannelConfig.Single().IsDisabled);
    }

    [Fact]
    public void Migrate_FromButtonRoleMigration_AppliesOnlyTranslate()
    {
        ResetDatabase();

        using var db = new SupportContext();
        db.GetService<IMigrator>().Migrate("20261112112245_AddButtonRole");

        Assert.DoesNotContain(db.Database.GetAppliedMigrations(), (x) => x.EndsWith("_AddTranslate", StringComparison.Ordinal));

        db.Database.Migrate();

        Assert.Contains(db.Database.GetAppliedMigrations(), (x) => x.EndsWith("_AddTranslate", StringComparison.Ordinal));
        Assert.Empty(db.ButtonRole);
        Assert.Empty(db.TranslateChannelConfig);
        Assert.Empty(db.TranslateTerm);
    }

    [Fact]
    public async Task TranslateTermStore_LoadAddUpdateRemove_RoundTripsThroughSqlite()
    {
        ResetDatabase();

        using (var db = new SupportContext())
            db.Database.Migrate();

        var guildId = 123UL;
        var store = TranslateTermStore.LoadFromDatabase();
        Assert.Equal(TranslateTermStore.AddResult.Added, await store.AddOrUpdateTermAsync(guildId, "Cat", "貓"));
        Assert.Equal(TranslateTermStore.AddResult.Updated, await store.AddOrUpdateTermAsync(guildId, "cat", "貓咪"));

        var reloaded = TranslateTermStore.LoadFromDatabase();
        var term = Assert.Single(reloaded.GetTerms(guildId));
        Assert.Equal("Cat", term.Source);
        Assert.Equal("貓咪", term.Target);

        Assert.True(await reloaded.RemoveTermAsync(guildId, "cat"));

        var afterRemove = TranslateTermStore.LoadFromDatabase();
        Assert.Empty(afterRemove.GetTerms(guildId));
    }

    private static void ResetDatabase()
    {
        string dbPath = Program.GetDataFilePath("DataBase.db");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(dbPath + suffix);
    }
}
