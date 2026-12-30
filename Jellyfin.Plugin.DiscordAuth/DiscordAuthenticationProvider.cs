using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Authentication;

namespace Jellyfin.Plugin.DiscordAuth;

// Jellyfin identifies password providers by their full type name. Only the OAuth flow
// is allowed to issue a session for an account owned by this provider.
public sealed class DiscordAuthenticationProvider : IAuthenticationProvider
{
    internal const string Legacy = "JellyfinDiscordAuth.DiscordAuthenticationProvider";
    internal static readonly string ProviderId = typeof(DiscordAuthenticationProvider).FullName!;

    public string Name => "Discord (DaddyBoard)";
    public bool IsEnabled => true;

    public Task<ProviderAuthenticationResult> Authenticate(string username, string password) =>
        throw new AuthenticationException("Use Sign in with Discord.");

    public Task ChangePassword(User user, string newPassword) =>
        throw new AuthenticationException("This account uses Discord sign-in.");
}
