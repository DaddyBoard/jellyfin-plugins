using System.Security.Cryptography;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Cryptography;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordAuth.Services;

public sealed class DiscordAccounts(
    Func<PluginConfiguration> settings,
    IDiscordApi discord,
    AccountLinks store,
    IUserManager users,
    ISessionManager sessions,
    ILibraryManager libraries,
    ICryptoProvider crypto,
    INetworkManager network,
    IProviderManager images,
    IApplicationPaths paths,
    ILogger<DiscordAccounts> logger) : IDisposable
{
    // The same singleton handles OAuth, migration and gateway events. A second
    // first login must observe the first one's durable link before it can create.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose() => _gate.Dispose();

    internal async Task<AuthenticationResult> SignInAsync(
        PluginConfiguration config, DiscordProfile profile, string remote, CancellationToken token)
    {
        profile.Validate();
        await _gate.WaitAsync(token);
        try
        {
            var links = store.Read();
            var link = links.SingleOrDefault(l => l.DiscordId == profile.Id);
            var access = await GetAccessAsync(config, profile.Id, token);
            if (access is null)
            {
                if (link is not null)
                {
                    await SuspendAsync(links, link);
                }

                throw new LoginDenied("Join the configured Discord server and obtain a member role before signing in.");
            }

            if (link is null && config.PauseNewAccounts)
            {
                throw new LoginDenied("New Discord accounts are paused. Ask your administrator to verify your account.");
            }

            // A name lookup can only veto a create or rename. It can never select
            // a user to sign in, grant roles to or attach an identity to.
            CheckNameAvailable(profile.Username, link?.UserId);
            if (link is null)
            {
                link = await ProvisionAsync(links, profile, access);
            }

            var user = OwnedUser(link);
            if (user.HasPermission(PermissionKind.IsDisabled) && !link.Suspended)
            {
                throw new LoginDenied("This Jellyfin account is disabled.");
            }

            if (!user.IsParentalScheduleAllowed() ||
                (!user.HasPermission(PermissionKind.EnableRemoteAccess) && !network.IsInLocalNetwork(remote)))
            {
                throw new LoginDenied("Jellyfin does not permit access at this time or from this network.");
            }

            if (!string.Equals(user.Username, profile.Username, StringComparison.Ordinal))
            {
                await users.RenameUser(user.Id, user.Username, profile.Username);
            }

            var avatar = await FetchAvatarAsync(profile, link.UserId, token);
            EnsureCurrent(config);
            user = await ApplyAsync(links, link, access, avatar);
            EnsureCurrent(config);

            // Jellyfin 12 can fall back to a name lookup if the ID disappears.
            // Supply no usable fallback and verify the returned session identity.
            var result = await sessions.AuthenticateDirect(new AuthenticationRequest
            {
                UserId = link.UserId,
                Username = string.Empty,
                RemoteEndPoint = remote,
                DeviceId = Guid.NewGuid().ToString("N"),
                DeviceName = "Discord sign-in",
                App = "Discord Auth",
                AppVersion = typeof(Plugin).Assembly.GetName().Version!.ToString()
            });
            if (result.User?.Id != user.Id || string.IsNullOrEmpty(result.AccessToken) ||
                string.IsNullOrEmpty(result.ServerId) || !ReferenceEquals(config, settings()))
            {
                if (!string.IsNullOrEmpty(result.AccessToken))
                {
                    await sessions.Logout(result.AccessToken);
                }

                throw new LoginDenied("Jellyfin could not confirm the linked account.");
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task RefreshAsync(PluginConfiguration config, string discordId, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var links = store.Read();
            var link = links.SingleOrDefault(l => l.DiscordId == discordId);
            if (link is null)
            {
                return;
            }

            var access = await GetAccessAsync(config, discordId, token);
            if (access is null)
            {
                await SuspendAsync(links, link);
                return;
            }

            await ApplyAsync(links, link, access);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static bool CanMigrate(User user) =>
        user.AuthenticationProviderId == DiscordAuthenticationProvider.Legacy &&
        !user.HasPermission(PermissionKind.IsAdministrator) && !user.HasPermission(PermissionKind.IsDisabled);

    // A Jellyfin administrator must explicitly pair two independently verified IDs.
    // Old DiscordUserData entries do not establish ownership, even for Discord-only users.
    internal async Task MigrateAsync(Guid userId, string discordId, CancellationToken token)
    {
        if (userId == Guid.Empty || !PluginConfiguration.ValidId(discordId))
        {
            throw new LoginDenied("Provide a Jellyfin user ID and a numeric Discord user ID.");
        }

        await _gate.WaitAsync(token);
        try
        {
            var config = settings();
            var links = store.Read();
            if (links.Any(l => l.DiscordId == discordId || l.UserId == userId))
            {
                throw new LoginDenied("One of these IDs is already linked.");
            }

            var access = await GetAccessAsync(config, discordId, token)
                ?? throw new LoginDenied("This Discord member is not eligible for sign-in.");
            var user = users.GetUserById(userId);
            if (user is null || !CanMigrate(user))
            {
                throw new LoginDenied("Only active, non-admin accounts created by the previous Discord provider can be migrated.");
            }

            await sessions.RevokeUserTokens(user.Id, string.Empty);
            EnsureCurrent(config);
            var link = new AccountLink(discordId, user.Id);
            // Save the binding before changing the provider. If the update fails,
            // an old-provider account will still be rejected by OwnedUser.
            store.Save([.. links, link]);
            try
            {
                LockToDiscord(user);
                access.Apply(user);
                await users.UpdateUserAsync(user);
            }
            catch
            {
                store.Save(links);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LibraryAccess?> GetAccessAsync(PluginConfiguration config, string id, CancellationToken token)
    {
        EnsureCurrent(config);
        config.CallbackUrl();
        var member = await discord.MemberAsync(config, id, token);
        if (member is not null && member.User.Id != id)
        {
            throw new LoginDenied("Discord membership did not match the authenticated identity.");
        }

        var access = member?.CanAccess(config.ServerId) == true
            ? await LibraryAccess.ResolveAsync(config, member, libraries, discord, token)
            : null;
        EnsureCurrent(config);
        return access;
    }

    private void EnsureCurrent(PluginConfiguration config)
    {
        if (!ReferenceEquals(config, settings()))
        {
            throw new LoginDenied("Discord settings changed. Please sign in again.");
        }
    }

    private User OwnedUser(AccountLink link)
    {
        var user = users.GetUserById(link.UserId);
        if (user is null || user.Id != link.UserId || user.AuthenticationProviderId != DiscordAuthenticationProvider.ProviderId)
        {
            throw new LoginDenied("The linked Jellyfin account is missing or has changed provider. Contact the server administrator.");
        }

        return user;
    }

    private void CheckNameAvailable(string name, Guid? owner)
    {
        if (users.GetUserByName(name) is { } existing && existing.Id != owner)
        {
            throw new LoginDenied("That username is already in use on Jellyfin. Ask your administrator to review the accounts.");
        }
    }

    private void LockToDiscord(User user)
    {
        user.AuthenticationProviderId = DiscordAuthenticationProvider.ProviderId;
        user.Password = crypto.CreatePasswordHash(RandomNumberGenerator.GetHexString(64)).ToString();
    }

    private async Task<AccountLink> ProvisionAsync(AccountLink[] links, DiscordProfile profile, LibraryAccess access)
    {
        // CreateUserAsync initially creates a passwordless local user. Assign a
        // random temporary name until the Discord-only provider has been saved.
        var user = await users.CreateUserAsync("discord-setup-" + Guid.NewGuid().ToString("N"));
        try
        {
            LockToDiscord(user);
            access.Apply(user);
            await users.UpdateUserAsync(user);
            await users.RenameUser(user.Id, user.Username, profile.Username);
            var link = new AccountLink(profile.Id, user.Id);
            store.Save([.. links, link]);
            return link;
        }
        catch
        {
            // Only roll back the fresh ID returned by this request.
            await users.DeleteUserAsync(user.Id);
            throw;
        }
    }

    private async Task<User> ApplyAsync(AccountLink[] links, AccountLink link, LibraryAccess access, ImageInfo? avatar = null)
    {
        var user = OwnedUser(link);
        if (user.HasPermission(PermissionKind.IsDisabled) && !link.Suspended)
        {
            throw new LoginDenied("This Jellyfin account is disabled.");
        }

        if (link.Suspended)
        {
            store.Save(links.Select(l => l == link ? l with { Suspended = false } : l).ToArray());
            user.SetPermission(PermissionKind.IsDisabled, false);
        }

        access.Apply(user);
        if (avatar is not null)
        {
            user.ProfileImage = avatar;
        }

        await users.UpdateUserAsync(user);
        return user;
    }

    private async Task SuspendAsync(AccountLink[] links, AccountLink link)
    {
        var user = OwnedUser(link);
        if (!user.HasPermission(PermissionKind.IsDisabled))
        {
            user.SetPermission(PermissionKind.IsDisabled, true);
            new LibraryAccess(false, false, []).Apply(user);
            await users.UpdateUserAsync(user);
            store.Save(links.Select(l => l == link ? l with { Suspended = true } : l).ToArray());
        }

        await sessions.RevokeUserTokens(user.Id, string.Empty);
    }

    private async Task<ImageInfo?> FetchAvatarAsync(DiscordProfile profile, Guid id, CancellationToken token)
    {
        if (string.IsNullOrEmpty(profile.Avatar))
        {
            return null;
        }

        try
        {
            var bytes = await discord.AvatarAsync(profile, token);
            if (bytes.Length > 0)
            {
                // A rename or recycled handle cannot overwrite another user's image.
                var path = Path.Combine(paths.DataPath, "discord-auth", "avatars", id.ToString("N") + ".png");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var stream = new MemoryStream(bytes);
                await images.SaveImage(stream, "image/png", path);
                return new ImageInfo(path);
            }
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("Could not update Discord avatar for Jellyfin user {UserId}.", id);
        }

        return null;
    }
}
