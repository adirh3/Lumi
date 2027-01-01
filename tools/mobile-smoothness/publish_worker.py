"""Train Mono, replay the phone workload with profile-guided AOT, then publish a clean worker."""

import argparse
import asyncio
import base64
import subprocess
from pathlib import Path

from playwright.async_api import async_playwright

from benchmark import PROBE, ROOT, WebRoot, browser_action, digest, native_wasm, page_identity


async def run_fixture(directory, *, recording):
    # Serve the standalone fixture at the same versioned path as a bundled worker.
    root = directory / "publish" / "wwwroot"
    prefix = f"/app/render-worker/{digest(root / 'service-worker-assets.js')}/"
    with WebRoot(root, isolated=True, standalone_worker=prefix) as server:
        url = f"http://127.0.0.1:{server.server_port}{prefix}index.html?smoothness=1"
        async with async_playwright() as playwright:
            browser = await playwright.chromium.launch(channel="msedge", headless=True)
            try:
                page = await browser.new_page(viewport={"width": 390, "height": 844}, has_touch=True,
                                              service_workers="block", locale="en-US")
                if recording:
                    await enable_profiler(page)
                await exercise(page, url, directory)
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


async def exercise(page, url, output):
    await page.add_init_script(PROBE)
    await page.goto(url, wait_until="domcontentloaded", timeout=120000)
    await page.wait_for_function("window.lumiSmoothness && document.querySelector('.splash-close')", timeout=120000)
    await page_identity(page, threaded=True)
    cdp = await page.context.new_cdp_session(page)
    for scenario in ("scroll-plain", "scroll-rich", "scroll-code", "scroll-reveal-cold", "switch-rich",
                     "popup-title", "popup-model", "scroll-models", "composer-rich", "type-plain"):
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


def publish(artifacts, output, version):
    # Mono's incremental native outputs can survive a change of profile.
    for directory in (artifacts, output):
        if directory.exists() and any(directory.iterdir()):
            raise ValueError(f"Use a fresh worker directory: {directory}")
    command = ["dotnet", "publish", str(ROOT / "src" / "Lumi.Mobile.Browser" / "Lumi.Mobile.Browser.csproj"),
               "-c", "Release", "-p:LumiPwaRenderWorker=true"]
    if version:
        command.append(f"-p:Version={version}")

    def build(directory, destination, *options):
        subprocess.run([*command, "--artifacts-path", str(directory), "-o", str(destination), *options], check=True)
        return native_wasm(destination / "wwwroot").stat().st_size

    training = artifacts / "training"
    interpreter_size = build(training, training / "publish", "-p:LumiMobileSmoothness=true",
                             "-p:RunAOTCompilation=false", "-p:WasmProfilers=aot", "-p:EnableDiagnostics=false")
    profile = training / "phone.aotprofile"
    profile.write_bytes(asyncio.run(asyncio.wait_for(run_fixture(training, recording=True), timeout=300)))
    print(f"Recorded {profile.stat().st_size:,} bytes of method metadata", flush=True)

    # With profile-only AOT, .NET 11's generic dedup pass emits duplicate Avalonia array wrappers.
    profiled = [f"-p:WasmAotProfilePath={profile}", "-p:WasmDedup=false"]
    replay = artifacts / "replay"
    if build(replay, replay / "publish", "-p:LumiMobileSmoothness=true", *profiled) <= interpreter_size:
        raise RuntimeError("The replay has no additional native code compared with the interpreter build")
    asyncio.run(asyncio.wait_for(run_fixture(replay, recording=False), timeout=300))

    # Only this build, without either the profiler or the synthetic PC, goes into the bundle.
    size = build(artifacts, output, *profiled)
    if size <= interpreter_size:
        raise RuntimeError("The worker has no additional native code compared with the interpreter build")
    print(f"Profiled worker: {size / 2**20:.1f} MiB")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--artifacts-path", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--version")
    args = parser.parse_args()
    publish(args.artifacts_path.resolve(), args.output.resolve(), args.version)
