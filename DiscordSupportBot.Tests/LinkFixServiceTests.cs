using Discord;
using DiscordSupportBot.Interaction.LinkFix;
using DiscordSupportBot.Interaction.LinkFix.Service;

namespace DiscordSupportBot.Tests;

public class LinkFixServiceTests
{
    [Theory]
    [InlineData("https://a.com/x", false)]
    [InlineData("||https://a.com/x||", true)]
    [InlineData("前文 ||https://a.com/x||", true)]
    [InlineData("||前文 https://a.com/x||", true)]
    [InlineData("||前文\n第二行\nhttps://a.com/x||", true)]
    [InlineData("||前文|| https://a.com/x", false)]
    [InlineData("https://a.com/x ||後文||", false)]
    public void IsInSpoiler_ChecksUrlPosition(string content, bool expected)
    {
        var index = content.IndexOf("https://", StringComparison.Ordinal);

        Assert.Equal(expected, LinkFixService.IsInSpoiler(content, index));
    }

    [Theory]
    [InlineData("https://fixvx.com/konnokai/status/123", true)]
    [InlineData("||https://fixvx.com/konnokai/status/123||", true)]
    [InlineData("https://a.com/x 後面還有字", false)]
    [InlineData("前面有字 https://a.com/x", false)]
    [InlineData("按鈕用戶組", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsLinkFixContent_OnlyMatchesUrlOnlyContent(string? content, bool expected)
    {
        Assert.Equal(expected, LinkFixService.IsLinkFixContent(content));
    }

    [Fact]
    public void RemoveButton_IsSecondaryTrashButton()
    {
        var component = LinkFixService.BuildRemoveButtonComponents();
        var button = Assert.Single(component.Components.OfType<ActionRowComponent>().SelectMany((x) => x.Components).OfType<ButtonComponent>());

        Assert.Equal(LinkFixService.RemoveButtonCustomId, button.CustomId);
        Assert.True(string.IsNullOrEmpty(button.Label));
        Assert.Equal("🗑️", button.Emote?.Name);
        Assert.Equal(ButtonStyle.Secondary, button.Style);
        Assert.False(button.IsDisabled);
    }

    // 按鈕的 custom id 由 LinkFixService 發出、由 LinkFixMessageCommand 處理，兩邊對不上按鈕就點不動
    [Fact]
    public async Task RemoveButtonCustomId_RoutesToButtonHandler()
    {
        using var client = new Discord.WebSocket.DiscordSocketClient();
        using var interactions = new Discord.Interactions.InteractionService(client);
        await interactions.AddModuleAsync<LinkFixMessageCommand>(null);

        var result = interactions.SearchComponentCommand(ActivityLeaderboardTests.FakeComponentInteraction.Create(LinkFixService.RemoveButtonCustomId));

        Assert.True(result.IsSuccess, result.ErrorReason);
        Assert.Equal("RemoveLinkFixByButtonAsync", result.Command.MethodName);
    }
}
