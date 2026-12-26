const parameters = new URLSearchParams(globalThis.location.search);
const version = parameters.get('version')?.trim() || '';
const invitation = /^#lumi-pair=([0-9a-f]{64})$/i.exec(globalThis.location.hash)?.[1];
if (invitation) {
    history.replaceState(history.state, '', location.pathname + location.search);
    document.querySelector('#code-step').remove();
}
await globalThis.lumiLocalization?.ready;

const validVersion = /^\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.-]+)?$/.test(version);
const apkUrl = validVersion
    ? `https://github.com/adirh3/Lumi/releases/download/v${encodeURIComponent(version)}/Lumi-${encodeURIComponent(version)}-android-arm64.apk`
    : 'https://github.com/adirh3/Lumi/releases/latest';

const download = document.querySelector('#download-apk');
download.href = apkUrl;

const versionLabel = document.querySelector('#version-label');
if (validVersion)
    versionLabel.textContent = globalThis.lumiLocalization?.text(
        'AndroidVersionMatching', `Lumi ${version}, matching this desktop release.`, version)
        ?? `Lumi ${version}, matching this desktop release.`;

const openLumi = document.querySelector('#open-lumi');
const server = globalThis.location.origin;
// A copied address (or a Microsoft redirect that lost the fragment) isn't a phone invitation.
if (!invitation && server.endsWith('.devtunnels.ms')) {
    document.querySelector('#code-step').remove();
    openLumi.replaceWith(globalThis.lumiLocalization?.text('TunnelScan',
        'Scan the Android app QR code in Settings → Devices on your computer.')
        ?? 'Scan the Android app QR code in Settings → Devices on your computer.');
}
openLumi.href =
    `intent://connect?server=${encodeURIComponent(server)}` +
    '#Intent;scheme=lumi;package=com.lumi.mobile;' +
    (invitation ? `S.lumiInvitation=${invitation};` : '') +
    `S.browser_fallback_url=${encodeURIComponent(apkUrl)};end`;
