using DiscordSupportBot.Interaction.Translate.Service;

namespace DiscordSupportBot.Tests;

public class TranslateTermTests
{
    [Theory]
    [InlineData("貓", "cat", true)]
    [InlineData("", "cat", false)]
    [InlineData("cat", "", false)]
    [InlineData("a\nb", "cat", false)]
    [InlineData("cat", "CAT", false)]
    [InlineData("cat ", "cat", false)]
    public void ValidateTerm_BasicCases(string source, string target, bool expected)
    {
        Assert.Equal(expected, TranslateTermStore.ValidateTerm(source, target));
    }

    [Theory]
    [InlineData("⟦貓⟧", "cat")]
    [InlineData("<貓>", "cat")]
    [InlineData("貓→cat", "dog")]
    [InlineData("||貓||", "cat")]
    [InlineData("cat", "https://x")]
    [InlineData("www.x", "cat")]
    [InlineData("貓", "discord.gg/abc")]
    [InlineData("@everyone", "cat")]
    [InlineData("貓", "@here")]
    [InlineData("U1", "cat")]
    [InlineData("貓", "U2說")]
    public void ValidateTerm_ForbiddenContent_IsRejected(string source, string target)
    {
        Assert.False(TranslateTermStore.ValidateTerm(source, target));
    }

    [Fact]
    public void ValidateTerm_LengthBoundaries()
    {
        var fifty = new string('a', 50);
        var fiftyOne = new string('a', 51);

        Assert.True(TranslateTermStore.ValidateTerm(fifty, "cat"));
        Assert.False(TranslateTermStore.ValidateTerm(fiftyOne, "cat"));
        Assert.False(TranslateTermStore.ValidateTerm("cat", fiftyOne));
        Assert.False(TranslateTermStore.ValidateTerm("   ", "cat"));
    }

    [Fact]
    public void MatchTerms_ChineseSourceHit_ReturnsForwardLine()
    {
        var terms = new List<TermEntry> { new("打王", "raid") };

        var lines = TranslateTermStore.MatchTerms(terms, "今天打王嗎");

        Assert.Equal(["打王 → raid"], lines);
    }

    [Fact]
    public void MatchTerms_EnglishTargetHit_ReturnsReverseLine()
    {
        var terms = new List<TermEntry> { new("貓", "cat") };

        var lines = TranslateTermStore.MatchTerms(terms, "I love Cat");

        Assert.Equal(["cat → 貓"], lines);
    }

    [Fact]
    public void MatchTerms_AsciiTermDoesNotMatchInsideWord()
    {
        var terms = new List<TermEntry> { new("貓", "cat") };

        Assert.Empty(TranslateTermStore.MatchTerms(terms, "category"));
    }

    [Fact]
    public void MatchTerms_AsciiTermMatchesBeforePunctuation()
    {
        var terms = new List<TermEntry> { new("貓", "cat") };

        Assert.Equal(["cat → 貓"], TranslateTermStore.MatchTerms(terms, "Cat!"));
    }

    [Fact]
    public void MatchTerms_LongerSourceFirst()
    {
        var terms = new List<TermEntry>
        {
            new("打", "hit"),
            new("打王", "raid")
        };

        var lines = TranslateTermStore.MatchTerms(terms, "打王");

        Assert.Equal(["打王 → raid", "打 → hit"], lines);
    }

    [Fact]
    public void MatchTerms_TruncatesToTwentyLines()
    {
        var terms = Enumerable.Range(1, 25)
            .Select((i) => new TermEntry($"詞{i}", $"term{i}"))
            .ToList();
        var masked = string.Join(" ", terms.Select((x) => x.Source));

        var lines = TranslateTermStore.MatchTerms(terms, masked);

        Assert.Equal(20, lines.Count);
    }

    [Fact]
    public void MatchTerms_NoHit_ReturnsEmpty()
    {
        var terms = new List<TermEntry> { new("打王", "raid") };

        Assert.Empty(TranslateTermStore.MatchTerms(terms, "今天休息"));
    }

    private sealed class FakeDb
    {
        public List<TermEntry> Terms { get; } = [];
        public int UpsertCalls { get; private set; }
        public int DeleteCalls { get; private set; }

        public Task Upsert(ulong guildId, string source, string target)
        {
            UpsertCalls++;
            var index = Terms.FindIndex((x) => string.Equals(x.Source, source, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                Terms[index] = new TermEntry(Terms[index].Source, target);
            else
                Terms.Add(new TermEntry(source, target));
            return Task.CompletedTask;
        }

        public Task<bool> Delete(ulong guildId, string source)
        {
            DeleteCalls++;
            var index = Terms.FindIndex((x) => string.Equals(x.Source, source, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return Task.FromResult(false);
            Terms.RemoveAt(index);
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task Store_Add_ReplacesSnapshotWithoutMutatingPreviousArray()
    {
        var db = new FakeDb();
        var store = new TranslateTermStore(db.Upsert, db.Delete);
        var before = store.GetTerms(1);

        var result = await store.AddOrUpdateTermAsync(1, "貓", "cat");

        Assert.Equal(TranslateTermStore.AddResult.Added, result);
        Assert.Empty(before);
        Assert.Equal([new TermEntry("貓", "cat")], store.GetTerms(1));
    }

    [Fact]
    public async Task Store_UpdateIsCaseInsensitiveAndKeepsSourceCasing()
    {
        var db = new FakeDb();
        var store = new TranslateTermStore(db.Upsert, db.Delete);
        await store.AddOrUpdateTermAsync(1, "Cat", "貓");

        var result = await store.AddOrUpdateTermAsync(1, "cat", "貓咪");

        Assert.Equal(TranslateTermStore.AddResult.Updated, result);
        Assert.Equal([new TermEntry("Cat", "貓咪")], store.GetTerms(1));
        Assert.Equal([new TermEntry("Cat", "貓咪")], db.Terms);
    }

    [Fact]
    public async Task Store_Invalid_DoesNotCallDb()
    {
        var db = new FakeDb();
        var store = new TranslateTermStore(db.Upsert, db.Delete);

        var result = await store.AddOrUpdateTermAsync(1, "cat", "CAT");

        Assert.Equal(TranslateTermStore.AddResult.Invalid, result);
        Assert.Equal(0, db.UpsertCalls);
        Assert.Empty(store.GetTerms(1));
    }

    [Fact]
    public async Task Store_LimitReachedForNewButUpdateStillWorks()
    {
        var db = new FakeDb();
        db.Terms.AddRange(Enumerable.Range(1, 100).Select((i) => new TermEntry($"詞{i}", $"term{i}")));
        var initial = new Dictionary<ulong, TermEntry[]>
        {
            [1] = db.Terms.ToArray()
        };
        var store = new TranslateTermStore(db.Upsert, db.Delete, initial);

        Assert.Equal(TranslateTermStore.AddResult.LimitReached, await store.AddOrUpdateTermAsync(1, "新詞", "new"));
        Assert.Equal(0, db.UpsertCalls);

        Assert.Equal(TranslateTermStore.AddResult.Updated, await store.AddOrUpdateTermAsync(1, "詞1", "updated"));
        Assert.Equal("updated", store.GetTerms(1).First((x) => x.Source == "詞1").Target);
    }

    [Fact]
    public async Task Store_RemoveIsCaseInsensitive()
    {
        var db = new FakeDb();
        var store = new TranslateTermStore(db.Upsert, db.Delete);
        await store.AddOrUpdateTermAsync(1, "Cat", "貓");

        Assert.True(await store.RemoveTermAsync(1, "cat"));
        Assert.Empty(store.GetTerms(1));
        Assert.Empty(db.Terms);
        Assert.False(await store.RemoveTermAsync(1, "cat"));
    }

    [Fact]
    public async Task Store_DbFailure_LeavesMemoryUnchanged()
    {
        var store = new TranslateTermStore(
            (guildId, source, target) => throw new InvalidOperationException("db down"),
            (guildId, source) => Task.FromResult(true));

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddOrUpdateTermAsync(1, "貓", "cat"));

        Assert.Empty(store.GetTerms(1));
    }
}
