using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.DiscordAuth.Configuration;

namespace Jellyfin.Plugin.DiscordAuth.Services;

public sealed record DiscordProfile(string Id, string Username, string? Avatar = null, bool Bot = false,
    string? Discriminator = null)
{
    public void Validate()
    {
        // Only consume the handle returned by /users/@me. Never sanitize two
        // different identities into the same string or fall back to a nickname.
        if (Bot || !PluginConfiguration.ValidId(Id) || Username is not { Length: >= 2 and <= 32 }
            || Username.Contains("..", StringComparison.Ordinal)
            || Username.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.' && c != '_'))
        {
            throw new LoginDenied("Discord did not return a valid username and user ID.");
        }
    }
}

public sealed record GuildMember(DiscordProfile User, string[] Roles, bool Pending = false)
{
    public bool CanAccess(string serverId) =>
        !User.Bot && !Pending && Roles.Any(id => PluginConfiguration.ValidId(id) && id != serverId);
}

public sealed record GuildRole(string Id, string Name);

public interface IDiscordApi
{
    Task<DiscordProfile> IdentifyAsync(PluginConfiguration config, string code, CancellationToken token);
    Task<GuildMember?> MemberAsync(PluginConfiguration config, string id, CancellationToken token);
    Task<GuildRole[]> RolesAsync(PluginConfiguration config, CancellationToken token);
    Task<byte[]> AvatarAsync(DiscordProfile profile, CancellationToken token);
}

internal sealed class DiscordApi(IHttpClientFactory factory) : IDiscordApi
{
    private sealed record TokenResponse([property: JsonPropertyName("access_token")] string AccessToken);

    private HttpClient Create() => factory.CreateClient(nameof(DiscordApi));

    public async Task<DiscordProfile> IdentifyAsync(PluginConfiguration config, string code, CancellationToken token)
    {
        using var client = Create();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = config.ClientId,
            ["client_secret"] = config.ClientSecret,
            ["redirect_uri"] = config.CallbackUrl()
        });
        using var response = await client.PostAsync("oauth2/token", form, token);
        if (!response.IsSuccessStatusCode)
        {
            throw new LoginDenied("Discord authorization expired or was refused. Please try again.");
        }

        var grant = await response.Content.ReadFromJsonAsync<TokenResponse>(token);
        if (string.IsNullOrWhiteSpace(grant?.AccessToken))
        {
            throw new LoginDenied("Discord authorization failed.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "users/@me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.AccessToken);
        using var result = await client.SendAsync(request, token);
        result.EnsureSuccessStatusCode();
        var profile = await result.Content.ReadFromJsonAsync<DiscordProfile>(token)
            ?? throw new LoginDenied("Discord did not return a user.");
        profile.Validate();
        return profile;
    }

    public async Task<GuildMember?> MemberAsync(PluginConfiguration config, string id, CancellationToken token)
    {
        if (!PluginConfiguration.ValidId(id))
        {
            throw new LoginDenied("Invalid Discord ID.");
        }

        using var client = BotClient(config);
        using var result = await client.GetAsync($"guilds/{config.ServerId}/members/{id}", token);
        if (result.StatusCode == HttpStatusCode.NotFound)
        {
            // Unknown Member (10007) is authoritative. A missing server or a
            // broken bot configuration must not disable every linked user.
            var error = await result.Content.ReadFromJsonAsync<DiscordError>(token);
            if (error?.Code == 10007)
            {
                return null;
            }
        }

        result.EnsureSuccessStatusCode();
        var member = await result.Content.ReadFromJsonAsync<GuildMember>(token);
        if (member?.User?.Id != id || member.Roles is null)
        {
            throw new LoginDenied("Discord could not verify this server membership.");
        }

        return member;
    }

    private sealed record DiscordError(int Code);

    public async Task<GuildRole[]> RolesAsync(PluginConfiguration config, CancellationToken token)
    {
        using var client = BotClient(config);
        var roles = await client.GetFromJsonAsync<GuildRole[]>($"guilds/{config.ServerId}/roles", token)
            ?? throw new LoginDenied("Discord could not return server roles.");
        return roles.Where(r => r.Id != config.ServerId && PluginConfiguration.ValidId(r.Id)).ToArray();
    }

    private HttpClient BotClient(PluginConfiguration config)
    {
        if (!PluginConfiguration.ValidId(config.ServerId) || string.IsNullOrWhiteSpace(config.BotToken))
        {
            throw new LoginDenied("Configure the Discord server ID and bot token first.");
        }

        var client = Create();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", config.BotToken);
        return client;
    }

    public async Task<byte[]> AvatarAsync(DiscordProfile profile, CancellationToken token)
    {
        if (!PluginConfiguration.ValidId(profile.Id))
        {
            return [];
        }

        string path;
        if (profile.Avatar is null)
        {
            // Discord assigns a default picture when the user removes their avatar.
            // https://docs.discord.com/developers/reference#image-formatting
            var index = uint.TryParse(profile.Discriminator, NumberStyles.None, CultureInfo.InvariantCulture, out var tag) && tag > 0
                ? tag % 5
                : (ulong.Parse(profile.Id, CultureInfo.InvariantCulture) >> 22) % 6;
            path = $"embed/avatars/{index}.png";
        }
        else if (profile.Avatar is { Length: > 0 and <= 64 } hash && hash.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            path = $"avatars/{profile.Id}/{hash}.png?size=256";
        }
        else
        {
            return [];
        }

        // The CDN must never receive an OAuth or bot authorization header.
        using var client = Create();
        client.Timeout = TimeSpan.FromSeconds(3);
        using var image = await client.GetAsync($"https://cdn.discordapp.com/{path}", token);
        image.EnsureSuccessStatusCode();
        if (image.StatusCode != HttpStatusCode.OK || image.Content.Headers.ContentType?.MediaType != "image/png")
        {
            return [];
        }

        var bytes = await image.Content.ReadAsByteArrayAsync(token);
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        ReadOnlySpan<byte> end = [73, 69, 78, 68, 174, 66, 96, 130];
        return bytes.AsSpan().StartsWith(signature) && bytes.AsSpan().EndsWith(end) ? bytes : [];
    }
}
