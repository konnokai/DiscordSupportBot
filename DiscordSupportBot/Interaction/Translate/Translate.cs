using Discord.Interactions;
using DiscordSupportBot.Interaction.Translate.Service;

namespace DiscordSupportBot.Interaction.Translate
{
    [Group("translate", "頻道自動翻譯")]
    [RequireContext(ContextType.Guild)]
    [DefaultMemberPermissions(GuildPermission.ManageMessages)]
    [RequireUserPermission(GuildPermission.ManageMessages)]
    public class Translate : TopLevelModule<TranslateService>
    {
        [SlashCommand("toggle", "開關這個頻道的自動翻譯")]
        public async Task ToggleAsync()
        {
            if (!_service.IsEnabled)
            {
                await Context.Interaction.SendErrorAsync("未設定 CommandCodeApiKey");
                return;
            }

            if (Context.Channel is not SocketGuildChannel channel)
            {
                await Context.Interaction.SendErrorAsync("只能在伺服器文字頻道或討論串中使用此指令");
                return;
            }

            var parentChannelId = (Context.Channel as SocketThreadChannel)?.ParentChannel?.Id;
            var isEnabled = _service.IsChannelEnabled(Context.Channel.Id, parentChannelId);
            if (!isEnabled)
            {
                var permissions = Context.Guild.CurrentUser.GetPermissions(channel);
                var isThread = Context.Channel is IThreadChannel;
                var missing = new List<string>();
                if (!permissions.ViewChannel)
                    missing.Add("查看頻道");
                if (!permissions.ReadMessageHistory)
                    missing.Add("讀取歷史訊息");
                if (isThread ? !permissions.SendMessagesInThreads : !permissions.SendMessages)
                    missing.Add(isThread ? "在討論串發送訊息" : "發送訊息");

                if (missing.Count > 0)
                {
                    await Context.Interaction.SendErrorAsync($"我在這個頻道缺少權限：{string.Join("、", missing)}，請修正後再試");
                    return;
                }
            }

            bool enabled;
            try
            {
                enabled = await _service.ToggleAsync(Context.Guild.Id, Context.Channel.Id, parentChannelId);
            }
            catch (Exception ex)
            {
                Log.Warn($"翻譯頻道設定切換失敗：guild={Context.Guild.Id} channel={Context.Channel.Id} reason={ex.GetType().Name}");
                await Context.Interaction.SendErrorAsync("設定失敗，請稍後再試");
                return;
            }

            await Context.Interaction.SendConfirmAsync(enabled
                ? $"已開啟 <#{Context.Channel.Id}> 的自動翻譯"
                : $"已關閉 <#{Context.Channel.Id}> 的自動翻譯");
        }

        [SlashCommand("list", "自動翻譯頻道清單")]
        public async Task ListAsync()
        {
            if (!_service.IsEnabled)
            {
                await Context.Interaction.SendErrorAsync("未設定 CommandCodeApiKey");
                return;
            }

            var channels = _service.GetChannels(Context.Guild.Id);
            if (channels.Count == 0)
            {
                await Context.Interaction.SendErrorAsync("此伺服器尚未設定自動翻譯頻道");
                return;
            }

            var items = channels.Select((x) => $"<#{x}>");
            await Context.Interaction.SendConfirmAsync(string.Join('\n', items));
        }

        [SlashCommand("term-add", "新增或更新固定譯法")]
        public async Task TermAddAsync(
            [Summary(description: "要固定譯法的原文")]
            [MaxLength(50)]
            string source,
            [Summary(description: "固定使用的譯文")]
            [MaxLength(50)]
            string target)
        {
            var trimmedSource = source.Trim();
            var trimmedTarget = target.Trim();

            TranslateTermStore.AddResult result;
            try
            {
                result = await _service.AddOrUpdateTermAsync(Context.Guild.Id, trimmedSource, trimmedTarget);
            }
            catch (Exception ex)
            {
                Log.Warn($"固定譯法新增失敗：guild={Context.Guild.Id} reason={ex.GetType().Name}");
                await Context.Interaction.SendErrorAsync("設定失敗，請稍後再試");
                return;
            }

            switch (result)
            {
                case TranslateTermStore.AddResult.Added:
                    await Context.Interaction.SendConfirmAsync($"已新增 **{Format.Sanitize(trimmedSource)}** → **{Format.Sanitize(trimmedTarget)}**");
                    break;
                case TranslateTermStore.AddResult.Updated:
                    await Context.Interaction.SendConfirmAsync($"已更新 **{Format.Sanitize(trimmedSource)}** → **{Format.Sanitize(trimmedTarget)}**");
                    break;
                case TranslateTermStore.AddResult.LimitReached:
                    await Context.Interaction.SendErrorAsync("詞表已滿 100 條");
                    break;
                default:
                    await Context.Interaction.SendErrorAsync("原文與譯文都要 1–50 字、不能換行、不能相同，也不能含連結、mention、<、>、→、||");
                    break;
            }
        }

        [SlashCommand("term-remove", "移除固定譯法")]
        public async Task TermRemoveAsync(
            [Summary(description: "要固定譯法的原文")]
            [MaxLength(50)]
            string source)
        {
            var trimmedSource = source.Trim();

            bool removed;
            try
            {
                removed = await _service.RemoveTermAsync(Context.Guild.Id, trimmedSource);
            }
            catch (Exception ex)
            {
                Log.Warn($"固定譯法移除失敗：guild={Context.Guild.Id} reason={ex.GetType().Name}");
                await Context.Interaction.SendErrorAsync("設定失敗，請稍後再試");
                return;
            }

            if (removed)
                await Context.Interaction.SendConfirmAsync($"已移除 **{Format.Sanitize(trimmedSource)}**");
            else
                await Context.Interaction.SendErrorAsync($"找不到 **{Format.Sanitize(trimmedSource)}** 的固定譯法");
        }

        [SlashCommand("term-list", "固定譯法清單")]
        public async Task TermListAsync()
        {
            var terms = _service.GetTerms(Context.Guild.Id);
            if (terms.Count == 0)
            {
                await Context.Interaction.SendErrorAsync("此伺服器尚未設定固定譯法");
                return;
            }

            var items = terms.Select((x) => $"**{Format.Sanitize(x.Source)}** → **{Format.Sanitize(x.Target)}**").ToList();
            await Context.SendPaginatedConfirmAsync(0, (page) =>
            {
                return new EmbedBuilder()
                    .WithTitle("固定譯法")
                    .WithDescription(string.Join('\n', items.Skip(page * 10).Take(10)))
                    .WithOkColor();
            }, terms.Count, 10);
        }
    }
}
