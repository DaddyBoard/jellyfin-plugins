using Jellyfin.Plugin.DiscordAuth.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.DiscordAuth;

public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        Instance = this;
    }

    internal static Plugin? Instance { get; private set; }
    public override Guid Id => new("c0154983-fcf6-4010-b739-d5bea67b5732");
    // Jellyfin 12.4 groups versions by their on-disk name at startup and
    // writes Name back after loading. Keep it stable across skipped upgrades.
    public override string Name => "Discord Auth (DaddyBoard)";
    private const string DisplayName = "Discord Auth";
    public override string Description => "Sign in with Discord using server membership and permanent account links.";

    public override PluginInfo GetPluginInfo()
    {
        var info = base.GetPluginInfo();
        info.Name = DisplayName;
        return info;
    }

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new()
        {
            Name = DisplayName,
            EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.config.html"
        }
    ];
}

internal sealed class LoginDenied(string message) : Exception(message);
