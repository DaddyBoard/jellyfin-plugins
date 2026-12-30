using System.Net;
using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.DiscordAuth.Configuration;
using Jellyfin.Plugin.DiscordAuth.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyfin.Plugin.DiscordAuth;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<Func<PluginConfiguration>>(() =>
            Plugin.Instance?.Configuration ?? throw new LoginDenied("Discord sign-in is not ready."));
        serviceCollection.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthenticationProvider, DiscordAuthenticationProvider>());
        serviceCollection.AddSingleton<AccountLinks>();
        serviceCollection.AddSingleton<DiscordAccounts>();
        serviceCollection.AddScoped<IEventConsumer<UserUpdatedEventArgs>, ManualSignInChanges>();
        serviceCollection.AddSingleton<IDiscordApi, DiscordApi>();
        serviceCollection.AddHttpClient(nameof(DiscordApi), client =>
        {
            client.BaseAddress = new Uri("https://discord.com/api/v10/");
            client.Timeout = TimeSpan.FromSeconds(12);
            client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordBot (https://github.com/DaddyBoard/jellyfin-plugins, 1.0)");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        });
        serviceCollection.AddHostedService<AvatarWorker>();
        serviceCollection.AddHostedService<DiscordGateway>();
        serviceCollection.AddSingleton<IStartupFilter, LoginButton>();
    }
}
