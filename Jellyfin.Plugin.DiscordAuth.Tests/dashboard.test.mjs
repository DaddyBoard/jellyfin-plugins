import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { pathToFileURL } from 'node:url';

// Run the actual settings page in Chromium. The only server data is synthetic.
async function exerciseDashboard() {
    const create = document.createElement.bind(document);
    document.createElement = (tag, extension) => {
        // Jellyfin Web 12.4's web components shim lowercases this string.
        if (extension) extension.toLowerCase();
        return create(tag);
    };
    const byId = id => document.getElementById(id);
    function check(condition, message) {
        if (!condition) throw new Error(message);
    }
    const data = {
        Connected: true, Roles: [{ Id: '7123', Name: 'Movie Club' }],
        Libraries: [{ ItemId: '1', Name: 'Movies' }, { ItemId: '2', Name: 'TV' }],
        LinkableUsers: [
            { Id: 'owner', Username: 'Owner', IsAdministrator: true },
            { Id: 'friend', Username: 'Friend', IsAdministrator: false }
        ],
        Links: [], LegacyUsers: []
    };
    const config = { LibraryRoleMappings: [{ LibraryId: '1', RoleId: '7123' }] };
    let finished;
    window.Dashboard = { showLoadingMsg() {}, hideLoadingMsg() { finished(); } };
    window.ApiClient = {
        getUrl: path => path,
        getJSON: async () => data,
        getPluginConfiguration: async () => config
    };
    function run(action) {
        return new Promise(resolve => {
            finished = resolve;
            action();
        });
    }
    const open = () => run(() => byId('discordAuthSettings').dispatchEvent(new Event('pageshow')));
    await open();
    const target = byId('daTarget');
    check(target.options.length === 3 && !target.disabled, 'Jellyfin account dropdown did not load');
    check(target.options[1].text === 'Owner (Administrator)', 'Missing admin label');
    const roles = byId('daLibraries').querySelectorAll('select');
    check(roles.length === 2 && roles[0].value === '7123' && !roles[1].value, 'Library mapping lost');
    check(!byId('daSave').disabled, 'Valid settings cannot be saved');

    // An unrelated settings failure must leave account linking usable.
    ApiClient.getPluginConfiguration = async () => { throw new Error('Unavailable'); };
    await open();
    check(target.options.length === 3 && !target.disabled, 'Account linking depends on role settings');
    check(byId('daSave').disabled, 'Partial settings could overwrite saved mappings');

    const missing = { UserId: 'deleted', DiscordId: '1234567890123456789', Missing: true, Manual: false };
    const active = { UserId: 'live', DiscordId: '987', Username: 'Active', Missing: false, Manual: false };
    data.Links = [missing, active];
    const requests = [];
    ApiClient.ajax = async ({ url, data: body }) => {
        const params = JSON.parse(body);
        requests.push({ url, params });
        if (url === 'DiscordAuth/Link/Preview') {
            const user = data.LinkableUsers.find(u => u.Id === params.UserId);
            return { ...params, DiscordUsername: 'member', JellyfinUsername: user.Username,
                IsAdministrator: user.IsAdministrator, MissingUserId: missing.UserId };
        }
        if (url === 'DiscordAuth/Link') {
            data.Links = [{ ...params, Username: 'Friend', Manual: true }, active];
        } else if (url === 'DiscordAuth/RemoveMissing') {
            data.Links = [active];
        }
    };
    await open();
    const buttons = () => Array.from(byId('daLinks').querySelectorAll('button'));
    check(buttons().map(b => b.textContent).join(',') === 'Relink,Remove link', 'Wrong recovery actions');
    target.value = 'owner';
    buttons()[0].click();
    check(!target.value && byId('daDiscordId').value === missing.DiscordId, 'Relink must copy only the exact Discord ID');
    check(!requests.length, 'Relink released the ID before confirmation');
    target.value = 'owner';
    await run(() => byId('daVerify').click());
    check(byId('daConfirm').disabled && !byId('daAdminWarning').classList.contains('hide'), 'Admin approval missing');
    target.value = 'friend';
    target.dispatchEvent(new Event('change'));
    await run(() => byId('daVerify').click());
    check(byId('daPair').textContent.includes('deleted Jellyfin user') &&
        byId('daConfirm').textContent === 'Relink account', 'Missing replacement warning');
    await run(() => byId('daConfirm').click());
    const save = requests.at(-1);
    check(save.url === 'DiscordAuth/Link' && save.params.UserId === 'friend' && save.params.MissingUserId === 'deleted'
        && save.params.DiscordId === missing.DiscordId && !save.params.ConfirmAdministrator, 'Wrong recovery request');
    check(buttons().length === 1 && buttons()[0].textContent === 'Unlink', 'Recovered link must be an additional sign-in');

    data.Links = [{ ...missing, Manual: true }, active];
    data.LinkableUsers = [];
    await open();
    check(buttons()[0].disabled && !buttons()[1].disabled, 'Removal must work without a linkable account');
    window.confirm = () => false;
    buttons()[1].click();
    check(requests.at(-1) === save, 'Cancelled removal sent a request');
    window.confirm = () => true;
    await run(() => buttons()[1].click());
    const remove = requests.at(-1);
    check(remove.url === 'DiscordAuth/RemoveMissing' && remove.params.UserId === missing.UserId &&
        remove.params.DiscordId === missing.DiscordId && !buttons().length, 'Removal must target the missing pair only');
}

test('Jellyfin dashboard loads accounts independently of library settings and recovers missing links', () => {
    const dir = mkdtempSync(join(tmpdir(), 'discord-auth-dashboard-'));
    try {
        const page = join(dir, 'dashboard.html');
        const source = readFileSync(new URL('../Jellyfin.Plugin.DiscordAuth/Configuration/config.html', import.meta.url), 'utf8');
        const harness = `<script>
            (${exerciseDashboard})().then(
                () => { document.body.textContent = 'Dashboard passed'; },
                error => { document.body.textContent = error.message; }
            );
        </script>`;
        writeFileSync(page, source.replace('</body>', () => harness + '</body>'));
        const html = execFileSync(process.env.CHROME_BIN || 'google-chrome', [
            '--headless', '--no-first-run', '--disable-background-networking',
            '--user-data-dir=' + join(dir, 'profile'), '--dump-dom', pathToFileURL(page).href
        ], { encoding: 'utf8', timeout: 30000, stdio: ['ignore', 'pipe', 'pipe'] });
        assert.match(html, /<body>Dashboard passed\s*<\/body>/);
    } finally {
        rmSync(dir, { recursive: true, force: true, maxRetries: 3 });
    }
});
