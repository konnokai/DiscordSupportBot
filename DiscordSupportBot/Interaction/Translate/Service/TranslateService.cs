using DiscordSupportBot.HttpClients;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace DiscordSupportBot.Interaction.Translate.Service
{
    public enum BotPermissionState
    {
        Ok,
        Missing,
        Unknown
    }

    public enum ToggleAction
    {
        RemoveConfig,
        WriteEnabledConfig,
        WriteDisabledConfig
    }

    public class TranslateService : IInteractionService
    {
        private sealed record Job(SocketUserMessage Message);

        public sealed record ChannelState(ulong GuildId, DateTimeOffset EnabledAt, bool IsDisabled = false);

        private readonly DiscordSocketClient _client;
        private readonly BotConfig _botConfig;
        private readonly CommandCodeClient _commandCodeClient;
        private readonly ConcurrentDictionary<ulong, ChannelState> _channels = new();
        private readonly TranslateTermStore _termStore = TranslateTermStore.LoadFromDatabase();
        private readonly TranslateInflight _inflight = new();
        private readonly Channel<Job> _queue;

        public bool IsEnabled => !string.IsNullOrWhiteSpace(_botConfig.CommandCodeApiKey);

        public TranslateService(DiscordSocketClient client, BotConfig botConfig)
        {
            _client = client;
            _botConfig = botConfig;
            _commandCodeClient = new CommandCodeClient(botConfig.CommandCodeApiKey ?? string.Empty);
            _queue = Channel.CreateBounded<Job>(new BoundedChannelOptions(10) { FullMode = BoundedChannelFullMode.Wait });

            using (var db = new SupportContext())
            {
                foreach (var config in db.TranslateChannelConfig.AsNoTracking())
                    // DB 可能在 Windows 與 Docker 間搬動，AddedAt 一律用 UTC 存讀才不會因時區不同錯亂 EnabledAt
                    _channels.TryAdd(config.ChannelId, new ChannelState(
                        config.GuildId,
                        new DateTimeOffset(DateTime.SpecifyKind(config.AddedAt, DateTimeKind.Utc)),
                        config.IsDisabled));
            }

            _client.MessageReceived += HandleMessageReceived;
            _client.MessageDeleted += HandleMessageDeleted;
            _client.MessagesBulkDeleted += HandleMessagesBulkDeleted;
            _client.ChannelDestroyed += HandleChannelDestroyed;
            _client.ThreadDeleted += HandleThreadDeleted;

            for (var i = 0; i < 3; i++)
                _ = Task.Run(WorkerLoopAsync);
        }

        public Task<TranslateTermStore.AddResult> AddOrUpdateTermAsync(ulong guildId, string source, string target)
            => _termStore.AddOrUpdateTermAsync(guildId, source, target);

        public Task<bool> RemoveTermAsync(ulong guildId, string source)
            => _termStore.RemoveTermAsync(guildId, source);

        public IReadOnlyList<TermEntry> GetTerms(ulong guildId)
            => _termStore.GetTerms(guildId);

        public IReadOnlyCollection<ulong> GetChannels(ulong guildId)
        {
            return _channels
                .Where((x) => x.Value.GuildId == guildId && !x.Value.IsDisabled)
                .Select((x) => x.Key)
                .ToList();
        }

        public bool IsChannelEnabled(ulong channelId, ulong? parentChannelId)
            => TryResolveChannelState(_channels, channelId, parentChannelId, out _);

        public async Task<bool> ToggleAsync(ulong guildId, ulong channelId, ulong? parentChannelId)
        {
            var isEnabled = IsChannelEnabled(channelId, parentChannelId);
            var parentEnabled = parentChannelId is ulong parentId
                && _channels.TryGetValue(parentId, out var parentState)
                && !parentState.IsDisabled;

            // 先寫 DB 成功才改記憶體，DB 失敗時記憶體狀態才不會與設定不一致
            using var db = new SupportContext();
            var config = db.TranslateChannelConfig.FirstOrDefault((x) => x.ChannelId == channelId);
            var addedAt = config is null
                ? DateTimeOffset.UtcNow
                : new DateTimeOffset(DateTime.SpecifyKind(config.AddedAt, DateTimeKind.Utc));

            switch (DecideToggleAction(isEnabled, parentEnabled))
            {
                case ToggleAction.RemoveConfig:
                    if (config is not null)
                    {
                        db.TranslateChannelConfig.Remove(config);
                        await db.SaveChangesAsync().ConfigureAwait(false);
                    }

                    _channels.TryRemove(channelId, out _);
                    return !isEnabled;

                case ToggleAction.WriteDisabledConfig:
                    if (config is null)
                        db.TranslateChannelConfig.Add(new TranslateChannelConfig
                        {
                            GuildId = guildId,
                            ChannelId = channelId,
                            AddedAt = addedAt.UtcDateTime,
                            IsDisabled = true
                        });
                    else
                        config.IsDisabled = true;

                    await db.SaveChangesAsync().ConfigureAwait(false);
                    _channels[channelId] = new ChannelState(guildId, addedAt, true);
                    return false;

                default:
                    if (config is not null)
                    {
                        // 關閉期間的訊息不能算進翻譯前文，重新開啟要從現在重新起算
                        addedAt = DateTimeOffset.UtcNow;
                        config.IsDisabled = false;
                        config.AddedAt = addedAt.UtcDateTime;
                        await db.SaveChangesAsync().ConfigureAwait(false);
                        _channels[channelId] = new ChannelState(guildId, addedAt);
                        return true;
                    }

                    try
                    {
                        db.TranslateChannelConfig.Add(new TranslateChannelConfig
                        {
                            GuildId = guildId,
                            ChannelId = channelId,
                            AddedAt = addedAt.UtcDateTime
                        });
                        await db.SaveChangesAsync().ConfigureAwait(false);
                    }
                    catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 })
                    {
                        // 唯一索引衝突代表設定已在資料庫中，EnabledAt 要對齊 DB 那一列的時間而不是重啟時間
                        db.ChangeTracker.Clear();
                        var existing = db.TranslateChannelConfig.AsNoTracking().FirstOrDefault((x) => x.ChannelId == channelId);
                        if (existing is not null)
                        {
                            if (existing.IsDisabled)
                            {
                                // 併發的另一邊剛寫入 opt-out，這裡是開啟，要改成啟用列並從現在重新起算
                                addedAt = DateTimeOffset.UtcNow;
                                db.TranslateChannelConfig.Attach(existing);
                                existing.IsDisabled = false;
                                existing.AddedAt = addedAt.UtcDateTime;
                                await db.SaveChangesAsync().ConfigureAwait(false);
                            }
                            else
                            {
                                addedAt = new DateTimeOffset(DateTime.SpecifyKind(existing.AddedAt, DateTimeKind.Utc));
                            }
                        }
                    }

                    _channels[channelId] = new ChannelState(guildId, addedAt);
                    return true;
            }
        }

        public static ToggleAction DecideToggleAction(bool isEnabled, bool parentEnabled)
        {
            // 父頻道開著時「開啟」等於沒有自己的設定，「關閉」才要留下 opt-out 列
            if (parentEnabled)
                return isEnabled ? ToggleAction.WriteDisabledConfig : ToggleAction.RemoveConfig;

            return isEnabled ? ToggleAction.RemoveConfig : ToggleAction.WriteEnabledConfig;
        }

        private Task HandleMessageReceived(SocketMessage message)
        {
            // 這個 handler 不能 await 網路，Discord.Net 會等它跑完才處理其他事件
            if (!IsEnabled)
                return Task.CompletedTask;

            if (message.Source != MessageSource.User || message is not SocketUserMessage userMessage)
                return Task.CompletedTask;

            if (userMessage.Author is null || userMessage.Author.IsBot)
                return Task.CompletedTask;

            if (!TryGetChannelState(message.Channel, out _))
                return Task.CompletedTask;

            var content = message.Content;
            if (string.IsNullOrWhiteSpace(content) || content.StartsWith("!!!", StringComparison.Ordinal))
                return Task.CompletedTask;

            _inflight.Begin(userMessage.Id);
            if (!_queue.Writer.TryWrite(new Job(userMessage)))
            {
                _inflight.Complete(userMessage.Id);
                Log.Warn($"翻譯佇列已滿，丟棄訊息：guild={GetGuildId(message.Channel)} channel={message.Channel.Id} message={message.Id}");
            }

            return Task.CompletedTask;
        }

        private async Task WorkerLoopAsync()
        {
            await foreach (var job in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                ulong? sentReplyId = null;
                try
                {
                    sentReplyId = await ProcessAsync(job).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warn($"翻譯處理失敗：guild={GetGuildId(job.Message.Channel)} channel={job.Message.Channel.Id} message={job.Message.Id} reason={ex.GetType().Name}");
                }
                finally
                {
                    // Reply 與 Redis 都在 Process 內寫完才到這裡，Complete 回 true 代表刪除事件已搶先標記、worker 負責刪
                    if (_inflight.Complete(job.Message.Id) && sentReplyId is ulong replyId)
                    {
                        try { await job.Message.Channel.DeleteMessageAsync(replyId).ConfigureAwait(false); } catch { }
                        try { await RedisConnection.RedisDb.KeyDeleteAsync(GetRedisKey(job.Message.Id)).ConfigureAwait(false); } catch { }
                    }
                }
            }
        }

        private async Task<ulong?> ProcessAsync(Job job)
        {
            var message = job.Message;
            // 編輯訊息會改快取中同一個物件，先存字串才能保證整段處理的是同一版內容
            var content = message.Content;
            var channelId = message.Channel.Id;
            var logContext = $"guild={GetGuildId(message.Channel)} channel={channelId} message={message.Id}";

            if (!TryGetChannelState(message.Channel, out var channelState))
                return null;
            logContext = $"guild={channelState.GuildId} channel={channelId} message={message.Id}";

            if (_inflight.IsDeleted(message.Id))
                return null;

            if (DateTime.UtcNow - message.Timestamp.UtcDateTime > TimeSpan.FromMinutes(2))
                return null;

            var (permissionState, missingPermissions) = CheckBotPermissions(message);
            if (permissionState == BotPermissionState.Unknown)
                return null;

            if (permissionState == BotPermissionState.Missing)
            {
                // 討論串的設定是繼承來的，不能因為單一討論串缺權限就關掉父頻道
                if (HasOwnChannelConfig(_channels, channelId))
                    _ = RemoveChannelConfig(channelId, $"缺少權限={string.Join("、", missingPermissions)}", channelState);
                else
                    Log.Warn($"討論串缺少權限，跳過翻譯：{logContext} 缺少權限={string.Join("、", missingPermissions)}");
                return null;
            }

            var (masked, tokens) = TranslateText.Mask(content);
            if (TranslateText.CountLetters(masked) < 2)
                return null;

            if (TranslateText.IsTooLong(content, masked))
                return null;

            if (_inflight.IsDeleted(message.Id))
                return null;

            var jev = await _commandCodeClient.ClassifyAsync(masked, logContext).ConfigureAwait(false);
            if (jev.Status == JevStatus.Unauthorized)
                return null;

            if (_inflight.IsDeleted(message.Id))
                return null;

            var direction = TranslateText.Decide(jev, masked);
            if (direction is null)
                return null;

            if (_inflight.IsDeleted(message.Id))
                return null;

            var contextEntries = GetContextEntries(message, channelState.EnabledAt);
            var (speakerLabels, currentLabel) = TranslateContext.AssignSpeakerLabels(contextEntries, message.Author?.Id ?? 0);
            var contextLines = TranslateContext.BuildContextLines(contextEntries, speakerLabels);
            var matchedTerms = TranslateTermStore.MatchTerms(_termStore.GetTerms(channelState.GuildId), masked);
            string? notes = matchedTerms.Count == 0
                ? null
                : TranslateContext.EscapeStructureTags(string.Join('\n', matchedTerms));
            var userContent = TranslateContext.BuildUserContent(contextLines, notes, masked, currentLabel);

            var modelOutput = await _commandCodeClient.TranslateAsync(direction.Value, userContent, logContext).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(modelOutput))
            {
                Log.Warn($"跳過翻譯，翻譯模型呼叫失敗：{logContext}");
                return null;
            }

            if (_inflight.IsDeleted(message.Id))
                return null;

            if (!TranslateText.ValidateOutput(modelOutput, masked))
            {
                Log.Warn($"跳過翻譯，模型輸出不合法：{logContext}");
                return null;
            }

            var unmasked = TranslateText.Unmask(modelOutput, tokens);
            if (unmasked is null || unmasked.Length > 2000)
            {
                Log.Warn($"跳過翻譯，譯文佔位符還原失敗：{logContext}");
                return null;
            }

            var finalText = TranslateText.ApplySpoiler(content, unmasked);
            if (finalText.Length > 2000)
                return null;

            if (_inflight.IsDeleted(message.Id))
                return null;

            try
            {
                var reply = await message.ReplyAsync(
                    finalText,
                    allowedMentions: AllowedMentions.None,
                    options: new RequestOptions { Timeout = 15000 }).ConfigureAwait(false);

                // 先留下 ID 再寫 Redis，WorkerLoop 的 Complete 才能在競態時刪掉這則譯文
                var sentReplyId = reply.Id;

                try
                {
                    await RedisConnection.RedisDb.StringSetAsync(
                        GetRedisKey(message.Id),
                        reply.Id.ToString(),
                        TimeSpan.FromHours(24)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warn($"譯文對照寫入 Redis 失敗：{logContext} reason={ex.GetType().Name}");
                }

                return sentReplyId;
            }
            catch (Discord.Net.HttpException ex)
            {
                if (ShouldRemoveOnHttpError(ex.DiscordCode, IsCurrentUserTimedOut(channelState.GuildId)))
                {
                    if (HasOwnChannelConfig(_channels, channelId))
                        _ = RemoveChannelConfig(channelId, $"code={(int?)ex.DiscordCode}", channelState);
                    else
                        Log.Warn($"討論串送出譯文遭拒（權限不足），跳過翻譯：{logContext} code={(int?)ex.DiscordCode}");
                    return null;
                }

                if (ex.DiscordCode is DiscordErrorCode.InsufficientPermissions or DiscordErrorCode.MissingPermissions)
                {
                    // 禁言期間 Discord 同樣會以權限錯誤拒絕送出，但這是暫時狀態，只記錄不關閉設定
                    Log.Warn($"送出譯文遭拒（權限不足），目前禁言中跳過翻譯：{logContext} code={(int?)ex.DiscordCode} reason={ex.GetType().Name}");
                    return null;
                }

                Log.Warn($"譯文送出失敗：{logContext} reason={ex.GetType().Name}");
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn($"譯文送出失敗：{logContext} reason={ex.GetType().Name}");
                return null;
            }
        }

        private List<ContextEntry> GetContextEntries(SocketUserMessage message, DateTimeOffset enabledAt)
        {
            var channel = message.Channel;

            try
            {
                // 快取回傳新到舊，純函式需要舊到新排序
                var candidates = channel.GetCachedMessages(message, Direction.Before, 20)
                    .Reverse()
                    .Select(ToCandidate)
                    .Where((x) => x is not null)
                    .Select((x) => x!)
                    .ToList();
                var replyTarget = ResolveReplyTarget(message, channel);
                return TranslateContext.SelectContextEntries(candidates, replyTarget, enabledAt, message.Timestamp);
            }
            catch (Exception ex)
            {
                // 前文只是語境，取不到時不該讓整則翻譯跟著失敗
                Log.Warn($"前文讀取失敗：channel={message.Channel.Id} message={message.Id} reason={ex.GetType().Name}");
                return [];
            }
        }

        private ContextCandidate? ResolveReplyTarget(SocketUserMessage message, ISocketMessageChannel channel)
        {
            var referenced = message.ReferencedMessage;
            if (referenced is null)
                return null;

            var referencedCandidate = ToCandidate(referenced);
            if (referencedCandidate is null)
                return null;

            var referenceMessageId = referenced.Reference?.MessageId;
            ulong? originalId = referenceMessageId is not null && referenceMessageId.Value.IsSpecified
                ? referenceMessageId.Value.Value
                : null;

            // 穿透或直用被回覆者的判斷抽在純函式，這裡只負責把 Discord 物件轉成資料與查快取
            return TranslateContext.ResolveReplyTarget(
                referenced.Author!.Id,
                _client.CurrentUser?.Id ?? 0,
                originalId,
                referencedCandidate,
                (id) =>
                {
                    var original = channel.GetCachedMessage(id);
                    return original is null ? null : ToCandidate(original);
                });
        }

        private static ContextCandidate? ToCandidate(IMessage message)
        {
            if (message.Author is null)
                return null;

            return new ContextCandidate(
                message.Id,
                message.Author.Id,
                message.Content ?? string.Empty,
                message.Timestamp,
                message.Source,
                message.Author.IsBot);
        }

        public static (BotPermissionState State, IReadOnlyList<string> MissingPermissions) EvaluateBotPermissions(
            bool cacheAvailable,
            bool isTimedOut,
            bool isThread,
            bool viewChannel,
            bool readMessageHistory,
            bool sendMessages,
            bool sendMessagesInThreads)
        {
            // 快取未準備好時權限值不可信，只能回 Unknown 跳過；禁言中 GetPermissions 不反映 timeout，也只能回 Unknown 省下模型費用
            if (!cacheAvailable || isTimedOut)
                return (BotPermissionState.Unknown, []);

            var missing = new List<string>();
            if (!viewChannel)
                missing.Add("查看頻道");
            if (!readMessageHistory)
                missing.Add("讀取歷史訊息");
            if (isThread ? !sendMessagesInThreads : !sendMessages)
                missing.Add(isThread ? "在討論串發送訊息" : "發送訊息");

            return missing.Count > 0
                ? (BotPermissionState.Missing, missing)
                : (BotPermissionState.Ok, []);
        }

        public static bool ShouldRemoveOnHttpError(DiscordErrorCode? code, bool timedOut)
        {
            // 禁言中 Discord 也會回權限錯誤，這種暫時狀態不能觸發移除設定
            return !timedOut && code is DiscordErrorCode.InsufficientPermissions or DiscordErrorCode.MissingPermissions;
        }

        public static bool TryRemoveChannel(
            ConcurrentDictionary<ulong, ChannelState> channels, ulong channelId, ChannelState? expectedState)
        {
            return expectedState is null
                ? channels.TryRemove(channelId, out _)
                : channels.TryRemove(new KeyValuePair<ulong, ChannelState>(channelId, expectedState));
        }

        public static bool TryResolveChannelState(
            ConcurrentDictionary<ulong, ChannelState> channels, ulong channelId, ulong? parentChannelId, out ChannelState state)
        {
            // 自己有設定時以自己為準，opt-out 的討論串不會再落回父頻道
            if (channels.TryGetValue(channelId, out state!))
                return !state.IsDisabled;

            // 討論串沒有自己的設定時沿用父頻道，父頻道關閉翻譯討論串就一起停
            if (parentChannelId is ulong parentId
                && channels.TryGetValue(parentId, out state!)
                && !state.IsDisabled)
                return true;

            state = null!;
            return false;
        }

        public static bool HasOwnChannelConfig(
            ConcurrentDictionary<ulong, ChannelState> channels, ulong channelId)
            => channels.ContainsKey(channelId);

        private bool IsCurrentUserTimedOut(ulong guildId)
        {
            var timedOutUntil = _client.GetGuild(guildId)?.CurrentUser?.TimedOutUntil;
            return timedOutUntil is { } until && until > DateTimeOffset.UtcNow;
        }

        private (BotPermissionState State, IReadOnlyList<string> MissingPermissions) CheckBotPermissions(SocketUserMessage message)
        {
            if (message.Channel is not SocketGuildChannel guildChannel)
                return EvaluateBotPermissions(false, false, false, false, false, false, false);

            var guild = _client.GetGuild(guildChannel.Guild.Id);
            var currentUser = guild?.CurrentUser;
            // IGuild.Available 在 SocketGuild 永遠為 true，改看連線狀態判斷快取是否已就緒
            var cacheAvailable = guild is not null && guild.IsConnected && currentUser is not null;
            if (!cacheAvailable)
                return EvaluateBotPermissions(false, false, false, false, false, false, false);

            var isTimedOut = currentUser!.TimedOutUntil is { } until && until > DateTimeOffset.UtcNow;
            var permissions = currentUser.GetPermissions(guildChannel);
            return EvaluateBotPermissions(
                true,
                isTimedOut,
                message.Channel is IThreadChannel,
                permissions.ViewChannel,
                permissions.ReadMessageHistory,
                permissions.SendMessages,
                permissions.SendMessagesInThreads);
        }

        private ulong GetGuildId(ISocketMessageChannel channel)
            => TryGetChannelState(channel, out var state) ? state.GuildId : 0;

        private bool TryGetChannelState(ISocketMessageChannel channel, out ChannelState state)
        {
            // 討論串沒有自己的設定時跟隨父頻道，所以讀訊息與送譯文都要走同一個解析
            var parentChannelId = channel is SocketThreadChannel thread ? thread.ParentChannel?.Id : null;
            return TryResolveChannelState(_channels, channel.Id, parentChannelId, out state);
        }

        private static string GetRedisKey(ulong messageId) => $"SupportBot:Translate:Reply:{messageId}";

        private Task HandleMessageDeleted(Cacheable<IMessage, ulong> message, Cacheable<IMessageChannel, ulong> channel)
        {
            var socketChannel = ResolveGuildChannelForDelete(channel);
            if (socketChannel is null)
                return Task.CompletedTask;

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleDeletedAsync(message.Id, socketChannel).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warn($"刪除同步失敗：channel={channel.Id} message={message.Id} reason={ex.GetType().Name}");
                }
            });
            return Task.CompletedTask;
        }

        private Task HandleMessagesBulkDeleted(IReadOnlyCollection<Cacheable<IMessage, ulong>> messages, Cacheable<IMessageChannel, ulong> channel)
        {
            var socketChannel = ResolveGuildChannelForDelete(channel);
            if (socketChannel is null)
                return Task.CompletedTask;

            _ = Task.Run(async () =>
            {
                try
                {
                    foreach (var message in messages)
                        await HandleDeletedAsync(message.Id, socketChannel).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warn($"批量刪除同步失敗：channel={channel.Id} reason={ex.GetType().Name}");
                }
            });
            return Task.CompletedTask;
        }

        private ISocketMessageChannel? ResolveGuildChannelForDelete(Cacheable<IMessageChannel, ulong> channel)
        {
            // 以伺服器為單位過濾，頻道關掉後刪除原訊息仍要清掉殘留譯文
            var guildChannel = channel.Value as SocketGuildChannel
                ?? _client.GetChannel(channel.Id) as SocketGuildChannel;
            if (guildChannel is null)
                return null;

            if (!_channels.Values.Any((x) => x.GuildId == guildChannel.Guild.Id && !x.IsDisabled))
                return null;

            return guildChannel as ISocketMessageChannel;
        }

        private async Task HandleDeletedAsync(ulong originalId, ISocketMessageChannel channel)
        {
            if (_inflight.TryMarkDeleted(originalId))
                return;

            // GETDEL 一次取值並刪除，重複的刪除事件只有一個會拿到譯文 ID（需 Redis 6.2+，正式環境為 8.4）
            var translationIdValue = await RedisConnection.RedisDb.StringGetDeleteAsync(GetRedisKey(originalId)).ConfigureAwait(false);
            if (translationIdValue.IsNullOrEmpty)
                return;

            if (ulong.TryParse(translationIdValue.ToString(), out var translationId))
            {
                try
                {
                    await channel.DeleteMessageAsync(translationId).ConfigureAwait(false);
                }
                catch { }
            }
        }

        private Task HandleChannelDestroyed(SocketChannel channel)
            => RemoveChannelConfig(channel.Id, "頻道已刪除");

        private Task HandleThreadDeleted(Cacheable<SocketThreadChannel, ulong> thread)
            => RemoveChannelConfig(thread.Id, "討論串已刪除");

        private Task RemoveChannelConfig(ulong channelId, string reason, ChannelState? expectedState = null)
        {
            var guildId = expectedState?.GuildId
                ?? (_channels.TryGetValue(channelId, out var state) ? state.GuildId : 0);
            if (!TryRemoveChannel(_channels, channelId, expectedState))
                return Task.CompletedTask;

            Log.Warn($"自動關閉翻譯：guild={guildId} channel={channelId} 原因={reason}");

            _ = Task.Run(async () =>
            {
                try
                {
                    using var db = new SupportContext();
                    var configs = db.TranslateChannelConfig.Where((x) => x.ChannelId == channelId).ToList();

                    // 條件移除時先讀出該列再比對 AddedAt，避開 SQLite TEXT 日期格式在 SQL 端的比對差異，也避免刪掉重開後的新設定
                    var toRemove = expectedState is null
                        ? configs
                        : configs.Where((x) => x.AddedAt == expectedState.EnabledAt.UtcDateTime).ToList();
                    db.TranslateChannelConfig.RemoveRange(toRemove);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Warn($"頻道設定清理失敗：channel={channelId} reason={ex.GetType().Name}");
                }
            });
            return Task.CompletedTask;
        }
    }
}
