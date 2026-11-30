// The pre-runtime pages read the same resx catalogs that ResourceManager uses in the mobile app.
// Publishing copies them as XML; the service worker includes them in its verified offline assets.
(() => {
    const supportedLanguage = value => {
        const code = (value || '').trim().toLowerCase();
        if (/^he(?:-|$)/.test(code)) return 'he';
        const base = code.split('-')[0];
        if (['de', 'fr', 'ja', 'ko', 'ar', 'ru'].includes(base)) return base;
        if (/^es(?:-|$)/.test(code)) return 'es';
        if (/^pt(?:-|$)/.test(code)) return 'pt-BR';
        if (/^zh(?:-hans(?:-|$)|-cn$|-sg$|$)/.test(code)) return 'zh-Hans';
        return 'en';
    };
    let language;
    let theme = 'System';
    try {
        const saved = JSON.parse(globalThis.localStorage?.getItem('lumi.mobile.connection.v1') || 'null');
        if (typeof saved?.language === 'string' && saved.language.trim())
            language = supportedLanguage(saved.language);
        if (saved?.theme === 'Light' || saved?.theme === 'Dark')
            theme = saved.theme;
    } catch {
        // Browser privacy settings must not prevent startup or the Android installation page.
    }
    language ??= supportedLanguage(navigator.languages?.[0] || navigator.language);
    let strings = new Map();
    const text = (key, fallback, ...args) => {
        const template = strings.get(key);
        return template === undefined ? fallback
            : template.replace(/\{(\d+)\}/g, (match, index) => String(args[Number(index)] ?? match));
    };
    document.documentElement.lang = language;
    document.documentElement.dir = language === 'he' || language === 'ar' ? 'rtl' : 'ltr';
    const systemDark = globalThis.matchMedia?.('(prefers-color-scheme: dark)')?.matches ?? true;
    const dark = theme === 'Dark' || (theme === 'System' && systemDark);
    if (theme !== 'System')
        document.documentElement.dataset.lumiTheme = dark ? 'dark' : 'light';
    const metas = document.querySelectorAll ? [...document.querySelectorAll('meta[name="theme-color"]')] : [];
    const fallbackMeta = metas.length === 0 ? document.querySelector('meta[name="theme-color"]') : null;
    if (fallbackMeta)
        metas.push(fallbackMeta);
    const chosen = dark ? '#18181b' : '#f5f5f7';
    for (const meta of metas) {
        if (theme !== 'System')
            meta.content = chosen;
        else if (meta.media?.includes('light'))
            meta.content = '#f5f5f7';
        else if (meta.media?.includes('dark'))
            meta.content = '#18181b';
        else
            meta.content = chosen;
    }

    const ready = (async () => {
        const cancellation = new AbortController();
        const timeout = setTimeout(() => cancellation.abort(), 3000);
        try {
            const response = await fetch(new URL(`./localization/${language}.xml`, document.baseURI), {
                credentials: 'same-origin',
                signal: cancellation.signal
            });
            if (!response.ok)
                return;
            const catalog = new DOMParser().parseFromString(await response.text(), 'application/xml');
            if (catalog.querySelector('parsererror'))
                return;
            strings = new Map([...catalog.querySelectorAll('data')].map(entry => [
                entry.getAttribute('name'), entry.querySelector('value')?.textContent ?? ''
            ]));
            for (const element of document.querySelectorAll('[data-lumi-string]'))
                element.textContent = text(element.dataset.lumiString, element.textContent);
            const manifest = document.querySelector('link[rel="manifest"]');
            if (manifest && language !== 'en')
                manifest.setAttribute('href', `/app/manifest.${language}.webmanifest`);
        } catch {
            // The HTML and call sites retain English fallbacks if the first network load fails.
        } finally {
            clearTimeout(timeout);
        }
    })();

    globalThis.lumiLocalization = { language, theme, ready, text };
})();
