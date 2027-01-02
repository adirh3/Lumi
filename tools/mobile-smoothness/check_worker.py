"""Check both profiled runtimes against their own loaders on an unpaired, loopback-only PC."""

import argparse
import io
import json
from pathlib import Path

from PIL import Image
from selenium import webdriver
from selenium.webdriver.support.ui import WebDriverWait

from benchmark import WebRoot, native_wasm


def check_frame(driver, threaded, image):
    def surface(page):
        state = page.execute_script("""
            if (sessionStorage.getItem('lumi.pwa.graphics-recovery.v1'))
                throw new Error('Lumi lost its WebGL context and attempted recovery');
            if (document.querySelector('#lumi-recovery[open], #startup-retry:not([hidden])'))
                throw new Error('Lumi showed startup recovery');
            const canvas = document.querySelector('canvas.avalonia-canvas');
            if (!document.querySelector('.splash-close') || !canvas || !canvas.width || !canvas.height)
                return null;
            const bounds = canvas.getBoundingClientRect();
            if (bounds.left > 0 || bounds.top > 0 || bounds.right < innerWidth || bounds.bottom < innerHeight)
                return null;
            // WebDriver includes the native code field even over an otherwise blank canvas.
            const field = document.querySelector('.lumi-native-text-input-overlay')?.getBoundingClientRect();
            const header = field?.height
                ? Math.min(1, field.top / innerHeight, (field.top - bounds.top) / bounds.height) : 1;
            const rt = getDotnetRuntime(0);
            // WebDriver's script and the app run in different realms in Firefox.
            return [canvas, header, !!rt.runtimeBuildInfo.wasmEnableThreads,
                    typeof window.SharedArrayBuffer === 'function' && rt.Module.HEAPU8.buffer instanceof window.SharedArrayBuffer,
                    rt.getConfig().resources.wasmNative[0].name];
        """)
        if state is None:
            return None, 0
        canvas, header, *actual = state
        if actual != [threaded, threaded, image]:
            raise RuntimeError(f"Requested threaded={threaded}, image={image}; "
                               f"got [threads, shared memory, image]={actual} at {page.current_url}")
        return canvas, header

    def rendered(page):
        canvas, header = surface(page)
        if canvas is None:
            return False
        # Safari can repaint an element offscreen. Also require the presented viewport,
        # and reject recovery or a different canvas across the captures.
        captures = canvas.screenshot_as_png, page.get_screenshot_as_png()
        current, after = surface(page)
        if current != canvas:
            return False
        for png in captures:
            with Image.open(io.BytesIO(png)) as frame:
                height = int(frame.height * min(header, after))
                if height <= 0:
                    return False
                low, high = frame.crop((0, 0, frame.width, height)).convert("L").getextrema()
                if high - low < 60:
                    return False
        print(f"threaded={threaded}: rendered {frame.width}x{frame.height}, image={image}", flush=True)
        return True

    WebDriverWait(driver, 120).until(rendered, "The pairing surface never rendered")


def check(browser, root):
    entry = json.loads((root / "render-worker-entry.json").read_text(encoding="utf-8-sig"))["entry"]
    worker = native_wasm((root / entry).parent).name
    ordinary = native_wasm(root).name

    with WebRoot(root, isolated=True) as server:
        url = f"http://127.0.0.1:{server.server_port}/app/"
        if browser == "firefox":
            options = webdriver.FirefoxOptions()
            options.add_argument("-headless")
            # The hosted Windows VM blocks WebGL 2 even with WARP available. Enable
            # it only in this disposable profile; the worker must still draw real pixels.
            options.set_preference("webgl.force-enabled", True)
            session = webdriver.Firefox(options=options)
        else:
            session = webdriver.Safari()
        with session as driver:
            print(browser, driver.capabilities["browserVersion"], flush=True)
            driver.set_page_load_timeout(120)
            driver.get(url + entry if browser == "safari" else url)
            check_frame(driver, True, worker)
            driver.refresh()
            check_frame(driver, True, worker)
            driver.get(url + "?renderer=copy-free")
            check_frame(driver, False, ordinary)
        if browser == "firefox":
            # Firefox before 145 had workers, shared memory and WebGL, but not async atomic waits.
            options.set_preference("javascript.options.atomics_wait_async", False)
            with webdriver.Firefox(options=options) as driver:
                driver.get(url)
                if driver.execute_script("return typeof window.Atomics.waitAsync") != "undefined":
                    raise RuntimeError("The Firefox compatibility profile still has Atomics.waitAsync")
                check_frame(driver, False, ordinary)
                if driver.current_url != url:
                    raise RuntimeError("An unsupported runtime must be skipped, not started and retried")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("browser", choices=("safari", "firefox"))
    parser.add_argument("root", type=Path)
    args = parser.parse_args()
    check(args.browser, args.root.resolve(strict=True))
