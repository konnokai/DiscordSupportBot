using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace DiscordSupportBot.Interaction.Translate.Service
{
    public sealed class TermEntry
    {
        public TermEntry(string source, string target)
        {
            Source = source;
            Target = target;
            // 比對器在建立時就編譯好，翻譯熱路徑只做 IsMatch，不逐則重新編譯 regex
            SourceMatcher = BuildMatcher(source);
            TargetMatcher = BuildMatcher(target);
        }

        public string Source { get; }
        public string Target { get; }
        public Regex? SourceMatcher { get; }
        public Regex? TargetMatcher { get; }

        public override bool Equals(object? obj)
            => obj is TermEntry other && Source == other.Source && Target == other.Target;

        public override int GetHashCode()
            => HashCode.Combine(Source, Target);

        private static Regex? BuildMatcher(string term)
        {
            if (string.IsNullOrEmpty(term) || !IsAsciiWord(term))
                return null;

            var pattern = $@"(?<![A-Za-z0-9]){Regex.Escape(term)}(?![A-Za-z0-9])";
            return new Regex(pattern, RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static bool IsAsciiWord(string term)
            => term.All((x) => x is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or ' ');
    }

    public partial class TranslateTermStore
    {
        public enum AddResult
        {
            Added,
            Updated,
            Invalid,
            LimitReached
        }

        private const int MaxTermsPerGuild = 100;

        private readonly ConcurrentDictionary<ulong, TermEntry[]> _terms = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly Func<ulong, string, string, Task> _upsertDb;
        private readonly Func<ulong, string, Task<bool>> _deleteDb;

        public TranslateTermStore(
            Func<ulong, string, string, Task> upsertDb,
            Func<ulong, string, Task<bool>> deleteDb,
            IReadOnlyDictionary<ulong, TermEntry[]>? initial = null)
        {
            _upsertDb = upsertDb;
            _deleteDb = deleteDb;

            if (initial is not null)
            {
                foreach (var (guildId, terms) in initial)
                    _terms[guildId] = terms;
            }
        }

        public static TranslateTermStore LoadFromDatabase()
        {
            var initial = new Dictionary<ulong, TermEntry[]>();
            using (var db = new SupportContext())
            {
                foreach (var group in db.TranslateTerm.AsNoTracking().OrderBy((x) => x.Id).AsEnumerable().GroupBy((x) => x.GuildId))
                    initial[group.Key] = group.Select((x) => new TermEntry(x.Source, x.Target)).ToArray();
            }

            return new TranslateTermStore(UpsertDbAsync, DeleteDbAsync, initial);
        }

        public IReadOnlyList<TermEntry> GetTerms(ulong guildId)
            => _terms.TryGetValue(guildId, out var terms) ? terms : [];

        public async Task<AddResult> AddOrUpdateTermAsync(ulong guildId, string source, string target)
        {
            if (!ValidateTerm(source, target))
                return AddResult.Invalid;

            var trimmedSource = source.Trim();
            var trimmedTarget = target.Trim();

            await _writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var snapshot = GetTerms(guildId);
                var existingIndex = FindIndex(snapshot, trimmedSource);

                if (existingIndex < 0 && snapshot.Count >= MaxTermsPerGuild)
                    return AddResult.LimitReached;

                var canonicalSource = existingIndex >= 0 ? snapshot[existingIndex].Source : trimmedSource;

                // 先寫 DB 成功才整份替換記憶體陣列，讀取端不用等鎖也不會看到半套舊資料
                await _upsertDb(guildId, canonicalSource, trimmedTarget).ConfigureAwait(false);

                _terms[guildId] = existingIndex >= 0
                    ? ReplaceAt(snapshot, existingIndex, new TermEntry(canonicalSource, trimmedTarget))
                    : AppendTerm(snapshot, new TermEntry(trimmedSource, trimmedTarget));

                return existingIndex >= 0 ? AddResult.Updated : AddResult.Added;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task<bool> RemoveTermAsync(ulong guildId, string source)
        {
            if (string.IsNullOrWhiteSpace(source))
                return false;

            var trimmedSource = source.Trim();

            await _writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var snapshot = GetTerms(guildId);
                var existingIndex = FindIndex(snapshot, trimmedSource);
                var canonicalSource = existingIndex >= 0 ? snapshot[existingIndex].Source : trimmedSource;

                if (!await _deleteDb(guildId, canonicalSource).ConfigureAwait(false))
                    return false;

                if (existingIndex >= 0)
                    _terms[guildId] = RemoveAt(snapshot, existingIndex);

                return true;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public static bool ValidateTerm(string? source, string? target)
        {
            if (source is null || target is null)
                return false;

            var trimmedSource = source.Trim();
            var trimmedTarget = target.Trim();

            if (trimmedSource.Length is < 1 or > 50 || trimmedTarget.Length is < 1 or > 50)
                return false;

            if (trimmedSource.Contains('\n') || trimmedSource.Contains('\r')
                || trimmedTarget.Contains('\n') || trimmedTarget.Contains('\r'))
                return false;

            if (ContainsForbiddenTermContent(trimmedSource) || ContainsForbiddenTermContent(trimmedTarget))
                return false;

            return !string.Equals(trimmedSource, trimmedTarget, StringComparison.OrdinalIgnoreCase);
        }

        public static IReadOnlyList<string> MatchTerms(IReadOnlyList<TermEntry> terms, string maskedMessage)
        {
            if (terms.Count == 0 || string.IsNullOrEmpty(maskedMessage))
                return [];

            var lines = new List<string>(Math.Min(terms.Count, 20));
            foreach (var term in terms.OrderByDescending((x) => x.Source.Length))
            {
                if (ContainsTerm(maskedMessage, term.Source, term.SourceMatcher))
                    lines.Add($"{term.Source} → {term.Target}");
                else if (ContainsTerm(maskedMessage, term.Target, term.TargetMatcher))
                    lines.Add($"{term.Target} → {term.Source}");
                else
                    continue;

                if (lines.Count >= 20)
                    break;
            }

            return lines;
        }

        private static bool ContainsTerm(string maskedMessage, string term, Regex? matcher)
        {
            if (string.IsNullOrEmpty(term))
                return false;

            // ASCII 詞的邊界比對已在 TermEntry 建立時編譯好，這裡直接用
            if (matcher is not null)
                return matcher.IsMatch(maskedMessage);

            return maskedMessage.Contains(term, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsForbiddenTermContent(string term)
        {
            foreach (var needle in new[] { "⟦", "⟧", "<", ">", "→", "||" })
            {
                if (term.Contains(needle, StringComparison.Ordinal))
                    return true;
            }

            foreach (var needle in new[] { "http", "www.", "discord.gg", "@everyone", "@here" })
            {
                if (term.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // 詞表會進 <notes> 給模型看，內部代號或結構字元會讓譯法行冒充其他區塊
            return SpeakerLabelRegex().IsMatch(term);
        }

        [GeneratedRegex(@"(?<![A-Za-z0-9])U\d+(?![A-Za-z0-9])")]
        private static partial Regex SpeakerLabelRegex();

        private static int FindIndex(IReadOnlyList<TermEntry> terms, string source)
        {
            for (var i = 0; i < terms.Count; i++)
            {
                if (string.Equals(terms[i].Source, source, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        private static TermEntry[] ReplaceAt(IReadOnlyList<TermEntry> terms, int index, TermEntry entry)
        {
            var copy = terms.ToArray();
            copy[index] = entry;
            return copy;
        }

        private static TermEntry[] AppendTerm(IReadOnlyList<TermEntry> terms, TermEntry entry)
        {
            var copy = new TermEntry[terms.Count + 1];
            for (var i = 0; i < terms.Count; i++)
                copy[i] = terms[i];
            copy[^1] = entry;
            return copy;
        }

        private static TermEntry[] RemoveAt(IReadOnlyList<TermEntry> terms, int index)
        {
            var copy = new TermEntry[terms.Count - 1];
            var targetIndex = 0;
            for (var i = 0; i < terms.Count; i++)
            {
                if (i == index)
                    continue;
                copy[targetIndex++] = terms[i];
            }
            return copy;
        }

        private static async Task UpsertDbAsync(ulong guildId, string source, string target)
        {
            using var db = new SupportContext();
            var terms = db.TranslateTerm.Where((x) => x.GuildId == guildId).ToList();
            var existing = terms.FirstOrDefault((x) => string.Equals(x.Source, source, StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                db.TranslateTerm.Add(new TranslateTerm
                {
                    GuildId = guildId,
                    Source = source,
                    Target = target
                });
            }
            else
            {
                existing.Target = target;
                db.TranslateTerm.Update(existing);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        private static async Task<bool> DeleteDbAsync(ulong guildId, string source)
        {
            using var db = new SupportContext();
            var terms = db.TranslateTerm.Where((x) => x.GuildId == guildId).ToList();
            var existing = terms.FirstOrDefault((x) => string.Equals(x.Source, source, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
                return false;

            db.TranslateTerm.Remove(existing);
            await db.SaveChangesAsync().ConfigureAwait(false);
            return true;
        }
    }
}
