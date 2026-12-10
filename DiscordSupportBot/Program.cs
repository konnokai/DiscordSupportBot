using Discord.Commands;
using Discord.Interactions;
using Discord.Webhook;
using DiscordSupportBot.Interaction;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DiscordSupportBot
{
    class Program
    {
        public static string VERSION => GetLinkerTime(Assembly.GetEntryAssembly());

        public static IUser ApplicatonOwner { get; private set; } = null;
        public static Stopwatch StopWatch { get; private set; } = new Stopwatch();
        public static DiscordSocketClient Client { get; set; }
        public static UpdateStatusFlags UpdateStatus { get; set; } = UpdateStatusFlags.Guild;
        public static ConnectionMultiplexer RedisConnection { get; private set; }
        public static bool IsDisconnect { get; internal set; } = false;
        public static bool IsConnect { get; private set; } = false;


        static Timer timerAddBookMark, timerUpdateStatus, timerUpdateGuildInfo, timerSaveDatebase, timerResetFundLeaderboard;
        static int _isSendingBookmarks;
        static int _isUpdatingGuildInfo;
        static int _isResettingFundLeaderboard;
        static readonly SemaphoreSlim _saveDatabaseLock = new(1, 1);
        static readonly List<ulong> _pinChannelList = new List<ulong>();
        static readonly BotConfig _botConfig = new BotConfig();

        public enum UpdateStatusFlags { Guild, Member, Info }

        static void Main(string[] args)
        {
            StopWatch.Start();

            Log.Info(VERSION + " 初始化中");
            Console.OutputEncoding = Encoding.UTF8;
            Console.CancelKeyPress += Console_CancelKeyPress;

            _botConfig.InitBotConfig();

            timerAddBookMark = new Timer(TimerHandler);
            timerUpdateStatus = new Timer(TimerHandler2);
            timerUpdateGuildInfo = new Timer(TimerHandler3);
            timerSaveDatebase = new Timer(TimerHandler4);
            timerResetFundLeaderboard = new Timer(TimerHandler5);

            MakePinChannelList();

            if (!Directory.Exists(Path.GetDirectoryName(GetDataFilePath(""))))
                Directory.CreateDirectory(Path.GetDirectoryName(GetDataFilePath("")));

            using (var db = new SupportContext())
            {
                // 啟動時自動套用未執行的 migration；正式資料庫必須已有 __EFMigrationsHistory
                db.Database.Migrate();
            }

            try
            {
                global::RedisConnection.Init(_botConfig.RedisOption);
                RedisConnection = global::RedisConnection.Instance.ConnectionMultiplexer;
                Log.Info("Redis已連線");
            }
            catch (Exception ex)
            {
                Log.Error("Redis連線錯誤，請確認伺服器是否已開啟");
                Log.Error(ex.Message);
                return;
            }

            MainAsync().ConfigureAwait(false).GetAwaiter().GetResult();
        }

        private static async void TimerHandler(object state) //僅限指定伺服器使用
        {
            if (IsDisconnect) return;
            if (Interlocked.CompareExchange(ref _isSendingBookmarks, 1, 0) != 0)
            {
                Log.Warn("書籤發送仍在執行，略過重複觸發");
                return;
            }

            try
            {
                string text = DateTime.Now.ToString("yyyy/MM/dd") + " 書籤";
                foreach (ITextChannel item in Client.GetGuild(463657254105645056).TextChannels.Where((x) => x.IsNsfw))
                {
                    if (_pinChannelList.Contains(item.Id))
                    {
                        await item.SendMessageAsync(text);
                        Log.FormatColorWrite("已發送文字 \"" + text + "\" 到 " + item.Guild.Name + "/" + item.Name, ConsoleColor.DarkCyan);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TimerHandler-SendBookmarks");
            }
            finally
            {
                Volatile.Write(ref _isSendingBookmarks, 0);
            }
        }

        private static void TimerHandler2(object state)
        {
            if (IsDisconnect) return;

            ChangeStatus();
        }

        private static async void TimerHandler3(object state)
        {
            if (IsDisconnect) return;
            if (Interlocked.CompareExchange(ref _isUpdatingGuildInfo, 1, 0) != 0)
            {
                Log.Warn("伺服器資訊更新仍在執行，略過重複觸發");
                return;
            }

            try
            {
                using var db = new SupportContext();
                foreach (var item in db.GuildConfig.ToList().Where((x) => x.ChannelMemberId != 0 || x.ChannelNitroId != 0))
                {
                    SocketGuild guild = Client.GetGuild(item.GuildId);
                    if (guild == null)
                    {
                        Log.Error("找不到 " + item.GuildId.ToString());
                        db.GuildConfig.Remove(item);
                        await db.SaveChangesAsync();
                        continue;
                    }

                    if (!guild.HasAllMembers)
                        await guild.DownloadUsersAsync();

                    if (item.ChannelMemberId != 0)
                    {
                        try
                        {
                            SocketGuildChannel channel1 = guild.GetChannel(item.ChannelMemberId);

                            if (channel1 == null) { Log.Error("找不到 " + item.ChannelMemberId.ToString()); item.ChannelMemberId = 0; }
                            else
                            {
                                if (channel1 is SocketVoiceChannel)
                                    await channel1.ModifyAsync((act) => { act.Name = "伺服器人數: " + guild.MemberCount.ToString(); });
                                else
                                    await channel1.ModifyAsync((act) => { act.Name = "伺服器人數-" + guild.MemberCount.ToString(); });
                            }

                            //Log.Info($"UpdateGuildMemberInfo: {guild.Name}({guild.Id}) - {guild.MemberCount}");
                        }
                        catch (TimeoutException) { }
                        catch (Exception ex)
                        {
                            Log.Error($"UpdateGuildMemberInfo: {guild.Name} ({guild.Id}): {item.ChannelMemberId}");
                            Log.Error(ex.ToString());

                            if (ex.Message.Contains("50001") || ex.Message.Contains("50013"))
                                item.ChannelMemberId = 0;
                        }
                    }

                    if (item.ChannelNitroId != 0)
                    {
                        try
                        {
                            SocketGuildChannel channel1 = guild.GetChannel(item.ChannelNitroId);

                            if (channel1 == null) { Log.Error("找不到 " + item.ChannelNitroId.ToString()); item.ChannelNitroId = 0; }
                            else
                            {
                                if (channel1 is SocketVoiceChannel)
                                    await channel1.ModifyAsync((act) => { act.Name = "Nitro數: " + guild.PremiumSubscriptionCount.ToString(); });
                                else
                                    await channel1.ModifyAsync((act) => { act.Name = "Nitro數-" + guild.PremiumSubscriptionCount.ToString(); });
                            }

                            //Log.Info($"UpdateGuildNitroInfo: {guild.Name}({guild.Id}) - {guild.PremiumSubscriptionCount}");
                        }
                        catch (TimeoutException) { }
                        catch (Exception ex)
                        {
                            Log.Error($"UpdateGuildNitroInfo: {guild.Name} ({guild.Id}): {item.ChannelNitroId}");
                            Log.Error(ex.ToString());

                            if (ex.Message.Contains("50001") || ex.Message.Contains("50013"))
                                item.ChannelNitroId = 0;
                        }
                    }

                    db.GuildConfig.Update(item);
                    db.SaveChanges();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TimerHandler3-UpdateGuildInfo");
            }
            finally
            {
                Volatile.Write(ref _isUpdatingGuildInfo, 0);
            }
        }

        private static async void TimerHandler4(object state)
        {
            if (IsDisconnect) return;
            if (!await _saveDatabaseLock.WaitAsync(0))
            {
                Log.Warn("活動資料庫保存仍在執行，略過重複觸發");
                return;
            }

            try
            {
                await EmoteActivity.SaveDatabaseAsync();
                await UserActivity.SaveDatabaseAsync();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TimerHandler4-SaveDatabase");
            }
            finally
            {
                _saveDatabaseLock.Release();
            }
        }

        private static async void TimerHandler5(object state)
        {
            if (IsDisconnect) return;

            // 補跑會把到期時間放在 state；正常排程用現在時間推算，不讀共用欄位
            var dueAt = state is DateTime catchUpDueAt
                ? catchUpDueAt
                : Interaction.Fund.Service.FundService.GetScheduledDueAt(DateTime.Now);

            if (Interlocked.CompareExchange(ref _isResettingFundLeaderboard, 1, 0) != 0)
            {
                Log.Warn("基金排行榜重置仍在執行，略過重複觸發");
                return;
            }

            try
            {
                // 先排下一次再做事，這次失敗也不會讓計時器停擺
                ScheduleFundReset(dueAt.AddMonths(1));

                // 拿到鎖之後再確認一次，排程剛跑完或補跑重複觸發都不會重置兩次
                var seasonKey = Interaction.Fund.Service.FundService.GetSeasonKey(dueAt);
                var lastResetSeason = await GetLastResetSeasonAsync();
                if (lastResetSeason != null && string.CompareOrdinal(lastResetSeason, seasonKey) >= 0)
                {
                    Log.Warn($"賽季 {seasonKey} 已處理過，跳過基金重置");
                    return;
                }

                var (deletedCount, channelIds) = await Interaction.Fund.Service.FundService.ResetAllLeaderboardsAsync(dueAt);
                Log.Info($"已重置所有基金排行榜，共處理 {deletedCount} 個封存 key，通知 {channelIds.Count} 個頻道");

                var embed = new EmbedBuilder()
                    .WithColor(00, 229, 132)
                    .WithDescription("每月排行榜已重置")
                    .Build();

                foreach (var channelId in channelIds)
                {
                    try
                    {
                        if (Client.GetChannel(channelId) is ITextChannel textChannel)
                            await textChannel.SendMessageAsync(embed: embed);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, $"TimerHandler5-Notify: channelId={channelId}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "TimerHandler5-ResetFundLeaderboard");
            }
            finally
            {
                Volatile.Write(ref _isResettingFundLeaderboard, 0);
            }
        }

        static void ScheduleFundReset(DateTime at)
        {
            var delay = at - DateTime.Now;
            if (delay < TimeSpan.FromSeconds(1))
                delay = TimeSpan.FromSeconds(1);

            timerResetFundLeaderboard.Change((long)Math.Round(delay.TotalMilliseconds), Timeout.Infinite);
        }

        // 排正常的下一次；跨月停機（例如 Docker 重啟）發現漏了就立刻補跑
        static async Task ScheduleFundResetAfterReadyAsync()
        {
            var currentMonth = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);
            ScheduleFundReset(currentMonth.AddMonths(1));

            var lastResetSeason = await GetLastResetSeasonAsync();
            if (!Interaction.Fund.Service.FundService.ShouldCatchUp(lastResetSeason, DateTime.Now))
                return;

            Log.Info("發現漏掉的基金排行榜重置，立即補跑");
            // 補跑自己帶到期時間，不動任何共用狀態
            _ = Task.Run(() => TimerHandler5(currentMonth));
        }

        static async Task<string> GetLastResetSeasonAsync()
        {
            try
            {
                return await global::RedisConnection.RedisDb.StringGetAsync(Interaction.Fund.Service.FundService.LastResetSeasonKey);
            }
            catch (Exception ex)
            {
                // 讀不到就當作沒有漏，照正常排程走
                Log.Error(ex, "FundReset-ReadLastResetSeason");
                return null;
            }
        }

        private static void Console_CancelKeyPress(object sender, ConsoleCancelEventArgs e)
        {
            IsDisconnect = true;
            e.Cancel = true;
        }

        static async Task MainAsync()
        {
            Client = new DiscordSocketClient(new DiscordSocketConfig
            {
                LogLevel = LogSeverity.Warning,
                ConnectionTimeout = int.MaxValue,
                MessageCacheSize = 50,
                GatewayIntents = GatewayIntents.All & ~GatewayIntents.GuildInvites & ~GatewayIntents.GuildScheduledEvents
                    & ~(!_botConfig.IsEnablePresenceIntent ? GatewayIntents.GuildPresences : GatewayIntents.None),
                AlwaysDownloadDefaultStickers = false,
                AlwaysResolveStickers = false,
                FormatUsersInBidirectionalUnicode = false,
                LogGatewayIntentWarnings = false,
            });

            #region 初始化互動指令系統
            var interactionServices = new ServiceCollection()
                //.AddHttpClient()
                .AddSingleton(Client)
                .AddSingleton(_botConfig)
                .AddSingleton<Interaction.Fund.Service.FundService>()
                .AddSingleton(new InteractionService(Client, new InteractionServiceConfig()
                {
                    AutoServiceScopes = true,
                    UseCompiledLambda = true,
                    EnableAutocompleteHandlers = true,
                    DefaultRunMode = Discord.Interactions.RunMode.Async
                }));

            interactionServices.LoadInteractionFrom(Assembly.GetAssembly(typeof(InteractionHandler)));
            IServiceProvider iService = interactionServices.BuildServiceProvider();
            iService.GetRequiredService<Interaction.Fund.Service.FundService>().Initialize();
            // ButtonRoleService 在建構時註冊按鈕事件，必須在啟動時建立，否則重啟後舊訊息的按鈕沒有反應
            iService.GetRequiredService<Interaction.Admin.Service.ButtonRoleService>();
            iService.GetRequiredService<Interaction.Translate.Service.TranslateService>();
            await iService.GetRequiredService<Interaction.Utility.UtilityService>().InitializeAsync();
            await iService.GetService<InteractionHandler>().InitializeAsync();
            #endregion

            #region 初始化一般指令系統
            var commandServices = new ServiceCollection()
                //.AddHttpClient()
                .AddSingleton(Client)
                .AddSingleton(_botConfig)
                .AddSingleton(new CommandService(new CommandServiceConfig()
                {
                    CaseSensitiveCommands = false,
                    DefaultRunMode = Discord.Commands.RunMode.Async,
                }));

            commandServices.LoadCommandFrom(Assembly.GetAssembly(typeof(CommandHandler)));
            IServiceProvider service = commandServices.BuildServiceProvider();
            await service.GetService<CommandHandler>().InitializeAsync();
            #endregion

            Client.Log += Log.LogMsg;

            Client.GuildMemberUpdated += async (before, after) => //僅限特定伺服器使用
            {
                if (!before.HasValue) // 不確定是不是因為還沒快取到人導致會回傳 null
                {
                    return;
                }

                var beforeUser = before.Value;
                if (beforeUser.Roles == after.Roles) return;

                SocketGuild socketGuild = beforeUser.Guild;
                if (socketGuild.Id == 463657254105645056)
                {
                    SocketRole rolePasserByJiaJia = socketGuild.GetRole(491838110460674058); //路過的甲甲
                    SocketRole roleMuted = socketGuild.GetRole(568223415778148352); //Muted
                    SocketRole roleP = socketGuild.GetRole(534871710474960896); //製作P

                    if (after.Roles.Contains(roleMuted) || after.Roles.Contains(roleP)) return;
                    if (beforeUser.Roles.Contains(roleMuted) || beforeUser.Roles.Contains(roleP)) return;
                    if (!beforeUser.Roles.Contains(rolePasserByJiaJia) && after.Roles.Contains(rolePasserByJiaJia)) return;

                    if (after.Roles.Count >= 3 && after.Roles.Contains(rolePasserByJiaJia))
                    {
                        await socketGuild.GetUser(before.Id).RemoveRoleAsync(rolePasserByJiaJia);
                        Console.WriteLine(string.Format("已移除 {0} 的 {1}", beforeUser.Username, rolePasserByJiaJia.Name));
                    }
                }
            };

            Client.JoinedGuild += async (guild) =>
            {
                await SendMessageToDiscordWebhookAsync($"加入 {guild.Name}({guild.Id})\n擁有者: {guild.OwnerId}");
            };

            Client.Ready += async () =>
            {
#if RELEASE
                timerAddBookMark.Change((long)(Math.Round(Convert.ToDateTime($"{DateTime.Now.AddDays(1):yyyy/MM/dd 00:00:00}").Subtract(DateTime.Now).TotalSeconds) + 3) * 1000, 24 * 60 * 60 * 1000);
                timerUpdateGuildInfo.Change((long)Math.Round(Convert.ToDateTime($"{DateTime.Now.AddMinutes(1):yyyy/MM/dd HH:mm:00}").Subtract(DateTime.Now).TotalSeconds) * 1000, 5 * 60 * 1000);

                // 放這裡才不會被後面的 DownloadUsers／REST 失敗拖累；內部自己接住 Redis 錯誤
                _ = ScheduleFundResetAfterReadyAsync();

                #region 正常寫法 
                //DateTime end = DateTime.Now.AddDays(1);
                //end = Convert.ToDateTime($"{end.ToShortDateString()} 00:00:00");
                //TimeSpan ts = end.Subtract(DateTime.Now);
                //long dayCount = (long)Math.Round(ts.TotalSeconds) + 3;
                //timerAddBookMark.Change(dayCount * 1000, 24 * 60 * 60 * 1000);
                #endregion

                await Client.DownloadUsersAsync([Client.GetGuild(463657254105645056)]);
#endif

                timerUpdateStatus.Change(0, 20 * 60 * 1000);
                timerSaveDatebase.Change(20 * 60 * 1000, 20 * 60 * 1000);

                UptimeKumaClient.Init(_botConfig.UptimeKumaPushUrl, Client);

                //var appInfo = await Client.GetApplicationInfoAsync().ConfigureAwait(false);
                //ApplicatonOwner = appInfo.Team != null ? Client.GetUser(appInfo.Team.OwnerUserId) : appInfo.Owner;
                ApplicatonOwner = await Client.Rest.GetUserAsync(284989733229297664); // 不知道為啥用 team 後會出現 null，直接寫死 zzz

                IsConnect = true;

                try
                {
                    InteractionService interactionService = iService.GetService<InteractionService>();

#if DEBUG
                    if (_botConfig.TestSlashCommandGuildId == 0 || Client.GetGuild(_botConfig.TestSlashCommandGuildId) == null)
                        Log.Warn("未設定測試Slash指令的伺服器或伺服器不存在，略過");
                    else
                    {
                        try
                        {
                            var result = await interactionService.AddModulesToGuildAsync(_botConfig.TestSlashCommandGuildId, true, interactionService.Modules.Where((x) => x.DontAutoRegister).ToArray());
                            Log.Info($"已註冊指令 ({_botConfig.TestSlashCommandGuildId}) : {string.Join(", ", result.Select((x) => x.Name))}");

                            result = await interactionService.RegisterCommandsToGuildAsync(_botConfig.TestSlashCommandGuildId);
                            Log.Info($"已註冊指令 ({_botConfig.TestSlashCommandGuildId}) : {string.Join(", ", result.Select((x) => x.Name))}");
                        }
                        catch (Exception ex)
                        {
                            Log.Error("註冊伺服器專用Slash指令失敗");
                            Log.Error(ex.ToString());
                        }
                    }
                }
#else
                    string commandSignature = string.Empty;
                    try
                    {
                        if (File.Exists(GetDataFilePath("CommandSignature.bin")))
                            commandSignature = Encoding.UTF8.GetString(File.ReadAllBytes(GetDataFilePath("CommandSignature.bin")));

                        File.WriteAllBytes(GetDataFilePath("CommandSignature.bin"), Encoding.UTF8.GetBytes(iService.GetService<InteractionHandler>().CommandSignature));
                    }
                    catch (Exception ex)
                    {
                        Log.Error("設定指令 Hash 失敗，請確認檔案是否正常");
                        Log.Error(ex.Message);
                        if (File.Exists(GetDataFilePath("CommandSignature.bin")))
                            File.Delete(GetDataFilePath("CommandSignature.bin"));

                        IsDisconnect = true;
                        return;
                    }

                    if (commandSignature != iService.GetService<InteractionHandler>().CommandSignature)
                    {
                        try
                        {
                            foreach (var item in interactionService.Modules.Where((x) => x.Preconditions.Any((x) => x is Interaction.Attribute.RequireGuildAttribute)))
                            {
                                var guildId = ((Interaction.Attribute.RequireGuildAttribute)item.Preconditions.FirstOrDefault((x) => x is Interaction.Attribute.RequireGuildAttribute)).GuildId;
                                var guild = Client.GetGuild(guildId.Value);

                                if (guild == null)
                                {
                                    Log.Warn($"{item.Name} 註冊失敗，伺服器 {guildId} 不存在");
                                    continue;
                                }

                                var result = await interactionService.AddModulesToGuildAsync(guild, true, item);
                                Log.Info($"已在 {guild.Name}({guild.Id}) 註冊指令: {string.Join(", ", result.Select((x) => x.Name))}");
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error("註冊伺服器專用Slash指令失敗");
                            Log.Error(ex.ToString());
                        }

                        await interactionService.RegisterCommandsGloballyAsync();
                        Log.Info("已註冊全球指令");
                    }
                }
#endif
                catch (Exception ex)
                {
                    Log.Error("註冊Slash指令失敗，關閉中...");
                    Log.Error(ex.ToString());
                    IsDisconnect = true;
                }

                Log.FormatColorWrite("準備完成", ConsoleColor.Green);
            };
            #region Login
            await Client.LoginAsync(TokenType.Bot, _botConfig.DiscordToken);
            #endregion

            await Client.StartAsync();

            do { await Task.Delay(1000); }
            while (!IsDisconnect);

#if RELEASE
            Log.Info("保存資料庫中...");
            await _saveDatabaseLock.WaitAsync();
            try
            {
                await EmoteActivity.SaveDatabaseAsync();
                await UserActivity.SaveDatabaseAsync();
            }
            finally
            {
                _saveDatabaseLock.Release();
            }
#endif
            await Client.StopAsync();

            return;
        }

        private static void MakePinChannelList()
        {
            //大眾口味飆車區
            _pinChannelList.Add(706441543724171385); //貼圖
            _pinChannelList.Add(706441613093634098); //本一
            _pinChannelList.Add(706441648015409199); //本二

            //幼跟沒幼
            _pinChannelList.Add(706439997825220698); //幼跟沒幼貼圖
            _pinChannelList.Add(706440023754408007); //幼跟沒幼本子
            _pinChannelList.Add(706440083527565333); //FBI貼圖
            _pinChannelList.Add(706440051378094140); //FBI本子

            //隔離專區
            _pinChannelList.Add(706439567577841695);
            _pinChannelList.Add(706439609965608970);
            _pinChannelList.Add(706542107837333554);
            _pinChannelList.Add(706531891645513739);
            _pinChannelList.Add(706541902618427453);
            _pinChannelList.Add(706439433653846025);
            _pinChannelList.Add(706532048168288286);
            _pinChannelList.Add(706532155064582246);
        }

        public static void ChangeStatus()
        {
            Task.Run(async () =>
            {
                switch (UpdateStatus)
                {
                    case UpdateStatusFlags.Guild:
                        await Client.SetCustomStatusAsync($"在 {Client.Guilds.Count} 個伺服器");
                        UpdateStatus = UpdateStatusFlags.Member;
                        break;
                    case UpdateStatusFlags.Member:
                        try
                        {
                            await Client.SetCustomStatusAsync($"服務 {Client.Guilds.Sum((x) => x.MemberCount)} 個成員");
                            UpdateStatus = UpdateStatusFlags.Info;
                        }
                        catch (Exception) { UpdateStatus = UpdateStatusFlags.Info; ChangeStatus(); }
                        break;
                    case UpdateStatusFlags.Info:
                        await Client.SetCustomStatusAsync("去打你的程式啦");
                        UpdateStatus = UpdateStatusFlags.Guild;
                        break;
                }
            });
        }

        public static string GetDataFilePath(string fileName)
        {
            return AppDomain.CurrentDomain.BaseDirectory + "Data" +
                (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "\\" : "/") + fileName;
        }

        public static async Task SendMessageToDiscordWebhookAsync(string content)
        {
            var userName = "Bot";
            var avatarUrl = "";

            if (IsConnect)
            {
                userName = Client.CurrentUser.Username;
                avatarUrl = Client.CurrentUser.GetAvatarUrl();
            }

            var webhookClient = new DiscordWebhookClient(_botConfig.WebHookUrl);
            await webhookClient.SendMessageAsync(content, username: userName, avatarUrl: avatarUrl).ConfigureAwait(false);
        }

        public static string GetLinkerTime(Assembly assembly)
        {
            const string BuildVersionMetadataPrefix = "+build";

            var attribute = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (attribute?.InformationalVersion != null)
            {
                var value = attribute.InformationalVersion;
                var index = value.IndexOf(BuildVersionMetadataPrefix);
                if (index > 0)
                {
                    value = value[(index + BuildVersionMetadataPrefix.Length)..];
                    return value;
                }
            }
            return default;
        }
    }
    public class Message
    {
        public string username { get; set; }
        public string content { get; set; }
        public string avatar_url { get; set; }
    }

}
