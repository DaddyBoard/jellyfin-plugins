using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Data.Events.Users;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.DiscordAuth.Tests;

public sealed partial class AccountTests
{
    private Task<DiscordAccounts.LinkPreview> Preview(User user, string id = DiscordId) =>
        _accounts.PreviewLinkAsync(user.Id, id, default);

    private async Task Link(User user) => await _accounts.LinkAsync(await Preview(user), default);

    [Fact]
    public async Task AdminRoleAndLibrarySyncCannotChangeAManuallyLinkedUser()
    {
        var local = AddUser("Friend", "Local");
        var other = AddUser("member", "PocketID");
        other.SetPermission(PermissionKind.IsAdministrator, true);
        local.SetPermission(PermissionKind.EnableAllFolders, false);
        local.SetPreference(PreferenceKind.EnabledFolders, ["original"]);
        _settings.AdminRoleId = "333";
        _settings.PauseNewAccounts = true;
        await Link(local);
        await Refresh();
        var login = await _accounts.SignInAsync(_settings, new(DiscordId, "member", "avatar"), "127.0.0.1", BrowserId, default);
        Assert.Equal(local.Id, login.User.Id);
        Assert.False(local.HasPermission(PermissionKind.IsAdministrator));
        Assert.False(local.HasPermission(PermissionKind.EnableAllFolders));
        Assert.Equal(["original"], local.GetPreference(PreferenceKind.EnabledFolders));
        Assert.Equal("Friend", local.Username);
        Assert.True(other.HasPermission(PermissionKind.IsAdministrator));
        _users.DidNotReceive().GetUserByName(Arg.Any<string>());
        await _api.Received(1).AvatarAsync(new(DiscordId, "member", "avatar"), Arg.Any<CancellationToken>());
        await _users.DidNotReceive().UpdateUserAsync(Arg.Any<User>());
    }

    [Fact]
    public async Task PreviewAndCommitRequireTheSameActiveAccountsAndCurrentMembership()
    {
        var user = AddUser("existing", "PocketID");
        var review = await Preview(user);
        var link = () => _accounts.LinkAsync(review, default);
        user.SetPermission(PermissionKind.IsAdministrator, true);
        await Assert.ThrowsAsync<LoginDenied>(link);
        user.SetPermission(PermissionKind.IsAdministrator, false);
        user.SetPermission(PermissionKind.IsDisabled, true);
        await Assert.ThrowsAsync<LoginDenied>(link);
        user.SetPermission(PermissionKind.IsDisabled, false);
        Member(null);
        await Assert.ThrowsAsync<LoginDenied>(link);
        Member(new(new(DiscordId, "member"), ["333"], Pending: true));
        await Assert.ThrowsAsync<LoginDenied>(link);
        Member(new(new(DiscordId, "member", Bot: true), ["333"]));
        await Assert.ThrowsAsync<LoginDenied>(link);
        Member(new(new(DiscordId, "member"), [_settings.ServerId]));
        await Assert.ThrowsAsync<LoginDenied>(link);
        Member(new(new("567", "member"), ["333"]));
        await Assert.ThrowsAsync<LoginDenied>(link);
        Member(new(new(DiscordId, "changed"), ["333"]));
        await Assert.ThrowsAsync<LoginDenied>(link);
        await Assert.ThrowsAsync<LoginDenied>(() => Preview(user, "00123"));
        Assert.Empty(_links.Read());
        await _users.DidNotReceive().UpdateUserAsync(Arg.Any<User>());
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("promoted")]
    [InlineData("changedProvider")]
    public async Task ChangedManualAccountNeverFallsBackToAnotherUser(string change)
    {
        var user = AddUser("owner", "PocketID");
        await Link(user);
        switch (change)
        {
            case "disabled": user.SetPermission(PermissionKind.IsDisabled, true); break;
            case "deleted": _db.Remove(user.Id); break;
            case "promoted": user.SetPermission(PermissionKind.IsAdministrator, true); break;
            case "changedProvider": user.AuthenticationProviderId = "Local"; break;
        }

        var other = AddUser("someone", "Local");
        await Assert.ThrowsAsync<LoginDenied>(() => Login(other.Username));
        await Refresh();
        await _sessions.DidNotReceive().AuthenticateDirect(Arg.Any<AuthenticationRequest>());
        await _users.DidNotReceive().UpdateUserAsync(Arg.Any<User>());
        await _accounts.UnlinkAsync(user.Id, DiscordId, default);
        Assert.Empty(_links.Read());
    }

    [Fact]
    public async Task ConcurrentConfirmationsAndExistingManagedLinksCannotBeReassigned()
    {
        var original = AddUser("old", "Local");
        var other = AddUser("other", "PocketID");
        var one = await Preview(original);
        var two = await Preview(other);
        _api.MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await Task.Yield();
            return (GuildMember?)new GuildMember(new(DiscordId, "member"), ["333"]);
        });
        var first = _accounts.LinkAsync(one, default);
        var second = _accounts.LinkAsync(two, default);
        await first;
        await Assert.ThrowsAsync<LoginDenied>(() => second);
        await Assert.ThrowsAsync<LoginDenied>(() => Preview(original, "789"));
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.UnlinkAsync(other.Id, DiscordId, default));
        Assert.Equal(original.Id, Assert.Single(_links.Read()).UserId);
        var managed = await Login("fresh", "987");
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.UnlinkAsync(managed.User.Id, "987", default));
        await Assert.ThrowsAsync<LoginDenied>(() => Preview(other, "987"));
        Assert.Equal(managed.User.Id, (await Login("fresh", "987")).User.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnlinkAndMembershipLossRevokeOnlySessionsIssuedByTheManualLink(bool unlink)
    {
        var user = AddUser("owner", "PocketID");
        user.SetPermission(PermissionKind.IsAdministrator, true);
        await Link(user);
        var login = await Login("owner");
        Assert.Equal(user.Id, login.User.Id);
        var request = Assert.Single(_sessions.ReceivedCalls(),
            call => call.GetMethodInfo().Name == nameof(ISessionManager.AuthenticateDirect))
            .GetArguments().OfType<AuthenticationRequest>().Single();
        var discord = Assert.Single(_logins);
        Assert.Equal("Jellyfin Web", request.App);
        Assert.Equal(BrowserId, request.DeviceId);
        var pocket = new Device(user.Id, "PocketID", "1", "Discord sign-in", "pocket-device");
        var differentUser = new Device(Guid.NewGuid(), request.App, request.AppVersion, request.DeviceName, request.DeviceId);
        _devices.GetDevices(Arg.Is<DeviceQuery>(q => q.UserId == user.Id))
            .Returns(_ => new QueryResult<Device>([.. _logins, pocket, differentUser]));
        if (unlink)
        {
            _api.ClearReceivedCalls();
            await _accounts.UnlinkAsync(user.Id, DiscordId, default);
            Assert.Empty(_links.Read());
            Assert.Empty(_api.ReceivedCalls());
        }
        else
        {
            Member(null);
            await Refresh();
            Assert.False(Assert.Single(_links.Read()).Suspended);
            Member(new(new(DiscordId, "member"), ["333"]));
            Assert.Equal(user.Id, (await Login()).User.Id);
        }

        await _sessions.Received(1).Logout(discord);
        await _sessions.DidNotReceive().Logout(pocket);
        await _sessions.DidNotReceive().Logout(differentUser);
        await _sessions.DidNotReceive().RevokeUserTokens(Arg.Any<Guid>(), Arg.Any<string>());
        Assert.False(user.HasPermission(PermissionKind.IsDisabled));
        Assert.True(user.HasPermission(PermissionKind.IsAdministrator));
        Assert.Equal("PocketID", user.AuthenticationProviderId);
    }

    [Fact]
    public async Task PolicyChangesEndSessionsThatNoLongerMatchTheManualApproval()
    {
        var user = AddUser("existing", "PocketID");
        await Link(user);
        var discord = new Device(user.Id, "Discord Auth", "1", "Browser", "DiscordAuth-manual-123");
        var local = new Device(user.Id, "Jellyfin", "1", "Browser", "local");
        _devices.GetDevices(Arg.Is<DeviceQuery>(q => q.UserId == user.Id))
            .Returns(new QueryResult<Device>([discord, local]));
        var consumer = new ManualSignInChanges(_links, _accounts);
        await consumer.OnEvent(new UserUpdatedEventArgs(user));
        await _sessions.DidNotReceive().Logout(Arg.Any<Device>());

        user.SetPermission(PermissionKind.IsAdministrator, true);
        await consumer.OnEvent(new UserUpdatedEventArgs(user));
        await _sessions.Received(1).Logout(discord);
        Assert.True(user.HasPermission(PermissionKind.IsAdministrator));

        await _accounts.UnlinkAsync(user.Id, DiscordId, default);
        await Link(user);
        _sessions.ClearReceivedCalls();
        await consumer.OnEvent(new UserUpdatedEventArgs(user));
        await _sessions.DidNotReceive().Logout(Arg.Any<Device>());
        user.AuthenticationProviderId = "Local";
        await consumer.OnEvent(new UserUpdatedEventArgs(user));
        await _sessions.Received(1).Logout(discord);
        await _sessions.DidNotReceive().Logout(local);
    }

    [Fact]
    public async Task ServerApiKeysOrdinaryUsersAndDisabledAdminsCannotManageSignIns()
    {
        var controller = new AdminController(() => _settings, Substitute.For<IApplicationPaths>(), _api,
            _library, _users, _links, _accounts, NullLogger<AdminController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var user = AddUser("regular", "Local");
        var disabled = AddUser("disabled", "Local");
        disabled.SetPermission(PermissionKind.IsAdministrator, true);
        disabled.SetPermission(PermissionKind.IsDisabled, true);
        var target = AddUser("existing", "PocketID");
        var pair = new AdminController.AccountPair(target.Id, DiscordId);
        var request = new AdminController.LinkRequest(target.Id, DiscordId, target.Username, "member", false);
        foreach (var actor in new[] { Guid.Empty, user.Id, disabled.Id })
        {
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("Jellyfin-UserId", actor.ToString("N"))], "Test"));
            Assert.IsType<ForbidResult>(await controller.Preview(pair, default));
            Assert.IsType<ForbidResult>(await controller.Link(request, default));
            Assert.IsType<ForbidResult>(await controller.Unlink(pair, default));
            Assert.IsType<ForbidResult>(await controller.RemoveMissing(pair, default));
        }

        Assert.Empty(_links.Read());
        Assert.Empty(_api.ReceivedCalls());
    }

    [Fact]
    public async Task OriginalLinkFileStaysDiscordManagedWhenAddingAnotherSignIn()
    {
        var old = AddUser("before", DiscordAuthenticationProvider.ProviderId);
        var file = Path.Combine(_folder.FullName, "Jellyfin.Plugin.DiscordAuth.links.json");
        await File.WriteAllTextAsync(file, $$"""
            [{"DiscordId":"765","UserId":"{{old.Id}}","Suspended":false}]
            """);
        var admin = AddUser("existing", "Local");
        await Link(admin);
        Assert.Null(_links.Read().Single(l => l.UserId == old.Id).Manual);
        Assert.NotNull(_links.Read().Single(l => l.UserId == admin.Id).Manual);
        Assert.Equal(old.Id, (await Login("after", "765")).User.Id);
        Assert.Equal("after", old.Username);
        Assert.Equal(admin.Id, (await Login()).User.Id);
        Assert.Equal("existing", admin.Username);
    }

    [Fact]
    public void InvalidManualLinksAreRejected()
    {
        var user = AddUser("existing", "Local");
        Assert.Throws<InvalidDataException>(() => _links.Save([new(DiscordId, user.Id, Manual: new("", true))]));
        Assert.Throws<InvalidDataException>(() => _links.Save([new(DiscordId, user.Id, true, new("Local", false))]));
        Assert.Empty(_links.Read());
    }
}
