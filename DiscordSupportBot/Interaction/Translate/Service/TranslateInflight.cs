using System.Collections.Concurrent;

namespace DiscordSupportBot.Interaction.Translate.Service
{
    // 用 TryUpdate/TryRemove 保證刪除標記與完成移除只有一個原子結果，避免 worker 與刪除事件互相漏刪
    public class TranslateInflight
    {
        private readonly ConcurrentDictionary<ulong, bool> _entries = new();

        public void Begin(ulong id)
        {
            _entries[id] = false;
        }

        public bool TryMarkDeleted(ulong id)
            => _entries.TryUpdate(id, true, false);

        public bool IsDeleted(ulong id)
            => _entries.TryGetValue(id, out var deleted) && deleted;

        public bool Complete(ulong id)
        {
            return _entries.TryRemove(id, out var deleted) && deleted;
        }
    }
}
