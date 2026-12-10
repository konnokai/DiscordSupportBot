using Microsoft.EntityFrameworkCore;

namespace DiscordSupportBot.DataBase
{
    class SupportContext : DbContext
    {
        public DbSet<GuildConfig> GuildConfig { get; set; }
        public DbSet<LinkFixConfig> LinkFixConfig { get; set; } 
        public DbSet<NCChannelCOD> NCChannelCOD { get; set; }
        public DbSet<Lottery> Lottery { get; set; }
        public DbSet<FoodWheelEntry> FoodWheelEntry { get; set; }
        public DbSet<AutoCreatePrivateThreadConfig> AutoCreatePrivateThreadConfig { get; set; }
        public DbSet<AutoCreatePrivateThreadBinding> AutoCreatePrivateThreadBinding { get; set; }
        public DbSet<ButtonRole> ButtonRole { get; set; }
        public DbSet<TranslateChannelConfig> TranslateChannelConfig { get; set; }
        public DbSet<TranslateTerm> TranslateTerm { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder options)
            => options.UseSqlite($"Data Source={Program.GetDataFilePath("DataBase.db")}");

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var config = modelBuilder.Entity<AutoCreatePrivateThreadConfig>();
            config.Property(x => x.MentionUserIds).IsRequired();
            config.Property(x => x.MentionRoleIds).IsRequired();
            config.HasIndex(x => x.MessageId)
                .IsUnique();

            modelBuilder.Entity<AutoCreatePrivateThreadBinding>()
                .HasIndex(x => new { x.ChannelId, x.UserId })
                .IsUnique();

            modelBuilder.Entity<ButtonRole>()
                .HasIndex(x => new { x.MessageId, x.EmojiName })
                .IsUnique();

            modelBuilder.Entity<TranslateChannelConfig>()
                .HasIndex(x => x.ChannelId)
                .IsUnique();

            var translateTerm = modelBuilder.Entity<TranslateTerm>();
            translateTerm.Property(x => x.Source).IsRequired().HasMaxLength(50);
            translateTerm.Property(x => x.Target).IsRequired().HasMaxLength(50);
            translateTerm.HasIndex(x => new { x.GuildId, x.Source })
                .IsUnique();
        }

        public static SupportContext GetDbContext()
        {
            var context = new SupportContext();
            context.Database.SetCommandTimeout(60);
            var conn = context.Database.GetDbConnection();
            conn.Open();
            using (var com = conn.CreateCommand())
            {
                com.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=OFF";
                com.ExecuteNonQuery();
            }
            return context;
        }
    }
}
