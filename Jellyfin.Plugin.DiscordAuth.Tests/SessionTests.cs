using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Events.Users;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Services;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Querying;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.DiscordAuth.Tests;

public sealed partial class AccountTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiscordLoginUsesTheWebSessionKeyForExistingAndNewUsers(bool manual)
    {
        if (manual)
        {
            await Link(AddUser("Owner", "PocketID"));
        }

        var result = await Login();
        await _sessions.Received(1).AuthenticateDirect(Arg.Is<AuthenticationRequest>(r =>
            r.App == "Jellyfin Web" && r.DeviceId == BrowserId && r.UserId == result.User.Id));
        var saved = Assert.Single(_links.Read());
        var stored = JsonSerializer.Serialize(saved);
        Assert.DoesNotContain(result.AccessToken, stored, StringComparison.Ordinal);
        Assert.DoesNotContain(BrowserId, stored, StringComparison.Ordinal);
        if (manual)
        {
            Assert.Equal(Assert.Single(_logins).Id, Assert.Single(saved.DiscordDeviceKeys!));
        }
        else
        {
            Assert.Null(saved.DiscordDeviceKeys);
        }
    }

    [Fact]
    public async Task ReplacementLoginsOnTheSameBrowserAreNotRevokedByUnlink()
    {
        var user = AddUser("Member", "Local");
        await Link(user);
        await Login();
        var original = Assert.Single(_logins);
        await Login();
        var replacement = Assert.Single(_logins);
        Assert.NotEqual(original.Id, replacement.Id);
        Assert.Equal(replacement.Id, Assert.Single(Assert.Single(_links.Read()).DiscordDeviceKeys!));

        await _accounts.SignInAsync(_settings, new(DiscordId, "member"), "127.0.0.1", "second", default);
        var other = _logins.Single(d => d.DeviceId == "second");
        Assert.Equal(2, Assert.Single(_links.Read()).DiscordDeviceKeys!.Length);
        var local = IssueDevice(user.Id, "Jellyfin Web", BrowserId);
        await _accounts.UnlinkAsync(user.Id, DiscordId, default);
        await _sessions.Received(1).Logout(other);
        await _sessions.DidNotReceive().Logout(local);
    }

    [Fact]
    public async Task PolicyChangeRevokesOldAndNewDiscordSessionsButNotOtherLogins()
    {
        var user = AddUser("Member", "Local");
        await Link(user);
        var legacy = IssueDevice(user.Id, "Discord Auth", "DiscordAuth-manual-legacy");
        var local = IssueDevice(user.Id, "Jellyfin Web", "DiscordAuth-manual-unrelated");
        await Login();
        var current = _logins.Single(d => d.DeviceId == BrowserId);
        user.SetPermission(PermissionKind.IsAdministrator, true);
        await new ManualSignInChanges(_links, _accounts).OnEvent(new UserUpdatedEventArgs(user));
        await _sessions.Received(1).Logout(legacy);
        await _sessions.Received(1).Logout(current);
        await _sessions.DidNotReceive().Logout(local);
    }

    [Fact]
    public async Task MissingIssuedDeviceRevokesTheUntrackedLogin()
    {
        var user = AddUser("Member", "Local");
        await Link(user);
        _devices.GetDevices(Arg.Any<DeviceQuery>()).Returns(new QueryResult<Device>());
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        await _sessions.Received(1).Logout(Assert.Single(_logins).AccessToken);
        Assert.Null(Assert.Single(_links.Read()).DiscordDeviceKeys);
    }
}
