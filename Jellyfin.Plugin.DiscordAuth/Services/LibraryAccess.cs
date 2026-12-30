using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.DiscordAuth.Services;

internal sealed record LibraryAccess(bool Administrator, bool AllFolders, string[] Folders)
{
    internal static async Task<LibraryAccess> ResolveAsync(
        PluginConfiguration config, GuildMember member, ILibraryManager library,
        IDiscordApi discord, CancellationToken token)
    {
        var roles = member.Roles.Where(r => r != config.ServerId && PluginConfiguration.ValidId(r))
            .ToHashSet(StringComparer.Ordinal);
        var admin = roles.Contains(config.AdminRoleId);
        if (admin || config.AllLibraries)
        {
            return new(admin, true, []);
        }

        var folders = library.GetVirtualFolders();
        if (config.LibraryRoleMappings.Count > 0)
        {
            var granted = config.LibraryRoleMappings.Where(m => roles.Contains(m.RoleId))
                .Select(m => m.LibraryId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new(false, false, folders.Where(f => granted.Contains(f.ItemId)).Select(f => f.ItemId).ToArray());
        }

        // Preserve the role-name/library-name convention only when no explicit
        // mapping exists. An empty grant never implies access to all libraries.
        var serverRoles = await discord.RolesAsync(config, token);
        var names = serverRoles.Where(r => roles.Contains(r.Id)).Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        return new(false, false, folders.Where(f => names.Contains(f.Name)).Select(f => f.ItemId).ToArray());
    }

    public void Apply(User user)
    {
        user.SetPermission(PermissionKind.IsAdministrator, Administrator);
        user.SetPermission(PermissionKind.EnableContentDeletion, Administrator);
        user.SetPermission(PermissionKind.EnableAllFolders, AllFolders);
        user.SetPreference(PreferenceKind.EnabledFolders, Folders);
        user.SetPreference(PreferenceKind.EnableContentDeletionFromFolders, Array.Empty<string>());
    }
}
