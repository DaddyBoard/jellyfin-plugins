using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Services;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.DiscordAuth.Tests;

public sealed partial class AccountTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ASlowMemberRequestCannotBlockAnotherIdentityOrLoseItsNewLink()
    {
        var lookup = new TaskCompletionSource<GuildMember?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>()).Returns(lookup.Task);
        var slow = Login();
        try
        {
            var fast = await Login("someone", "987").WaitAsync(Timeout);
            Assert.False(slow.IsCompleted);
            Assert.Equal(fast.User.Id, Assert.Single(_links.Read()).UserId);
        }
        finally
        {
            lookup.SetResult(new(new(DiscordId, "member"), ["333"]));
        }

        var first = await slow;
        Assert.Equal(2, _links.Read().Length);
        Assert.Equal(first.User.Id, _links.Read().Single(l => l.DiscordId == DiscordId).UserId);
    }

    [Fact]
    public async Task ALoginWaitsForAnEarlierGatewayCheckOfThatMemberThenVerifiesAgain()
    {
        var id = (await Login()).User.Id;
        var lookup = new TaskCompletionSource<GuildMember?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.ClearReceivedCalls();
        _api.MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>())
            .Returns(lookup.Task, Task.FromResult<GuildMember?>(null));
        var refresh = Refresh();
        var login = Login();
        Assert.False(login.IsCompleted);
        await _api.Received(1).MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>());
        lookup.SetResult(new(new(DiscordId, "member"), ["333"]));
        await refresh;
        await Assert.ThrowsAsync<LoginDenied>(() => login);
        await _api.Received(2).MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>());
        Assert.True(_db[id].HasPermission(PermissionKind.IsDisabled));
    }

    [Fact]
    public async Task ConcurrentDiscordIdsCannotBothClaimTheSameJellyfinAccount()
    {
        var user = AddUser("existing", "Local");
        var one = await Preview(user);
        var two = await Preview(user, "987");
        var lookup = new TaskCompletionSource<GuildMember?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.MemberAsync(_settings, DiscordId, Arg.Any<CancellationToken>()).Returns(lookup.Task);
        var slow = _accounts.LinkAsync(one, default);
        try
        {
            await _accounts.LinkAsync(two, default).WaitAsync(Timeout);
        }
        finally
        {
            lookup.SetResult(new(new(DiscordId, "member"), ["333"]));
        }

        await Assert.ThrowsAsync<LoginDenied>(() => slow);
        Assert.Equal("987", Assert.Single(_links.Read()).DiscordId);
    }

    [Fact]
    public async Task ASlowPictureDoesNotHoldTheLoginOrTheNextMembershipCheck()
    {
        ServeAvatars();
        var user = AddUser("existing", "Local");
        await Link(user);
        var pending = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var profile = new DiscordProfile(DiscordId, "member", "slow");
        _api.AvatarAsync(profile, Arg.Any<CancellationToken>()).Returns(pending.Task);
        var timings = new SignInTimings();
        try
        {
            var signIn = _accounts.SignInAsync(_settings, profile, "127.0.0.1", BrowserId, default, timings);
            Assert.Equal(user.Id, (await signIn.WaitAsync(Timeout)).User.Id);
            Assert.False(pending.Task.IsCompleted);
            Assert.Contains("membership;dur=", timings.ToString(), StringComparison.Ordinal);
            Assert.Contains("avatar-wait;dur=", timings.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(DiscordId, timings.ToString(), StringComparison.Ordinal);
            Member(null);
            await Assert.ThrowsAsync<LoginDenied>(() => Login().WaitAsync(Timeout));
        }
        finally
        {
            pending.SetResult([1, 2, 3]);
        }
    }

    [Fact]
    public async Task RejoiningAfterSuspensionStillRefreshesThePicture()
    {
        ServeAvatars();
        var id = (await Login()).User.Id;
        Member(null);
        await Refresh();
        Member(new(new(DiscordId, "member"), ["333"]));
        var result = await _accounts.SignInAsync(_settings, new(DiscordId, "member", "new"), "127.0.0.1", BrowserId, default);
        Assert.Equal(id, result.User.Id);
        Assert.Equal("new", await File.ReadAllTextAsync(_db[id].ProfileImage!.Path));
    }
}
