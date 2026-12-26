// Microsoft authenticates the navigation. This page only ferries the app's proof and the
// encrypted response. Never read a web pairing or put the response in a browser fallback URL.
const args = new URLSearchParams(location.search);
const proof = args.get('request');
history.replaceState(null, '', location.pathname);
await globalThis.lumiLocalization?.ready;
const status = document.querySelector('#status');
const text = (key, fallback) => globalThis.lumiLocalization?.text(key, fallback) ?? fallback;

try {
    if (!/^https:\/\/[a-z0-9-]+-\d{1,5}\.[a-z0-9]+\.devtunnels\.ms$/.test(location.origin)
        || !/^[A-F0-9]{112}$/.test(proof))
        throw new Error();
    const response = await fetch('/lumi/tunnel-sign-in', {
        method: 'POST', mode: 'same-origin', credentials: 'same-origin', cache: 'no-store', redirect: 'error',
        referrerPolicy: 'strict-origin', referrer: '',
        headers: { 'X-Lumi-Tunnel-Proof': proof }, signal: AbortSignal.timeout(60_000)
    });
    if (response.headers.get('X-Lumi-Response') !== 'remote')
        throw new Error();
    if (response.status === 401) {
        status.textContent = text('PairInvitationExpired', 'Scan a fresh QR code from your computer.');
    } else {
        if (!response.ok)
            throw new Error();
        const reply = await response.json();
        if (typeof reply !== 'string' || reply.length > 16384 || !/^[a-zA-Z0-9+/]+=*$/.test(reply))
            throw new Error();
        const app = args.get('preview') === '1' ? 'com.lumi.mobile.preview' : 'com.lumi.mobile';
        document.querySelector('#return').href = `intent://connect?server=${encodeURIComponent(location.origin)}` +
            `#Intent;scheme=lumi;package=${app};S.lumiTunnelProof=${proof};S.lumiTunnelReply=${encodeURIComponent(reply)};end`;
        status.textContent = text('TunnelReturn', 'Return to the Android app to finish connecting.');
        document.querySelector('#ready').hidden = false;
    }
} catch {
    status.textContent = text('TunnelFailed', 'Couldn’t connect. Return to Lumi and try again.');
}
