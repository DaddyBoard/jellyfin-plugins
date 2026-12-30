using System.Globalization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.DiscordAuth.Configuration;

// Keep the names of connection and role settings compatible with JellyfinDiscordAuth.xml.
// Legacy account mappings are deliberately absent. New links live outside plugin settings.
public sealed class PluginConfiguration : BasePluginConfiguration
{
    public string ServerUrl { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
    public string BotToken { get; set; } = string.Empty;
    public string AdminRoleId { get; set; } = string.Empty;
    public List<LibraryRoleMapping> LibraryRoleMappings { get; set; } = [];
    public bool AllLibraries { get; set; }
    public bool PauseNewAccounts { get; set; }

    internal static bool ValidId(string? value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
        && id != 0 && id.ToString(CultureInfo.InvariantCulture) == value;

    internal string CallbackUrl()
    {
        if (!ValidId(ServerId) || !ValidId(ClientId) ||
            string.IsNullOrWhiteSpace(BotToken) || string.IsNullOrWhiteSpace(ClientSecret) ||
            !Uri.TryCreate(ServerUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            (!string.IsNullOrWhiteSpace(AdminRoleId) && (!ValidId(AdminRoleId) || AdminRoleId == ServerId)) ||
            LibraryRoleMappings.Any(m => m.UseDefaultAssign && !string.IsNullOrEmpty(m.RoleId) && m.RoleId == AdminRoleId))
        {
            throw new LoginDenied("Check the Discord application, server URL, server ID and role settings.");
        }

        return uri.AbsoluteUri.TrimEnd('/') + "/DiscordAuth/Callback";
    }
}

public sealed class LibraryRoleMapping
{
    public string LibraryId { get; set; } = string.Empty;
    public string RoleId { get; set; } = string.Empty;
    public bool UseDefaultAssign { get; set; }
}
