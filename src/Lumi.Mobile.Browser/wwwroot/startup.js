// This module is served from the ordinary app, even when the versioned worker module graph fails.
const worker = /^\/app\/render-worker\/[0-9a-f]{64}\/index\.html$/.test(location.pathname);
const failure = error => {
    console.error('[Lumi PWA] Could not load the app modules.', error);
    if (worker) {
        const fallback = new URL(location.href);
        fallback.pathname = '/app/';
        fallback.searchParams.set('renderer', 'copy-free');
        location.replace(fallback.href);
    } else {
        const retry = document.getElementById('startup-retry');
        retry.hidden = false;
        retry.addEventListener('click', () => location.reload(), { once: true });
        const status = document.querySelector('.lumi-splash span');
        const message = error?.message ?? String(error);
        status.textContent = globalThis.lumiLocalization?.text('WebStartFailed', 'Lumi could not start: {0}', message)
            ?? `Lumi could not start: ${message}`;
    }
};

if (worker) {
    const timer = setTimeout(() => failure(new Error('The worker entry module did not load.')), 30000);
    window.addEventListener('lumi-pwa-main', () => clearTimeout(timer), { once: true });
}

// A slow link, or a PC that just fell asleep, can keep the gateway from answering for seconds. An app that is ready to
// open from this device waits only until this long after the launch.
const gatewayPatience = 1000;

async function start() {
    if (location.protocol === 'https:' && location.hostname.endsWith('.devtunnels.ms')) {
        try {
            const { prepareTunnelLaunch } = await import('/app/tunnelReconnect.js');
            const { canStartFromCache } = await import('/app/pwaHost.js');
            const opened = new AbortController();
            const patience = new Promise(resolve => setTimeout(resolve, gatewayPatience));
            const gateway = prepareTunnelLaunch(opened.signal).catch(error =>
                console.warn('[Lumi PWA] Could not prepare private tunnel reconnect.', error.name));
            // A verified local runtime can start alongside sign-in. A fast gateway
            // response needn't wait for a cache inventory (or an older worker).
            if (await Promise.race([canStartFromCache(), gateway.then(() => false)])) {
                globalThis.lumiGatewayLaunch = async () => {
                    const answer = await Promise.race([gateway, patience]);
                    opened.abort();
                    return answer;
                };
            } else if (await gateway === 'navigating') {
                return;
            }
        } catch (error) {
            // An unavailable credential store must not keep the existing connection/recovery UI from opening.
            console.warn('[Lumi PWA] Could not prepare private tunnel reconnect.', error.name);
        }
    }
    await import(new URL('./main.js', location.href));
}

start().catch(failure);
