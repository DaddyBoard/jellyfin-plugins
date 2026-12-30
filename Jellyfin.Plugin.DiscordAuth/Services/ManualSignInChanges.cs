using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller.Events;

namespace Jellyfin.Plugin.DiscordAuth.Services;

// Jellyfin applies new permissions to sessions that are already open. End a
// manual Discord session when its original account approval no longer applies.
internal sealed class ManualSignInChanges(AccountLinks store, DiscordAccounts accounts)
    : IEventConsumer<UserUpdatedEventArgs>
{
    public Task OnEvent(UserUpdatedEventArgs eventArgs)
    {
        // Jellyfin can publish this event during a plugin-managed rename.
        // Read the atomic snapshot without re-entering the account mutation lock.
        var user = eventArgs.Argument;
        var manual = store.Read().SingleOrDefault(l => l.UserId == user.Id)?.Manual;
        return manual is not null && !DiscordAccounts.MatchesApproval(user, manual)
            ? accounts.RevokeManualSessionsAsync(user.Id)
            : Task.CompletedTask;
    }
}
