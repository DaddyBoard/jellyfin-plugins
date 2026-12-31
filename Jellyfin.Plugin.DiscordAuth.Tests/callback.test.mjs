import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { setImmediate } from 'node:timers/promises';
import { runInNewContext } from 'node:vm';

const callback = readFileSync(new URL('../Jellyfin.Plugin.DiscordAuth/Web/callback.js', import.meta.url), 'utf8');
const success = { AccessToken: 'fixture', UserId: 'user', ServerId: 'server' };

function signIn({ device, indexedDB, result = success } = {}) {
    const values = new Map([
        ['jellyfin_credentials', JSON.stringify({ Servers: [{ Id: 'other' }] })],
        ['user-user-server', 'old profile'],
        ['user-user-other', 'other profile']
    ]);
    if (device) values.set('_deviceId2', device);
    const location = new URL('https://test.invalid/jellyfin/DiscordAuth/Callback?code=fixture&state=test');
    const login = { values };
    login.done = runInNewContext(callback, {
        URL, URLSearchParams, indexedDB, setTimeout, clearTimeout,
        location: { href: location.href, search: location.search, pathname: location.pathname,
            replace: path => { login.redirected = path; } },
        history: { replaceState() {} },
        document: { getElementById: () => ({}) },
        crypto: { randomUUID: () => 'fresh-id' },
        localStorage: {
            getItem: key => values.get(key) ?? null,
            setItem: (key, value) => values.set(key, value),
            removeItem: key => values.delete(key)
        },
        fetch: async (path, options) => {
            login.request = { path, method: options.method, ...JSON.parse(options.body) };
            return result ? { ok: true, json: async () => result }
                : { ok: false, headers: { get: () => 'text/plain' }, text: async () => 'Denied' };
        }
    });
    return login;
}

for (const device of ['browser+example/1', null]) {
    test(device ? 'Discord uses the existing Jellyfin Web ID' : 'Direct sign-in initializes a shared Web ID', async () => {
        const login = signIn({ device });
        await login.done;
        assert.deepEqual(login.request, {
            path: 'Exchange', method: 'POST', state: 'test', code: 'fixture', deviceId: device ?? 'fresh-id'
        });
        assert.equal(login.values.get('_deviceId2'), login.request.deviceId);
        assert.equal(login.redirected, '../web/index.html');
        const { Servers } = JSON.parse(login.values.get('jellyfin_credentials'));
        assert.equal(Servers[0].ManualAddress, 'https://test.invalid/jellyfin');
        assert.deepEqual(Servers[1], { Id: 'other' });
        assert.equal(login.values.has('user-user-server'), false);
        assert.equal(login.values.get('user-user-other'), 'other profile');
    });
}

test('Discord waits for Jellyfin Web to discard cached dashboard results before redirecting', async () => {
    const calls = [];
    const tx = {
        objectStore(name) {
            return { delete: key => calls.push([name, key]) };
        }
    };
    const open = { result: {
        transaction(name, mode) { calls.push([name, mode]); return tx; },
        close() { calls.push('close'); }
    } };
    const login = signIn({ indexedDB: { open(name) { calls.push(name); return open; } } });
    await setImmediate();
    open.onsuccess();
    await setImmediate();
    assert.deepEqual(calls, [
        'keyval-store', ['keyval', 'readwrite'], ['keyval', 'jellyfin-query-cache'], 'close'
    ]);
    assert.equal(login.redirected, undefined);
    tx.oncomplete();
    await login.done;
    assert.equal(login.redirected, '../web/index.html');
});

test('A first visit leaves database creation to Jellyfin Web', async () => {
    let aborted = false;
    const open = { transaction: { abort() { aborted = true; } } };
    const login = signIn({ indexedDB: { open: () => open } });
    await setImmediate();
    open.onupgradeneeded();
    open.onerror();
    await login.done;
    assert.ok(aborted);
    assert.equal(login.redirected, '../web/index.html');
});

test('A blocked database cannot strand login or clear the new session later', async () => {
    const calls = [];
    const open = { result: { transaction() { calls.push('late transaction'); }, close() { calls.push('close'); } } };
    const login = signIn({ indexedDB: { open: () => open } });
    await setImmediate();
    open.onblocked();
    await login.done;
    assert.equal(login.redirected, '../web/index.html');
    open.onsuccess();
    assert.deepEqual(calls, ['close']);
});

test('Denied or incomplete exchanges leave the current profile and query cache alone', async () => {
    for (const result of [null, { UserId: 'user', ServerId: 'server' }]) {
        let opened = false;
        const login = signIn({ result, indexedDB: { open() { opened = true; } } });
        await login.done;
        assert.equal(opened, false);
        assert.equal(login.redirected, undefined);
        assert.equal(login.values.get('user-user-server'), 'old profile');
        assert.deepEqual(JSON.parse(login.values.get('jellyfin_credentials')), { Servers: [{ Id: 'other' }] });
    }
});
