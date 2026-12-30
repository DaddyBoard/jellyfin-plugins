using System.Security.Cryptography;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Library;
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
    IDeviceManager devices,
    ILibraryManager libraries,
    ICryptoProvider crypto,
    INetworkManager network,
    IImageProcessor images,
    IApplicationPaths paths,
    ILogger<DiscordAccounts> logger) : IDisposable
{
    private const string ManualDevicePrefix = "DiscordAuth-manual-";

    // The same singleton handles OAuth, linking, migration and gateway events. A second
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
            var member = await EligibleMemberAsync(config, profile.Id, token);
            if (link?.Manual is not null)
            {
                // Only the picture follows Discord. The admin selected this
                // exact ID pair and Jellyfin controls its name and permissions.
                var target = ManualUser(link);
                if (member is null || target is null)
                {
                    await RevokeManualSessionsAsync(link.UserId);
                    throw new LoginDenied("This Discord sign-in is no longer eligible. Check membership and the linked account.");
                }

                CheckSignIn(target, remote);
                return await AuthenticateAsync(config, link, profile, remote, token);
            }

            if (member is null)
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
            var access = await AccessAsync(config, member, token);
            if (link is null)
            {
                link = await ProvisionAsync(links, profile, access);
            }

            var user = OwnedUser(link);
            if (user.HasPermission(PermissionKind.IsDisabled) && !link.Suspended)
            {
                throw new LoginDenied("This Jellyfin account is disabled.");
            }

            CheckSignIn(user, remote);
            if (!string.Equals(user.Username, profile.Username, StringComparison.Ordinal))
            {
                await users.RenameUser(user.Id, user.Username, profile.Username);
            }

            EnsureCurrent(config);
            await ApplyAsync(links, link, access);
            return await AuthenticateAsync(config, link, profile, remote, token);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CheckSignIn(User user, string remote)
    {
        if (!user.IsParentalScheduleAllowed() ||
            (!user.HasPermission(PermissionKind.EnableRemoteAccess) && !network.IsInLocalNetwork(remote)))
        {
            throw new LoginDenied("Jellyfin does not permit access at this time or from this network.");
        }
    }

    private async Task<AuthenticationResult> AuthenticateAsync(
        PluginConfiguration config, AccountLink link, DiscordProfile profile, string remote, CancellationToken token)
    {
        EnsureCurrent(config);
        // Jellyfin 12 can fall back to a name lookup if the ID disappears.
        // Supply no usable fallback and verify the returned session identity.
        var result = await sessions.AuthenticateDirect(new AuthenticationRequest
        {
            UserId = link.UserId,
            Username = string.Empty,
            RemoteEndPoint = remote,
            DeviceId = (link.Manual is null ? "" : ManualDevicePrefix) + Guid.NewGuid().ToString("N"),
            DeviceName = "Discord sign-in",
            App = "Discord Auth",
            AppVersion = typeof(Plugin).Assembly.GetName().Version!.ToString()
        });
        if (result.User?.Id == link.UserId && !string.IsNullOrEmpty(result.AccessToken) &&
            !string.IsNullOrEmpty(result.ServerId) && ReferenceEquals(config, settings()))
        {
            await SyncAvatarAsync(link, profile, token);
            // An administrator may have changed the account during the download.
            if (ReferenceEquals(config, settings()) && (link.Manual is null || ManualUser(link) is not null))
            {
                return result;
            }
        }

        if (!string.IsNullOrEmpty(result.AccessToken))
        {
            await sessions.Logout(result.AccessToken);
        }

        throw new LoginDenied("Jellyfin could not confirm the linked account.");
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

            var member = await EligibleMemberAsync(config, discordId, token);
            if (link.Manual is not null)
            {
                if (member is null || ManualUser(link) is null)
                {
                    await RevokeManualSessionsAsync(link.UserId);
                }

                return;
            }

            if (member is null)
            {
                await SuspendAsync(links, link);
                return;
            }

            await ApplyAsync(links, link, await AccessAsync(config, member, token));
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static bool CanMigrate(User user) =>
        user.AuthenticationProviderId == DiscordAuthenticationProvider.Legacy &&
        !user.HasPermission(PermissionKind.IsAdministrator) && !user.HasPermission(PermissionKind.IsDisabled);

    internal static bool CanLink(User user) =>
        !user.HasPermission(PermissionKind.IsDisabled) && !string.IsNullOrWhiteSpace(user.AuthenticationProviderId);

    internal sealed record LinkPreview(Guid UserId, string JellyfinUsername, bool IsAdministrator,
        string DiscordId, string DiscordUsername, Guid? MissingUserId = null);

    internal async Task<LinkPreview> PreviewLinkAsync(Guid userId, string discordId, CancellationToken token) =>
        (await ReviewAsync(store.Read(), userId, discordId, token)).Preview;

    private async Task<(LinkPreview Preview, string ProviderId, DiscordProfile Profile)> ReviewAsync(
        AccountLink[] links, Guid userId, string discordId, CancellationToken token)
    {
        var missingUserId = CheckAvailable(links, userId, discordId, allowMissing: true);
        var member = await EligibleMemberAsync(settings(), discordId, token)
            ?? throw new LoginDenied("Choose a server member who passed screening and has a role beyond @everyone.");
        member.User.Validate();
        var user = users.GetUserById(userId);
        if (user is null || user.Id != userId || !CanLink(user))
        {
            throw new LoginDenied("Choose an active Jellyfin account.");
        }

        return (new(user.Id, user.Username, user.HasPermission(PermissionKind.IsAdministrator),
            member.User.Id, member.User.Username, missingUserId), user.AuthenticationProviderId, member.User);
    }

    internal async Task LinkAsync(LinkPreview confirmed, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            // Recheck both sides when saving. A stale page cannot link a newly
            // promoted admin or a different pair than the one just reviewed.
            var links = store.Read();
            var (current, provider, profile) = await ReviewAsync(links, confirmed.UserId, confirmed.DiscordId, token);
            if (current != confirmed ||
                (current.MissingUserId is Guid previous && users.GetUserById(previous) is not null))
            {
                throw new LoginDenied("Review both accounts again and explicitly confirm any administrator access.");
            }

            // Replace a reviewed missing link in one write. Sign-in must never
            // see the Discord ID as free and provision another account.
            var manual = new ManualSignIn(provider, current.IsAdministrator);
            var link = new AccountLink(current.DiscordId, current.UserId, Manual: manual);
            store.Save([.. links.Where(l => l.UserId != current.MissingUserId), link]);
            await SyncAvatarAsync(link, profile, token);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task UnlinkAsync(Guid userId, string discordId, CancellationToken token, bool missingOnly = false)
    {
        await _gate.WaitAsync(token);
        try
        {
            var links = store.Read();
            var link = links.SingleOrDefault(l => l.UserId == userId && l.DiscordId == discordId);
            if (missingOnly)
            {
                if (link is null || users.GetUserById(userId) is not null)
                {
                    throw new LoginDenied("The link changed or the Jellyfin user still exists. Refresh Linked accounts.");
                }
            }
            else if (link?.Manual is null)
            {
                throw new LoginDenied("That manual link was not found. Refresh the page and check both accounts.");
            }
            else
            {
                // Unlinking must work even if Discord is offline.
                await RevokeManualSessionsAsync(userId);
            }

            store.Save(links.Where(l => l != link).ToArray());
        }
        finally
        {
            _gate.Release();
        }
    }

    private User? ManualUser(AccountLink link)
    {
        var user = users.GetUserById(link.UserId);
        return user is not null && user.Id == link.UserId && link.Manual is { } manual &&
            MatchesApproval(user, manual) ? user : null;
    }

    internal static bool MatchesApproval(User user, ManualSignIn manual) =>
        CanLink(user) && user.AuthenticationProviderId == manual.ProviderId &&
        (manual.AdministratorApproved || !user.HasPermission(PermissionKind.IsAdministrator));

    internal async Task RevokeManualSessionsAsync(Guid userId)
    {
        var issued = devices.GetDevices(new DeviceQuery { UserId = userId });
        foreach (var device in issued.Items)
        {
            if (device.UserId == userId && device.DeviceId.StartsWith(ManualDevicePrefix, StringComparison.Ordinal))
            {
                await sessions.Logout(device);
            }
        }
    }

    private Guid? CheckAvailable(AccountLink[] links, Guid userId, string discordId, bool allowMissing = false)
    {
        if (userId == Guid.Empty || !PluginConfiguration.ValidId(discordId))
        {
            throw new LoginDenied("Provide a Jellyfin user ID and a numeric Discord user ID.");
        }

        if (links.Any(l => l.UserId == userId))
        {
            throw new LoginDenied("That Jellyfin account is already linked. Check Linked accounts before continuing.");
        }

        var previous = links.SingleOrDefault(l => l.DiscordId == discordId);
        if (previous is null)
        {
            return null;
        }

        if (allowMissing && users.GetUserById(previous.UserId) is null)
        {
            return previous.UserId;
        }

        throw new LoginDenied("That Discord ID is already linked. Check Linked accounts before continuing.");
    }

    // A Jellyfin administrator must explicitly pair two independently verified IDs.
    // Old DiscordUserData entries do not establish ownership, even for Discord-only users.
    internal async Task MigrateAsync(Guid userId, string discordId, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var config = settings();
            var links = store.Read();
            CheckAvailable(links, userId, discordId);
            var member = await EligibleMemberAsync(config, discordId, token)
                ?? throw new LoginDenied("This Discord member is not eligible for sign-in.");
            var access = await AccessAsync(config, member, token);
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

            await SyncAvatarAsync(link, member.User, token);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<GuildMember?> EligibleMemberAsync(PluginConfiguration config, string id, CancellationToken token)
    {
        EnsureCurrent(config);
        config.CallbackUrl();
        var member = await discord.MemberAsync(config, id, token);
        if (member is not null && member.User.Id != id)
        {
            throw new LoginDenied("Discord membership did not match the authenticated identity.");
        }

        EnsureCurrent(config);
        return member?.CanAccess(config.ServerId) == true ? member : null;
    }

    private async Task<LibraryAccess> AccessAsync(PluginConfiguration config, GuildMember member, CancellationToken token)
    {
        var access = await LibraryAccess.ResolveAsync(config, member, libraries, discord, token);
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

    private async Task ApplyAsync(AccountLink[] links, AccountLink link, LibraryAccess access)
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
        await users.UpdateUserAsync(user);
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

    // Called under _gate after a link or sign-in succeeds. An image error
    // must not undo it. The next Discord sign-in will retry.
    private async Task SyncAvatarAsync(AccountLink link, DiscordProfile profile, CancellationToken token)
    {
        try
        {
            var bytes = await discord.AvatarAsync(profile, token);
            if (bytes.Length > 0)
            {
                await SaveAvatarAsync(link, bytes, token);
            }
        }
        catch (Exception error)
        {
            logger.LogWarning("Could not update Discord avatar for Jellyfin user {UserId} ({ErrorType}).",
                link.UserId, error.GetType().Name);
        }
    }

    private async Task SaveAvatarAsync(AccountLink link, byte[] bytes, CancellationToken token)
    {
        // Alternate between two paths belonging to this ID. Keep the active
        // file intact until Jellyfin accepts its replacement. Never delete a
        // local upload or another user's picture.
        var directory = Path.Combine(paths.DataPath, "discord-auth", "avatars");
        var first = Path.Combine(directory, $"{link.UserId:N}.png");
        var second = Path.Combine(directory, $"{link.UserId:N}-2.png");
        var current = users.GetUserById(link.UserId)?.ProfileImage?.Path;
        var owned = current == first || current == second;
        if (owned && File.Exists(current) && new FileInfo(current).Length == bytes.Length &&
            (await File.ReadAllBytesAsync(current, token)).AsSpan().SequenceEqual(bytes))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        var next = current == first ? second : first;
        string? cleanup = next;
        try
        {
            await File.WriteAllBytesAsync(next, bytes, token);
            if (images.GetImageDimensions(next) is not { Width: > 0, Height: > 0 })
            {
                return;
            }

            // UpdateUserAsync also persists policy. Read the approved user
            // again after I/O so an older copy cannot revert other edits.
            var user = link.Manual is null ? OwnedUser(link) : ManualUser(link);
            if (user is null || user.HasPermission(PermissionKind.IsDisabled) || user.ProfileImage?.Path != current)
            {
                return;
            }

            var previous = user.ProfileImage;
            user.ProfileImage = new ImageInfo(next);
            try
            {
                await users.UpdateUserAsync(user);
                cleanup = owned ? current : null;
            }
            catch
            {
                user.ProfileImage = previous;
                throw;
            }
        }
        finally
        {
            if (cleanup is not null)
            {
                File.Delete(cleanup);
            }
        }
    }
}
