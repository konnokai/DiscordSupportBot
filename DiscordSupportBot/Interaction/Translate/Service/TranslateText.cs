using DiscordSupportBot.HttpClients;
using System.Text.RegularExpressions;

namespace DiscordSupportBot.Interaction.Translate.Service
{
    public enum LocalLanguage
    {
        Zh,
        Ja,
        Ko,
        Other
    }

    public static partial class TranslateText
    {
        public static (string Masked, List<string> Tokens) Mask(string content)
        {
            var tokens = new List<string>();
            if (string.IsNullOrEmpty(content))
                return (string.Empty, tokens);

            string Replace(Match match)
            {
                tokens.Add(match.Value);
                return $"⟦{tokens.Count - 1}⟧";
            }

            // 程式碼區塊要先遮，避免裡面的網址或 mention 被分開遮住
            var masked = CodeBlockRegex().Replace(content, Replace);
            masked = InlineCodeRegex().Replace(masked, Replace);
            masked = UrlRegex().Replace(masked, Replace);
            masked = DiscordTokenRegex().Replace(masked, Replace);
            masked = EveryoneHereRegex().Replace(masked, Replace);
            return (masked, tokens);
        }

        public static string? Unmask(string output, IReadOnlyList<string> tokens)
        {
            if (output is null)
                return null;

            // 模型多寫、少寫或重複佔位符都代表譯文結構不可信，⟦00⟧ 這種補零寫法不是合法佔位符
            foreach (var extra in PlaceholderRegex().Matches(output).Cast<Match>())
            {
                if (!int.TryParse(extra.Value[1..^1], out var index) || index < 0 || index >= tokens.Count
                    || extra.Value != $"⟦{index}⟧")
                    return null;
            }

            for (var i = 0; i < tokens.Count; i++)
            {
                var placeholder = $"⟦{i}⟧";
                if (CountOccurrences(output, placeholder) != 1)
                    return null;
            }

            // 一次掃描替換，避免原文 token 裡的佔位符文字被後面的替換誤傷
            return PlaceholderRegex().Replace(output, (match) =>
            {
                var index = int.Parse(match.Value[1..^1]);
                return tokens[index];
            });
        }

        public static bool ValidateOutput(string? output, string masked)
        {
            if (string.IsNullOrWhiteSpace(output))
                return false;

            // 網址已被遮住，譯文出現 http 代表模型自行編造連結
            if (output.Contains("http", StringComparison.OrdinalIgnoreCase))
                return false;

            // mention 與頻道刷屏詞在原文已被遮住，譯文出現原始 token 代表模型自行編造
            if (DiscordTokenRegex().IsMatch(output) || EveryoneHereRegex().IsMatch(output))
                return false;

            // 輸入結構標籤不屬於譯文，結束標籤或標籤內的空白同樣代表模型把語境當成要翻譯的內容
            if (StructureTagOutputRegex().IsMatch(output)
                || output.Contains("speaker=", StringComparison.OrdinalIgnoreCase))
                return false;

            // 說話者代號是內部標記，原文沒有的代號出現在譯文代表模型把代號寫進正文
            var maskedLabels = SpeakerLabelRegex().Matches(masked).Select((x) => x.Value).ToHashSet();
            if (SpeakerLabelRegex().Matches(output).Cast<Match>().Any((x) => !maskedLabels.Contains(x.Value)))
                return false;

            // 邀請連結與 www 網址同理，除非原文 masked 本來就帶有同樣的東西
            foreach (var needle in new[] { "www.", "discord.gg/", "discord.com/invite" })
            {
                if (output.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    && !masked.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (output.Length > masked.Length * 4 + 50)
                return false;

            if (string.Equals(output.Trim(), masked.Trim(), StringComparison.Ordinal))
                return false;

            return true;
        }

        public static string ApplySpoiler(string original, string translated)
        {
            var originalCount = CountOccurrences(original, "||");
            if (originalCount == 0)
                return translated;

            var translatedCount = CountOccurrences(translated, "||");
            return translatedCount == originalCount ? translated : $"||{translated}||";
        }

        public static int CountLetters(string masked)
        {
            if (string.IsNullOrEmpty(masked))
                return 0;

            var withoutPlaceholders = PlaceholderRegex().Replace(masked, string.Empty);
            return LetterRegex().Matches(withoutPlaceholders).Count;
        }

        public static LocalLanguage DetectLocal(string masked)
        {
            if (string.IsNullOrEmpty(masked))
                return LocalLanguage.Other;

            var withoutPlaceholders = PlaceholderRegex().Replace(masked, string.Empty);
            var letterCount = LetterRegex().Matches(withoutPlaceholders).Count;
            if (letterCount == 0)
                return LocalLanguage.Other;

            var kanaCount = 0;
            var hangulCount = 0;
            var chineseCount = 0;
            foreach (var ch in withoutPlaceholders)
            {
                if (IsKana(ch))
                    kanaCount++;
                else if (IsHangul(ch))
                    hangulCount++;
                else if (IsChinese(ch))
                    chineseCount++;
            }

            // 單一外來字形不足以判定語言，須達數量與比例門檻才算日文或韓文
            if (kanaCount >= 2 && kanaCount * 10 >= letterCount)
                return LocalLanguage.Ja;
            if (hangulCount >= 2 && hangulCount * 10 >= letterCount)
                return LocalLanguage.Ko;

            return chineseCount * 2 >= letterCount ? LocalLanguage.Zh : LocalLanguage.Other;
        }

        public static TranslateDirection? Decide(JevResult? jev, string masked)
        {
            var local = DetectLocal(masked);

            if (jev is null || jev.Status == JevStatus.Failed)
                return FromLocal(local);

            if (jev.Status == JevStatus.Unauthorized)
                return null;

            var lang = jev.Lang?.Trim().ToLowerInvariant();
            if (lang == "none" || jev.Worth < 0.3)
                return null;

            // Jev 說中文但本地看到假名或諺文時，信任本地字形避免翻錯方向
            if (lang == "zh" && local is LocalLanguage.Ja or LocalLanguage.Ko)
                return TranslateDirection.ToZhTw;

            return lang == "zh" ? TranslateDirection.ToEn : TranslateDirection.ToZhTw;
        }

        private static TranslateDirection FromLocal(LocalLanguage local)
            => local == LocalLanguage.Zh ? TranslateDirection.ToEn : TranslateDirection.ToZhTw;

        public static bool IsTooLong(string original, string masked)
        {
            if (original is null)
                return true;

            // 先用本地判斷估方向，長度檢查要在呼叫 Jev 前完成
            return DetectLocal(masked) == LocalLanguage.Zh
                ? original.Length > 500
                : original.Length > 1000;
        }

        private static bool IsKana(char ch)
            // ・與 ー常出現在中文譯名或借詞裡，單獨不當日文證據
            => ch != '\u30FB' && ch != '\u30FC'
                && ((ch >= '\u3040' && ch <= '\u30FF')
                    || (ch >= '\u31F0' && ch <= '\u31FF')
                    || (ch >= '\uFF66' && ch <= '\uFF9F'));

        private static bool IsHangul(char ch)
            => (ch >= '\uAC00' && ch <= '\uD7AF')
                || (ch >= '\u1100' && ch <= '\u11FF')
                || (ch >= '\u3130' && ch <= '\u318F');

        private static bool IsChinese(char ch)
            => (ch >= '\u3400' && ch <= '\u4DBF')
                || (ch >= '\u4E00' && ch <= '\u9FFF');

        private static int CountOccurrences(string text, string value)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(value))
                return 0;

            var count = 0;
            var index = 0;
            while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += value.Length;
            }
            return count;
        }

        [GeneratedRegex(@"```[\s\S]*?```")]
        private static partial Regex CodeBlockRegex();

        [GeneratedRegex(@"`[^`\n]+`")]
        private static partial Regex InlineCodeRegex();

        [GeneratedRegex(@"https?://\S+")]
        private static partial Regex UrlRegex();

        [GeneratedRegex(@"<(?:@!?\d+|@&\d+|#\d+|a?:[A-Za-z0-9_]+:\d+|t:\d+(?::[a-zA-Z])?|/[^>]*:\d+)>")]
        private static partial Regex DiscordTokenRegex();

        [GeneratedRegex(@"@(everyone|here)\b")]
        private static partial Regex EveryoneHereRegex();

        [GeneratedRegex(@"⟦\d+⟧")]
        private static partial Regex PlaceholderRegex();

        [GeneratedRegex(@"\p{L}")]
        private static partial Regex LetterRegex();

        // 中文字在 .NET 算 \w，\b 會讓「U2說」漏抓，改用英數前後界線判斷
        [GeneratedRegex(@"(?<![A-Za-z0-9])U\d+(?![A-Za-z0-9])")]
        private static partial Regex SpeakerLabelRegex();

        [GeneratedRegex(@"</?\s*(context|notes|message)\b", RegexOptions.IgnoreCase)]
        private static partial Regex StructureTagOutputRegex();
    }
}
