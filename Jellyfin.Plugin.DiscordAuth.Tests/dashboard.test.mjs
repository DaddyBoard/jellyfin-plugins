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
    function open() {
        return new Promise(resolve => {
            finished = resolve;
            byId('discordAuthSettings').dispatchEvent(new Event('pageshow'));
        });
    }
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
}

test('Jellyfin dashboard loads existing accounts and saved library roles independently', () => {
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
