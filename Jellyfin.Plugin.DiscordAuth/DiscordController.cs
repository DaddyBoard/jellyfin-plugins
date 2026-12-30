using System.Security;
using System.Security.Cryptography;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using Jellyfin.Plugin.DiscordAuth.Services;
using MediaBrowser.Common.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordAuth;

[ApiController]
[AllowAnonymous]
[Route("DiscordAuth")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DiscordController(
    Func<PluginConfiguration> settings,
    IDiscordApi discord,
    DiscordAccounts accounts,
    ILogger<DiscordController> logger) : ControllerBase
{
    private const string StateCookie = "Jellyfin.DiscordAuth.State";

    [HttpGet("Login")]
    public IActionResult Login()
    {
        var config = settings();
        try
        {
            var callback = new Uri(config.CallbackUrl());
            var state = RandomNumberGenerator.GetHexString(64);
            Response.Cookies.Append(StateCookie, state, new CookieOptions
            {
                HttpOnly = true,
                Secure = callback.Scheme == Uri.UriSchemeHttps,
                Path = callback.AbsolutePath[..^"Callback".Length],
                SameSite = SameSiteMode.Lax,
                MaxAge = TimeSpan.FromMinutes(10)
            });
            return Redirect(QueryHelpers.AddQueryString("https://discord.com/oauth2/authorize",
                new Dictionary<string, string?>
                {
                    ["client_id"] = config.ClientId,
                    ["response_type"] = "code",
                    ["scope"] = "identify",
                    ["redirect_uri"] = callback.AbsoluteUri,
                    ["state"] = state
                }));
        }
        catch (LoginDenied error)
        {
            return new ContentResult { Content = error.Message, ContentType = "text/plain", StatusCode = 400 };
        }
    }

    [HttpGet("Callback")]
    public IActionResult Callback()
    {
        // No OAuth parameters or access tokens are interpolated into HTML.
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";
        return Resource("callback.html", "text/html; charset=utf-8");
    }

    [HttpGet("Callback.js")]
    public IActionResult CallbackScript() => Resource("callback.js", "application/javascript");

    [HttpGet("LoginScript")]
    public IActionResult LoginScript() => Resource("login.js", "application/javascript");

    [HttpPost("Exchange")]
    [Consumes("application/json")]
    public async Task<IActionResult> Exchange([FromBody] OAuthCode input, CancellationToken token)
    {
        var config = settings();
        try
        {
            var callback = new Uri(config.CallbackUrl());
            var expectedOrigin = callback.GetLeftPart(UriPartial.Authority);
            if (!string.Equals(Request.Headers.Origin.ToString(), expectedOrigin, StringComparison.OrdinalIgnoreCase)
                || !Request.Cookies.TryGetValue(StateCookie, out var state) || state.Length != 64
                || !string.Equals(input.State, state, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(input.Code))
            {
                return BadRequest("Discord sign-in expired. Start again from Jellyfin.");
            }

            if (input.DeviceId is not { Length: > 0 and <= 256 } ||
                input.DeviceId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '+' or '=' or '.' or '/' or '-')))
            {
                return BadRequest("Invalid Jellyfin Web device ID. Reload Jellyfin and try again.");
            }

            Response.Cookies.Delete(StateCookie, new CookieOptions
            {
                Path = callback.AbsolutePath[..^"Callback".Length],
                Secure = callback.Scheme == Uri.UriSchemeHttps
            });
            var timings = new SignInTimings();
            var identity = await discord.IdentifyAsync(config, input.Code, token);
            timings.Mark("oauth");
            var result = await accounts.SignInAsync(config, identity, HttpContext.GetNormalizedRemoteIP().ToString(),
                input.DeviceId, token, timings);
            var report = timings.ToString();
            Response.Headers["Server-Timing"] = report;
            if (timings.Elapsed >= 1000)
            {
                logger.LogInformation("Discord sign-in timings (ms) {Timings}", report);
            }
            return Ok(new
            {
                result.AccessToken,
                result.ServerId,
                UserId = result.User.Id.ToString("N"),
                Username = result.User.Name
            });
        }
        catch (LoginDenied error)
        {
            return StatusCode(StatusCodes.Status403Forbidden, error.Message);
        }
        catch (SecurityException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, "Jellyfin declined this sign-in.");
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger.LogError("Discord sign-in stopped ({ErrorType}).", error.GetType().Name);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Discord sign-in is unavailable. Please try again later.");
        }
    }

    private FileStreamResult Resource(string fileName, string contentType) =>
        File(typeof(Plugin).Assembly.GetManifestResourceStream($"Jellyfin.Plugin.DiscordAuth.Web.{fileName}")!, contentType);

    public sealed record OAuthCode(string Code, string State, string DeviceId);
}
