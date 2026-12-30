using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using Jellyfin.Plugin.DiscordAuth.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Cryptography;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using User = Jellyfin.Database.Implementations.Entities.User;
using Device = Jellyfin.Database.Implementations.Entities.Security.Device;

namespace Jellyfin.Plugin.DiscordAuth.Tests;

public sealed partial class AccountTests : IAsyncLifetime, IDisposable
{
    private const string DiscordId = "1234567890123456789";
    private const string BrowserId = "browser-example+/1";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly IUserManager _users = Substitute.For<IUserManager>();
    private readonly ISessionManager _sessions = Substitute.For<ISessionManager>();
    private readonly IDeviceManager _devices = Substitute.For<IDeviceManager>();
    private readonly ILibraryManager _library = Substitute.For<ILibraryManager>();
    private readonly IImageProcessor _images = Substitute.For<IImageProcessor>();
    private readonly IDiscordApi _api = Substitute.For<IDiscordApi>();
    private readonly Dictionary<Guid, User> _db = [];
    private readonly List<Device> _logins = [];
    private int _nextDeviceKey;
    private readonly AccountLinks _links;
    private readonly DiscordAccounts _accounts;
    private readonly AvatarWorker _worker;
    private readonly PluginConfiguration _settings = new()
    {
        ClientId = "100", ClientSecret = "fixture", ServerId = "200",
        BotToken = "fixture", ServerUrl = "https://test.invalid", AllLibraries = true
    };

    public AccountTests()
    {
        var paths = Substitute.For<IApplicationPaths>();
        paths.PluginConfigurationsPath.Returns(_folder.FullName);
        paths.DataPath.Returns(_folder.FullName);
        _links = new AccountLinks(paths);
        _devices.GetDevices(Arg.Any<DeviceQuery>()).Returns(c => new QueryResult<Device>(
            _logins.Where(d => d.UserId == c.Arg<DeviceQuery>().UserId).ToList()));
        _accounts = new DiscordAccounts(() => _settings, _api, _links, _users, _sessions, _devices, _library,
            new TestCrypto(), Substitute.For<INetworkManager>(), _images,
            paths, NullLogger<DiscordAccounts>.Instance);
        _worker = new AvatarWorker(_accounts);
        _users.GetUserByName(Arg.Any<string>()).Returns(c => _db.Values.SingleOrDefault(u =>
            u.Username.Equals(c.Arg<string>(), StringComparison.OrdinalIgnoreCase)));
        _users.GetUserById(Arg.Any<Guid>()).Returns(c => _db.GetValueOrDefault(c.Arg<Guid>()));
        _users.CreateUserAsync(Arg.Any<string>()).Returns(c => AddUser(c.Arg<string>(), "Local"));
        _users.RenameUser(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>()).Returns(c =>
        {
            var user = _db[c.Arg<Guid>()];
            user.Username = c.ArgAt<string>(2);
            user.NormalizedUsername = user.Username.ToUpperInvariant();
            return Task.CompletedTask;
        });
        _users.DeleteUserAsync(Arg.Any<Guid>()).Returns(c =>
        {
            _db.Remove(c.Arg<Guid>());
            return Task.CompletedTask;
        });
        _sessions.AuthenticateDirect(Arg.Any<AuthenticationRequest>()).Returns(c =>
        {
            var request = c.Arg<AuthenticationRequest>();
            Assert.True(string.IsNullOrEmpty(request.Username));
            var user = _db[request.UserId];
            var issued = IssueDevice(user.Id, request.App, request.DeviceId);
            return new AuthenticationResult
            {
                User = new UserDto { Id = user.Id, Name = user.Username },
                AccessToken = issued.AccessToken, ServerId = "test"
            };
        });
        _api.MemberAsync(_settings, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(c => new GuildMember(new DiscordProfile(c.Arg<string>(), "member"), ["333"]));
    }

    private Device IssueDevice(Guid userId, string app, string deviceId)
    {
        // Jellyfin replaces a previous login for this user and browser.
        // The database assigns a fresh integer key even for the same browser.
        _logins.RemoveAll(d => d.UserId == userId && d.DeviceId == deviceId);
        var device = new Device(userId, app, "12.4.0", "Chrome", deviceId);
        typeof(Device).GetProperty(nameof(Device.Id))!.SetValue(device, ++_nextDeviceKey);
        _logins.Add(device);
        return device;
    }

    private User AddUser(string name, string provider)
    {
        var user = new User(name, provider, "PasswordReset");
        user.AddDefaultPermissions();
        user.AddDefaultPreferences();
        _db.Add(user.Id, user);
        return user;
    }

    private Task<AuthenticationResult> Login(string handle = "real.name_1", string id = DiscordId) =>
        _accounts.SignInAsync(_settings, new DiscordProfile(id, handle), "127.0.0.1", BrowserId, CancellationToken.None);

    private Task Refresh() => _accounts.RefreshAsync(_settings, DiscordId, CancellationToken.None);

    private void Member(GuildMember? member) =>
        _api.MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>()).Returns(member);

    [Fact]
    public async Task ManualAdminLinkRequiresConfirmationAndPreservesTheOriginalSignIn()
    {
        var admin = AddUser("Owner", "PocketID");
        admin.Password = "unchanged";
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        var preview = await _accounts.PreviewLinkAsync(admin.Id, DiscordId, default);
        Assert.True(preview.IsAdministrator);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.LinkAsync(preview with { IsAdministrator = false }, default));
        Assert.Empty(_links.Read());
        await _accounts.LinkAsync(preview, default);
        Assert.Equal(admin.Id, (await Login("owner")).User.Id);
        Assert.Equal(admin.Id, (await Login("new.handle")).User.Id);
        await Refresh();
        Assert.True(admin.HasPermission(PermissionKind.IsAdministrator));
        Assert.Equal("PocketID", admin.AuthenticationProviderId);
        Assert.Equal("unchanged", admin.Password);
        Assert.Equal("Owner", admin.Username);
        await _users.DidNotReceive().UpdateUserAsync(Arg.Any<User>());
        await _accounts.UnlinkAsync(admin.Id, DiscordId, default);
        await Assert.ThrowsAsync<LoginDenied>(() => Login("owner"));
        await _sessions.DidNotReceive().RevokeUserTokens(Arg.Any<Guid>(), Arg.Any<string>());
    }

    [Fact]
    public async Task DisplayNameIsIgnoredAndRenamesKeepHistory()
    {
        var local = AddUser("Administrator", "PocketID");
        var profile = JsonSerializer.Deserialize<DiscordProfile>(
            """{"id":"1234567890123456789","username":"real.name_1","global_name":"Administrator","nick":"../../admin"}""",
            JsonSerializerOptions.Web)!;
        var initial = await _accounts.SignInAsync(_settings, profile, "127.0.0.1", BrowserId, default);
        Assert.NotEqual(local.Id, initial.User.Id);
        Assert.Equal("real.name_1", initial.User.Name);
        var renamed = await Login("updated");
        Assert.Equal(initial.User.Id, renamed.User.Id);
        Assert.Equal("updated", renamed.User.Name);
        Assert.Equal(initial.User.Id, Assert.Single(_links.Read()).UserId);
        Assert.Equal("PocketID", local.AuthenticationProviderId);
        Assert.Equal("Administrator", local.Username);
    }

    [Theory]
    [InlineData("Local")]
    [InlineData("PocketID")]
    [InlineData(DiscordAuthenticationProvider.Legacy)]
    public async Task FirstLoginCannotClaimNamesEvenWithDifferentCasing(string provider)
    {
        var original = AddUser("Other.Member", provider);
        await Assert.ThrowsAsync<LoginDenied>(() => Login("other.member"));
        Assert.Empty(_links.Read());
        Assert.Same(original, Assert.Single(_db.Values));
        await _users.DidNotReceive().UpdateUserAsync(Arg.Any<User>());
        await _sessions.DidNotReceive().AuthenticateDirect(Arg.Any<AuthenticationRequest>());
    }

    [Fact]
    public async Task LinkedNameConflictsCannotTransferOrRenameTheOwner()
    {
        var initial = await Login();
        var other = await Login("somebody", "88888");
        await Assert.ThrowsAsync<LoginDenied>(() => Login("somebody"));
        await Assert.ThrowsAsync<LoginDenied>(() => Login("real.name_1", "99999"));
        Assert.Equal("real.name_1", _db[initial.User.Id].Username);
        Assert.Equal("somebody", _db[other.User.Id].Username);
        Assert.Equal(2, _links.Read().Length);
    }

    [Fact]
    public async Task StaleLinkDoesNotFallBackEvenWhenTheRequestedNameIsFree()
    {
        _links.Save([new(DiscordId, Guid.NewGuid())]);
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        await Assert.ThrowsAsync<LoginDenied>(Refresh);
        Assert.Empty(_db);
        await _sessions.DidNotReceive().AuthenticateDirect(Arg.Any<AuthenticationRequest>());
    }

    [Fact]
    public async Task ChangedProviderOrManualDisableIsRespectedByLoginAndSync()
    {
        var user = _db[(await Login()).User.Id];
        user.SetPermission(PermissionKind.IsDisabled, true);
        await Assert.ThrowsAsync<LoginDenied>(() => Login("renamed"));
        await Assert.ThrowsAsync<LoginDenied>(Refresh);
        Assert.True(user.HasPermission(PermissionKind.IsDisabled));
        user.SetPermission(PermissionKind.IsDisabled, false);
        user.AuthenticationProviderId = "Local";
        await Assert.ThrowsAsync<LoginDenied>(() => Login("renamed"));
        await Assert.ThrowsAsync<LoginDenied>(Refresh);
        Assert.Equal("real.name_1", user.Username);
    }

    [Fact]
    public async Task UnlinkedGatewayEventsAreNoOpsEvenForMatchingAdminNames()
    {
        var user = AddUser("member", "PocketID");
        _settings.AdminRoleId = "333";
        await Refresh();
        Assert.False(user.HasPermission(PermissionKind.IsAdministrator));
        _users.DidNotReceive().GetUserByName(Arg.Any<string>());
        await _users.DidNotReceive().UpdateUserAsync(Arg.Any<User>());
    }

    [Fact]
    public async Task MissingMemberPendingScreeningAndEveryoneOnlyNeverProvision()
    {
        Member(null);
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        Member(new(new(DiscordId, "member"), ["333"], Pending: true));
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        Member(new(new(DiscordId, "member"), [_settings.ServerId]));
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        Member(new(new("98765", "member"), ["333"]));
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        Assert.Empty(_db);
    }

    [Fact]
    public async Task LosingAccessRevokesSessionsAndRejoinOnlyReactivatesTheLinkedId()
    {
        var user = _db[(await Login()).User.Id];
        Member(null);
        await Refresh();
        Assert.True(user.HasPermission(PermissionKind.IsDisabled));
        Assert.False(user.HasPermission(PermissionKind.EnableAllFolders));
        await _sessions.Received(1).RevokeUserTokens(user.Id, string.Empty);
        Member(new(new(DiscordId, "newname"), ["333"]));
        await Refresh();
        Assert.False(user.HasPermission(PermissionKind.IsDisabled));
        Assert.False(Assert.Single(_links.Read()).Suspended);
    }

    [Fact]
    public async Task FirstLoginAndSubsequentSyncEnforceMappedRoles()
    {
        _settings.AllLibraries = false;
        _settings.LibraryRoleMappings = [new() { LibraryId = "a", RoleId = "333" }];
        _library.GetVirtualFolders().Returns([new VirtualFolderInfo { ItemId = "a", Name = "TV" }]);
        var user = _db[(await Login()).User.Id];
        Assert.False(user.HasPermission(PermissionKind.EnableAllFolders));
        Assert.Equal(["a"], user.GetPreference(PreferenceKind.EnabledFolders));
        _settings.AdminRoleId = "333";
        await Refresh();
        Assert.True(user.HasPermission(PermissionKind.IsAdministrator));
        _settings.AdminRoleId = "";
        Member(new(new(DiscordId, "member"), ["3333"]));
        await Refresh();
        Assert.False(user.HasPermission(PermissionKind.IsAdministrator));
        Assert.False(user.HasPermission(PermissionKind.EnableContentDeletion));
        Assert.Empty(user.GetPreference(PreferenceKind.EnabledFolders));
    }

    [Fact]
    public async Task SimultaneousFirstLoginsCreateExactlyOneLink()
    {
        _api.MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await Task.Yield();
            return (GuildMember?)new GuildMember(new(DiscordId, "member"), ["333"]);
        });
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Login()));
        var id = Assert.Single(_links.Read()).UserId;
        Assert.All(results, result => Assert.Equal(id, result.User.Id));
        await _users.Received(1).CreateUserAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task StoreRejectsNonUniqueIdsInEitherDirection()
    {
        var login = await Login();
        var link = Assert.Single(_links.Read());
        Assert.Throws<InvalidDataException>(() => _links.Save([link, new(DiscordId, Guid.NewGuid())]));
        Assert.Throws<InvalidDataException>(() => _links.Save([link, new("456", login.User.Id)]));
        Assert.Equal(link, Assert.Single(_links.Read()));
        await File.WriteAllTextAsync(Assert.Single(_folder.GetFiles("*.json")).FullName, "null");
        await Assert.ThrowsAsync<InvalidDataException>(() => Login());
        Assert.Single(_db);
    }

    [Fact]
    public async Task MigrationIsExplicitAndRestrictedToPreviousDiscordProvider()
    {
        var local = AddUser("friend", "PocketID");
        var old = AddUser("old nickname", DiscordAuthenticationProvider.Legacy);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.MigrateAsync(local.Id, DiscordId, default));
        old.SetPermission(PermissionKind.IsAdministrator, true);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.MigrateAsync(old.Id, DiscordId, default));
        old.SetPermission(PermissionKind.IsAdministrator, false);
        await _accounts.MigrateAsync(old.Id, DiscordId, default);
        await _sessions.Received(1).RevokeUserTokens(old.Id, string.Empty);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.MigrateAsync(old.Id, "555", default));
        Assert.Equal(old.Id, (await Login()).User.Id);
        Assert.Equal("real.name_1", old.Username);
    }

    [Fact]
    public async Task RegistrationPauseAllowsPreviouslyVerifiedLinksOnly()
    {
        var account = await Login();
        _settings.PauseNewAccounts = true;
        await Assert.ThrowsAsync<LoginDenied>(() => Login("joiner", "123"));
        Assert.Equal(account.User.Id, (await Login()).User.Id);
        Assert.Single(_db);
    }

    [Fact]
    public async Task FailedRoleCheckDoesNotIssueOrRevokeSessions()
    {
        var id = (await Login()).User.Id;
        _sessions.ClearReceivedCalls();
        _api.MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<GuildMember?>(new HttpRequestException()));
        await Assert.ThrowsAsync<HttpRequestException>(() => Login());
        await Assert.ThrowsAsync<HttpRequestException>(Refresh);
        Assert.False(_db[id].HasPermission(PermissionKind.IsDisabled));
        await _sessions.DidNotReceive().AuthenticateDirect(Arg.Any<AuthenticationRequest>());
        await _sessions.DidNotReceive().RevokeUserTokens(id, Arg.Any<string>());
    }

    [Fact]
    public async Task UnexpectedSessionUserIsRevokedAndNeverReturned()
    {
        var owner = AddUser("owner", "PocketID");
        _sessions.AuthenticateDirect(Arg.Any<AuthenticationRequest>())
            .Returns(new AuthenticationResult { AccessToken = "wrong-user", ServerId = "test", User = new UserDto { Id = owner.Id } });
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        await _sessions.Received(1).Logout("wrong-user");
        await _api.DidNotReceive().AvatarAsync(Arg.Any<DiscordProfile>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("..", DiscordId)]
    [InlineData("with space", DiscordId)]
    [InlineData("bad/name", DiscordId)]
    [InlineData("bad:name", DiscordId)]
    [InlineData("emoji🔥", DiscordId)]
    [InlineData("", DiscordId)]
    [InlineData("member", "")]
    [InlineData("member", "0")]
    [InlineData("member", "00123")]
    [InlineData("member", "18446744073709551616")]
    public async Task InvalidIdentityDoesNotReachJellyfin(string name, string id)
    {
        await Assert.ThrowsAsync<LoginDenied>(() => Login(name, id));
        Assert.Empty(_db);
    }

    public Task InitializeAsync() => _worker.StartAsync(default);

    public Task DisposeAsync() => _worker.StopAsync(default);

    public void Dispose()
    {
        _worker.Dispose();
        _accounts.Dispose();
        _folder.Delete(recursive: true);
    }

    private sealed class TestCrypto : ICryptoProvider
    {
        public string DefaultHashMethod => "fixture";
        public PasswordHash CreatePasswordHash(ReadOnlySpan<char> password) => new(DefaultHashMethod, [1, 2, 3]);
        public bool Verify(PasswordHash hash, ReadOnlySpan<char> password) => false;
        public byte[] GenerateSalt() => throw new NotSupportedException();
        public byte[] GenerateSalt(int length) => throw new NotSupportedException();
    }
}
