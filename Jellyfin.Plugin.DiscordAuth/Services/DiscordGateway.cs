using System.Globalization;
using System.Threading.Channels;
using Discord;
using Discord.WebSocket;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DiscordAuth.Services;

// Never run Jellyfin I/O on a Discord gateway event handler. Membership is
// re-read via REST, so a delayed event cannot resurrect an obsolete role.
internal sealed class DiscordGateway(
    DiscordAccounts accounts,
    AccountLinks store,
    ILogger<DiscordGateway> logger) : BackgroundService
{
    private readonly Channel<Change> _events = Channel.CreateUnbounded<Change>(
        new UnboundedChannelOptions { SingleReader = true });

    private sealed record Change(PluginConfiguration Config, string? Id = null, SocketGuildUser? Joined = null);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Discord plugin not initialized.");
        plugin.ConfigurationChanged += Restart;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var config = plugin.Configuration;
                try
                {
                    await RunAsync(plugin, config, stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Discord event connection failed ({ErrorType}). Retrying in 30 seconds.", error.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                }
            }
        }
        finally
        {
            plugin.ConfigurationChanged -= Restart;
            _events.Writer.TryComplete();
        }
    }

    private void Restart(object? sender, BasePluginConfiguration settings) =>
        _events.Writer.TryWrite(new Change((PluginConfiguration)settings));

    private async Task RunAsync(Plugin plugin, PluginConfiguration config, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(config.BotToken) || !PluginConfiguration.ValidId(config.ServerId))
        {
            while (ReferenceEquals(config, plugin.Configuration))
            {
                await _events.Reader.ReadAsync(token);
            }

            return;
        }

        config.CallbackUrl();
        var server = ulong.Parse(config.ServerId, CultureInfo.InvariantCulture);
        using var socket = new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMembers
        });

        Task Queue(ulong guildId, ulong userId, SocketGuildUser? joined = null)
        {
            if (guildId == server)
            {
                _events.Writer.TryWrite(new Change(config, userId.ToString(CultureInfo.InvariantCulture), joined));
            }

            return Task.CompletedTask;
        }

        socket.UserLeft += (guild, user) => Queue(guild.Id, user.Id);
        socket.UserJoined += user => Queue(user.Guild.Id, user.Id, user);
        socket.GuildMemberUpdated += (_, user) => Queue(user.Guild.Id, user.Id);
        socket.Ready += () =>
        {
            _events.Writer.TryWrite(new Change(config));
            return Task.CompletedTask;
        };

        await socket.LoginAsync(TokenType.Bot, config.BotToken);
        await socket.StartAsync();
        try
        {
            while (ReferenceEquals(plugin.Configuration, config))
            {
                var change = await _events.Reader.ReadAsync(token);
                if (!ReferenceEquals(config, change.Config) || !ReferenceEquals(config, plugin.Configuration))
                {
                    continue;
                }

                try
                {
                    if (change.Id is null)
                    {
                        foreach (var link in store.Read())
                        {
                            _events.Writer.TryWrite(new Change(config, link.DiscordId));
                        }

                        continue;
                    }

                    if (change.Joined is not null)
                    {
                        await AssignDefaultsAsync(config, change.Joined);
                    }

                    await accounts.RefreshAsync(config, change.Id, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning("Discord role sync skipped ({ErrorType}).", error.GetType().Name);
                }
            }
        }
        finally
        {
            await socket.StopAsync();
            await socket.LogoutAsync();
        }
    }

    private static async Task AssignDefaultsAsync(PluginConfiguration config, SocketGuildUser user)
    {
        if (user.IsBot)
        {
            return;
        }

        var defaults = config.LibraryRoleMappings
            .Where(m => m.UseDefaultAssign && PluginConfiguration.ValidId(m.RoleId) && m.RoleId != config.AdminRoleId)
            .Select(m => ulong.Parse(m.RoleId, CultureInfo.InvariantCulture))
            .Distinct().Select(user.Guild.GetRole)
            .Where(r => r is { IsEveryone: false, IsManaged: false } && !r.Permissions.Administrator)
            .ToArray();
        if (defaults.Length > 0)
        {
            await user.AddRolesAsync(defaults);
        }
    }
}
