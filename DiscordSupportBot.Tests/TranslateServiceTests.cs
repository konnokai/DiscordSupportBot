using Newtonsoft.Json;
using DiscordSupportBot.HttpClients;
using DiscordSupportBot.Interaction.Translate;
using DiscordSupportBot.Interaction.Translate.Service;

namespace DiscordSupportBot.Tests;

public class TranslateServiceTests
{
    [Theory]
    [InlineData("看 https://example.com/a?b=1 好嗎")]
    [InlineData("<@123> 明天打王")]
    [InlineData("<@!123> 明天打王")]
    [InlineData("<@&456> 明天打王")]
    [InlineData("<#789> 明天打王")]
    [InlineData("<a:x:1> 明天打王")]
    [InlineData("<:x:1> 明天打王")]
    [InlineData("<t:1:R> 見")]
    [InlineData("</poll question:123> 投票")]
    [InlineData("```code\nhello``` 中文訊息")]
    [InlineData("`inline code` 中文訊息")]
    [InlineData("@everyone 集合打王")]
    [InlineData("@here 集合打王")]
    public void Mask_ThenUnmask_RoundTrips(string content)
    {
        var (masked, tokens) = TranslateText.Mask(content);

        Assert.NotEmpty(tokens);
        Assert.Equal(content, TranslateText.Unmask(masked, tokens));
    }

    [Fact]
    public void Mask_ReplacesUrlMentionAndCodeWithPlaceholders()
    {
        var (masked, tokens) = TranslateText.Mask("看 `code` https://example.com <@123> 明天打王");

        Assert.Equal(["`code`", "https://example.com", "<@123>"], tokens);
        Assert.Equal("看 ⟦0⟧ ⟦1⟧ ⟦2⟧ 明天打王", masked);
    }

    [Fact]
    public void Unmask_MissingPlaceholder_ReturnsNull()
    {
        var (_, tokens) = TranslateText.Mask("看 https://example.com 好嗎");

        Assert.Null(TranslateText.Unmask("看 好嗎", tokens));
    }

    [Fact]
    public void Unmask_DuplicatePlaceholder_ReturnsNull()
    {
        var (_, tokens) = TranslateText.Mask("看 https://example.com 好嗎");

        Assert.Null(TranslateText.Unmask("看 ⟦0⟧ ⟦0⟧ 好嗎", tokens));
    }

    [Fact]
    public void Unmask_ZeroPaddedPlaceholder_ReturnsNull()
    {
        var (_, tokens) = TranslateText.Mask("看 https://example.com 好嗎");

        Assert.Null(TranslateText.Unmask("看 ⟦0⟧ ⟦00⟧ 好嗎", tokens));
    }

    [Fact]
    public void Unmask_OriginalContainsLiteralPlaceholder_ReturnsNull()
    {
        var (masked, tokens) = TranslateText.Mask("⟦0⟧ 看 https://example.com 好嗎");

        Assert.Null(TranslateText.Unmask(masked, tokens));
    }

    [Fact]
    public void ValidateOutput_OutputContainingHttp_IsRejected()
    {
        Assert.False(TranslateText.ValidateOutput("see https://evil.example now", "日本語のテキスト"));
    }

    [Fact]
    public void ValidateOutput_TooLong_IsRejected()
    {
        var masked = "短い";
        var output = string.Concat(Enumerable.Repeat("あ", masked.Length * 4 + 51));

        Assert.False(TranslateText.ValidateOutput(output, masked));
    }

    [Fact]
    public void ValidateOutput_SameAsMasked_IsRejected()
    {
        Assert.False(TranslateText.ValidateOutput("  日本語のテキスト  ", "日本語のテキスト"));
    }

    [Fact]
    public void ValidateOutput_ValidTranslation_IsAccepted()
    {
        Assert.True(TranslateText.ValidateOutput("這是一句譯文", "これは日本語です"));
    }

    [Theory]
    [InlineData("trans <@123> text")]
    [InlineData("trans @everyone text")]
    [InlineData("trans www.x.com text")]
    [InlineData("trans discord.gg/abc text")]
    [InlineData("trans discord.com/invite/abc text")]
    public void ValidateOutput_OutputContainingFabricatedTokenOrInvite_IsRejected(string output)
    {
        Assert.False(TranslateText.ValidateOutput(output, "日本語のテキストです"));
    }

    [Fact]
    public void ApplySpoiler_TranslationLostSpoiler_WrapsWholeText()
    {
        Assert.Equal("||the secret||", TranslateText.ApplySpoiler("||秘密||", "the secret"));
    }

    [Fact]
    public void ApplySpoiler_SpoilerCountMatches_KeepsText()
    {
        Assert.Equal("||the secret||", TranslateText.ApplySpoiler("||秘密||", "||the secret||"));
        Assert.Equal("plain", TranslateText.ApplySpoiler("沒有暴雷", "plain"));
    }

    [Theory]
    [InlineData("今天打王打了三小時", LocalLanguage.Zh)]
    [InlineData("明日のイベント何時から?", LocalLanguage.Ja)]
    [InlineData("明日のイベント何時から？", LocalLanguage.Ja)]
    [InlineData("안녕하세요", LocalLanguage.Ko)]
    [InlineData("Anyone up for raids tonight?", LocalLanguage.Other)]
    [InlineData("這個好吃の", LocalLanguage.Zh)]
    [InlineData("哈利・波特", LocalLanguage.Zh)]
    public void DetectLocal_DetectsLanguage(string masked, LocalLanguage expected)
    {
        Assert.Equal(expected, TranslateText.DetectLocal(masked));
    }

    [Theory]
    [InlineData("😂😂")]
    [InlineData("<@123>")]
    [InlineData("123!!")]
    public void CountLetters_TooFewLetters_IsSkipped(string content)
    {
        var (masked, _) = TranslateText.Mask(content);

        Assert.True(TranslateText.CountLetters(masked) < 2);
    }

    [Fact]
    public void ParseJev_ValidJson_ReturnsZhAndWorth()
    {
        var result = CommandCodeClient.ParseJev("""
            {"model":"typesafe/jev","answers":{"lang":{"type":"choice","choice":"zh","confidence":0.99,"probabilities":{"ja":0,"ko":0,"en":0,"zh":0.99,"none":0,"other":0.01}},"worth":{"type":"noul","noul":0.85}},"usage":{"input_tokens":442,"output_tokens":76}}
            """);

        Assert.Equal(JevStatus.Success, result.Status);
        Assert.Equal("zh", result.Lang);
        Assert.Equal(0.85, result.Worth);
    }

    [Theory]
    [InlineData("""{"answers":{"lang":{"choice":"fr"},"worth":{"noul":0.9}}}""")]
    [InlineData("""{"answers":{"lang":{"choice":"zh"},"worth":{"noul":1.5}}}""")]
    [InlineData("""{"answers":{"lang":{"choice":"zh"},"worth":{"noul":NaN}}}""")]
    [InlineData("""{}""")]
    [InlineData("""{"answers":{"lang":{"choice":"zh"}}}""")]
    public void ParseJev_Invalid_ReturnsFailed(string json)
    {
        Assert.Equal(JevStatus.Failed, CommandCodeClient.ParseJev(json).Status);
    }

    [Fact]
    public void Decide_None_ReturnsNull()
    {
        var jev = new JevResult(JevStatus.Success, "none", 0.9);

        Assert.Null(TranslateText.Decide(jev, "今天打王打了三小時"));
    }

    [Fact]
    public void Decide_LowWorth_ReturnsNull()
    {
        var jev = new JevResult(JevStatus.Success, "ja", 0.09);

        Assert.Null(TranslateText.Decide(jev, "明日のイベント何時から？"));
    }

    [Fact]
    public void Decide_Zh_ReturnsToEn()
    {
        var jev = new JevResult(JevStatus.Success, "zh", 0.85);

        Assert.Equal(TranslateDirection.ToEn, TranslateText.Decide(jev, "今天打王打了三小時"));
    }

    [Fact]
    public void Decide_Ja_ReturnsToZhTw()
    {
        var jev = new JevResult(JevStatus.Success, "ja", 0.85);

        Assert.Equal(TranslateDirection.ToZhTw, TranslateText.Decide(jev, "明日のイベント何時から？"));
    }

    [Fact]
    public void Decide_JevSaysZhButKanaExists_ReturnsToZhTw()
    {
        var jev = new JevResult(JevStatus.Success, "zh", 0.85);

        Assert.Equal(TranslateDirection.ToZhTw, TranslateText.Decide(jev, "明日のイベント何時から？"));
    }

    [Fact]
    public void Decide_Failed_UsesLocalRules()
    {
        var failed = new JevResult(JevStatus.Failed, null, 0);

        Assert.Equal(TranslateDirection.ToEn, TranslateText.Decide(failed, "今天打王打了三小時"));
        Assert.Equal(TranslateDirection.ToZhTw, TranslateText.Decide(failed, "明日のイベント何時から？"));
        Assert.Equal(TranslateDirection.ToZhTw, TranslateText.Decide(failed, "Anyone up for raids tonight?"));
    }

    [Fact]
    public void BuildChatRequest_ToEn_UsesEnglishPrompt()
    {
        var request = CommandCodeClient.BuildChatRequest(TranslateDirection.ToEn, "今天打王");
        var json = JsonConvert.SerializeObject(request);

        Assert.Contains("\"model\":\"deepseek/deepseek-v4.1-flash\"", json);
        Assert.Contains("\"reasoning_effort\":\"low\"", json);
        Assert.Equal(TranslatePrompts.ToEn, request.Messages[0].Content);
        Assert.Equal("今天打王", request.Messages[1].Content);
    }

    [Fact]
    public void BuildChatRequest_ToZhTw_UsesZhTwPrompt()
    {
        var request = CommandCodeClient.BuildChatRequest(TranslateDirection.ToZhTw, "hello world");
        var json = JsonConvert.SerializeObject(request);

        Assert.Contains("\"model\":\"deepseek/deepseek-v4.1-flash\"", json);
        Assert.Contains("\"reasoning_effort\":\"low\"", json);
        Assert.Equal(TranslatePrompts.ToZhTw, request.Messages[0].Content);
    }

    [Fact]
    public void ParseChat_Valid_ReturnsContent()
    {
        var json = """{"choices":[{"message":{"content":"hello","reasoning_content":"ignored"},"finish_reason":"stop"}]}""";

        Assert.Equal("hello", CommandCodeClient.ParseChat(json));
    }

    [Fact]
    public void ParseChat_DateLikeContent_KeepsOriginalText()
    {
        var json = """{"choices":[{"message":{"content":"2026-12-10T08:00:00Z"},"finish_reason":"stop"}]}""";

        Assert.Equal("2026-12-10T08:00:00Z", CommandCodeClient.ParseChat(json));
    }

    [Theory]
    [InlineData("""{"choices":[{"message":{"content":"hello"},"finish_reason":"length"}]}""")]
    [InlineData("""{"choices":[{"message":{"content":null},"finish_reason":"stop"}]}""")]
    public void ParseChat_Invalid_ReturnsNull(string json)
    {
        Assert.Null(CommandCodeClient.ParseChat(json));
    }

    [Fact]
    public void BuildJevRequest_EscapesStateAndWrapsMessage()
    {
        var request = CommandCodeClient.BuildJevRequest("<b> & <script>");

        Assert.Equal("typesafe/jev", request.Model);
        Assert.Equal("<message>‹b› ＆ ‹script›</message>", request.State);
        Assert.Contains("lang", request.Questions.Keys);
        Assert.Contains("worth", request.Questions.Keys);
    }

    [Fact]
    public void TranslateInflight_BeginThenMarkDeleted_CompleteReturnsTrue()
    {
        var inflight = new TranslateInflight();
        inflight.Begin(100);

        Assert.True(inflight.TryMarkDeleted(100));
        Assert.True(inflight.Complete(100));
    }

    [Fact]
    public void TranslateInflight_BeginThenComplete_TryMarkDeletedReturnsFalseAndLeavesNoEntry()
    {
        var inflight = new TranslateInflight();
        inflight.Begin(200);

        Assert.False(inflight.Complete(200));
        Assert.False(inflight.TryMarkDeleted(200));
        Assert.False(inflight.IsDeleted(200));
        Assert.False(inflight.Complete(200));
    }

    [Theory]
    [InlineData("今天打王打了三小時", 501, true)]
    [InlineData("Anyone up for raids tonight?", 1001, true)]
    [InlineData("今天打王打了三小時", 500, false)]
    public void IsTooLong_AppliesDirectionLimit(string sample, int length, bool expected)
    {
        var original = string.Concat(Enumerable.Repeat(sample, length / Math.Max(1, sample.Length) + 1))[..length];
        var (masked, _) = TranslateText.Mask(original);

        Assert.Equal(expected, TranslateText.IsTooLong(original, masked));
    }
}
