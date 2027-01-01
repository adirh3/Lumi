"""Check both profiled runtimes against their own loaders on an unpaired, loopback-only PC."""

import argparse
import io
import json
from pathlib import Path

from PIL import Image
from selenium import webdriver
from selenium.webdriver.common.by import By
from selenium.webdriver.support.ui import WebDriverWait

from benchmark import WebRoot, native_wasm


def check_frame(driver, threaded, image):
    WebDriverWait(driver, 120).until(lambda page: page.execute_script("""
        if (document.querySelector('#lumi-recovery[open], #startup-retry:not([hidden])'))
            throw new Error('Lumi showed startup recovery');
        return !!document.querySelector('.splash-close') && !!document.querySelector('canvas.avalonia-canvas');
    """))
    actual = driver.execute_script("""
        const rt = getDotnetRuntime(0);
        // WebDriver's script and the app run in different realms in Firefox.
        return [!!rt.runtimeBuildInfo.wasmEnableThreads,
                typeof window.SharedArrayBuffer === 'function' && rt.Module.HEAPU8.buffer instanceof window.SharedArrayBuffer,
                rt.getConfig().resources.wasmNative[0].name];
    """)
    if actual != [threaded, threaded, image]:
        raise RuntimeError(f"Requested threaded={threaded}, image={image}; got [threads, shared memory, image]={actual}")
    canvas = driver.find_element(By.CSS_SELECTOR, "canvas.avalonia-canvas")
    with Image.open(io.BytesIO(canvas.screenshot_as_png)) as image:
        low, high = image.convert("L").getextrema()
        if high - low < 60:
            raise RuntimeError("The pairing surface is blank")
        print(f"threaded={threaded}: rendered {image.width}x{image.height}")


def check(browser, root):
    entry = json.loads((root / "render-worker-entry.json").read_text(encoding="utf-8-sig"))["entry"]
    worker = native_wasm((root / entry).parent).name
    ordinary = native_wasm(root).name

    with WebRoot(root, isolated=True) as server:
        url = f"http://127.0.0.1:{server.server_port}/app/"
        if browser == "firefox":
            options = webdriver.FirefoxOptions()
            options.add_argument("-headless")
            session = webdriver.Firefox(options=options)
        else:
            session = webdriver.Safari()
        with session as driver:
            print(browser, driver.capabilities["browserVersion"])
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
