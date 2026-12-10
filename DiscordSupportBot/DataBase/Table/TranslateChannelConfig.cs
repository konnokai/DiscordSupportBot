namespace DiscordSupportBot.DataBase.Table
{
    public class TranslateChannelConfig : DbEntity
    {
        public ulong GuildId { get; set; }
        public ulong ChannelId { get; set; }
        // 只有討論串會用到：父頻道開著時仍要記住這個討論串被個別關閉
        public bool IsDisabled { get; set; }
    }
}
