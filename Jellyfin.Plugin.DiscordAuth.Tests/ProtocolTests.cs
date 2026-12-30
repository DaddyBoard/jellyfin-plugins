using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using Jellyfin.Plugin.DiscordAuth.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.DiscordAuth.Tests;

public sealed class ProtocolTests
{
    private readonly PluginConfiguration _config = new()
    {
        ClientId = "123", ClientSecret = "fixture", ServerId = "456",
        BotToken = "fixture-bot", ServerUrl = "https://media.invalid/jellyfin/"
    };

    [Fact]
    public void DashboardAndSettingsUseTheNewNameWhileTheLoaderCanReplaceOldVersions()
    {
        var paths = Substitute.For<IApplicationPaths>();
        paths.PluginsPath.Returns(Path.GetTempPath());
        var plugin = new Plugin(paths, Substitute.For<IXmlSerializer>());
        Assert.Equal("Discord Auth", plugin.GetPluginInfo().Name);
        Assert.Equal("Discord Auth", Assert.Single(plugin.GetPages()).Name);
        Assert.Equal("Discord Auth (DaddyBoard)", plugin.Name);
        Assert.Equal("Jellyfin.Plugin.DiscordAuth.xml", plugin.GetPluginInfo().ConfigurationFileName);
    }

    [Fact]
    public void AuthorizationUsesOnlyIdentifyAndTheConfiguredPublicCallback()
    {
        var controller = Controller(Substitute.For<IDiscordApi>());
        controller.Request.Host = new HostString("internal.invalid");
        var redirect = Assert.IsType<RedirectResult>(controller.Login());
        var url = new Uri(redirect.Url);
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal("discord.com", url.Host);
        Assert.Equal("identify", query["scope"].ToString());
        Assert.Equal("https://media.invalid/jellyfin/DiscordAuth/Callback", query["redirect_uri"].ToString());
        var cookie = controller.Response.Headers.SetCookie.ToString();
        Assert.Contains(query["state"].ToString(), cookie, StringComparison.Ordinal);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/jellyfin/DiscordAuth/", cookie, StringComparison.Ordinal);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("", "https://media.invalid")]
    [InlineData("wrong", "https://media.invalid")]
    [InlineData("correct", "https://unrelated.invalid")]
    public async Task InvalidBrowserStateOrOriginStopsBeforeExchange(string state, string origin)
    {
        var api = Substitute.For<IDiscordApi>();
        var controller = Controller(api);
        controller.Request.Headers.Origin = origin;
        var expected = new string('a', 64);
        controller.Request.Headers.Cookie = "Jellyfin.DiscordAuth.State=" + expected;
        var input = new DiscordController.OAuthCode("fixture-code", state == "correct" ? expected : state, "browser");
        Assert.IsType<BadRequestObjectResult>(await controller.Exchange(input, default));
        await api.DidNotReceive().IdentifyAsync(Arg.Any<PluginConfiguration>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidBrowserIdentityIsRejectedBeforeContactingDiscord()
    {
        var api = Substitute.For<IDiscordApi>();
        var state = new string('x', 64);
        foreach (var id in new[] { string.Empty, " ", "a\r\nb", new string('x', 257) })
        {
            var controller = Controller(api);
            controller.Request.Headers.Origin = "https://media.invalid";
            controller.Request.Headers.Cookie = "Jellyfin.DiscordAuth.State=" + state;
            var result = await controller.Exchange(new("fixture", state, id), default);
            Assert.IsType<BadRequestObjectResult>(result);
        }

        Assert.Empty(api.ReceivedCalls());
    }

    [Fact]
    public async Task TokensStayOnTheirOwnRequestsAndDisplayNamesAreIgnored()
    {
        var handler = new Handler(request =>
        {
            var uri = request.RequestUri!;
            var authorization = request.Headers.Authorization?.ToString();
            if (uri.Host == "cdn.discordapp.com")
            {
                Assert.Null(authorization);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            }

            Assert.Equal("discord.com", uri.Host);
            switch (uri.AbsolutePath)
            {
                case "/api/v10/oauth2/token":
                    Assert.Null(authorization);
                    Assert.Equal(HttpMethod.Post, request.Method);
                    return Json("""{"access_token":"fixture-bearer"}""");
                case "/api/v10/users/@me":
                    Assert.Equal("Bearer fixture-bearer", authorization);
                    return Json("""{"id":"1234567890123456789","username":"actual.user","global_name":"Owner","avatar":"test"}""");
                default:
                    Assert.Equal("Bot fixture-bot", authorization);
                    Assert.Equal("/api/v10/guilds/456/members/1234567890123456789", uri.AbsolutePath);
                    return Json("""{"user":{"id":"1234567890123456789","username":"actual.user"},"nick":"Admin","roles":["333"]}""");
            }
        });
        using (handler)
        {
            var api = Client(handler);
            var profile = await api.IdentifyAsync(_config, "fixture-code", default);
            Assert.Equal("actual.user", profile.Username);
            var member = await api.MemberAsync(_config, profile.Id, default);
            Assert.Equal(profile.Id, member!.User.Id);
            await api.AvatarAsync(profile, default);
            Assert.Equal(4, handler.Calls);
        }
    }

    [Theory]
    [InlineData("a_test", "0", "/avatars/1234567890123456789/a_test.png?size=256")]
    [InlineData(null, "0", "/embed/avatars/1.png")]
    [InlineData(null, "1234", "/embed/avatars/4.png")]
    public async Task AvatarUsesTheGlobalPictureOrDiscordDefaultWithoutCredentials(
        string? avatar, string discriminator, string expectedPath)
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAADAAAAAwCAIAAADYYG7QAAAAQ0lEQVRYw+3ORwHAIAAAMYYh/EtCRV1wfSQKMve5409WHRASEhKqA0JCQkJ1QEhISKgOCAkJCdUBISEhoTogJCT02gd3jAF9ms4QzQAAAABJRU5ErkJggg==");
        using var handler = new Handler(request =>
        {
            Assert.Equal("https://cdn.discordapp.com" + expectedPath, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            var body = new ByteArrayContent(png);
            body.Headers.ContentType = new("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
        });
        var profile = new DiscordProfile("1234567890123456789", "member", avatar, Discriminator: discriminator);
        Assert.Equal(png, await Client(handler).AvatarAsync(profile, default));
    }

    [Fact]
    public async Task InvalidAvatarPathsAndTruncatedImagesAreIgnored()
    {
        using var handler = new Handler(_ =>
        {
            var body = new ByteArrayContent([137, 80, 78, 71, 13, 10, 26, 10]);
            body.Headers.ContentType = new("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
        });
        var api = Client(handler);
        Assert.Empty(await api.AvatarAsync(new("../123", "member", "test"), default));
        Assert.Empty(await api.AvatarAsync(new("123", "member", "../test"), default));
        Assert.Equal(0, handler.Calls);
        Assert.Empty(await api.AvatarAsync(new("123", "member", "test"), default));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("10004")]
    [InlineData("10007")]
    public async Task OnlyUnknownMemberMeansTheMemberLeft(string code)
    {
        using var handler = new Handler(_ => Json("{\"code\":" + code + "}", HttpStatusCode.NotFound));
        var api = Client(handler);
        if (code == "10007")
        {
            Assert.Null(await api.MemberAsync(_config, "111", default));
        }
        else
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => api.MemberAsync(_config, "111", default));
        }
    }

    [Fact]
    public void SettingsImportPreservesMappingsButCannotImportLegacyIdentities()
    {
        const string xml = """
        <PluginConfiguration>
            <ServerId>555</ServerId>
            <LibraryRoleMappings><LibraryRoleMapping>
                <LibraryId>movies</LibraryId><RoleId>321</RoleId>
            </LibraryRoleMapping></LibraryRoleMappings>
            <DiscordUserData><item><key><guid>11111111-1111-1111-1111-111111111111</guid></key>
              <value><DiscordUser><Id>999</Id><Username>owner</Username></DiscordUser></value>
            </item></DiscordUserData>
        </PluginConfiguration>
        """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var imported = AdminController.ReadSettings(stream);
        Assert.Equal("555", imported.ServerId);
        Assert.Equal("321", Assert.Single(imported.LibraryRoleMappings).RoleId);
        Assert.DoesNotContain("owner", JsonSerializer.Serialize(imported), StringComparison.Ordinal);
    }

    [Fact]
    public void MissingGuildAndAutoAssignedAdminRoleFailClosed()
    {
        _config.ServerId = string.Empty;
        Assert.Throws<LoginDenied>(() => _config.CallbackUrl());
        _config.ServerId = "456";
        _config.AdminRoleId = "789";
        _config.LibraryRoleMappings = [new() { LibraryId = "1", RoleId = "789", UseDefaultAssign = true }];
        Assert.Throws<LoginDenied>(() => _config.CallbackUrl());
    }

    private DiscordController Controller(IDiscordApi api) =>
        new(() => _config, api, null!, NullLogger<DiscordController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    private static DiscordApi Client(HttpMessageHandler handler)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(nameof(DiscordApi)).Returns(_ =>
            new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://discord.com/api/v10/") });
        return new DiscordApi(factory);
    }

    private static HttpResponseMessage Json(string value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(value, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(send(request));
        }
    }
}
