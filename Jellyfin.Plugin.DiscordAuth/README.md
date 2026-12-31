# Discord Auth

Jellyfin Web sign-in for members of one Discord server. Requires Jellyfin 12.4, .NET 10 and a Discord application with a bot. The plugin uses the [Discord user ID](https://docs.discord.com/developers/resources/user#user-object) to identify the account. Discord-managed accounts follow the Discord username. Existing accounts linked by an administrator keep their Jellyfin name. Display names, nicknames and email addresses play no part.

This is a compatible downstream implementation of [EvanTrow’s Discord Authentication v1.2.0.0](https://github.com/EvanTrow/Jellyfin-Discord-Auth/tree/7ec2754dbb4047e713984463ec8b9e4dcc96f18a). The upstream snapshot is kept separately on the [upstream reference branch](https://github.com/DaddyBoard/jellyfin-plugins/tree/upstream/discord-auth-1.2.0.0). The catalogue package builds from this directory and has a separate plugin ID, assembly, provider and account store.

## Upgrading to 1.0.0.9

Update **Discord Auth** in Jellyfin and restart the server. Existing settings and account links carry over. Jellyfin may show the old name while the update awaits a restart. The package retains the original internal name so Jellyfin 12.4 can replace the previous version on startup.

Sign out in the affected browser and choose **Sign in with Discord** once. Jellyfin Web 12.4 can save empty results when dashboard requests overlap sign-out. A successful Discord login now discards Jellyfin Web's saved query results so **Paths**, **Devices** and **Scheduled Tasks** can fetch fresh data. Web reloads the signed-in user's profile and keeps browser preferences.

Since **1.0.0.8**, Discord sign-in reuses Jellyfin Web's device ID. Signing in again also resolves duplicate sessions from older versions. Each browser has its own session and remote controls.

## Link an existing account

Available in **1.0.0.1** and later. Update the plugin and restart Jellyfin. Existing links carry over. A signed-in Jellyfin administrator can set up Discord as an additional sign-in method for an existing account, including their own. Members only need to click **Sign in with Discord**.

1. Save your Discord application and server settings first. Keep your regular admin session open.
2. Open **Dashboard → Plugins → Discord Auth → Link an existing account**. Choose the active Jellyfin account from the dropdown. Disabled and already linked accounts are omitted.
3. In Discord, enable **Developer Mode** and use **Copy User ID** on the member's profile. Check the numeric ID independently with the owner. Paste it into **Discord user ID** and choose **Verify Discord ID**.
4. Check the returned Discord username, ID and Jellyfin account. For an administrator, tick the confirmation only if this Discord account should have **full Jellyfin administrator access**. Select **Link account**.
5. Test **Sign in with Discord** in a private window. The existing account keeps its username, password, authentication provider, permissions and history. No Discord administrator role is required. Membership checks still apply.

**Profile pictures** sync automatically from **1.0.0.5**. Confirming a link or relink copies the member's global Discord picture to Jellyfin. Every successful Discord sign-in refreshes it, including for accounts linked before the update. A picture uploaded in Jellyfin will be replaced on the next Discord sign-in. Other sign-in methods leave the picture alone.

The plugin uses a static PNG, including the [Discord default avatar](https://docs.discord.com/developers/reference#image-formatting) if the member has no custom picture. If the download fails, the current picture stays in place and sign-in continues. Unlinking leaves the last synced picture in Jellyfin.

From **1.0.0.6**, the plugin checks the current Discord avatar against the last picture it saved. It skips an unchanged download while the same Jellyfin picture is still present. Linking and sign-in wait up to 100 ms for a new picture before letting the download finish in the background. Update to **1.0.0.7** or later to keep the picture available while Jellyfin loads the home page during a refresh. The previous picture may remain visible until the page reloads.

Only one Discord ID can be paired with each Jellyfin account. **Linked accounts → Unlink** removes an additional sign-in and ends sessions issued through that link. Other login methods stay active. If you change the login provider or promote a regular account to administrator, version 1.0.0.2 also ends the existing Discord sessions when Jellyfin reports that change. Review the account, unlink it and confirm a new link to use Discord again.

**New members** get a Discord-managed account automatically when they are eligible, their username is free and **Pause new account creation** is off. A matching name alone cannot grant access. For an existing account, add the mapping before the first Discord sign-in to avoid creating a separate account. You can add links while registration is paused.

### Recover a link after deleting a duplicate Jellyfin account

From **1.0.0.4**, open **Linked accounts** and find **Missing Jellyfin user** with the member's Discord ID. The ID stays reserved after deletion so signing in again cannot create another duplicate.

1. Choose **Relink**. The form fills in the Discord ID. Select the member's existing Jellyfin account.
2. Choose **Verify Discord ID** and check the returned Discord username, ID and Jellyfin account with the owner.
3. Select **Relink account**. The member can sign in immediately with Discord. Their existing Jellyfin account keeps its history, permissions and other sign-in methods. This does not recover data from the deleted account.

Use **Remove link** only if you want to release the ID. The next eligible sign-in can create a fresh account if registration is open and the username is available. Both recovery actions require the previous Jellyfin user to be missing. Disabled users and users with a changed provider still exist.

### Empty Jellyfin account dropdown

On servers with media libraries, versions 1.0.0.1 and 1.0.0.2 could stop loading the dashboard before showing any accounts. Update to **1.0.0.3** or later, restart Jellyfin and hard-refresh the web client. Verify any saved library roles before saving settings. If a single account is missing, check **Linked accounts** and confirm the user is enabled in **Dashboard → Users**.

### Diagnose a slow sign-in

The Discord redirect page covers the whole sign-in. Each login still checks membership and roles with Discord. Look for `Discord sign-in timings (ms)` in the Jellyfin log for successful requests taking at least one second. The same numbers appear on every successful `POST /DiscordAuth/Exchange` in the `Server-Timing` response header.

- `oauth` covers the code exchange and Discord profile lookup. `membership` measures the live server member request.
- `roles` includes library access checks. `identity-wait` and `account-wait` measure time waiting on other operations.
- `jellyfin` covers account and session work. `avatar-wait` includes the image check, the short wait for a download and the final account check.
- `total` measures the server-side sign-in. Browser navigation and loading Jellyfin Web take additional time.

Share only the timing line when troubleshooting. The rest of the network request can contain credentials.

## Moving from Discord Authentication

1. Keep a working local administrator session. Back up Jellyfin, including the original `plugins/configurations/JellyfinDiscordAuth.xml`. Treat this file as a secret.
2. Remove the original Discord authentication plugin and restart Jellyfin. Both plugins use the same routes, so only one can run. Remove the original repository if it is no longer needed.
3. Install from the catalogue below. Choose **Load previous settings** if the previous XML file is present. Check the public URL, roles and libraries before saving. This imports connection and role settings only.
4. To preserve watch history, select **Pause new account creation** before saving. Under **Keep an existing Discord user's history**, pick the original Jellyfin account and enter its owner's verified numeric Discord user ID. Confirm ownership independently with that person. Use Discord developer mode and **Copy User ID**. Never infer ownership from a matching name or an old link.
5. This migration converts active, non-administrator users of the old Discord provider to Discord-managed accounts. It signs out that user's sessions. The next successful Discord sign-in keeps the same Jellyfin ID and updates the username. For administrators or accounts that should keep their current provider, use **Link an existing account** above.
6. After review, clear **Pause new account creation** and save. A name already reserved by another account will block sign-in. Resolve the naming conflict before retrying.

Installing the plugin does not invalidate sessions issued by older plugins. If an account may have been accessed by someone else, revoke affected sessions, review recent activity and check administrator privileges, devices and API keys before reopening sign-in.

## Install and configure

1. In **Dashboard → Plugins → Repositories**, add [DaddyBoard’s catalogue](https://raw.githubusercontent.com/DaddyBoard/jellyfin-plugins/main/manifest.json). Install **Discord Auth** and restart Jellyfin.
2. In the [Discord developer portal](https://discord.com/developers/applications), register the exact callback. For example, use `https://media.example.org/DiscordAuth/Callback` for a Jellyfin server at `https://media.example.org`. Include any base path. The OAuth scope is `identify`.
3. Add the application's bot to the intended Discord server and enable **Server Members Intent** for live membership events. **Manage Roles** is only needed for automatic assignments. Place the bot above the roles it should grant.
4. In the plugin settings, enter the public HTTPS Jellyfin URL, application ID, client secret, server ID and bot token. Save once to load roles. Leave the administrator role empty unless you intend to grant full Jellyfin administration to its members.
5. Choose **Allow eligible members to access all libraries** or assign a role to each accessible library. With no assignments and all-library access off, Discord role names must match library names exactly. Unmatched libraries stay unavailable. Automatic assignment grants that role to new members when they join the server.
6. Open Jellyfin Web in a private window and choose **Sign in with Discord**. The plugin shows the button on the first screen. An existing login disclaimer form or link ending in `/DiscordAuth/Login` takes precedence.

## Account lifecycle

- A successful sign-in requires a fresh membership check, completed membership screening and at least one role beyond `@everyone`. A missing configuration or unavailable membership check blocks sign-in.
- The first login creates a Discord-only account if registration is open and the username is free. An existing name never authorizes linking, even if the original account was deleted and a replacement uses its name.
- Loss of membership or all eligible roles suspends a Discord-managed account and revokes its sessions. On a manually linked account, the plugin only ends sessions issued through that link. It never synchronizes Discord permissions onto the existing Jellyfin account. Verified rejoining can lift a suspension made by this plugin. Manually disabled accounts stay disabled. Live updates require a working gateway connection.
- Back up `plugins/configurations/Jellyfin.Plugin.DiscordAuth.links.json` with the Jellyfin database. It holds the one-to-one ID pairs, suspension flags and Jellyfin database keys for Discord logins on manually linked accounts. These keys let the plugin revoke a Discord login independently of a later password or SSO login from the same browser. The file contains no access tokens. Missing user records, changed providers, invalid files and duplicate IDs block sign-in. Use **Linked accounts** to recover a missing user's link. The plugin never automatically reassigns a deleted account.
- The plugin authenticates Jellyfin Web. Other clients can use Jellyfin Quick Connect if enabled.

## Build and test

From the repository root with the .NET 10 SDK, run

```sh
dotnet test Jellyfin.Plugin.DiscordAuth.Tests -c Release
node --test Jellyfin.Plugin.DiscordAuth.Tests/*.test.mjs
dotnet publish Jellyfin.Plugin.DiscordAuth -c Release -o artifacts/discord
```

The tests use synthetic identities and require no Discord credentials. The dashboard test runs in Chrome. Set `CHROME_BIN` to use a different Chromium executable. The release workflow runs the tests before packaging the plugin and its Discord.Net dependencies.
