using System.Text.Json;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.DiscordAuth.Services;

// Links written by 1.0.0.0 have no Manual field and remain Discord-managed.
// A manual link adds a sign-in method to an account managed elsewhere.
internal sealed record AccountLink(string DiscordId, Guid UserId, bool Suspended = false,
    ManualSignIn? Manual = null, int[]? DiscordDeviceKeys = null)
{
    // A new session doesn't change which account may receive an avatar.
    internal bool SameBinding(AccountLink other) => UserId == other.UserId && DiscordId == other.DiscordId
        && Suspended == other.Suspended && Manual == other.Manual;
}

internal sealed record ManualSignIn(string ProviderId, bool AdministratorApproved);

// Never accept links from a dashboard configuration update. An old settings page
// must not be able to overwrite a login that happened while it was open.
public sealed class AccountLinks(IApplicationPaths paths)
{
    private readonly string _path = Path.Combine(paths.PluginConfigurationsPath, "Jellyfin.Plugin.DiscordAuth.links.json");

    internal AccountLink[] Read()
    {
        try
        {
            var links = JsonSerializer.Deserialize<AccountLink[]>(File.ReadAllBytes(_path))
                ?? throw new InvalidDataException("Empty Discord link document.");
            Validate(links);
            return links;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    // All mutations are serialized by the singleton DiscordAccounts service.
    internal void Save(AccountLink[] links)
    {
        Validate(links);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, links);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void Validate(AccountLink[] links)
    {
        var users = new HashSet<Guid>();
        var discord = new HashSet<string>(StringComparer.Ordinal);
        if (links.Any(l => l is null || !PluginConfiguration.ValidId(l.DiscordId) || l.UserId == Guid.Empty
            || (l.Manual is not null && (l.Suspended || string.IsNullOrWhiteSpace(l.Manual.ProviderId)))
            || (l.DiscordDeviceKeys is not null && (l.Manual is null || l.DiscordDeviceKeys.Any(key => key <= 0)))
            || !discord.Add(l.DiscordId) || !users.Add(l.UserId)))
        {
            throw new InvalidDataException("Invalid Discord account link or duplicate account ID.");
        }
    }
}
