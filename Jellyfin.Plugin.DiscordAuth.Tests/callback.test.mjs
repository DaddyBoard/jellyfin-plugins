import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { runInNewContext } from 'node:vm';

const callback = readFileSync(new URL('../Jellyfin.Plugin.DiscordAuth/Web/callback.js', import.meta.url), 'utf8');

for (const device of ['browser+example/1', null]) {
    test(device ? 'Discord uses the existing Jellyfin Web ID' : 'Direct sign-in initializes a shared Web ID', async () => {
        const values = new Map();
        if (device) values.set('_deviceId2', device);
        const location = new URL('https://test.invalid/jellyfin/DiscordAuth/Callback?code=fixture&state=test');
        let redirected;
        let request;
        await runInNewContext(callback, {
            URL, URLSearchParams,
            location: { ...location, href: location.href, search: location.search, pathname: location.pathname,
                replace: path => { redirected = path; } },
            history: { replaceState() {} },
            document: { getElementById: () => ({}) },
            crypto: { randomUUID: () => 'fresh-id' },
            localStorage: {
                getItem: key => values.get(key) ?? null,
                setItem: (key, value) => values.set(key, value)
            },
            fetch: async (path, options) => {
                request = { path, method: options.method, ...JSON.parse(options.body) };
                return { ok: true, json: async () => ({ AccessToken: 'fixture', UserId: 'user', ServerId: 'server' }) };
            }
        });
        assert.deepEqual(request, {
            path: 'Exchange', method: 'POST', state: 'test', code: 'fixture', deviceId: device ?? 'fresh-id'
        });
        assert.equal(values.get('_deviceId2'), request.deviceId);
        assert.equal(redirected, '../web/index.html');
        assert.equal(JSON.parse(values.get('jellyfin_credentials')).Servers[0].ManualAddress, 'https://test.invalid/jellyfin');
    });
}
