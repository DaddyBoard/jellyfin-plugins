# Discord Auth (DaddyBoard)

Jellyfin Web sign-in for members of one Discord server. Requires Jellyfin 12.4, .NET 10 and a Discord application with a bot. The plugin uses the [Discord user ID](https://docs.discord.com/developers/resources/user#user-object) to identify the account. The Jellyfin name follows the Discord username on successful sign-in. Display names, nicknames and email addresses play no part.

This is a compatible downstream implementation of [EvanTrow’s Discord Authentication v1.2.0.0](https://github.com/EvanTrow/Jellyfin-Discord-Auth/tree/7ec2754dbb4047e713984463ec8b9e4dcc96f18a). The upstream snapshot is kept separately on the [upstream reference branch](https://github.com/DaddyBoard/jellyfin-plugins/tree/upstream/discord-auth-1.2.0.0). The catalogue package builds from this directory and has a separate plugin ID, assembly, provider and account store.

## Moving from Discord Authentication

1. Keep a working local administrator session. Back up Jellyfin, including the original `plugins/configurations/JellyfinDiscordAuth.xml`. Treat this file as a secret.
2. Remove the original Discord authentication plugin and restart Jellyfin. Both plugins use the same routes, so only one can run. Remove the original repository if it is no longer needed.
3. Install from the catalogue below. Choose **Load previous settings** if the previous XML file is present. Check the public URL, roles and libraries before saving. This imports connection and role settings only.
4. To preserve watch history, select **Pause new account creation** before saving. Under **Keep an existing Discord user's history**, pick the original Jellyfin account and enter its owner's verified numeric Discord user ID. Confirm ownership independently with that person. Use Discord developer mode and **Copy User ID**. Never infer ownership from a matching name or an old link.
5. Only active, non-administrator users managed by the old Discord provider are eligible. Linking signs out that user's sessions. The next successful Discord sign-in keeps the same Jellyfin ID and updates the username. Local and other SSO accounts stay separate.
6. After review, clear **Pause new account creation** and save. A name already reserved by another account will block sign-in. Resolve the naming conflict before retrying.

Installing the plugin does not invalidate sessions issued by older plugins. If an account may have been accessed by someone else, revoke affected sessions, review recent activity and check administrator privileges, devices and API keys before reopening sign-in.

## Install and configure

1. In **Dashboard → Plugins → Repositories**, add [DaddyBoard’s catalogue](https://raw.githubusercontent.com/DaddyBoard/jellyfin-plugins/main/manifest.json). Install **Discord Auth (DaddyBoard)** and restart Jellyfin.
2. In the [Discord developer portal](https://discord.com/developers/applications), register the exact callback. For example, use `https://media.example.org/DiscordAuth/Callback` for a Jellyfin server at `https://media.example.org`. Include any base path. The OAuth scope is `identify`.
3. Add the application's bot to the intended Discord server and enable **Server Members Intent** for live membership events. **Manage Roles** is only needed for automatic assignments. Place the bot above the roles it should grant.
4. In the plugin settings, enter the public HTTPS Jellyfin URL, application ID, client secret, server ID and bot token. Save once to load roles. Leave the administrator role empty unless you intend to grant full Jellyfin administration to its members.
5. Choose **Allow eligible members to access all libraries** or assign a role to each accessible library. With no assignments and all-library access off, Discord role names must match library names exactly. Unmatched libraries stay unavailable. Automatic assignment grants that role to new members when they join the server.
6. Open Jellyfin Web in a private window and choose **Sign in with Discord**. The plugin shows the button on the first screen. An existing login disclaimer form or link ending in `/DiscordAuth/Login` takes precedence.

## Account lifecycle

- A successful sign-in requires a fresh membership check, completed membership screening and at least one role beyond `@everyone`. A missing configuration or unavailable membership check blocks sign-in.
- The first login creates a Discord-only account if registration is open and the username is free. An existing name never authorizes linking, even if the original account was deleted and a replacement uses its name.
- Gateway events from the configured server refresh only linked accounts. Loss of membership or all eligible roles suspends the linked account and revokes its sessions. Verified rejoining can lift a suspension made by this plugin. Manually disabled accounts stay disabled. Live updates require a working gateway connection.
- Back up `plugins/configurations/Jellyfin.Plugin.DiscordAuth.links.json` with the Jellyfin database. It holds the one-to-one ID pairs and suspension flags. Missing user records, changed providers, invalid files and duplicate IDs fail closed. To retire a stale binding, stop Jellyfin, back up the file, verify both IDs and remove only that entry. The plugin never automatically reassigns a deleted account.
- The plugin authenticates Jellyfin Web. Other clients can use Jellyfin Quick Connect if enabled.

## Build and test

From the repository root with the .NET 10 SDK, run

```sh
dotnet test Jellyfin.Plugin.DiscordAuth.Tests -c Release
dotnet publish Jellyfin.Plugin.DiscordAuth -c Release -o artifacts/discord
```

The tests use synthetic identities and require no Discord credentials. The release workflow runs them before packaging the plugin and its Discord.Net dependencies.
