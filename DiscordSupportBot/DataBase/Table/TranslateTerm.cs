namespace DiscordSupportBot.DataBase.Table
{
    public class TranslateTerm : DbEntity
    {
        public ulong GuildId { get; set; }
        public string Source { get; set; }
        public string Target { get; set; }
    }
}
