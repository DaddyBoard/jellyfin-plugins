(function discordButton() {
    'use strict';
    const login = new URL('Login', document.currentScript.src);
    function placeButton() {
        const page = document.querySelector('#loginPage');
        const container = page?.querySelector('.readOnlyContent');
        if (!container) return;
        const existing = page.querySelector('#btnDiscordLogin');
        if (page.querySelector('form[action$="/DiscordAuth/Login"], a[href$="/DiscordAuth/Login"]')) {
            existing?.remove();
            return;
        }
        if (existing) return;

        const button = document.createElement('button');
        button.id = 'btnDiscordLogin';
        button.type = 'button';
        button.className = 'raised block emby-button button-submit';
        button.textContent = 'Sign in with Discord';
        button.addEventListener('click', () => location.assign(login.href));
        container.prepend(button);
    }
    document.addEventListener('viewshow', placeButton);
    new MutationObserver(placeButton).observe(document.body, { childList: true, subtree: true });
    placeButton();
}());
