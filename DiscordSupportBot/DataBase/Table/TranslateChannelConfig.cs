namespace DiscordSupportBot.DataBase.Table
{
    public class TranslateChannelConfig : DbEntity
    {
        public ulong GuildId { get; set; }
        public ulong ChannelId { get; set; }
    }
}
