using Discord.Interactions;
using Discord.Net;

namespace DiscordSupportBot.Interaction.Admin
{
    public class AutoGrantRole : TopLevelModule
    {
        [SlashCommand("grant-role-all", "一次給予伺服器所有成員特定用戶組")]
        [RequireContext(ContextType.Guild)]
        [DefaultMemberPermissions(GuildPermission.Administrator)]
        [RequireBotPermission(GuildPermission.ManageRoles)]
        [RequireUserPermission(GuildPermission.Administrator)]
        public async Task GrantRoleToAllAsync([Summary("用戶組", "要給予的用戶組")] IRole role)
        {
            if (role == Context.Guild.EveryoneRole)
            {
                await Context.Interaction.SendErrorAsync("不可給予 Everyone 用戶組");
                return;
            }

            if (role.IsManaged)
            {
                await Context.Interaction.SendErrorAsync($"不可給予 {role} 這類由服務管理的用戶組");
                return;
            }

            // Discord 只讓管理員指派低於自己最高用戶組的用戶組，這裡先擋，避免繞過階級限制
            if (role.Position >= ((IGuildUser)Context.User).Hierarchy)
            {
                await Context.Interaction.SendErrorAsync($"{role} 不低於你目前的最高用戶組，無法發送", true);
                return;
            }

            if (role.Position >= Context.Guild.CurrentUser.Hierarchy)
            {
                await Context.Interaction.SendErrorAsync($"我的用戶組比 {role} 還低，故沒有權限可增加用戶組");
                return;
            }

            // 全員補發含管理權限的用戶組時，任何成員都能在撤回前破壞伺服器
            const GuildPermission dangerousPermissions = GuildPermission.Administrator | GuildPermission.ManageGuild |
                GuildPermission.ManageRoles | GuildPermission.ManageChannels | GuildPermission.BanMembers |
                GuildPermission.KickMembers | GuildPermission.ManageWebhooks | GuildPermission.ModerateMembers;
            if ((role.Permissions.RawValue & (ulong)dangerousPermissions) != 0)
            {
                await Context.Interaction.SendErrorAsync($"不可一次把含管理權限的 {role} 發給所有成員");
                return;
            }

            await DeferAsync(true);

            try
            {
                if (!Context.Guild.HasAllMembers)
                    await Context.Guild.DownloadUsersAsync();
            }
            catch (Exception ex)
            {
                Log.Error($"GrantRoleToAllAsync-DownloadUsers: {ex}");
                await Context.Interaction.SendErrorAsync("下載成員名單失敗，請稍後再試", true);
                return;
            }

            int notHoldingNum = Context.Guild.Users.Count((x) => !x.IsBot && !x.Roles.Contains(role));
            if (notHoldingNum == 0)
            {
                await Context.Interaction.SendConfirmAsync("所有成員都已持有此用戶組", true, true);
                return;
            }

            Log.Info($"[{Context.Guild.Name}] {Context.User.Username}({Context.User.Id}) 執行 grant-role-all: {role.Name}({role.Id})");

            if (!await PromptUserConfirmAsync($"確定要給予所有成員 {role.Mention} 用戶組嗎？\n" +
                                              $"目前未持有該用戶組的成員有 {notHoldingNum} 人，人數多時需要一段時間", 30))
            {
                await Context.Interaction.SendConfirmAsync("已取消或逾時，未變更任何成員", true, true);
                return;
            }

            var requestOptions = new RequestOptions { AuditLogReason = $"grant-role-all by {Context.User.Id}" };
            int addNum = 0, ignoreNum = 0, errorNum = 0;
            foreach (var user in Context.Guild.Users)
            {
                if (user.IsBot)
                    continue;

                if (user.Roles.Contains(role))
                {
                    ignoreNum++;
                    continue;
                }

                try
                {
                    await user.AddRoleAsync(role, requestOptions);
                    addNum++;
                }
                catch (HttpException discordEx) when (discordEx.DiscordCode == DiscordErrorCode.UnknownRole)
                {
                    Log.Error("GrantRoleToAllAsync-AddRole-UnknownRole");
                    break;
                }
                catch (HttpException discordEx) when (discordEx.DiscordCode == DiscordErrorCode.MissingPermissions || discordEx.DiscordCode == DiscordErrorCode.InsufficientPermissions)
                {
                    Log.Error("GrantRoleToAllAsync-AddRole-MissingPermissions");
                    await Context.Interaction.SendErrorAsync($"我沒有權限可增加用戶組，請確認我的用戶組比 {role} 還高\n目前新增人數: {addNum}", true);
                    return;
                }
                catch (Exception ex)
                {
                    Log.Error($"GrantRoleToAllAsync-AddRole({user.Id}): {ex}");
                    errorNum++;
                }
            }

            var result = new EmbedBuilder()
                .WithOkColor()
                .WithTitle("新增完成")
                .WithDescription($"新增人數: {addNum}\n" +
                                 $"已持有用戶組而忽略人數: {ignoreNum}\n" +
                                 $"遇到錯誤人數: {errorNum}")
                .Build();

            if (!Context.Interaction.IsValidToken)
            {
                // 大量成員可能跑超過 interaction token 的 15 分鐘，改用私訊回報
                try
                {
                    await Context.User.SendMessageAsync(embed: result);
                }
                catch (Exception ex)
                {
                    Log.Error($"GrantRoleToAllAsync-ReportDM: {ex}");
                }
                return;
            }

            await Context.Interaction.FollowupAsync(embed: result, ephemeral: true);
        }

        [SlashCommand("auto-grant-role", "自動根據清單給予特定用戶組")]
        [RequireContext(ContextType.Guild)]
        [DefaultMemberPermissions(GuildPermission.ManageRoles)]
        [RequireBotPermission(GuildPermission.ManageRoles)]
        [RequireUserPermission(GuildPermission.ManageRoles)]
        public async Task AutoGrantRoleAsync([Summary("用戶組", "要給予的用戶組")] IRole role, [Summary("清單", "文字檔，內含使用者完整名稱(包含後面#四位數)或使用者Id")] Attachment attachment)
        {
            if (role == Context.Guild.EveryoneRole)
            {
                await Context.Interaction.SendErrorAsync("不可給予 Everyone 用戶組");
                return;
            }

            if (role.Position >= Context.Guild.CurrentUser.Hierarchy)
            {
                await Context.Interaction.SendErrorAsync($"我的用戶組比 {role} 還低，故沒有權限可增加用戶組");
                return;
            }

            await DeferAsync(true);

            using HttpClient httpClient = new();
            string userIdContext;
            try
            {
                userIdContext = await httpClient.GetStringAsync(attachment.Url);
            }
            catch (Exception ex)
            {
                Log.Error($"AutoGrantRoleAsync-DownloadAttachment: {ex}");
                await Context.Interaction.SendErrorAsync($"下載使用者清單失敗: {ex.Message}", true);
                return;
            }

            string[] userList;
            try
            {
                userList = userIdContext.Split(["\r", "\n", "\r\n", ",", "|"], StringSplitOptions.RemoveEmptyEntries);
            }
            catch (Exception ex)
            {
                Log.Error($"AutoGrantRoleAsync-SplitUserList: {ex}");
                await Context.Interaction.SendErrorAsync($"分離使用者清單失敗: {ex.Message}", true);
                return;
            }

            int ignoreNum = 0, addNum = 0, notInListNum = 0, errorNum = 0;
            foreach (var user in Context.Guild.Users)
            {
                try
                {
                    if (userList.Any((x) => x.Trim() == user.Id.ToString() || x.Trim() == $"{user.Username}#{user.Discriminator}"))
                    {
                        if (!user.Roles.Contains(role))
                        {
                            await user.AddRoleAsync(role);
                            addNum++;
                        }
                        else
                        {
                            ignoreNum++;
                        }
                    }
                    else
                    {
                        notInListNum++;
                    }
                }
                catch (HttpException discordEx) when (discordEx.DiscordCode == DiscordErrorCode.MissingPermissions || discordEx.DiscordCode == DiscordErrorCode.InsufficientPermissions)
                {
                    Log.Error($"AutoGrantRoleAsync-AddRole-MissingPermissions");
                    await Context.Interaction.SendErrorAsync($"我沒有權限可增加用戶組，請確認我的用戶組比 {role} 還高", true);
                    return;
                }
                catch (Exception ex)
                {
                    Log.Error($"AutoGrantRoleAsync-AddRole: {ex}");
                    await Context.Interaction.SendErrorAsync($"無法新增 {user} 的用戶組: {ex.Message}", true);
                    errorNum++;
                }
            }

            await Context.Interaction.FollowupAsync(embed: new EmbedBuilder()
                .WithOkColor()
                .WithTitle("新增完成")
                .WithDescription($"清單人數: {userList.Length}\n" +
                                 $"新增人數: {addNum}\n" +
                                 $"已持有用戶組而忽略人數: {ignoreNum}\n" +
                                 $"未在清單內而忽略人數: {notInListNum}\n" +
                                 $"遇到錯誤人數: {errorNum}")
                .Build());
        }
    }
}