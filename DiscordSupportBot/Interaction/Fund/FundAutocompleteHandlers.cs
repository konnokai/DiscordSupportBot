using Discord.Interactions;
using DiscordSupportBot.DataBase.FundSeason;

namespace DiscordSupportBot.Interaction.Fund
{
    public class FundSeasonAutocompleteHandler : AutocompleteHandler
    {
        public override Task<AutocompletionResult> GenerateSuggestionsAsync(
            IInteractionContext context,
            IAutocompleteInteraction autocompleteInteraction,
            IParameterInfo parameter,
            IServiceProvider services)
        {
            // autocomplete 不受 RequireContext 保護，DM 裡沒有 guild
            if (context.Guild == null)
                return Task.FromResult(AutocompletionResult.FromSuccess());

            var current = autocompleteInteraction.Data.Current.Value?.ToString() ?? string.Empty;
            var results = FundSeasonStore.Default.GetSeasonKeys(context.Guild.Id)
                .Where(x => string.IsNullOrEmpty(current) || x.Contains(current, StringComparison.OrdinalIgnoreCase))
                .Take(25)
                .Select(x => new AutocompleteResult($"{x} 賽季", x));

            return Task.FromResult(AutocompletionResult.FromSuccess(results));
        }
    }
}
