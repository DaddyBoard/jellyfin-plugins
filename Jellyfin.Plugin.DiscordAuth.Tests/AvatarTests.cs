using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Services;
using MediaBrowser.Model.Drawing;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.DiscordAuth.Tests;

public sealed partial class AccountTests
{
    private void ServeAvatars()
    {
        _images.GetImageDimensions(Arg.Any<string>()).Returns(new ImageDimensions(48, 48));
        _api.AvatarAsync(Arg.Any<DiscordProfile>(), Arg.Any<CancellationToken>())
            .Returns(call => System.Text.Encoding.UTF8.GetBytes(call.Arg<DiscordProfile>().Avatar ?? "default"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkAndRelinkUseTheConfirmedMembersPictureAndEveryDiscordLoginRefreshesIt(bool relink)
    {
        ServeAvatars();
        var user = AddUser("Friend", "PocketID");
        var other = AddUser("member", "Local");
        var upload = new ImageInfo(Path.Combine(_folder.FullName, "local.png"));
        await File.WriteAllTextAsync(upload.Path, "original");
        user.ProfileImage = upload;
        if (relink)
        {
            _links.Save([new AccountLink(DiscordId, Guid.NewGuid())]);
        }

        Member(new(new(DiscordId, "member", "preview"), ["333"]));
        var review = await Preview(user);
        Assert.Same(upload, user.ProfileImage);
        await _api.DidNotReceive().AvatarAsync(Arg.Any<DiscordProfile>(), Arg.Any<CancellationToken>());

        Member(new(new(DiscordId, "member", "confirmed"), ["333"]));
        await _accounts.LinkAsync(review, default);
        var first = user.ProfileImage!;
        Assert.Equal("confirmed", await File.ReadAllTextAsync(first.Path));
        Assert.Equal("original", await File.ReadAllTextAsync(upload.Path));

        var oauth = new DiscordProfile(DiscordId, "member", "current");
        async Task SignIn() => Assert.Equal(user.Id, (await _accounts.SignInAsync(_settings, oauth, "127.0.0.1", BrowserId, default)).User.Id);
        await SignIn();
        var second = user.ProfileImage!;
        Assert.Equal("current", await File.ReadAllTextAsync(second.Path));
        Assert.Equal(first.Path, second.Path);
        Assert.NotSame(first, second);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(second.Path)!));
        await SignIn();
        Assert.Same(second, user.ProfileImage);
        user.ProfileImage = upload;
        await SignIn();
        Assert.Equal("current", await File.ReadAllTextAsync(user.ProfileImage!.Path));
        await _api.Received(2).AvatarAsync(oauth, Arg.Any<CancellationToken>());
        Assert.Null(other.ProfileImage);
        Assert.Equal("Friend", user.Username);
        Assert.Equal("PocketID", user.AuthenticationProviderId);
        Assert.False(user.HasPermission(PermissionKind.IsAdministrator));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-2")]
    public async Task UpgradesKeepEitherPreviousPicturePathReadableAndRefreshTheImageTag(string suffix)
    {
        ServeAvatars();
        var user = AddUser("Existing", "Local");
        var directory = _folder.CreateSubdirectory(Path.Combine("discord-auth", "avatars"));
        var path = Path.Combine(directory.FullName, $"{user.Id:N}{suffix}.png");
        await File.WriteAllTextAsync(path, "old");
        user.ProfileImage = new ImageInfo(path) { LastModified = DateTime.UnixEpoch };

        await Link(user);

        Assert.Equal(path, user.ProfileImage!.Path);
        Assert.NotEqual(DateTime.UnixEpoch, user.ProfileImage.LastModified);
        Assert.Equal("default", await File.ReadAllTextAsync(path));
        Assert.Single(directory.GetFiles());
    }

    [Fact]
    public async Task PictureFailuresPreserveTheLinkSessionAndLastGoodPicture()
    {
        var user = AddUser("Owner", "Local");
        user.SetPermission(PermissionKind.IsAdministrator, true);
        _api.AvatarAsync(Arg.Any<DiscordProfile>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<byte[]>(new HttpRequestException()));
        await Link(user);
        Assert.Null(user.ProfileImage);
        Assert.Equal(user.Id, (await Login()).User.Id);

        ServeAvatars();
        Assert.Equal(user.Id, (await Login()).User.Id);
        var previous = user.ProfileImage!;
        Assert.Equal("default", await File.ReadAllTextAsync(previous.Path));
        var changed = new DiscordProfile(DiscordId, "member", "different");
        _images.GetImageDimensions(Arg.Any<string>()).Returns(default(ImageDimensions));
        Assert.Equal(user.Id, (await _accounts.SignInAsync(_settings, changed, "127.0.0.1", BrowserId, default)).User.Id);
        Assert.Same(previous, user.ProfileImage);
        _images.GetImageDimensions(Arg.Any<string>()).Returns(new ImageDimensions(48, 48));
        _users.UpdateUserAsync(user).Returns(Task.FromException(new IOException()));
        Assert.Equal(user.Id, (await _accounts.SignInAsync(_settings, changed, "127.0.0.1", BrowserId, default)).User.Id);
        Assert.Same(previous, user.ProfileImage);
        Assert.Equal("default", await File.ReadAllTextAsync(previous.Path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(previous.Path)!));
        Assert.True(user.HasPermission(PermissionKind.IsAdministrator));
    }

    [Fact]
    public async Task AProviderChangeDuringDownloadCannotOverwriteTheAccountOrReturnASession()
    {
        ServeAvatars();
        var user = AddUser("Owner", "PocketID");
        await Link(user);
        var picture = user.ProfileImage;
        _api.AvatarAsync(Arg.Any<DiscordProfile>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            user.AuthenticationProviderId = "Local";
            return new byte[] { 1, 2, 3 };
        });

        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.SignInAsync(
            _settings, new(DiscordId, "member", "changed"), "127.0.0.1", BrowserId, default));
        await _sessions.Received(1).Logout(Assert.Single(_logins).AccessToken);
        Assert.Equal("Local", user.AuthenticationProviderId);
        Assert.Same(picture, user.ProfileImage);
    }

    [Fact]
    public async Task RejectedLinksDeniedSignInsAndGatewayEventsCannotChangeThePicture()
    {
        ServeAvatars();
        var user = AddUser("Owner", "Local");
        user.SetPermission(PermissionKind.IsAdministrator, true);
        var review = await Preview(user);
        await Assert.ThrowsAsync<LoginDenied>(() => _accounts.LinkAsync(review with { IsAdministrator = false }, default));
        await _api.DidNotReceive().AvatarAsync(Arg.Any<DiscordProfile>(), Arg.Any<CancellationToken>());
        await _accounts.LinkAsync(review, default);
        var picture = user.ProfileImage;
        _api.ClearReceivedCalls();
        Member(new(new(DiscordId, "member", "changed"), ["333"]));
        await Refresh();
        user.SetPermission(PermissionKind.IsDisabled, true);
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        user.SetPermission(PermissionKind.IsDisabled, false);
        Member(null);
        await Assert.ThrowsAsync<LoginDenied>(() => Login());
        Assert.Same(picture, user.ProfileImage);
        await _api.DidNotReceive().AvatarAsync(Arg.Any<DiscordProfile>(), Arg.Any<CancellationToken>());
    }
}
