using System.Xml;
using System.Xml.Serialization;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using Jellyfin.Plugin.DiscordAuth.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordAuth;

[ApiController]
[Route("DiscordAuth")]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminController(
    Func<PluginConfiguration> settings,
    IApplicationPaths paths,
    IDiscordApi discord,
    ILibraryManager library,
    IUserManager users,
    AccountLinks store,
    DiscordAccounts accounts,
    ILogger<AdminController> logger) : ControllerBase
{
    private string LegacyFile => Path.Combine(paths.PluginConfigurationsPath, "JellyfinDiscordAuth.xml");

    [HttpGet("ConfigurationData")]
    public async Task<IActionResult> ConfigurationData(CancellationToken token)
    {
        var config = settings();
        GuildRole[] roles = [];
        var connected = false;
        if (PluginConfiguration.ValidId(config.ServerId) && !string.IsNullOrWhiteSpace(config.BotToken))
        {
            try
            {
                roles = await discord.RolesAsync(config, token);
                connected = true;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // The administrator needs access to the form to fix the connection.
            }
        }

        var links = store.Read();
        var linked = links.Select(l => l.UserId).ToHashSet();
        var byId = users.GetUsers().ToDictionary(u => u.Id);
        var candidates = byId.Values.Where(u => !linked.Contains(u.Id) && DiscordAccounts.CanLink(u))
            .OrderBy(u => u.Username).ToArray();
        return Ok(new
        {
            Connected = connected,
            Roles = roles.OrderBy(r => r.Name),
            Libraries = library.GetVirtualFolders().Select(f => new { f.ItemId, f.Name }).OrderBy(f => f.Name),
            CanImport = System.IO.File.Exists(LegacyFile),
            LegacyUsers = candidates.Where(DiscordAccounts.CanMigrate).Select(u => new { u.Id, u.Username }),
            LinkableUsers = candidates.Select(u => new
            {
                u.Id, u.Username, IsAdministrator = u.HasPermission(PermissionKind.IsAdministrator)
            }),
            Links = links.Select(l => new
            {
                l.UserId, l.DiscordId, Username = byId.GetValueOrDefault(l.UserId)?.Username,
                Missing = !byId.ContainsKey(l.UserId),
                l.Suspended, Manual = l.Manual is not null
            })
        });
    }

    [HttpGet("PreviousSettings")]
    public IActionResult PreviousSettings()
    {
        if (!System.IO.File.Exists(LegacyFile))
        {
            return NotFound();
        }

        using var input = System.IO.File.OpenRead(LegacyFile);
        return Ok(ReadSettings(input));
    }

    internal static PluginConfiguration ReadSettings(Stream input)
    {
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        return (PluginConfiguration)serializer.Deserialize(reader)!;
    }

    [HttpPost("Link/Preview")]
    [Consumes("application/json")]
    public Task<IActionResult> Preview([FromBody] AccountPair request, CancellationToken token) =>
        AsAdministrator(async _ => Ok(await accounts.PreviewLinkAsync(request.UserId, request.DiscordId, token)), token);

    [HttpPost("Link")]
    [Consumes("application/json")]
    public Task<IActionResult> Link([FromBody] LinkRequest request, CancellationToken token) =>
        AsAdministrator(async actor =>
        {
            await accounts.LinkAsync(new(request.UserId, request.JellyfinUsername, request.ConfirmAdministrator,
                request.DiscordId, request.DiscordUsername, request.MissingUserId), token);
            logger.LogInformation("Administrator {Actor} added Discord sign-in to Jellyfin user {Target}.", actor, request.UserId);
            return NoContent();
        }, token);

    [HttpPost("Unlink")]
    [Consumes("application/json")]
    public Task<IActionResult> Unlink([FromBody] AccountPair request, CancellationToken token) =>
        AsAdministrator(async actor =>
        {
            await accounts.UnlinkAsync(request.UserId, request.DiscordId, token);
            logger.LogInformation("Administrator {Actor} removed Discord sign-in from Jellyfin user {Target}.", actor, request.UserId);
            return NoContent();
        }, token);

    [HttpPost("RemoveMissing")]
    [Consumes("application/json")]
    public Task<IActionResult> RemoveMissing([FromBody] AccountPair request, CancellationToken token) =>
        AsAdministrator(async actor =>
        {
            await accounts.UnlinkAsync(request.UserId, request.DiscordId, token, missingOnly: true);
            logger.LogInformation("Administrator {Actor} cleared a Discord link for deleted Jellyfin user {Target}.", actor, request.UserId);
            return NoContent();
        }, token);

    // Jellyfin's elevation policy also accepts server API keys. A change to a
    // user's login methods requires a signed-in, active administrator.
    private async Task<IActionResult> AsAdministrator(Func<Guid, Task<IActionResult>> action, CancellationToken token)
    {
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var actor) || actor == Guid.Empty ||
            users.GetUserById(actor) is not { } admin || !admin.HasPermission(PermissionKind.IsAdministrator) ||
            admin.HasPermission(PermissionKind.IsDisabled))
        {
            return Forbid();
        }

        try
        {
            return await action(actor);
        }
        catch (LoginDenied error)
        {
            return BadRequest(error.Message);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return StatusCode(503, "Could not verify the Discord member. Check the bot settings and try again.");
        }
    }

    [HttpPost("Migrate")]
    [Consumes("application/json")]
    public async Task<IActionResult> Migrate([FromBody] AccountPair request, CancellationToken token)
    {
        try
        {
            await accounts.MigrateAsync(request.UserId, request.DiscordId, token);
            return NoContent();
        }
        catch (LoginDenied error)
        {
            return BadRequest(error.Message);
        }
    }

    public sealed record AccountPair(Guid UserId, string DiscordId);

    public sealed record LinkRequest(Guid UserId, string DiscordId, string JellyfinUsername,
        string DiscordUsername, bool ConfirmAdministrator, Guid? MissingUserId = null);
}
