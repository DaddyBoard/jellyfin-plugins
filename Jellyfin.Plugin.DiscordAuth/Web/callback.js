(async function finishDiscordLogin() {
    'use strict';

    // Jellyfin Web 12.4 persists query results across page loads. Requests
    // racing logout can leave fresh null results after a 401. These keys
    // are shared across users, so start each new login with a fresh cache.
    function resetWebQueries() {
        return new Promise(resolve => {
            let open;
            try {
                open = indexedDB.open('keyval-store');
            } catch {
                // Private browsing or a storage policy can disable IndexedDB.
                resolve();
                return;
            }

            // A blocked database must not strand a completed Discord login.
            const timer = setTimeout(finish, 1000);
            function finish() {
                clearTimeout(timer);
                open.onsuccess = () => open.result.close();
                resolve();
            }

            // On a first visit, let Jellyfin create its own database schema.
            open.onupgradeneeded = () => open.transaction.abort();
            open.onerror = open.onblocked = finish;
            open.onsuccess = () => {
                const db = open.result;
                try {
                    const tx = db.transaction('keyval', 'readwrite');
                    tx.oncomplete = tx.onabort = finish;
                    tx.objectStore('keyval').delete('jellyfin-query-cache');
                } catch {
                    // The client may use a different storage layout.
                    finish();
                } finally {
                    db.close();
                }
            };
        });
    }

    const query = new URLSearchParams(location.search);
    const code = query.get('code');
    const state = query.get('state');
    history.replaceState(null, '', location.pathname);
    const status = document.getElementById('status');
    if (!code || !state) {
        status.textContent = 'Sign-in cancelled. Return to Jellyfin to try again.';
        return;
    }

    try {
        // Jellyfin Web 12.4 uses this key for its HTTP requests. The
        // WebSocket gets its device ID from the login that issued the token.
        // A direct /DiscordAuth/Login link may run before Web's first visit.
        let deviceId = localStorage.getItem('_deviceId2');
        if (!deviceId) {
            deviceId = crypto.randomUUID();
            localStorage.setItem('_deviceId2', deviceId);
        }

        const response = await fetch('Exchange', {
            method: 'POST',
            credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ code, state, deviceId })
        });
        if (!response.ok) {
            const type = response.headers.get('Content-Type') || '';
            const reason = type.startsWith('application/json') ? await response.json()
                : type.startsWith('text/plain') ? await response.text() : null;
            status.textContent = typeof reason === 'string' && reason.length
                ? reason : 'Sign-in failed. Return to Jellyfin to try again.';
            return;
        }

        const { AccessToken, UserId, ServerId } = await response.json();
        if (!AccessToken || !UserId || !ServerId) throw new Error();
        await resetWebQueries();
        const address = new URL('../', location.href).href.replace(/\/$/, '');
        const credentials = JSON.parse(localStorage.getItem('jellyfin_credentials') || '{}');
        const servers = credentials.Servers || [];
        // Bind credentials to the server that issued them, even on clients which
        // have previously connected to several Jellyfin instances.
        const current = servers.find(s => s.Id === ServerId) || {};
        Object.assign(current, {
            Id: ServerId, AccessToken, UserId, ManualAddress: address,
            LastConnectionMode: 2, DateLastAccessed: Date.now()
        });
        credentials.Servers = [current, ...servers.filter(s => s.Id !== ServerId)];
        localStorage.setItem('jellyfin_credentials', JSON.stringify(credentials));
        // Let Web fetch the full profile and policy for this session.
        localStorage.removeItem('user-' + UserId + '-' + ServerId);
        localStorage.setItem('enableAutoLogin', 'true');
        location.replace('../web/index.html');
    } catch {
        status.textContent = 'Could not finish sign-in. Check that this browser allows site storage and try again.';
    }
}());
