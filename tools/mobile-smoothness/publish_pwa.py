"""Train and replay each Lumi renderer independently, then bundle the two clean Release builds."""

import argparse
import asyncio
import base64
import subprocess
from pathlib import Path

from playwright.async_api import TimeoutError as PlaywrightTimeoutError, async_playwright

from benchmark import PROBE, ROOT, WebRoot, browser_action, digest, native_wasm, page_identity


async def run_fixture(directory, *, threaded, recording):
    root = directory / "publish" / "wwwroot"
    # Only the standalone worker needs a versioned entry. Train the ordinary renderer
    # without isolation, as on a phone that cannot use shared memory.
    prefix = f"/app/render-worker/{digest(root / 'service-worker-assets.js')}/" if threaded else None
    with WebRoot(root, isolated=threaded, standalone_worker=prefix) as server:
        url = f"http://127.0.0.1:{server.server_port}{prefix or '/app/'}index.html?smoothness=1"
        async with async_playwright() as playwright:
            browser = await playwright.chromium.launch(channel="msedge", headless=True)
            try:
                print(f"Edge {browser.version}: {directory.parent.name} {directory.name}", flush=True)
                page = await browser.new_page(viewport={"width": 390, "height": 844}, has_touch=True,
                                              service_workers="block", locale="en-US")
                if recording:
                    await enable_profiler(page)
                await exercise(page, url, directory, threaded=threaded)
                if recording:
                    return await read_profile(page)
            finally:
                await browser.close()


async def enable_profiler(page):
    # Configure the SDK's profiler before main.js imports the same host builder.
    await page.route("**/app/startup.js", lambda route: route.fulfill(content_type="text/javascript", body="""
        const { dotnet } = await import(new URL('./_framework/dotnet.js', location.href));
        dotnet.withConfig({ aotProfilerOptions: {
            writeAt: 'Lumi.Mobile.Browser.BrowserSmoothness::FinishAotProfile',
            sendTo: 'System.Runtime.InteropServices.JavaScript.JavaScriptExports::DumpAotProfileData'
        } });
        await import(new URL('./main.js', location.href));
    """))


async def exercise(page, url, output, *, threaded):
    page.on("pageerror", lambda error: print(f"Page error: {error}", flush=True))
    page.on("console", lambda message: print(f"Edge {message.type}: {message.text[:1000]}", flush=True)
            if message.type in ("warning", "error") else None)
    page.on("requestfailed", lambda request: print(f"Failed request: {request.url} {request.failure}", flush=True))
    page.on("response", lambda response: print(f"HTTP {response.status}: {response.url}", flush=True)
            if response.status >= 400 else None)
    page.on("crash", lambda _: print("Edge page crashed", flush=True))
    await page.add_init_script(PROBE)
    await page.goto(url, wait_until="domcontentloaded", timeout=120000)
    try:
        await page.wait_for_function("window.lumiSmoothness && document.querySelector('.splash-close')", timeout=120000)
    except PlaywrightTimeoutError:
        state = await page.evaluate("""() => {
            const rt = window.getDotnetRuntime?.(0), pool = rt?.Module?.PThread;
            const canvas = document.createElement('canvas');
            let glError;
            canvas.addEventListener('webglcontextcreationerror', e => glError = e.statusMessage);
            return {url: location.href, fixture: !!window.lumiSmoothness, splashClosed: !!document.querySelector('.splash-close'),
                status: document.querySelector('.lumi-splash span')?.textContent,
                retry: !!document.querySelector('#startup-retry:not([hidden])'),
                recovery: document.querySelector('#lumi-recovery[open] #lumi-recovery-message')?.textContent,
                visible: !document.hidden, isolated: crossOriginIsolated, shared: typeof SharedArrayBuffer,
                waitAsync: typeof Atomics.waitAsync, offscreen: typeof OffscreenCanvas,
                webgl2: !!canvas.getContext('webgl2'), glError,
                runtime: rt?.runtimeBuildInfo, workers: pool && Object.keys(pool.pthreads).length,
                canvas: !!document.querySelector('canvas.avalonia-canvas'), workerCanvas: window.__lumiSmoothness?.workerCanvas,
                errors: window.__lumiSmoothness?.errors?.slice(0, 3)};
        }""")
        print(f"Fixture startup timed out: {state}", flush=True)
        raise
    print(f"Fixture ready: {await page_identity(page, threaded)}", flush=True)
    cdp = await page.context.new_cdp_session(page)
    for scenario in ("scroll-plain", "scroll-rich", "scroll-code", "scroll-reveal-cold", "switch-rich",
                     "popup-title", "popup-model", "scroll-models", "popup-project", "nav-settings",
                     "settings-appearance", "nav-jobs", "nav-customize", "open-rich", "send-rich",
                     "composer-rich", "type-plain"):
        await browser_action(page, cdp, scenario, output, scenario, slowdown=False)
    errors = await page.evaluate("__lumiSmoothness.errors")
    if errors:
        raise RuntimeError(f"{output.name} failed: {errors[0]}")


async def read_profile(page):
    encoded = await page.evaluate("""async () => {
        const runtime = getDotnetRuntime(0);
        const api = await runtime.getAssemblyExports(runtime.getConfig().mainAssemblyName);
        await api.Lumi.Mobile.Browser.BrowserInterop.WaitForFirstFrame();
        await api.Lumi.Mobile.Browser.BrowserSmoothness.FinishAotProfile();
        const bytes = runtime.INTERNAL.aotProfileData;
        if (!bytes?.length) throw new Error('Mono did not return a profile');
        const reader = new FileReader();
        const result = new Promise((resolve, reject) => {
            reader.onload = () => resolve(reader.result.split(',')[1]);
            reader.onerror = () => reject(reader.error);
        });
        reader.readAsDataURL(new Blob([bytes]));
        return result;
    }""")
    data = base64.b64decode(encoded, validate=True)
    if not data.startswith(b"AOTPROFILE") or not all(name in data for name in (
            b"Lumi.Mobile", b"Avalonia.Base", b"StrataTheme", b"SkiaSharp")):
        raise RuntimeError("The Mono profile is invalid or missing the phone rendering workload")
    return data


def publish_renderer(artifacts, output, version, *, worker=None):
    threaded = worker is None
    renderer = "worker" if threaded else "ordinary"
    command = ["dotnet", "publish", str(ROOT / "src" / "Lumi.Mobile.Browser" / "Lumi.Mobile.Browser.csproj"),
               "-c", "Release", f"-p:LumiPwaRenderWorker={str(threaded).lower()}"]
    if version:
        command.append(f"-p:Version={version}")

    def build(directory, destination, *options, bundle=None):
        args = [*command, "--artifacts-path", str(directory), "-o", str(destination), *options]
        if bundle is not None:
            args.append(f"-p:LumiPwaWorkerRoot={bundle / 'publish' / 'wwwroot'}")
        subprocess.run(args, check=True)
        return native_wasm(destination / "wwwroot").stat().st_size

    def run(directory, *, recording):
        return asyncio.run(asyncio.wait_for(run_fixture(directory, threaded=threaded, recording=recording), timeout=300))

    training = artifacts / "training"
    interpreter_size = build(training, training / "publish", "-p:LumiMobileSmoothness=true",
                             "-p:RunAOTCompilation=false", "-p:WasmProfilers=aot", "-p:EnableDiagnostics=false")
    profile = training / "phone.aotprofile"
    profile.write_bytes(run(training, recording=True))
    print(f"{renderer}: recorded {profile.stat().st_size:,} bytes of method metadata", flush=True)

    # With profile-only AOT, .NET 11's generic dedup pass emits duplicate Avalonia array wrappers.
    profiled = [f"-p:WasmAotProfilePath={profile}", "-p:WasmDedup=false"]
    replay = artifacts / "replay"
    replay_size = build(replay, replay / "publish", "-p:LumiMobileSmoothness=true", *profiled,
                        bundle=worker / "replay" if worker else None)
    if replay_size <= interpreter_size:
        raise RuntimeError(f"The {renderer} replay has no additional native code compared with the interpreter build")
    run(replay, recording=False)

    # Never mix the replay worker with the clean shell.
    size = build(artifacts, output, *profiled, bundle=worker)
    if size <= interpreter_size:
        raise RuntimeError(f"The {renderer} publish has no additional native code compared with the interpreter build")
    print(f"Profiled {renderer}: {size / 2**20:.1f} MiB", flush=True)


def publish(artifacts, output, version):
    # Mono's incremental native outputs can survive a change of profile.
    if artifacts.is_relative_to(output) or output.is_relative_to(artifacts):
        raise ValueError("Keep build artifacts separate from the published app")
    for directory in (artifacts, output):
        if directory.exists() and any(directory.iterdir()):
            raise ValueError(f"Use a fresh directory: {directory}")
    worker = artifacts / "worker"
    publish_renderer(worker, worker / "publish", version)
    publish_renderer(artifacts / "ordinary", output, version, worker=worker)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--artifacts-path", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--version")
    args = parser.parse_args()
    publish(args.artifacts_path.resolve(), args.output.resolve(), args.version)
