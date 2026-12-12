using Discord.Interactions;
using Discord.Net;
using DiscordSupportBot.Interaction.LinkFix.Service;

namespace DiscordSupportBot.Interaction.LinkFix
{
    [RequireContext(ContextType.Guild)]
    public class LinkFixMessageCommand : TopLevelModule
    {
        [MessageCommand("刪除機器人訊息")]
        public async Task RemoveLinkFixMessageAsync(IMessage message)
        {
            if (message.Author.Id != Context.Client.CurrentUser.Id)
            {
                await Context.Interaction.SendErrorAsync("只能移除我發送的訊息");
                return;
            }

            // 連結修正一律是回覆訊息，內容只有修正後的網址；按鈕用戶組等系統訊息因此不會被誤改
            if (message.Type != MessageType.Reply || !LinkFixService.IsLinkFixContent(message.Content) || message is not IUserMessage userMessage)
            {
                await Context.Interaction.SendErrorAsync("只能移除連結修正的訊息");
                return;
            }

            // 抓原訊息可能打 REST、編輯也可能超過互動回應的 3 秒期限，先延後回應
            await DeferAsync(true);

            // 只有貼原連結的人能移除，右鍵選單也不能刪別人的預覽
            IMessage referencedMessage = null;
            try
            {
                if (message.Reference?.MessageId.IsSpecified == true)
                    referencedMessage = await Context.Channel.GetMessageAsync(message.Reference.MessageId.Value);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "LinkFixMessageCommand.GetReferencedMessage");
                await Context.Interaction.SendErrorAsync("移除失敗，請稍後再試", true);
                return;
            }

            if (referencedMessage == null)
            {
                await Context.Interaction.SendErrorAsync("找不到原訊息，無法移除", true);
                return;
            }

            if (!LinkFixService.CanRemoveLinkFix(Context.User.Id, referencedMessage.Author.Id))
            {
                await Context.Interaction.SendErrorAsync("只有原訊息發送者可以移除連結預覽", true);
                return;
            }

            try
            {
                // 不真的刪除，改寫內容並壓掉預覽，讓原本的 embed 消失；順手清掉垃圾桶按鈕，免得變成死按鈕
                await userMessage.ModifyAsync((act) =>
                {
                    act.Content = "已移除原訊息";
                    act.Flags = MessageFlags.SuppressEmbeds;
                    act.Components = new ComponentBuilder().Build();
                });
                Log.Info($"[{Context.Guild}/{Context.Channel}] {Context.User.Username} 移除連結修正訊息 {message.Id} 的預覽");
                await Context.Interaction.SendConfirmAsync("已移除連結預覽", true, true);
            }
            catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMessage)
            {
                await Context.Interaction.SendConfirmAsync("訊息已經被移除了", true, true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "LinkFixMessageCommand.RemoveLinkFixMessageAsync");
                await Context.Interaction.SendErrorAsync("移除失敗，請稍後再試", true);
            }
        }

        [ComponentInteraction($"{LinkFixService.RemoveButtonCustomIdPrefix}:*")]
        public async Task RemoveLinkFixByButtonAsync(ulong ownerId)
        {
            if (!LinkFixService.CanRemoveLinkFix(Context.User.Id, ownerId))
            {
                await Context.Interaction.SendErrorAsync("只有原訊息發送者可以移除連結預覽");
                return;
            }

            var component = (IComponentInteraction)Context.Interaction;
            var message = component.Message;

            // 跟右鍵指令同一組檢查，只認 Bot 連結修正的回覆
            if (message.Author.Id != Context.Client.CurrentUser.Id || message.Type != MessageType.Reply || !LinkFixService.IsLinkFixContent(message.Content))
            {
                await Context.Interaction.SendErrorAsync("只能移除連結修正的訊息");
                return;
            }

            try
            {
                // UpdateAsync 一次改掉內容並壓預覽，按鈕本身也一併清掉，不用先 Defer 再追送訊息
                await component.UpdateAsync((act) =>
                {
                    act.Content = "已移除原訊息";
                    act.Flags = MessageFlags.SuppressEmbeds;
                    act.Components = new ComponentBuilder().Build();
                });
                Log.Info($"[{Context.Guild}/{Context.Channel}] {Context.User.Username} 移除連結修正訊息 {message.Id} 的預覽");
            }
            catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMessage)
            {
                // 訊息已經不見了，什麼都不用做
            }
            catch (Exception ex)
            {
                Log.Error(ex, "LinkFixMessageCommand.RemoveLinkFixByButtonAsync");
                // UpdateAsync 失敗時互動通常還沒回應，送錯誤讓點的人知道；互動已過期就吞掉
                try { await Context.Interaction.SendErrorAsync("移除失敗，請稍後再試"); }
                catch { }
            }
        }
    }
}
