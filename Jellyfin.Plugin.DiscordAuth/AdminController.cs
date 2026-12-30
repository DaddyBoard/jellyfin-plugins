using System.Xml;
using System.Xml.Serialization;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using Jellyfin.Plugin.DiscordAuth.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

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
    DiscordAccounts accounts) : ControllerBase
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
        var candidates = users.GetUsers().Where(DiscordAccounts.CanMigrate)
            .Where(u => !links.Any(l => l.UserId == u.Id))
            .Select(u => new { u.Id, u.Username }).OrderBy(u => u.Username);
        return Ok(new
        {
            Connected = connected,
            Roles = roles.OrderBy(r => r.Name),
            Libraries = library.GetVirtualFolders().Select(f => new { f.ItemId, f.Name }).OrderBy(f => f.Name),
            CanImport = System.IO.File.Exists(LegacyFile),
            LegacyUsers = candidates,
            Links = links.Select(l => new { l.UserId, l.DiscordId, Username = users.GetUserById(l.UserId)?.Username, l.Suspended })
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

    [HttpPost("Migrate")]
    [Consumes("application/json")]
    public async Task<IActionResult> Migrate([FromBody] Migration request, CancellationToken token)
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

    public sealed record Migration(Guid UserId, string DiscordId);
}
