using System.Security.Cryptography;
using AsyncKeyedLock;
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

public sealed partial class DiscordAccounts(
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
    private const string LegacyManualDevicePrefix = "DiscordAuth-manual-";

    // Order checks and gateway events for the same identity. Unrelated
    // members can call Discord concurrently. Only local changes to users
    // and the shared link file need the global lock. Always take it last.
    private readonly AsyncKeyedLocker<string> _members = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Dispose()
    {
        _members.Dispose();
        _gate.Dispose();
    }

    internal async Task<AuthenticationResult> SignInAsync(
        PluginConfiguration config, DiscordProfile profile, string remote, string deviceId, CancellationToken token,
        SignInTimings? timings = null)
    {
        profile.Validate();
        using var identity = await _members.LockAsync(profile.Id, token);
        timings?.Mark("identity-wait");
        var member = await EligibleMemberAsync(config, profile.Id, token);
        timings?.Mark("membership");
        var link = store.Read().SingleOrDefault(l => l.DiscordId == profile.Id);
        if (link is null && config.PauseNewAccounts && member is not null)
        {
            throw new LoginDenied("New Discord accounts are paused. Ask your administrator to verify your account.");
        }

        var access = member is not null && link?.Manual is null ? await AccessAsync(config, member, token) : null;
        timings?.Mark("roles");
        AuthenticationResult result;
        Task avatar;
        await _gate.WaitAsync(token);
        try
        {
            timings?.Mark("account-wait");
            EnsureCurrent(config);
            if (link?.Manual is not null)
            {
                var target = ManualUser(link);
                if (member is null || target is null)
                {
                    ForgetAvatar(link.UserId);
                    await RevokeManualSessionsAsync(link);
                    throw new LoginDenied("This Discord sign-in is no longer eligible. Check membership and the linked account.");
                }

                CheckSignIn(target, remote);
            }
            else
            {
                link = await PrepareManagedAsync(link, profile, remote, access, config);
            }

            result = await AuthenticateAsync(config, link, remote, deviceId);
            timings?.Mark("jellyfin");
            avatar = QueueAvatar(config, link, profile);
        }
        finally
        {
            _gate.Release();
        }

        await WaitForAvatarAsync(avatar, token);
        if (!ReferenceEquals(config, settings()) || (link.Manual is not null && ManualUser(link) is null))
        {
            await sessions.Logout(result.AccessToken);
            throw new LoginDenied("Jellyfin could not confirm the linked account.");
        }

        timings?.Mark("avatar-wait");
        return result;
    }

    private async Task<AccountLink> PrepareManagedAsync(AccountLink? link, DiscordProfile profile,
        string remote, LibraryAccess? access, PluginConfiguration config)
    {
        // Other identities may have changed the file during the network calls.
        // Never write back a snapshot taken before acquiring _gate.
        var links = store.Read();
        if (access is null)
        {
            if (link is not null)
            {
                await SuspendAsync(links, link);
            }

            throw new LoginDenied("Join the configured Discord server and obtain a member role before signing in.");
        }

        // Names can veto creation or rename, never select an account.
        CheckNameAvailable(profile.Username, link?.UserId);
        link ??= await ProvisionAsync(links, profile, access);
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
        return await ApplyAsync(links, link, access);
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
        PluginConfiguration config, AccountLink link, string remote, string deviceId)
    {
        EnsureCurrent(config);
        // Jellyfin 12 can fall back to a name lookup if the ID disappears.
        // Supply no usable fallback and verify the returned session identity.
        var result = await sessions.AuthenticateDirect(new AuthenticationRequest
        {
            UserId = link.UserId,
            Username = string.Empty,
            RemoteEndPoint = remote,
            // Jellyfin keys sessions by user, client and device ID. Web
            // supplies the precise browser name and version after redirect.
            DeviceId = deviceId,
            DeviceName = "Web Browser",
            App = "Jellyfin Web",
            AppVersion = typeof(ISessionManager).Assembly.GetName().Version!.ToString(3)
        });
        try
        {
            if (result.User?.Id != link.UserId || string.IsNullOrEmpty(result.AccessToken) ||
                string.IsNullOrEmpty(result.ServerId) || !ReferenceEquals(config, settings()) ||
                (link.Manual is not null && ManualUser(link) is null))
            {
                throw new LoginDenied("Jellyfin could not confirm the linked account.");
            }

            if (link.Manual is not null)
            {
                RememberManualSession(link, deviceId, result.AccessToken);
            }

            return result;
        }
        catch
        {
            // Never return a token if we could not record how to revoke it.
            if (!string.IsNullOrEmpty(result.AccessToken))
            {
                await sessions.Logout(result.AccessToken);
            }

            throw;
        }
    }

    internal async Task RefreshAsync(PluginConfiguration config, string discordId, CancellationToken token)
    {
        using var identity = await _members.LockAsync(discordId, token);
        var link = store.Read().SingleOrDefault(l => l.DiscordId == discordId);
        if (link is null)
        {
            return;
        }

        var member = await EligibleMemberAsync(config, discordId, token);
        var access = member is not null && link.Manual is null ? await AccessAsync(config, member, token) : null;
        await _gate.WaitAsync(token);
        try
        {
            EnsureCurrent(config);
            if (link.Manual is not null)
            {
                if (member is null || ManualUser(link) is null)
                {
                    ForgetAvatar(link.UserId);
                    await RevokeManualSessionsAsync(link);
                }

                return;
            }

            var links = store.Read();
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

    internal static bool CanLink(User user) =>
        !user.HasPermission(PermissionKind.IsDisabled) && !string.IsNullOrWhiteSpace(user.AuthenticationProviderId);

    internal sealed record LinkPreview(Guid UserId, string JellyfinUsername, bool IsAdministrator,
        string DiscordId, string DiscordUsername, Guid? MissingUserId = null);

    internal async Task<LinkPreview> PreviewLinkAsync(Guid userId, string discordId, CancellationToken token)
    {
        var profile = await LinkProfileAsync(settings(), userId, discordId, token);
        return Review(store.Read(), userId, profile).Preview;
    }

    private async Task<DiscordProfile> LinkProfileAsync(
        PluginConfiguration config, Guid userId, string discordId, CancellationToken token)
    {
        CheckAvailable(store.Read(), userId, discordId, allowMissing: true);
        var member = await EligibleMemberAsync(config, discordId, token)
            ?? throw new LoginDenied("Choose a server member who passed screening and has a role beyond @everyone.");
        member.User.Validate();
        return member.User;
    }

    private (LinkPreview Preview, string ProviderId) Review(AccountLink[] links, Guid userId, DiscordProfile profile)
    {
        var missingUserId = CheckAvailable(links, userId, profile.Id, allowMissing: true);
        var user = users.GetUserById(userId);
        if (user is null || user.Id != userId || !CanLink(user))
        {
            throw new LoginDenied("Choose an active Jellyfin account.");
        }

        return (new(user.Id, user.Username, user.HasPermission(PermissionKind.IsAdministrator),
            profile.Id, profile.Username, missingUserId), user.AuthenticationProviderId);
    }

    internal async Task LinkAsync(LinkPreview confirmed, CancellationToken token)
    {
        using var identity = await _members.LockAsync(confirmed.DiscordId, token);
        var config = settings();
        var profile = await LinkProfileAsync(config, confirmed.UserId, confirmed.DiscordId, token);
        Task avatar;
        await _gate.WaitAsync(token);
        try
        {
            EnsureCurrent(config);
            // Recheck both sides after the member lookup. Another Discord
            // identity may have claimed the target while this request waited.
            var links = store.Read();
            var (current, provider) = Review(links, confirmed.UserId, profile);
            if (current != confirmed)
            {
                throw new LoginDenied("Review both accounts again and explicitly confirm any administrator access.");
            }

            // Replace a reviewed missing link in one write. Sign-in must never
            // see the Discord ID as free and provision another account.
            var manual = new ManualSignIn(provider, current.IsAdministrator);
            var link = new AccountLink(current.DiscordId, current.UserId, Manual: manual);
            store.Save([.. links.Where(l => l.UserId != current.MissingUserId), link]);
            if (current.MissingUserId is Guid previous)
            {
                ForgetAvatar(previous);
            }

            avatar = QueueAvatar(config, link, profile);
        }
        finally
        {
            _gate.Release();
        }

        await WaitForAvatarAsync(avatar, token);
    }

    internal async Task UnlinkAsync(Guid userId, string discordId, CancellationToken token, bool missingOnly = false)
    {
        using var identity = await _members.LockAsync(discordId, token);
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
                await RevokeManualSessionsAsync(link);
            }

            store.Save(links.Where(l => l != link).ToArray());
            ForgetAvatar(userId);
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

    private void RememberManualSession(AccountLink link, string deviceId, string token)
    {
        // Device.Id is the database key of this particular login. DeviceId
        // belongs to the browser and can later be reused by another provider.
        var active = devices.GetDevices(new DeviceQuery { UserId = link.UserId }).Items;
        var issued = active.SingleOrDefault(d => d.UserId == link.UserId && d.DeviceId == deviceId && d.AccessToken == token);
        var links = store.Read();
        var index = Array.FindIndex(links, link.SameBinding);
        if (issued is not { Id: > 0 } || index < 0)
        {
            throw new LoginDenied("Jellyfin could not confirm the Discord session.");
        }

        // Drop keys for expired and replaced logins on each new sign-in.
        var previous = links[index].DiscordDeviceKeys;
        var keys = active.Where(d => d.UserId == link.UserId && (d.Id == issued.Id || previous?.Contains(d.Id) == true))
            .Select(d => d.Id).ToArray();
        links[index] = link with { DiscordDeviceKeys = keys };
        store.Save(links);
    }

    internal async Task RevokeManualSessionsAsync(AccountLink link)
    {
        var issued = devices.GetDevices(new DeviceQuery { UserId = link.UserId });
        foreach (var device in issued.Items)
        {
            var legacy = device.AppName == "Discord Auth" &&
                device.DeviceId.StartsWith(LegacyManualDevicePrefix, StringComparison.Ordinal);
            if (device.UserId == link.UserId && (legacy || link.DiscordDeviceKeys?.Contains(device.Id) == true))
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
        using var identity = await _members.LockAsync(discordId, token);
        var config = settings();
        CheckAvailable(store.Read(), userId, discordId);
        var member = await EligibleMemberAsync(config, discordId, token)
            ?? throw new LoginDenied("This Discord member is not eligible for sign-in.");
        var access = await AccessAsync(config, member, token);
        Task avatar;
        await _gate.WaitAsync(token);
        try
        {
            EnsureCurrent(config);
            var links = store.Read();
            CheckAvailable(links, userId, discordId);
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

            avatar = QueueAvatar(config, link, member.User);
        }
        finally
        {
            _gate.Release();
        }

        await WaitForAvatarAsync(avatar, token);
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

    private async Task<AccountLink> ApplyAsync(AccountLink[] links, AccountLink link, LibraryAccess access)
    {
        var user = OwnedUser(link);
        if (user.HasPermission(PermissionKind.IsDisabled) && !link.Suspended)
        {
            throw new LoginDenied("This Jellyfin account is disabled.");
        }

        if (link.Suspended)
        {
            var active = link with { Suspended = false };
            store.Save(links.Select(l => l == link ? active : l).ToArray());
            link = active;
            user.SetPermission(PermissionKind.IsDisabled, false);
        }

        access.Apply(user);
        await users.UpdateUserAsync(user);
        return link;
    }

    private async Task SuspendAsync(AccountLink[] links, AccountLink link)
    {
        ForgetAvatar(link.UserId);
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
}
