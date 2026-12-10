using System.Text.RegularExpressions;

namespace DiscordSupportBot.Interaction.Translate.Service
{
    public sealed record ContextEntry(ulong AuthorId, string Content, bool IsReplyTarget);

    public sealed record ContextCandidate(
        ulong MessageId,
        ulong AuthorId,
        string Content,
        DateTimeOffset Timestamp,
        MessageSource Source,
        bool IsBot);

    public static partial class TranslateContext
    {
        public static List<ContextEntry> SelectContextEntries(
            IReadOnlyList<ContextCandidate> candidates,
            ContextCandidate? replyTarget,
            DateTimeOffset enabledAt,
            DateTimeOffset originalTimestamp)
        {
            var selected = candidates
                .Where((x) => IsValidContextCandidate(x, enabledAt, originalTimestamp))
                .TakeLast(5)
                .ToList();

            var entries = selected
                .Select((x) => new ContextEntry(x.AuthorId, GeneralizeForContext(x.Content), false))
                .ToList();

            if (replyTarget is not null && IsValidReplyTarget(replyTarget, enabledAt))
            {
                var existingIndex = selected.FindIndex((x) => x.MessageId == replyTarget.MessageId);
                if (existingIndex >= 0)
                {
                    entries[existingIndex] = entries[existingIndex] with { IsReplyTarget = true };
                }
                else
                {
                    // 被回覆者依時間插入而不是固定最前，否則舊到新的語境順序會被打亂
                    var entry = new ContextEntry(replyTarget.AuthorId, GeneralizeForContext(replyTarget.Content), true);
                    var insertIndex = selected.FindIndex((x) => x.Timestamp > replyTarget.Timestamp);
                    if (insertIndex < 0)
                        entries.Add(entry);
                    else
                        entries.Insert(insertIndex, entry);
                }
            }

            return entries;
        }

        private static bool IsValidContextCandidate(ContextCandidate candidate, DateTimeOffset enabledAt, DateTimeOffset originalTimestamp)
        {
            if (candidate.Source != MessageSource.User || candidate.IsBot)
                return false;
            if (string.IsNullOrWhiteSpace(candidate.Content) || candidate.Content.StartsWith("!!!", StringComparison.Ordinal))
                return false;
            if (candidate.Timestamp < enabledAt)
                return false;
            if (candidate.Timestamp < originalTimestamp.AddMinutes(-10) || candidate.Timestamp > originalTimestamp)
                return false;

            // 前文只給語境，湊不到兩個字母的訊息沒有可用的語意
            return TranslateText.CountLetters(GeneralizeForContext(candidate.Content)) >= 2;
        }

        private static bool IsValidReplyTarget(ContextCandidate candidate, DateTimeOffset enabledAt)
        {
            if (candidate.Source != MessageSource.User || candidate.IsBot)
                return false;
            if (string.IsNullOrWhiteSpace(candidate.Content) || candidate.Content.StartsWith("!!!", StringComparison.Ordinal))
                return false;
            if (candidate.Timestamp < enabledAt)
                return false;

            // 被回覆者與一般前文用同一門檻，避免指令或只有表情的內容冒充語境
            return TranslateText.CountLetters(GeneralizeForContext(candidate.Content)) >= 2;
        }

        public static ContextCandidate? ResolveReplyTarget(
            ulong referencedAuthorId,
            ulong botId,
            ulong? referenceMessageId,
            ContextCandidate referenced,
            Func<ulong, ContextCandidate?> lookup)
        {
            if (referencedAuthorId != botId)
                return referenced;

            if (referenceMessageId is null)
                return null;

            return lookup(referenceMessageId.Value);
        }

        public static string GeneralizeForContext(string content)
        {
            if (string.IsNullOrEmpty(content))
                return string.Empty;

            var result = content;
            // 前文一行一則，換行若保留會讓內容偽造成下一位說話者的發言
            result = NewlineRegex().Replace(result, " / ");
            result = CodeBlockRegex().Replace(result, "[code]");
            result = InlineCodeRegex().Replace(result, "[code]");
            result = UrlRegex().Replace(result, "[link]");
            result = EmojiRegex().Replace(result, "[emoji]");
            result = TimeRegex().Replace(result, "[time]");
            result = MentionRegex().Replace(result, "[mention]");
            result = EveryoneHereRegex().Replace(result, "[mention]");
            result = result.Replace("⟦", "[").Replace("⟧", "]");
            result = EscapeStructureTags(result);

            if (result.Length > 200)
            {
                result = result[..200];
                // 截斷點不能把 surrogate pair 切一半，否則字串會帶著孤立的 high surrogate
                if (char.IsHighSurrogate(result[^1]))
                    result = result[..199];
            }

            return result;
        }

        public static string EscapeStructureTags(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            // 只跳脫會破壞外層結構的標籤，其他小於號如愛心 <3 要原樣保留
            return StructureTagRegex().Replace(text, "‹");
        }

        public static (Dictionary<ulong, string> Labels, string CurrentLabel) AssignSpeakerLabels(
            IReadOnlyList<ContextEntry> entries, ulong currentAuthorId)
        {
            var labels = new Dictionary<ulong, string>();
            foreach (var entry in entries)
            {
                if (!labels.ContainsKey(entry.AuthorId))
                    labels[entry.AuthorId] = $"U{labels.Count + 1}";
            }

            if (!labels.TryGetValue(currentAuthorId, out var currentLabel))
            {
                currentLabel = $"U{labels.Count + 1}";
                labels[currentAuthorId] = currentLabel;
            }

            return (labels, currentLabel);
        }

        public static List<string> BuildContextLines(IReadOnlyList<ContextEntry> entries, IReadOnlyDictionary<ulong, string> labels)
        {
            return entries
                .Select((x) => $"{labels[x.AuthorId]}{(x.IsReplyTarget ? "（被回覆）" : string.Empty)}: {x.Content}")
                .ToList();
        }

        public static string BuildUserContent(
            IReadOnlyList<string> contextLines, string? notes, string maskedMessage, string speakerLabel)
        {
            var blocks = new List<string>();

            if (!string.IsNullOrWhiteSpace(notes))
                blocks.Add($"<notes>\n{notes}\n</notes>");

            if (contextLines.Count > 0)
                blocks.Add($"<context>\n{string.Join('\n', contextLines)}\n</context>");

            // 目前訊息的遮蔽文字先跳脫結構標籤，避免原文偽造結束標籤吃掉外層格式
            blocks.Add($"<message speaker=\"{speakerLabel}\">{EscapeStructureTags(maskedMessage)}</message>");

            return string.Join('\n', blocks);
        }

        [GeneratedRegex(@"\r?\n")]
        private static partial Regex NewlineRegex();

        [GeneratedRegex(@"```[\s\S]*?```")]
        private static partial Regex CodeBlockRegex();

        [GeneratedRegex(@"`[^`\n]+`")]
        private static partial Regex InlineCodeRegex();

        [GeneratedRegex(@"https?://\S+")]
        private static partial Regex UrlRegex();

        [GeneratedRegex(@"<a?:[A-Za-z0-9_]+:\d+>")]
        private static partial Regex EmojiRegex();

        [GeneratedRegex(@"<t:\d+(?::[a-zA-Z])?>")]
        private static partial Regex TimeRegex();

        [GeneratedRegex(@"<(?:@!?\d+|@&\d+|#\d+|/[^>]*:\d+)>")]
        private static partial Regex MentionRegex();

        [GeneratedRegex(@"@(everyone|here)\b")]
        private static partial Regex EveryoneHereRegex();

        [GeneratedRegex(@"<(?=/?(?:message|context|notes))", RegexOptions.IgnoreCase)]
        private static partial Regex StructureTagRegex();
    }
}
