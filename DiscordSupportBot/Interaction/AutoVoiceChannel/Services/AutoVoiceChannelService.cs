using StackExchange.Redis;
using System.Collections.Concurrent;

namespace DiscordSupportBot.Interaction.AutoVoiceChannel.Services
{
    public class AutoVoiceChannelService : IInteractionService
    {
        // 每個伺服器共用一把鎖，HashSet 只在持有該鎖時讀寫
        private readonly ConcurrentDictionary<ulong, HashSet<ulong>> _voiceChannelCache = new();
        private readonly ConcurrentDictionary<ulong, SemaphoreSlim> _guildLocks = new();
        // 最近一次 Bot 移動的目標，只在持有該伺服器鎖時讀寫
        private readonly ConcurrentDictionary<ulong, (ulong ChannelId, DateTimeOffset MovedAt)> _recentMoves = new();
        private static readonly TimeSpan MoveProtectionWindow = TimeSpan.FromSeconds(2);
        private readonly DiscordSocketClient _client;
        private readonly Timer _maintenanceTimer;
        private int _isRunningMaintenance;

        private SemaphoreSlim GetGuildLock(ulong guildId)
            => _guildLocks.GetOrAdd(guildId, _ => new SemaphoreSlim(1, 1));

        private HashSet<ulong> GetTrackedChannels(ulong guildId)
            => _voiceChannelCache.GetOrAdd(guildId, _ => new HashSet<ulong>());

        public AutoVoiceChannelService(DiscordSocketClient client)
        {
            _client = client;
            _client.UserVoiceStateUpdated += _client_UserVoiceStateUpdated;

            Interlocked.Exchange(ref _isRunningMaintenance, 1);
            _ = Task.Run(async () =>
            {
                try
                {
                    await MergeAllTrackedFromRedisAsync();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "AutoVoiceChannel-InitialRefresh");
                }
                finally
                {
                    Volatile.Write(ref _isRunningMaintenance, 0);
                }
            });

            _maintenanceTimer = new Timer(async (obj) =>
            {
                if (Interlocked.CompareExchange(ref _isRunningMaintenance, 1, 0) != 0)
                    return;

                try
                {
                    await RemoveEmptyVoiceChannelsAsync();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "AutoVoiceChannel-Maintenance");
                }
                finally
                {
                    Volatile.Write(ref _isRunningMaintenance, 0);
                }
            }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        }

        private async Task RemoveEmptyVoiceChannelsAsync()
        {
            using var db = SupportContext.GetDbContext();
            foreach (var item in db.GuildConfig)
            {
                // 停用自動建立時仍要清理已追蹤的房間，只是不再建立新房
                var guild = _client.GetGuild(item.GuildId);
                if (guild == null)
                    continue;

                var gate = GetGuildLock(item.GuildId);
                await gate.WaitAsync();
                try
                {
                    await MergeTrackedFromRedisAsync(item.GuildId);
                    foreach (var voiceChannelId in GetTrackedChannels(item.GuildId).ToArray())
                        await DeleteVoiceChannelIfEmptyAsync(guild, voiceChannelId, item.AutoVoiceChannel);
                }
                catch (Exception ex)
                {
                    Log.Error($"RemoveEmptyVoiceChannelsAsync-{item.GuildId} ({item.AutoVoiceChannel}): {ex}");
                }
                finally
                {
                    gate.Release();
                }
            }
        }

        private async Task MergeAllTrackedFromRedisAsync()
        {
            using var db = SupportContext.GetDbContext();
            foreach (var item in db.GuildConfig)
            {
                var gate = GetGuildLock(item.GuildId);
                await gate.WaitAsync();
                try
                {
                    await MergeTrackedFromRedisAsync(item.GuildId);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"MergeAllTrackedFromRedisAsync-{item.GuildId}");
                }
                finally
                {
                    gate.Release();
                }
            }
        }

        // 只合併不清空，Redis 讀不到時保留記憶體裡的登記
        private async Task MergeTrackedFromRedisAsync(ulong guildId)
        {
            var tracked = GetTrackedChannels(guildId);
            var redisIds = new HashSet<ulong>();
            try
            {
                await foreach (var redisValue in RedisConnection.RedisDb.SetScanAsync($"discordVoiceChannelCache:{guildId}"))
                {
                    if (ulong.TryParse(redisValue.ToString(), out var channelId))
                        redisIds.Add(channelId);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"AutoVoiceChannel-RedisScan: {guildId}");
            }

            // 只補 Redis 缺少的部分，避免每次掃描都逐筆重寫全部 ID
            var missingIds = FindMissingTrackedIds(tracked, redisIds)
                .Select(channelId => (RedisValue)channelId).ToArray();
            MergeTrackedIds(tracked, redisIds);

            if (missingIds.Length > 0)
            {
                try
                {
                    await RedisConnection.RedisDb.SetAddAsync($"discordVoiceChannelCache:{guildId}", missingIds);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"AutoVoiceChannel-RedisBackfill: {guildId}");
                }
            }
        }

        internal static void MergeTrackedIds(HashSet<ulong> tracked, IEnumerable<ulong> redisIds)
        {
            foreach (var channelId in redisIds)
                tracked.Add(channelId);
        }

        internal static VoiceChannelCleanupAction DecideCleanup(
            bool isTracked, bool isLobby, bool isConnected, bool socketChannelFound, bool socketChannelEmpty)
        {
            if (!isTracked || isLobby || !isConnected)
                return VoiceChannelCleanupAction.Keep;
            if (!socketChannelFound)
                return VoiceChannelCleanupAction.VerifyViaRest;
            return socketChannelEmpty ? VoiceChannelCleanupAction.Delete : VoiceChannelCleanupAction.Keep;
        }

        internal static bool ShouldSkipImmediateDelete(ulong? previousChannelId, ulong? moveTargetChannelId)
            => previousChannelId.HasValue && previousChannelId.Value == moveTargetChannelId;

        internal static bool ShouldAutoCreate(
            bool isBot, ulong lobbyChannelId, ulong? afterChannelId, ulong? latestChannelId)
            => !isBot && lobbyChannelId != 0 && afterChannelId == lobbyChannelId && latestChannelId == lobbyChannelId;

        internal static bool IsRecentMoveProtected(
            ulong channelId, ulong? recentChannelId, DateTimeOffset recentMovedAt, DateTimeOffset now)
            => recentChannelId.HasValue && recentChannelId.Value == channelId &&
               now - recentMovedAt < MoveProtectionWindow;

        internal static ulong[] FindMissingTrackedIds(HashSet<ulong> tracked, HashSet<ulong> redisIds)
            => tracked.Except(redisIds).ToArray();

        private bool IsRecentMoveProtected(ulong guildId, ulong channelId)
            => _recentMoves.TryGetValue(guildId, out var recent) &&
               IsRecentMoveProtected(channelId, recent.ChannelId, recent.MovedAt, DateTimeOffset.UtcNow);

        private void ScheduleDeferredRecheck(SocketGuild guild, ulong voiceChannelId, ulong lobbyChannelId)
        {
            _ = Task.Run(async () =>
            {
                // 不持鎖等待，時間到再重新取得鎖複查
                await Task.Delay(MoveProtectionWindow + TimeSpan.FromMilliseconds(500));
                var gate = GetGuildLock(guild.Id);
                await gate.WaitAsync();
                try
                {
                    await DeleteVoiceChannelIfEmptyAsync(guild, voiceChannelId, lobbyChannelId);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"AutoVoiceChannel-DeferredRecheck: {guild.Id} {voiceChannelId}");
                }
                finally
                {
                    gate.Release();
                }
            });
        }

        private async Task DeleteVoiceChannelIfEmptyAsync(SocketGuild guild, ulong voiceChannelId, ulong lobbyChannelId)
        {
            // 先排除未追蹤、大廳與未連線，避免每次離開事件都掃描全部成員
            var tracked = GetTrackedChannels(guild.Id);
            if (!tracked.Contains(voiceChannelId) ||
                voiceChannelId == lobbyChannelId ||
                !guild.IsConnected)
                return;

            var voiceChannel = guild.GetVoiceChannel(voiceChannelId);
            var action = DecideCleanup(
                true,
                false,
                true,
                voiceChannel != null,
                voiceChannel != null && !voiceChannel.ConnectedUsers.Any());

            if (action == VoiceChannelCleanupAction.Keep)
                return;

            if (action == VoiceChannelCleanupAction.Delete &&
                IsRecentMoveProtected(guild.Id, voiceChannelId))
            {
                // Gateway 可能還沒同步，延後複查而不是現在刪掉剛移動到的房間
                ScheduleDeferredRecheck(guild, voiceChannelId, lobbyChannelId);
                return;
            }

            if (action == VoiceChannelCleanupAction.VerifyViaRest)
            {
                // Socket cache 還沒同步時不能刪 Redis 登記，先問 Discord 頻道還在不在
                try
                {
                    if (await _client.Rest.GetChannelAsync(voiceChannelId) == null)
                        await ClearTrackingAsync(guild.Id, voiceChannelId);
                }
                catch (Discord.Net.HttpException httpEx) when (httpEx.DiscordCode == DiscordErrorCode.UnknownChannel)
                {
                    await ClearTrackingAsync(guild.Id, voiceChannelId);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"AutoVoiceChannel-VerifyChannel: {guild.Id} {voiceChannelId}");
                }
                return;
            }

            try
            {
                await voiceChannel!.DeleteAsync();
            }
            catch (Discord.Net.HttpException httpEx) when (httpEx.DiscordCode == DiscordErrorCode.MissingPermissions)
            {
                Log.Warn($"因缺少權限，無法刪除語音頻道: {voiceChannel}");
                return;
            }
            catch (Discord.Net.HttpException httpEx) when (httpEx.DiscordCode == DiscordErrorCode.UnknownChannel)
            {
                await ClearTrackingAsync(guild.Id, voiceChannelId);
                return;
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"AutoVoiceChannel-DeleteVoiceChannel: {guild.Id} {voiceChannelId}");
                return;
            }

            await ClearTrackingAsync(guild.Id, voiceChannelId);
            Log.Info($"刪除語音頻道: {voiceChannel!.Name}");
        }

        private async Task ClearTrackingAsync(ulong guildId, ulong voiceChannelId)
        {
            GetTrackedChannels(guildId).Remove(voiceChannelId);
            try
            {
                await RedisConnection.RedisDb.SetRemoveAsync($"discordVoiceChannelCache:{guildId}", voiceChannelId);
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"AutoVoiceChannel-RedisRemove: {guildId} {voiceChannelId}");
            }
        }

        private Task _client_UserVoiceStateUpdated(SocketUser user, SocketVoiceState before, SocketVoiceState after)
        {
            if (user is not IGuildUser usr ||
                before.VoiceChannel?.Id == after.VoiceChannel?.Id)
                return Task.CompletedTask;

            _ = Task.Run(async () =>
            {
                var gate = GetGuildLock(usr.GuildId);
                await gate.WaitAsync();
                try
                {
                    using var db = SupportContext.GetDbContext();
                    var guildConfig = db.GuildConfig.FirstOrDefault((x) => x.GuildId == usr.GuildId);
                    if (guildConfig == null)
                        return;

                    var lobbyChannelId = guildConfig.AutoVoiceChannel;

                    // 收到目標頻道的加入事件代表 Gateway 已同步，提早解除保護
                    if (after.VoiceChannel is { } joinedChannel &&
                        _recentMoves.TryGetValue(usr.GuildId, out var recentMove) &&
                        recentMove.ChannelId == joinedChannel.Id)
                    {
                        _recentMoves.TryRemove(usr.GuildId, out _);
                    }

                    ulong? moveTargetChannelId = null;

                    // 只認最新狀態還在大廳的人，避免處理過期事件時多建一間空房
                    if (after.VoiceChannel is { } lobby &&
                        ShouldAutoCreate(usr.IsBot, lobbyChannelId, lobby.Id, usr.VoiceChannel?.Id))
                    {
                        moveTargetChannelId = await CreateVoiceChannelAndMoveUser(usr, lobby);
                    }

                    if (before.VoiceChannel is { } previous &&
                        !ShouldSkipImmediateDelete(previous.Id, moveTargetChannelId))
                    {
                        await DeleteVoiceChannelIfEmptyAsync(previous.Guild, previous.Id, lobbyChannelId);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"AutoVoiceChannel-{usr.GuildId}");
                }
                finally
                {
                    gate.Release();
                }
            });
            return Task.CompletedTask;
        }

        // 成功移動時回傳目標頻道 ID，其餘回 null。本方法必須在持有該伺服器鎖時呼叫。
        private async Task<ulong?> CreateVoiceChannelAndMoveUser(IGuildUser user, SocketVoiceChannel voiceChannel)
        {
            var tracked = GetTrackedChannels(voiceChannel.Guild.Id);
            string roomName = $"{user.Username}";

            // 只重用已追蹤、非大廳、同分類的房間，避免誤用人工建立的同名頻道
            IVoiceChannel newChannel = voiceChannel.Guild.VoiceChannels.FirstOrDefault((x) =>
                x.Name == roomName &&
                x.Id != voiceChannel.Id &&
                x.CategoryId == voiceChannel.CategoryId &&
                tracked.Contains(x.Id));
            var createdNewChannel = false;

            if (newChannel == null)
            {
                try
                {
                    newChannel = await voiceChannel.Guild.CreateVoiceChannelAsync(roomName, (act) =>
                    {
                        act.Bitrate = voiceChannel.Bitrate;
                        act.CategoryId = voiceChannel.CategoryId;
                        act.UserLimit = voiceChannel.UserLimit;
                    });
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"AutoVoiceChannel-CreateVoiceChannel: {voiceChannel.Guild.Id} {roomName}");
                    return null;
                }

                createdNewChannel = true;
                Log.Info($"建立語音頻道: {newChannel.Name}");

                tracked.Add(newChannel.Id);
                try
                {
                    await RedisConnection.RedisDb.SetAddAsync($"discordVoiceChannelCache:{voiceChannel.Guild.Id}", newChannel.Id);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, $"AutoVoiceChannel-RedisAdd: {voiceChannel.Guild.Id} {newChannel.Id}");
                }
            }

            // 建房期間使用者可能已離開大廳，這時不要移動到一間空房
            if (user.VoiceChannel?.Id != voiceChannel.Id)
            {
                if (createdNewChannel)
                    await DeleteVoiceChannelIfEmptyAsync(voiceChannel.Guild, newChannel.Id, voiceChannel.Id);
                return null;
            }

            // 移動逾時也可能已在 Discord 完成，先記錄保護，避免舊事件在 Gateway 同步前刪房
            _recentMoves[voiceChannel.Guild.Id] = (newChannel.Id, DateTimeOffset.UtcNow);
            try
            {
                await voiceChannel.Guild.MoveAsync(user, newChannel);
                return newChannel.Id;
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"AutoVoiceChannel-MoveUser: {voiceChannel.Guild.Id} {user.Id} {newChannel.Id}");
                if (createdNewChannel)
                    await DeleteVoiceChannelIfEmptyAsync(voiceChannel.Guild, newChannel.Id, voiceChannel.Id);
                return null;
            }
        }

        internal enum VoiceChannelCleanupAction { Keep, Delete, VerifyViaRest }
    }
}
