using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Services;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.DiscordAuth.Tests;

public sealed partial class AccountTests
{
    private Task RemoveMissing(Guid userId, string discordId = DiscordId) =>
        _accounts.UnlinkAsync(userId, discordId, default, missingOnly: true);

    [Fact]
    public async Task DeletedDuplicateCanBeReplacedWithoutReleasingTheDiscordId()
    {
        var existing = AddUser("Friend", "PocketID");
        var duplicate = await Login();
        _db.Remove(duplicate.User.Id);
        var other = await Login("other", "987");
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        var review = await Preview(existing);
        Assert.Equal(duplicate.User.Id, review.MissingUserId);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.LinkAsync(review with { MissingUserId = null }, default));
        await Assert.ThrowsAsync<LoginDenied>(() => Preview(_db[other.User.Id]));
        Assert.Equal(duplicate.User.Id, _links.Read().Single(l => l.DiscordId == DiscordId).UserId);

        // Hold the membership check open while a sign-in and another admin's
        // confirmation arrive. They must both see the committed link.
        var rival = await Preview(AddUser("Rival", "Local"));
        var membership = new TaskCompletionSource<GuildMember?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>()).Returns(membership.Task);
        var save = _accounts.LinkAsync(review, default);
        var signIn = Login();
        var competingSave = _accounts.LinkAsync(rival, default);
        Assert.False(signIn.IsCompleted);
        membership.SetResult(new(new(DiscordId, "member"), ["333"]));
        await save;
        Assert.Equal(existing.Id, (await signIn).User.Id);
        await Assert.ThrowsAsync<LoginDenied>(() => competingSave);
        await Assert.ThrowsAsync<LoginDenied>(() => RemoveMissing(duplicate.User.Id));
        Assert.Equal("Friend", existing.Username);
        Assert.Equal("PocketID", existing.AuthenticationProviderId);
        Assert.Equal(2, _links.Read().Length);
        var saved = _links.Read().Single(l => l.DiscordId == DiscordId);
        Assert.Equal(new AccountLink(DiscordId, existing.Id, Manual: new("PocketID", false)),
            saved with { DiscordDeviceKeys = null });
        Assert.Equal(_logins.Single(d => d.UserId == existing.Id).Id, Assert.Single(saved.DiscordDeviceKeys!));
        Assert.Equal(other.User.Id, (await Login("other", "987")).User.Id);
    }

    [Fact]
    public async Task RecoveryRequiresCurrentMembershipAdminApprovalAndTheSameMissingPair()
    {
        var admin = AddUser("Owner", "PocketID");
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        var original = new AccountLink(DiscordId, Guid.NewGuid(), Suspended: true);
        _links.Save([original]);
        var review = await Preview(admin);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.LinkAsync(review with { IsAdministrator = false }, default));
        Member(null);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.LinkAsync(review, default));
        Assert.Equal(original, Assert.Single(_links.Read()));
        Member(new(new(DiscordId, "member"), ["333"]));
        var changed = original with { UserId = Guid.NewGuid() };
        _links.Save([changed]);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.LinkAsync(review, default));
        Assert.Equal(changed, Assert.Single(_links.Read()));
        await Link(admin);
        Assert.Equal(new AccountLink(DiscordId, admin.Id, Manual: new("PocketID", true)), Assert.Single(_links.Read()));
        Assert.Equal(admin.Id, (await Login()).User.Id);
    }

    [Fact]
    public async Task RestoredDisabledOrChangedProviderAccountsAreNeverMissing()
    {
        var id = (await Login()).User.Id;
        var original = _db[id];
        _db.Remove(id);
        var existing = AddUser("Friend", "Local");
        var review = await Preview(existing);
        _api.MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _db[id] = original;
            return new GuildMember(new(DiscordId, "member"), ["333"]);
        });
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.LinkAsync(review, default));
        await Assert.ThrowsAsync<LoginDenied>(() => RemoveMissing(id));
        original.SetPermission(PermissionKind.IsDisabled, true);
        await Assert.ThrowsAsync<LoginDenied>(() => Preview(existing));
        await Assert.ThrowsAsync<LoginDenied>(() => RemoveMissing(id));
        original.SetPermission(PermissionKind.IsDisabled, false);
        original.AuthenticationProviderId = "Local";
        await Assert.ThrowsAsync<LoginDenied>(() => Preview(existing));
        await Assert.ThrowsAsync<LoginDenied>(() => RemoveMissing(id));
        Assert.Equal(new AccountLink(DiscordId, id), Assert.Single(_links.Read()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheExactMissingPairCanBeClearedOffline(bool manual)
    {
        var old = new AccountLink(DiscordId, Guid.NewGuid(), Manual: manual ? new("Local", false) : null);
        _links.Save([old]);
        var legacy = AddUser("Legacy", DiscordAuthenticationProvider.Legacy);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.MigrateAsync(legacy.Id, DiscordId, default));
        await Assert.ThrowsAsync<LoginDenied>(() => RemoveMissing(old.UserId, "987"));
        await Assert.ThrowsAsync<LoginDenied>(() => RemoveMissing(Guid.NewGuid()));
        Assert.Equal(old, Assert.Single(_links.Read()));
        await RemoveMissing(old.UserId);
        Assert.Empty(_api.ReceivedCalls());
        Assert.Empty(_links.Read());
        _settings.PauseNewAccounts = true;
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        _settings.PauseNewAccounts = false;
        var fresh = await Login();
        Assert.NotEqual(old.UserId, fresh.User.Id);
        Assert.Equal(new AccountLink(DiscordId, fresh.User.Id), Assert.Single(_links.Read()));
    }
}
