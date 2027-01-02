"""Headed, isolated mobile smoothness benchmark. See docs/testing.md."""

import argparse
import asyncio
import base64
import hashlib
import html
import io
import json
import math
import re
import shlex
import socket
import statistics
import subprocess
import threading
import time
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from PIL import Image, ImageChops, ImageStat

ROOT = Path(__file__).resolve().parents[2]
SCENARIOS = [
    "composer-empty",
    "scroll-plain", "scroll-rich", "scroll-code", "scroll-chats", "scroll-models",
    "switch-plain", "switch-rich", "switch-code",
    "popup-model", "popup-project", "popup-title",
    "nav-jobs", "nav-customize", "nav-settings", "nav-chats",
    "composer-plain", "composer-rich", "composer-code",
    "scroll-reveal-cold", "scroll-reveal-retained",
    "send-plain", "send-rich", "send-work",
    "open-rich", "chat-back",
    "settings-appearance", "settings-defaults", "settings-back",
    "rapid-return", "stream-back", "stream-settings", "type-plain",
]
# Typing and a second tap come at a person's pace, whether or not the app has answered yet.
PWA_ONLY = ("rapid-return", "type-plain")
SECOND_TAP_MS = 150
KEY_INTERVAL_MS = 70
TRANSCRIPT_STROKES = 4
REVEAL_STROKES = 12
SURFACE_HISTORY_FRAMES = 128


def stroke_count(scenario):
    return REVEAL_STROKES if scenario.startswith("scroll-reveal-") else (
        1 if scenario in ("scroll-chats", "scroll-models") else TRANSCRIPT_STROKES)


def fixture_query(args):
    """The in-memory PC's simulated network, which the PWA reads from its address (see MobileSmoothnessFixture)."""
    options = {"subscription-ms": args.subscription_ms, "transcript-ms": args.transcript_ms}
    return "".join(f"&{name}={value}" for name, value in options.items() if value)

# Installed before Avalonia/workerFrames. Clock opportunities, GL submissions and compositor swaps
# are independent channels; none of these is advertised as physical input-to-photon latency.
PROBE = r"""
(() => {
    const state = window.__lumiSmoothness = {active:false, batches:[], errors:[], touches:[], keys:[], tasks:[], paints:[]};
    addEventListener('error', e => state.errors.push(e.message));
    addEventListener('unhandledrejection', e => state.errors.push(String(e.reason)));
    addEventListener('lumi-render-worker-canvas', e => state.workerCanvas = e.detail);
    addEventListener('pointerdown', e => {
        if (state.active) state.touches.push({time:e.timeStamp, trusted:e.isTrusted, type:e.pointerType});
    }, {capture:true, passive:true});
    addEventListener('keydown', e => { if (state.active && e.isTrusted) state.keys.push(e.timeStamp); },
        {capture:true, passive:true});
    // The page's own thread, which on the threaded build is not the one that runs the app.
    const watch = (type, rows, options) => new PerformanceObserver(list => {
        if (state.active) for (const entry of list.getEntries())
            state[rows].push({name:entry.name, start:entry.startTime, duration:entry.duration});
    }).observe({type, ...options});
    watch('longtask', 'tasks');
    watch('event', 'paints', {durationThreshold:16});
    const getContext = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function(type, options) {
        const gl = getContext.call(this,type,options);
        if (!gl || !this.classList.contains('avalonia-canvas') || !['webgl','webgl2'].includes(type)
            || gl.__smoothnessWrapped) return gl;
        gl.__smoothnessWrapped = true;
        let pending = false;
        for (const name of ['clear','clearBufferfv','clearBufferiv','clearBufferuiv','clearBufferfi',
            'drawArrays','drawElements','drawArraysInstanced','drawElementsInstanced',
            'drawRangeElements','blitFramebuffer']) {
            const original = gl[name];
            if (typeof original !== 'function') continue;
            gl[name] = function(...args) {
                const result = original.apply(this,args);
                if (state.active && !pending) {
                    pending = true;
                    queueMicrotask(() => {
                        pending = false;
                        if (state.active) state.batches.push(performance.now());
                    });
                }
                return result;
            };
        }
        return gl;
    };
})();
"""


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()

def native_wasm(root):
    files = list((root / "_framework").glob("dotnet.native*.wasm"))
    loader = root / "_framework" / "dotnet.js"
    active = [path for path in files if loader.is_file() and path.name in loader.read_text(encoding="utf-8")]
    if len(active) != 1:
        raise ValueError(f"One native WASM artifact referenced by the runtime loader is required, found {active}")
    return active[0]

def web_build_fingerprint(root):
    native_wasm(root)
    digestor = hashlib.sha256()
    files = sorted(path for path in root.rglob("*") if path.is_file()
                   and path.suffix not in (".br", ".gz", ".map"))
    for path in files:
        digestor.update(str(path.relative_to(root)).replace("\\", "/").encode())
        digestor.update(bytes.fromhex(digest(path)))
    return digestor.hexdigest()


def percentile(values, fraction):
    if not values or not all(math.isfinite(value) for value in values):
        raise ValueError("Missing or non-finite timing evidence")
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, math.ceil((len(ordered) - 1) * fraction))]


def cadence(stamps, refresh_ms, minimum=3):
    if not math.isfinite(refresh_ms) or refresh_ms <= 0 or len(stamps) < minimum:
        raise ValueError("Insufficient frame evidence")
    gaps = [b - a for a, b in zip(stamps, stamps[1:])]
    if any(not math.isfinite(gap) or gap <= 0 for gap in gaps):
        raise ValueError("Frame timestamps must be finite and strictly increasing")
    missed = [max(0, round(gap / refresh_ms) - 1) for gap in gaps]
    return {
        "frames": len(stamps),
        "rateHz": 1000 * len(gaps) / (stamps[-1] - stamps[0]),
        "gapP50Ms": percentile(gaps, .5),
        "gapP95Ms": percentile(gaps, .95),
        "gapMaxMs": max(gaps),
        "missedRefreshes": sum(missed),
        "missedRefreshShare": sum(missed) / (len(gaps) + sum(missed)),
        "hitchesOver50Ms": sum(gap > 50 for gap in gaps),
        "excessGapMs": sum(max(0, gap - refresh_ms) for gap in gaps),
    }


def ui_stalls(start, stamps):
    """Waits between UI frames, counting the one before the first frame: a slow first open is mostly that one."""
    line = [start, *[stamp for stamp in stamps if stamp > start]]
    gaps = [b - a for a, b in zip(line, line[1:])]
    if not gaps:
        raise ValueError("No UI frame followed the action")
    return {"worstMs": max(gaps), "over50Ms": sum(gap > 50 for gap in gaps),
            "blockedMs": sum(max(0, gap - 50) for gap in gaps)}


def filmstrip(events, viewport, app):
    """The frames the compositor really showed, cropped to the app."""
    shots = []
    for event in events:
        data = event.get("args", {}).get("snapshot") if event.get("name") == "Screenshot" else None
        if data:
            image = Image.open(io.BytesIO(base64.b64decode(data))).convert("RGB")
            scale = image.width / viewport[0]
            shots.append((event["ts"] / 1000, image.crop((0, 0, round(app[0] * scale), round(app[1] * scale)))))
    # A frame of another size is the driver's own screenshot passing through the compositor, not the app.
    size = max((image.size for _, image in shots), default=None)
    return sorted((shot for shot in shots if shot[1].size == size), key=lambda shot: shot[0])


def visual_progress(shots, touched, end):
    """
    When the screen first changed after the touch, and when it was half and nine tenths of the way to how it settled.
    Input-to-ready says that the content could be used; this says that it was actually on the screen.
    """
    before = [image for at, image in shots if at <= touched]
    after = [(at, image) for at, image in shots if touched < at <= end]
    if not before or not after:
        raise ValueError("The compositor showed no frame around the action")
    first, last = before[-1], after[-1][1]

    def distance(a, b):
        return sum(ImageStat.Stat(ImageChops.difference(a, b)).mean) / 3

    def changed(a, b):
        histogram = ImageChops.difference(a, b).convert("L").histogram()
        return sum(histogram[5:]) / (a.width * a.height)

    whole = distance(first, last)
    result = {"frames": len(after), "firstChangeMs": None, "halfShownMs": None, "mostlyShownMs": None,
              "longestStillMs": max(b - a for a, b in zip([touched, *[at for at, _ in after]], [at for at, _ in after]))}
    for at, image in after:
        if result["firstChangeMs"] is None and changed(first, image) >= .001:
            result["firstChangeMs"] = at - touched
        # Nothing to travel towards when an action ends where it began.
        progress = 1 - distance(image, last) / whole if whole > .5 else 0
        for key, share in (("halfShownMs", .5), ("mostlyShownMs", .9)):
            if result[key] is None and progress >= share:
                result[key] = at - touched
    return result


def typing_delays(keys, updates, offset):
    """For each keystroke, how long until the app had its text."""
    delays = []
    for index, key in enumerate(keys):
        taken = next((update["timeMs"] + offset for update in updates if update["length"] > index), None)
        if taken is None:
            raise ValueError("The app did not take every keystroke")
        delays.append(max(0, taken - key))
    return delays


def verify_motion(before, after, scrolling, composer=False):
    first, second = [Image.open(io.BytesIO(png)).convert("RGB") for png in (before, after)]
    if first.size != second.size:
        raise ValueError("The viewport changed during measurement")
    width, height = first.size
    # Ignore the floating header, composer and OS bars: a breathing indicator is not scroll motion.
    region = (int(width * .05), int(height * (.5 if composer else .22)),
              int(width * .95), int(height * (.96 if composer else .7)))
    diff = ImageChops.difference(first.crop(region), second.crop(region)).convert("L")
    changed = sum(diff.histogram()[20:]) / (diff.width * diff.height)
    if changed < (.005 if scrolling else .002):
        raise ValueError(f"No verified content change ({changed:.2%} changed pixels)")
    return changed


def validate_measurement(state, scenario):
    if state.get("error"):
        raise ValueError(state["error"])
    row = state.get("measurement")
    if not row or not row.get("complete") or row.get("error") or row.get("scenario") != scenario:
        raise ValueError(f"Incomplete/failed action {scenario}: "
                         f"{row.get('error') if row else 'no measurement'}")
    if row.get("inputToReadyMs") is None or row["inputToReadyMs"] < 0:
        raise ValueError("Missing input-to-content-ready evidence")
    if row["activeEndMs"] <= row["startMs"]:
        raise ValueError("Empty active measurement window")
    opens = scenario.startswith(("switch-", "open-"))
    if opens or scenario.startswith("send-"):
        phases = (["inputToTranscriptMs", "inputToTailMs", "inputToUncoveredMs", "inputToReadyMs",
                   "inputToActionableMs"] if opens
                  else ["inputToReadyMs", "inputToConfirmationMs", "inputToStreamMs", "inputToReplyMs"])
        duration = row["activeEndMs"] - row["startMs"]
        for key in phases:
            value = row.get(key)
            if value is None or not 0 <= value <= duration:
                raise ValueError(f"Missing or invalid {scenario} phase evidence: {key}={value} in {duration:g} ms")
        if opens:
            if row["inputToActionableMs"] < row["inputToReadyMs"]:
                raise ValueError("Switch was marked actionable before it was visible")
            if not row["inputToTranscriptMs"] <= row["inputToTailMs"] <= row["inputToReadyMs"] \
                    or row["inputToUncoveredMs"] > row["inputToReadyMs"]:
                raise ValueError("Switch readiness preceded the destination's layout or the drawer closing")
        elif any(row[a] >= row[b] for a, b in zip(phases, phases[1:])):
            raise ValueError("Send must show the optimistic bubble, confirmation, stream and final answer in order")
    if scenario == "rapid-return" and (row.get("secondInputMs") is None or row["secondInputMs"] >= row["inputToReadyMs"]):
        raise ValueError("The second tap was not answered")
    if scenario.startswith("scroll-"):
        if row["travel"] < 150 or row["gestureUpdates"] < 1 or row.get("inputToScrollMs") is None:
            raise ValueError("The real touch gesture did not scroll the intended content")
    if scenario.startswith("scroll-reveal-"):
        presentations = row.get("presentations", [])
        cold = [event for event in presentations if event["phase"] == "cold"]
        retained = [event for event in presentations if event["phase"] == "retained"]
        if row["travel"] < 2000:
            raise ValueError("The reveal workload did not cross enough real transcript content")
        if scenario.endswith("cold") and len({event["turnId"] for event in cold}) < 3:
            raise ValueError("The cold workload did not build at least three new transcript turns")
        if scenario.endswith("retained") and (cold or len({event["turnId"] for event in retained}) < 3):
            raise ValueError("The retained workload must revisit at least three turns without cold construction")
    if scenario.startswith("composer-"):
        focus = row.get("inputToFocusMs")
        if focus is None or focus < 0:
            raise ValueError("The actual composer did not receive input focus")
        if row.get("softKeyboardExpected") and any(
                row.get(key) is None or row[key] < 0
                for key in ("inputToKeyboardRequestMs", "inputToKeyboardReportedMs")):
            raise ValueError("Android did not request and report an actual soft keyboard")
    frames = [frame for frame in row["frames"] if row["startMs"] <= frame["timeMs"] <= row["activeEndMs"]]
    minimum = 3 if scenario.startswith("scroll-") else 2
    if len(frames) < minimum:
        raise ValueError(f"The action produced fewer than {minimum} UI-frame samples")
    if scenario.startswith("scroll-") and any(
            frame.get("contentOffset") is None or not math.isfinite(frame["contentOffset"]) for frame in frames):
        raise ValueError("Missing measured content positions during scrolling")
    if state["loadedTurns"] > 24:
        raise ValueError("The fixture bypassed bounded initial transcript loading")
    return row, frames


def send_motion(row, frames):
    if not all(frame.get("tailError") is not None and math.isfinite(frame["tailError"]) for frame in frames):
        raise ValueError("Incomplete send layout evidence")
    if row["softKeyboardExpected"] and (max(frame["keyboardInset"] for frame in frames) < 1
                                        or frames[-1]["keyboardInset"] >= 1):
        raise ValueError("Send did not exercise a real keyboard dismissal")
    visible = [i for i, frame in enumerate(frames) if frame.get("bubbleBottom") is not None]
    if not visible or visible[-1] != len(frames) - 1 or abs(frames[-1]["tailError"]) > 1:
        raise ValueError("The sent bubble and reply did not settle at the tail")
    positions = [frames[i]["bubbleBottom"] for i in visible]
    if not all(map(math.isfinite, positions)) or frames[visible[0]]["timeMs"] >= row["startMs"] + row["inputToConfirmationMs"]:
        raise ValueError("No measured optimistic bubble before the PC confirmed it")
    history = [frame["historyShift"] for frame in frames if frame.get("historyShift") is not None]
    if len(history) < 2 or not all(map(math.isfinite, history)):
        raise ValueError("Missing the previous answer's position during send")
    history.insert(0, 0)
    peak = overshoot = 0
    for shift in history:
        peak = max(peak, shift)
        overshoot = max(overshoot, peak - shift)
    # This reply only grows. Its user's bubble moves up, never back down, relative to
    # the composer. Ignore sub-DIP layout rounding, not a page rolling out above it.
    return {
        "peakTailErrorDip": max(abs(frame["tailError"]) for frame in frames),
        "historyOvershootDip": overshoot,
        "largestHistoryStepDip": max(abs(b - a) for a, b in zip(history, history[1:])),
        "bubbleBacktrackDip": sum(b - a for a, b in zip(positions, positions[1:]) if b - a > 1),
        "missingBubbleFrames": len(frames) - visible[0] - len(visible),
        "bubbleReplacements": row["bubbleReplacements"],
    }


def trace_swaps(events, start, end):
    boundaries = [[event["ts"] for event in events if event.get("name") == name] for name in (start, end)]
    if any(len(values) != 1 for values in boundaries) or boundaries[1][0] <= boundaries[0][0]:
        raise ValueError("Missing or ambiguous compositor trace boundaries")
    low, high = boundaries[0][0], boundaries[1][0]
    stamps = sorted({
        event["ts"] / 1000 for event in events
        if event.get("name") == "Display::DrawAndSwap" and event.get("ph") in ("B", "X")
        and low <= event["ts"] <= high
    })
    if not stamps:
        raise ValueError("The headed compositor produced no swap evidence")
    return stamps


def surface_frames(text):
    lines = text.strip().splitlines()
    if not lines or not lines[0].strip().isdigit() or int(lines[0]) <= 0:
        raise ValueError("SurfaceFlinger did not report a display refresh period")
    period = int(lines[0]) / 1_000_000
    frames = []
    for line in lines[1:]:
        fields = line.split()
        if len(fields) != 3 or not all(field.isdigit() for field in fields):
            raise ValueError("Malformed SurfaceFlinger frame evidence")
        desired, presented, ready = map(int, fields)
        if presented not in (0, 9223372036854775807):
            frames.append(presented / 1_000_000)
    return period, frames

def surface_name(line):
    # Recent Android dumps describe a requested layer rather than printing just its name.
    match = re.fullmatch(r"RequestedLayerState\{(.+) parentId=\d+\}", line)
    return match.group(1) if match else line

def default_physical_display(text):
    displays = [line for line in text.splitlines() if line.startswith("Display id 0:")]
    match = re.search(r'\buniqueId "local:(\d+)"', displays[0]) if len(displays) == 1 else None
    if match is None or not re.search(r"\bstate ON\b", displays[0]):
        raise ValueError("An active, unambiguous physical default display is required for Android captures")
    return match.group(1)

def check_surface_poll(elapsed_seconds, refresh_ms):
    if elapsed_seconds * 1000 >= SURFACE_HISTORY_FRAMES * refresh_ms:
        raise ValueError("SurfaceFlinger sampling could have wrapped its frame history; evidence is incomplete")

def rendered_window(stamps, start, end):
    in_window = [stamp for stamp in stamps if start <= stamp <= end]
    # Layout/input is observed before its render submission. Keep the first completed frame
    # after the final content update, rather than cutting off the paint of that update.
    following = next((stamp for stamp in stamps if stamp > end), None)
    if following is not None:
        in_window.append(following)
    return in_window


def controls(rows, slowed):
    groups = {}
    for row in rows:
        groups.setdefault(row["scenario"], []).append(row["contentFrameGaps"]["gapP95Ms"])
    spreads = {
        key: (max(values) - min(values)) / max(statistics.median(values), 1)
        for key, values in groups.items()
    }
    ready_spreads = {}
    actionable_spreads = {}
    unstable_send_metrics = {}
    for scenario in groups:
        if not scenario.startswith("scroll-"):
            values = [row["measurement"]["inputToReadyMs"] for row in rows if row["scenario"] == scenario]
            ready_spreads[scenario] = (max(values) - min(values)) / max(statistics.median(values), 1)
        actionable = [row["measurement"].get("inputToActionableMs") for row in rows if row["scenario"] == scenario]
        if scenario.startswith(("switch-", "open-")) and all(value is not None for value in actionable):
            actionable_spreads[scenario] = (max(actionable) - min(actionable)) / max(statistics.median(actionable), 1)
        if scenario.startswith("send-"):
            motions = [row["sendMotion"] for row in rows if row["scenario"] == scenario]
            for key in motions[0]:
                values = [motion[key] for motion in motions]
                # Ignore layout rounding, but never round away a lost or replaced bubble.
                tolerance = max(1, .20 * statistics.median(values)) if key.endswith("Dip") else 0
                if max(values) - min(values) > tolerance:
                    unstable_send_metrics.setdefault(scenario, []).append(key)
    repeatable_by_scenario = {
        key: value <= .20 and ready_spreads.get(key, 0) <= .20 and actionable_spreads.get(key, 0) <= .20
             and key not in unstable_send_metrics
        for key, value in spreads.items()
    }
    measurement = slowed["measurement"] if slowed else {}
    at = measurement.get("injectedStallAtMs")
    frames = measurement.get("frames", [])
    detected = bool(at is not None and measurement.get("injectedStallMs") == 120
                    and any(first["timeMs"] <= at and second["timeMs"] >= at + 115
                            and second["timeMs"] - first["timeMs"] >= 115
                            for first, second in zip(frames, frames[1:])))
    return {
        "spreadByScenario": spreads,
        "readySpreadByScenario": ready_spreads,
        "actionableSpreadByScenario": actionable_spreads,
        "unstableSendMetricsByScenario": unstable_send_metrics,
        "repeatableByScenario": repeatable_by_scenario,
        "maximumAllowedSpread": .20,
        "repeatable": all(repeatable_by_scenario.values()),
        "known120MsStallDetected": detected,
    }


def summarize(state, refresh_ms, render_stamps, changed, host=None):
    row, frames = validate_measurement(state, state["measurement"]["scenario"])
    distinct_frames = []
    for frame in frames:
        if distinct_frames and frame["timeMs"] == distinct_frames[-1]["timeMs"]:
            distinct_frames[-1] = frame
        else:
            distinct_frames.append(frame)
    coalesced_ui_samples = len(frames) - len(distinct_frames)
    frames = distinct_frames
    opportunities = cadence([frame["timeMs"] for frame in frames], refresh_ms,
                            3 if row["scenario"].startswith("scroll-") else 2)
    content = opportunities
    if row["scenario"].startswith("scroll-"):
        moving = [frames[0]["timeMs"]]
        previous = frames[0]["contentOffset"]
        for frame in frames[1:]:
            if abs(frame["contentOffset"] - previous) > .2:
                moving.append(frame["timeMs"])
                previous = frame["contentOffset"]
        content = cadence(moving, refresh_ms)
    if not render_stamps:
        raise ValueError(f"No rendered output during {row['scenario']}")
    required = 3 if row["scenario"].startswith("scroll-") else 2
    render = cadence(render_stamps, refresh_ms, required) if len(render_stamps) >= required else None
    if row["scenario"].startswith("scroll-") and render is None:
        raise ValueError(f"Insufficient continuous scroll frames during {row['scenario']}")
    return {
        "scenario": row["scenario"],
        "fixture": state["fixture"],
        "configuration": state["configuration"],
        "measurement": row,
        "uiStalls": ui_stalls(row["startMs"], [frame["timeMs"] for frame in frames]),
        **(host or {}),
        "uiFrameOpportunities": opportunities,
        "contentFrameGaps": content,
        "renderOutputGaps": render,
        "renderedFrames": len(render_stamps),
        "sendMotion": send_motion(row, frames) if row["scenario"].startswith("send-") else None,
        "coalescedUiSamples": coalesced_ui_samples,
        "blankP95": percentile([frame["blankFraction"] for frame in frames], .95),
        "blankMax": max(frame["blankFraction"] for frame in frames),
        "unbuiltViewportMs": sum(
            max(first["blankFraction"], second["blankFraction"]) * (second["timeMs"] - first["timeMs"])
            for first, second in zip(frames, frames[1:])),
        "changedPixelShare": changed,
        "presentationCount": len(row.get("presentations", [])),
        "coldTurns": len({event["turnId"] for event in row.get("presentations", []) if event["phase"] == "cold"}),
        "retainedTurns": len({event["turnId"] for event in row.get("presentations", []) if event["phase"] == "retained"}),
        "presentationMaxMs": max((event["durationMs"] for event in row.get("presentations", [])), default=0),
    }


class WebRoot(ThreadingHTTPServer):
    # The runtime starts up to 16 downloads alongside its workers. Windows can
    # refuse a burst of loopback connections with Python 3.12's default backlog of five.
    request_queue_size = 32

    def __init__(self, root, isolated=False, *, standalone_worker=None):
        self.last_request = time.monotonic()
        server = self

        class Handler(SimpleHTTPRequestHandler):
            extensions_map = {**SimpleHTTPRequestHandler.extensions_map, ".wasm": "application/wasm",
                              ".js": "text/javascript", ".mjs": "text/javascript"}

            def __init__(self, *args, **kwargs):
                super().__init__(*args, directory=str(root), **kwargs)

            def end_headers(self):
                server.last_request = time.monotonic()
                self.send_header("Cross-Origin-Resource-Policy", "same-origin")
                if isolated:
                    # Match the document headers on a worker-capable Lumi host.
                    self.send_header("Cross-Origin-Opener-Policy", "same-origin")
                    self.send_header("Cross-Origin-Embedder-Policy", "require-corp")
                super().end_headers()

            def translate_path(self, path):
                if standalone_worker and path.startswith(standalone_worker):
                    path = "/" + path[len(standalone_worker):]
                elif path.startswith("/app/"):
                    path = path[4:]
                return super().translate_path(path)

            def do_GET(self):
                if isolated and self.path == "/lumi/hello":
                    body = b'{"hostName":"Sample PC","capabilities":["scoped-events-v1"],"isPaired":false}'
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(body)))
                    self.send_header("X-Lumi-Response", "remote")
                    self.end_headers()
                    self.wfile.write(body)
                    return
                super().do_GET()

            def log_message(self, *args):
                pass

        super().__init__(("127.0.0.1", 0), Handler)

    def __enter__(self):
        self._thread = threading.Thread(target=self.serve_forever, daemon=True)
        self._thread.start()
        return self

    def __exit__(self, *args):
        self.shutdown()
        self._thread.join()
        super().__exit__(*args)


async def read_trace(cdp):
    complete = asyncio.get_running_loop().create_future()
    cdp.once("Tracing.tracingComplete", lambda event: complete.set_result(event))
    await cdp.send("Tracing.end")
    event = await asyncio.wait_for(complete, 30)
    chunks = []
    while True:
        part = await cdp.send("IO.read", {"handle": event["stream"]})
        chunks.append(base64.b64decode(part["data"]) if part.get("base64Encoded") else part["data"].encode())
        if part.get("eof"):
            break
        if sum(map(len, chunks)) > 128 * 1024 * 1024:
            raise ValueError("The trace exceeded its bounded 128 MiB budget")
    await cdp.send("IO.close", {"handle": event["stream"]})
    return json.loads(b"".join(chunks))


async def page_identity(page, threaded):
    identity = await page.evaluate("""threaded => {
        const canvas=document.querySelector('#out canvas.avalonia-canvas');
        const box=canvas.getBoundingClientRect();
        // The render worker owns the app's canvas; ask the same GPU through another one.
        const source=threaded?document.createElement('canvas'):canvas;
        const gl=source.getContext('webgl2')||source.getContext('webgl');
        const debug=gl?.getExtension('WEBGL_debug_renderer_info');
        return {width:box.width,height:box.height,pixels:[canvas.width,canvas.height],dpr:devicePixelRatio,
            hidden:document.hidden,worker:window.lumiWorkerFrames?.state??'normal',
            browserViewport:[innerWidth,innerHeight],
            gpu:gl?gl.getParameter(debug?.UNMASKED_RENDERER_WEBGL??gl.RENDERER):'unreported',
            threads:!!getDotnetRuntime(0).runtimeBuildInfo.wasmEnableThreads,isolated:crossOriginIsolated,
            workerCanvas:__lumiSmoothness.workerCanvas??null,
            workerAssets:performance.getEntriesByType('resource').some(
                entry=>/\\/render-worker\\/[0-9a-f]{64}\\/_framework\\/dotnet\\.native.*\\.wasm/.test(entry.name))};
    }""", threaded)
    expected = (True, True, "webgl2", True, "normal") if threaded else (False, None, None, False, None)
    actual = tuple(identity[key] for key in ("threads", "isolated", "workerCanvas", "workerAssets", "worker"))
    if any(want is not None and want != got for want, got in zip(expected, actual)) or (
            not threaded and identity["workerCanvas"]):
        raise ValueError(f"The page did not run the {'threaded' if threaded else 'ordinary'} renderer: {identity}")
    return identity


async def browser_trial(args, root, output, trial, slowdown=False, scenarios=None):
    from playwright.async_api import async_playwright

    threaded = args.renderer == "threaded"
    with WebRoot(root, isolated=threaded) as server:
        async with async_playwright() as playwright:
            browser = await playwright.chromium.launch(
                executable_path=str(args.browser_exe), headless=False,
                args=["--window-position=20,20", f"--window-size={max(640,args.width + 100)},{args.height + 200}"]
                     + ([f"--force-device-scale-factor={args.dpr}"] if args.dpr else []),
                ignore_default_args=["--disable-background-timer-throttling",
                                     "--disable-renderer-backgrounding", "--disable-backgrounding-occluded-windows"])
            try:
                agent = {"user_agent": "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) "
                                       f"Chrome/{browser.version.split('.')[0]}.0.0.0 Mobile Safari/537.36"} \
                    if threaded else {}
                context = await browser.new_context(
                    no_viewport=True, has_touch=True, color_scheme="dark", **agent)
                page = await context.new_page()
                messages = []
                page.on("console", lambda message: messages.append(f"{message.type}: {message.text}"))
                page.on("pageerror", lambda error: messages.append(f"pageerror: {error}"))
                await page.bring_to_front()
                await page.set_content("<style>body{background:#111}div{width:40px;height:40px;background:white;"
                                       "animation:move 1s linear infinite alternate}@keyframes move{to{transform:translateX(100px)}}"
                                       "</style><div></div>")
                calibration = await page.evaluate("""async () => {
                    const stamps=[]; await new Promise(resolve => {
                        const tick=t=>{stamps.push(t); stamps.length<90?requestAnimationFrame(tick):resolve()};
                        requestAnimationFrame(tick);
                    }); return {stamps, hidden:document.hidden};
                }""")
                refresh_ms = statistics.median([
                    b - a for a, b in zip(calibration["stamps"], calibration["stamps"][1:])])
                if calibration["hidden"] or refresh_ms > 35:
                    raise ValueError("The browser is hidden/throttled; this is not a valid headed smoothness run")
                if args.refresh_hz and abs(refresh_ms - 1000 / args.refresh_hz) > 1000 / args.refresh_hz * .15:
                    raise ValueError("Observed display cadence does not match --refresh-hz")
                await context.add_init_script(PROBE)
                # Use a real native browser surface, not CDP's emulated DPR (which can disagree with
                # Avalonia's backing-store scale). The embedded phone gets an exact CSS/DIP viewport.
                await context.add_init_script(f"""
                    addEventListener('DOMContentLoaded',()=>{{
                        const out=document.getElementById('out');
                        if(out) Object.assign(out.style,{{width:'{args.width}px',height:'{args.height}px',
                            position:'absolute',left:'0',top:'0',right:'auto',bottom:'auto'}});
                    }});
                """)
                navigation_started = time.monotonic()
                # Any workerframes value, even 0, turns the render worker off.
                frames = "" if threaded else f"&workerframes={args.workerframes}"
                await page.goto(f"http://127.0.0.1:{server.server_port}/app/?smoothness=1{frames}{fixture_query(args)}")
                await page.wait_for_function("window.lumiSmoothness", timeout=120000)
                await page.wait_for_function("""() => {
                    const canvas=document.querySelector('#out canvas.avalonia-canvas');
                    if(!canvas) return false;
                    const box=canvas.getBoundingClientRect();
                    return box.width>0 && box.height>0 &&
                        Math.abs(canvas.width-box.width*devicePixelRatio)<=1 &&
                        Math.abs(canvas.height-box.height*devicePixelRatio)<=1;
                }""", timeout=10000)
                control_and_canvas_ready_ms = (time.monotonic() - navigation_started) * 1000
                # The app saves itself for offline use after it starts. That is not part of any action.
                quiet = time.monotonic() + 120
                while time.monotonic() - server.last_request < 1.5:
                    if time.monotonic() > quiet:
                        raise ValueError("The page never finished loading in the background")
                    await asyncio.sleep(.1)
                cdp = await context.new_cdp_session(page)
                processes = await browser.new_browser_cdp_session()
                if args.cpu_rate != 1:
                    await cdp.send("Emulation.setCPUThrottlingRate", {"rate": args.cpu_rate})
                identity = await page_identity(page, threaded)
                identity["cpuRate"] = args.cpu_rate
                (output / f"metadata-{trial}.json").write_text(json.dumps(identity), encoding="utf-8")
                if identity["hidden"] or identity["browserViewport"][0] < args.width \
                    or identity["browserViewport"][1] < args.height \
                    or abs(identity["width"]-args.width)>1 or abs(identity["height"]-args.height)>1 \
                    or any(abs(pixels - css * identity["dpr"]) > 1 for pixels, css in
                                           zip(identity["pixels"], (identity["width"], identity["height"]))):
                    raise ValueError(f"Invalid canvas geometry or visibility: {identity}")
                rows = []
                selected = ["scroll-rich"] if slowdown else scenarios or args.scenarios
                for scenario in selected:
                    for warm in range(args.warmup if not slowdown and scenario != "composer-empty" else 0):
                        await browser_action(page, cdp, scenario, output, f"warm-{trial}-{scenario}-{warm}", False, args.hold_ms)
                    await cdp.send("Tracing.start", {
                        "categories": "blink.user_timing,viz,benchmark,disabled-by-default-devtools.screenshot",
                        "transferMode": "ReturnAsStream",
                    })
                    spent = await cpu_seconds(processes)
                    row = await browser_action(page, cdp, scenario, output, f"{trial}-{scenario}", slowdown, args.hold_ms)
                    spent = {kind: (after - spent.get(kind, 0)) * 1000
                             for kind, after in (await cpu_seconds(processes)).items()}
                    trace = await read_trace(cdp)
                    (output / f"trace-{trial}-{scenario}.json").write_text(json.dumps(trace), encoding="utf-8")
                    events = trace["traceEvents"]
                    start_mark = row.pop("startMark")
                    swaps = trace_swaps(events, start_mark, row.pop("endMark"))
                    row["compositorSwapGaps"] = cadence(swaps, refresh_ms, 2) if len(swaps) >= 2 else None
                    state = row.pop("state")
                    data = row.pop("data")
                    measure = state["measurement"]
                    app_offset = state["nativeClockMs"] - state["clockMs"]
                    trace_offset = next(event["ts"] for event in events if event.get("name") == start_mark) / 1000 \
                        - data["started"]
                    # The render worker's drawing is out of the page's sight, so its evidence is the compositor's swaps.
                    stamps = [swap - trace_offset for swap in swaps] if threaded else data["batches"]
                    rendered = rendered_window(stamps, measure["startMs"] + app_offset, measure["activeEndMs"] + app_offset)
                    acted = (data["keys"] or [touch["time"] for touch in data["touches"]])[0]
                    host = {
                        "cpuMs": spent,
                        "pageLongTasks": [task["duration"] for task in data["tasks"]],
                        "visible": None if scenario.startswith("scroll-") else visual_progress(
                            filmstrip(events, identity["browserViewport"], (args.width, args.height)),
                            acted + trace_offset, measure["activeEndMs"] + app_offset + trace_offset),
                    }
                    if scenario == "type-plain":
                        host["typingDelaysMs"] = typing_delays(data["keys"], measure["typing"], app_offset)
                        # Under 16 ms the browser doesn't report a key's time to its next paint.
                        host["slowKeyPaintsMs"] = [paint["duration"] for paint in data["paints"] if paint["name"] == "keydown"]
                    row.update(summarize(state, refresh_ms, rendered, row["changedPixelShare"], host))
                    row["trial"] = trial
                    (output / f"result-{trial}-{row['scenario']}.json").write_text(json.dumps(row), encoding="utf-8")
                    rows.append(row)
                errors = await page.evaluate("__lumiSmoothness.errors")
                if errors:
                    raise ValueError(f"Browser runtime errors: {errors}")
                return {"browserVersion": browser.version, "browserSha256": digest(args.browser_exe),
                        "viewport": identity, "refreshMs": refresh_ms,
                        "controlAndCanvasReadyMs": control_and_canvas_ready_ms,
                        "calibration": calibration, "rows": rows}
            finally:
                if "page" in locals():
                    (output / f"console-{trial}.json").write_text(json.dumps(messages, indent=2), encoding="utf-8")
                    if "rows" not in locals() or not rows:
                        try:
                            (output / f"failure-{trial}.png").write_bytes(await page.screenshot())
                        except Exception as error:
                            messages.append(f"Failure screenshot unavailable: {error}")
                await browser.close()


async def cpu_seconds(processes):
    totals = {}
    for process in (await processes.send("SystemInfo.getProcessInfo"))["processInfo"]:
        totals[process["type"]] = totals.get(process["type"], 0) + process["cpuTime"]
    return totals


async def browser_input(cdp, scenario, state, hold_ms=0):
    target = state["target"]

    def touch(kind, point=None):
        return asyncio.create_task(cdp.send("Input.dispatchTouchEvent", {
            "type": kind, "touchPoints": [{"x": point["x"], "y": point["y"]}] if point else []}))

    if scenario.startswith("scroll-"):
        for _ in range(stroke_count(scenario)):
            await cdp.send("Input.synthesizeScrollGesture", {
                "x": target["x"], "y": target["y"],
                "yDistance": -260 if scenario in ("scroll-chats", "scroll-models") else 260,
                "speed": 650, "gestureSourceType": "touch", "preventFling": False,
            })
    elif state.get("textToType"):
        sent = []
        for char in state["textToType"]:
            sent += [asyncio.create_task(cdp.send("Input.dispatchKeyEvent", {"type": kind, "key": char, **text}))
                     for kind, text in (("keyDown", {"text": char}), ("keyUp", {}))]
            await asyncio.sleep(KEY_INTERVAL_MS / 1000)
        await asyncio.gather(*sent)
    elif state.get("secondTarget"):
        # Sent on time, not once the page has answered the first: that wait is what this measures.
        sent = [touch("touchStart", target), touch("touchEnd")]
        await asyncio.sleep(SECOND_TAP_MS / 1000)
        await asyncio.gather(*sent, touch("touchStart", state["secondTarget"]), touch("touchEnd"))
    else:
        down = touch("touchStart", target)
        await (asyncio.sleep(hold_ms / 1000) if hold_ms else down)
        await asyncio.gather(down, touch("touchEnd"))


async def browser_action(page, cdp, scenario, output, label, slowdown, hold_ms=0):
    state = await page.evaluate("request=>lumiSmoothness.command(request)",
                                {"operation": "prepare", "scenario": scenario})
    if state.get("error"):
        raise ValueError(state["error"])
    prepared = state
    before = await page.locator("#out").screenshot(scale="css")
    # Taking it resizes what the compositor captures for a frame or two, which would look like an answer to the tap.
    await asyncio.sleep(.25)
    armed = await page.evaluate("request=>lumiSmoothness.command(request)",
                               {"operation": "arm", "scenario": scenario, "stallMs": 120 if slowdown else 0})
    if armed.get("error"):
        raise ValueError(armed["error"])
    start, end = f"lumi-{label}-start", f"lumi-{label}-end"
    started = await page.evaluate("""name=>{
        for (const rows of ['batches','touches','keys','tasks','paints']) __lumiSmoothness[rows]=[];
        __lumiSmoothness.active=true;
        return performance.mark(name).startTime;
    }""", start)
    await browser_input(cdp, scenario, prepared, hold_ms)
    finished = await page.evaluate("request=>lumiSmoothness.command(request)", {"operation": "finish-input"})
    if finished.get("error"):
        raise ValueError(finished["error"])
    deadline = time.monotonic() + armed["actionTimeoutMs"] / 1000 + 5
    while True:
        await asyncio.sleep(.15)
        state = await page.evaluate("""async () => {
            const state=await lumiSmoothness.command({operation:'read'});
            state.browserClockMs=performance.now(); return state;
        }""")
        if state.get("error") or state.get("measurement", {}).get("complete"):
            break
        if time.monotonic() > deadline:
            (output / f"{label}-state.json").write_text(json.dumps(state), encoding="utf-8")
            diagnostics = await page.evaluate("""() => ({
                visibility:document.visibilityState, focused:document.hasFocus(),
                activeElement:document.activeElement?.tagName,
                touches:__lumiSmoothness.touches, errors:__lumiSmoothness.errors,
                batches:__lumiSmoothness.batches.length
            })""")
            (output / f"{label}-browser.json").write_text(json.dumps(diagnostics), encoding="utf-8")
            raise ValueError(f"Timed out waiting for {scenario}")
    (output / f"{label}-state.json").write_text(json.dumps(state), encoding="utf-8")
    validate_measurement(state, scenario)
    data = await page.evaluate("""name=>{
        performance.mark(name); __lumiSmoothness.active=false;
        const {batches,touches,keys,tasks,paints}=__lumiSmoothness;
        return {batches,touches,keys,tasks,paints};
    }""", end)
    data["started"] = started
    if prepared.get("textToType"):
        if len(data["keys"]) != len(prepared["textToType"]):
            raise ValueError("The browser did not receive every trusted keystroke")
    elif not data["touches"] or any(not touch["trusted"] or touch["type"] != "touch" for touch in data["touches"]):
        raise ValueError("The browser did not receive trusted touch input")
    after = await page.locator("#out").screenshot(scale="css")
    (output / f"{label}-before.png").write_bytes(before)
    (output / f"{label}-after.png").write_bytes(after)
    # A tap that comes straight back ends where it began, and a word in the composer is small: both have their own proof.
    changed = None if scenario in PWA_ONLY else verify_motion(
        before, after, scenario.startswith("scroll-"), scenario.startswith("composer-"))
    return {"state": state, "data": data, "startMark": start, "endMark": end, "changedPixelShare": changed}


class Android:
    def __init__(self, args):
        self.args = args
        self.port = args.port

    def adb(self, *arguments, binary=False, timeout=30):
        return subprocess.check_output([str(self.args.adb), "-s", self.args.serial, *arguments],
                                       text=not binary, timeout=timeout)

    def command(self, request):
        with socket.create_connection(("127.0.0.1", self.port), timeout=30) as client:
            client.sendall((json.dumps(request) + "\n").encode())
            data = bytearray()
            while not data.endswith(b"\n"):
                part = client.recv(65536)
                if not part:
                    raise ConnectionError("Benchmark control channel closed without a response")
                data.extend(part)
                if len(data) > 2 * 1024 * 1024:
                    raise ValueError("Benchmark control response exceeded 2 MiB")
            return json.loads(data)

    def screenshot(self):
        display = default_physical_display(self.adb("shell", "cmd", "display", "get-displays"))
        image = self.adb("exec-out", "screencap", "-p", "-d", display, binary=True)
        if not image.startswith(b"\x89PNG\r\n\x1a\n"):
            raise ValueError("Android did not return a PNG for the active physical display")
        return image


def android_trial(args, output, trial, slowdown=False):
    device = Android(args)
    device.adb("shell", "am", "force-stop", "com.lumi.mobile.smoothness")
    device.adb("shell", "monkey", "-p", "com.lumi.mobile.smoothness", "-c",
               "android.intent.category.LAUNCHER", "1")
    deadline = time.monotonic() + 30
    while True:
        try:
            state = device.command({"operation": "read"})
            if state.get("error"):
                raise ValueError(state["error"])
            break
        except (ConnectionError, OSError):
            if time.monotonic() > deadline:
                raise
            time.sleep(.2)
    deadline = time.monotonic() + 15
    while True:
        surfaces = [surface_name(name) for name in device.adb("shell", "dumpsys", "SurfaceFlinger", "--list").splitlines()
                    if "com.lumi.mobile.smoothness" in name and "SurfaceView" in name and "BLAST" in name]
        if surfaces or time.monotonic() >= deadline:
            break
        # The control endpoint can exist before Android has presented its native surface.
        time.sleep(.2)
    if len(surfaces) != 1:
        raise ValueError(f"An unambiguous Avalonia surface is required: {surfaces}")
    surface = surfaces[0]
    period, _ = surface_frames(device.adb("shell", "dumpsys", "SurfaceFlinger", "--latency", shlex.quote(surface)))
    if args.refresh_hz and abs(period - 1000 / args.refresh_hz) > period * .15:
        raise ValueError("Android display cadence does not match --refresh-hz")
    rows = []
    for scenario in (["scroll-rich"] if slowdown else args.scenarios):
        for warm in range(args.warmup if not slowdown and scenario != "composer-empty" else 0):
            android_action(device, scenario, surface, output, f"warm-{trial}-{scenario}-{warm}", False, period)
        row = android_action(device, scenario, surface, output, f"{trial}-{scenario}", slowdown, period)
        row["trial"] = trial
        rows.append(row)
        (output / f"result-{trial}-{scenario}.json").write_text(json.dumps(row), encoding="utf-8")
    return {"surface": surface, "refreshMs": period,
            "device": device.adb("shell", "getprop", "ro.product.model").strip(),
            "build": device.adb("shell", "getprop", "ro.build.fingerprint").strip(),
            "viewport": rows[0]["viewport"],
            "rows": rows}


def android_action(device, scenario, surface, output, label, slowdown, period):
    state = device.command({"operation": "prepare", "scenario": scenario})
    if state.get("error"):
        raise ValueError(state["error"])
    viewport = {"width": state["viewWidth"], "height": state["viewHeight"], "scale": state["scale"]}
    target = state["target"]
    x, y = round(target["x"] * target["scale"]), round(target["y"] * target["scale"])
    before = device.screenshot()
    armed = device.command({"operation": "arm", "scenario": scenario, "stallMs": 120 if slowdown else 0})
    if armed.get("error"):
        raise ValueError(armed["error"])
    stamps, raw, failures = set(), [], []
    stop = threading.Event()

    def collect():
        last_poll = time.monotonic()
        while not stop.is_set():
            try:
                text = device.adb("shell", "dumpsys", "SurfaceFlinger", "--latency", shlex.quote(surface))
                observed_period, frames = surface_frames(text)
                if abs(observed_period - period) > period * .10:
                    raise ValueError("Android changed refresh mode during the action")
                now = time.monotonic()
                check_surface_poll(now - last_poll, period)
                last_poll = now
                stamps.update(frames)
                raw.append(text)
            except Exception as error:
                failures.append(str(error))
                return
            stop.wait(.25)

    collector = threading.Thread(target=collect, daemon=True)
    collector.start()
    try:
        if scenario.startswith("scroll-"):
            distance = round(260 * target["scale"])
            direction = -1 if scenario in ("scroll-chats", "scroll-models") else 1
            for _ in range(stroke_count(scenario)):
                device.adb("shell", "input", "touchscreen", "swipe", str(x), str(y),
                           str(x), str(y + direction * distance), "400")
        else:
            device.adb("shell", "input", "touchscreen", "tap", str(x), str(y))
        finished = device.command({"operation": "finish-input"})
        if finished.get("error"):
            raise ValueError(finished["error"])
        deadline = time.monotonic() + 20
        while True:
            time.sleep(.15)
            state = device.command({"operation": "read"})
            if state.get("error") or state.get("measurement", {}).get("complete"):
                break
            if time.monotonic() > deadline:
                raise ValueError(f"Timed out waiting for {scenario}")
    finally:
        stop.set()
        collector.join(timeout=35)
        (output / f"{label}-state.json").write_text(json.dumps(state), encoding="utf-8")
        (output / f"{label}-surface.json").write_text(json.dumps(raw), encoding="utf-8")
    if failures or collector.is_alive():
        raise ValueError(f"Incomplete Android surface collector: {failures}")
    validate_measurement(state, scenario)
    after = device.screenshot()
    (output / f"{label}-before.png").write_bytes(before)
    (output / f"{label}-after.png").write_bytes(after)
    (output / f"{label}-surface.json").write_text(json.dumps(raw), encoding="utf-8")
    mapping = state["nativeClockMs"] - state["clockMs"]
    measurement = state["measurement"]
    frames = rendered_window(sorted(stamps), measurement["startMs"] + mapping, measurement["activeEndMs"] + mapping)
    result = summarize(state, period, frames, verify_motion(before, after, scenario.startswith("scroll-"),
                                                         scenario.startswith("composer-")))
    result["viewport"] = viewport
    return result


def validate_trials(trials):
    if not trials or not trials[0].get("rows"):
        raise ValueError("Missing trial evidence")
    first = trials[0]
    row = first["rows"][0]
    fixture, configuration = row.get("fixture"), row.get("configuration")
    if not fixture or configuration not in ("Debug", "Release"):
        raise ValueError("Missing measured fixture/build configuration")
    for trial in trials:
        for key in ("viewport", "browserVersion", "browserSha256", "device", "build"):
            if first.get(key) != trial.get(key):
                raise ValueError(f"Trial environment differs: {key}")
        if abs(first["refreshMs"] - trial["refreshMs"]) > first["refreshMs"] * .10:
            raise ValueError("Trial refresh modes differ")
        if not trial.get("rows") or any(
                row.get("fixture") != fixture or row.get("configuration") != configuration
                for row in trial["rows"]):
            raise ValueError("Measured fixture/build configuration differs")
    return fixture, configuration


def compare_reports(first, second):
    keys = ("platform", "renderer", "firstUse", "fixture", "configuration", "driverSha256", "scenarios",
            "transcriptStrokes", "revealStrokes", "warmup", "holdMs", "subscriptionMs", "transcriptMs")
    if any(first.get(key) != second.get(key) for key in keys):
        raise ValueError("The reports describe different workloads or collectors")
    if not first.get("complete") or not second.get("complete"):
        raise ValueError("Incomplete evidence cannot pass a comparison")
    if not first["controls"]["repeatable"] or not second["controls"]["repeatable"]:
        raise ValueError("An unstable baseline/candidate cannot certify an improvement")
    fixture, configuration = validate_trials(first["trials"] + second["trials"])
    if fixture != first["fixture"] or configuration != first["configuration"]:
        raise ValueError("Report metadata does not match the measured fixture/build")
    return scenario_changes(first, second)


SHOWN = {
    "firstChange": lambda row: (row.get("visible") or {}).get("firstChangeMs"),
    "mostlyShown": lambda row: (row.get("visible") or {}).get("mostlyShownMs"),
    "worstStall": lambda row: (row.get("uiStalls") or {}).get("worstMs"),
    "blocked": lambda row: (row.get("uiStalls") or {}).get("blockedMs"),
    "secondInputDelay": lambda row: row["measurement"].get("secondInputDelayMs"),
    "typingDelay95": lambda row: percentile(row["typingDelaysMs"], .95) if row.get("typingDelaysMs") else None,
}


def median_of(rows, read):
    values = [read(row) for row in rows]
    return statistics.median(values) if values and all(value is not None for value in values) else None


def scenario_changes(first, second):
    def actionable(rows):
        values = [row["measurement"].get("inputToActionableMs") for row in rows]
        return statistics.median(values) if all(value is not None for value in values) else None

    changes = []
    for scenario in first["scenarios"]:
        a = [row for trial in first["trials"] for row in trial["rows"] if row["scenario"] == scenario]
        b = [row for trial in second["trials"] for row in trial["rows"] if row["scenario"] == scenario]
        if not a or not b:
            raise ValueError(f"Missing scenario: {scenario}")
        change = {
            "scenario": scenario,
            "readyBeforeMs": statistics.median(row["measurement"]["inputToReadyMs"] for row in a),
            "readyAfterMs": statistics.median(row["measurement"]["inputToReadyMs"] for row in b),
            "actionableBeforeMs": actionable(a),
            "actionableAfterMs": actionable(b),
            "contentGap95BeforeMs": statistics.median(row["contentFrameGaps"]["gapP95Ms"] for row in a),
            "contentGap95AfterMs": statistics.median(row["contentFrameGaps"]["gapP95Ms"] for row in b),
            "renderGap95BeforeMs": statistics.median(row["renderOutputGaps"]["gapP95Ms"] for row in a
                if row["renderOutputGaps"] is not None) if all(row["renderOutputGaps"] is not None for row in a) else None,
            "renderGap95AfterMs": statistics.median(row["renderOutputGaps"]["gapP95Ms"] for row in b
                if row["renderOutputGaps"] is not None) if all(row["renderOutputGaps"] is not None for row in b) else None,
            "repeatable": all((report.get("controls") or {}).get("repeatableByScenario", {}).get(scenario) is True
                              for report in (first, second)),
            # Every run after was quicker than every run before: true however noisy the runs were.
            "readySeparated": max(row["measurement"]["inputToReadyMs"] for row in b)
                < min(row["measurement"]["inputToReadyMs"] for row in a),
        }
        for key, read in SHOWN.items():
            change[key + "BeforeMs"], change[key + "AfterMs"] = median_of(a, read), median_of(b, read)
        for name, samples in (("Before", a), ("After", b)):
            if scenario.startswith("send-"):
                for key in samples[0]["sendMotion"]:
                    values = [row["sendMotion"][key] for row in samples]
                    change[key + name] = statistics.median(values)
                    change[key + "Worst" + name] = max(values)
            if scenario.startswith("scroll-"):
                change["contentHz" + name] = statistics.median(row["contentFrameGaps"]["rateHz"] for row in samples)
        changes.append(change)
    return changes

def write_report(output, report):
    (output / "report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    rows = [row for trial in report["trials"] for row in trial["rows"]]
    table = []
    sends = []
    switches = []
    shown = []
    for scenario in report["scenarios"]:
        group = [row for row in rows if row["scenario"] == scenario]
        if not group:
            continue
        ready = percentile([row["measurement"]["inputToReadyMs"] for row in group], .95)
        gap = statistics.median(row["contentFrameGaps"]["gapP95Ms"] for row in group)
        worst = statistics.median(row["contentFrameGaps"]["gapMaxMs"] for row in group)
        outputs = [row["renderOutputGaps"]["gapP95Ms"] for row in group if row["renderOutputGaps"]]
        rendered = f"{statistics.median(outputs):.1f}" if outputs else "single redraw"
        stable = report.get("controls", {}).get("repeatableByScenario", {}).get(scenario)
        stability = "yes" if stable else "no" if stable is False else "not established"
        content_rate = (f"{statistics.median(row['contentFrameGaps']['rateHz'] for row in group):.1f}"
                        if scenario.startswith("scroll-") else "—")
        if scenario.startswith("send-"):
            worst_case = [max(row["sendMotion"][key] for row in group)
                          for key in ("largestHistoryStepDip", "historyOvershootDip", "peakTailErrorDip",
                                      "bubbleBacktrackDip", "missingBubbleFrames", "bubbleReplacements")]
            sends.append(f"<tr><td>{html.escape(scenario)}</td>" +
                         "".join(f"<td>{value:.1f}</td>" for value in worst_case) + "</tr>")
        if any(row.get("uiStalls") for row in group):
            cells = [median_of(group, read) for read in SHOWN.values()]
            shown.append(f"<tr><td>{html.escape(scenario)}</td>" +
                         "".join(f"<td>{'—' if value is None else format(value, '.1f')}</td>" for value in cells) + "</tr>")
        if scenario.startswith(("switch-", "open-")):
            phases = [statistics.median(row["measurement"][key] for row in group)
                      for key in ("inputToTranscriptMs", "inputToTailMs", "inputToUncoveredMs", "inputToReadyMs",
                                  "inputToActionableMs")]
            switches.append(f"<tr><td>{html.escape(scenario)}</td>" +
                            "".join(f"<td>{value:.1f}</td>" for value in phases) + "</tr>")
        table.append((max(ready, worst), f"<tr><td>{html.escape(scenario)}</td><td>{ready:.1f}</td>"
                      f"<td>{content_rate}</td><td>{gap:.1f}</td><td>{worst:.1f}</td><td>{rendered}</td>"
                      f"<td>{max(row['blankP95'] for row in group):.1%}</td><td>{stability}</td></tr>"))
    keyboard_rows = []
    for scenario in report["scenarios"]:
        if not scenario.startswith("composer-"):
            continue
        group = [row for row in rows if row["scenario"] == scenario]
        if not group:
            continue
        def timing(key):
            values = [row["measurement"].get(key) for row in group]
            return f"{percentile(values, .95):.1f}" if all(value is not None for value in values) else "not available"
        keyboard_rows.append(f"<tr><td>{html.escape(scenario)}</td><td>{timing('inputToFocusMs')}</td>"
                             f"<td>{timing('inputToKeyboardRequestMs')}</td>"
                             f"<td>{timing('inputToKeyboardReportedMs')}</td></tr>")
    network = (f"<p>Simulated PC: subscriptions answered {report.get('subscriptionMs') or 0} ms late, "
               f"transcript reads {report.get('transcriptMs') or 0} ms late.</p>")
    errors = "".join(f"<li>{html.escape(error)}</li>" for error in report["errors"])
    startup = [trial["controlAndCanvasReadyMs"] for trial in report["trials"]
               if "controlAndCanvasReadyMs" in trial]
    startup_html = (
        f"<p>Cold app navigation to control/canvas-ready, median: {statistics.median(startup):.1f} ms. "
        "Fresh browser profiles on uncompressed localhost assets; not first visible paint, browser startup, "
        "or a mobile-network loading measurement.</p>"
        if startup else "")
    content = f"""<!doctype html><html lang="en"><meta charset="utf-8">
<title>Lumi mobile smoothness</title><style>
body{{font:15px system-ui;margin:40px auto;max-width:1100px;padding:0 20px;background:#15151a;color:#ededf1}}
table{{border-collapse:collapse;width:100%}}th,td{{padding:12px;text-align:left;border-bottom:1px solid #3a3a43}}
th{{color:#b7b8cf}}code{{word-break:break-all}}a{{color:#a4b9ff}}p{{line-height:1.6}}
</style><h1>Lumi mobile smoothness — {html.escape(report['platform'])}{html.escape(' · ' + report['renderer'] if report.get('renderer') else '')}{' · first use' if report.get('firstUse') else ''}</h1>
<p><strong>Complete:</strong> {report['complete']} · <strong>Repeatable:</strong> {report.get('repeatable','not established')}
 · <strong>Known stall detected:</strong> {report.get('controls',{}).get('known120MsStallDetected','not established')}</p>
<p>Trusted touch, real shared mobile views, independent frame channels. Times are milliseconds;
these are not physical touch-to-photon measurements. Rows are ranked by readiness/worst content gap.</p>
{startup_html}
{network}
<table><tr><th>Action</th><th>Ready p95</th><th>Moving<br>updates/s</th><th>Content gap p95<br>(median run)</th>
<th>Worst content gap<br>(median run)</th><th>Rendered gap p95</th><th>Unbuilt viewport p95</th><th>Repeatable</th></tr>
{''.join(row for _,row in sorted(table,reverse=True))}</table><ul>{errors}</ul>
<h2>What was on screen, and how long the app was busy</h2>
<p>Median ms from the touch or key. First change and nine tenths shown come from the compositor's own frames.
A stall is a wait for the next UI frame, including the first; blocked time is what exceeds 50 ms of each.
The last two are how late the app heard a second tap, and the p95 wait for a typed letter.</p>
<table><tr><th>Action</th><th>First change</th><th>Mostly shown</th><th>Worst stall</th><th>Blocked</th>
<th>Second tap heard</th><th>Typing p95</th></tr>{''.join(shown)}</table>
<h2>Switch timeline</h2>
<p>Median ms from touch. Loading the destination, laying out the newest turn and closing the drawer can overlap.
Visible is when the chat is ready to read. Actionable also requires PC confirmation for sending, editing and answering.</p>
<table><tr><th>Action</th><th>Data</th><th>Tail laid out</th><th>Drawer closed</th><th>Visible</th>
<th>Actionable</th></tr>{''.join(switches)}</table>
<h2>Send stability</h2>
<p>Ready measures the optimistic bubble with Thinking. Worst trial through PC confirmation, streaming and final layout.
Previous-answer motion excludes the keyboard; tail and bubble positions are relative to the unobscured reading edge.
These are layout observations, not render-thread entrance effects.</p>
<table><tr><th>Action</th><th>Largest history step (DIP)</th><th>Overshoot (DIP)</th>
<th>Peak tail error (DIP)</th><th>Bubble backtrack (DIP)</th>
<th>Missing frames</th><th>Bubble replacements</th></tr>{''.join(sends)}</table>
<h2>Composer and keyboard</h2>
<p>Focus, Lumi's native IME request, and the OS-reported keyboard opening are separate timings.
The keyboard report is an inset notification, not the first visible keyboard pixel.
Composer readiness waits for the reported inset's animation and valid composer layout above it.
Desktop-hosted PWA runs have no OS soft keyboard: only actual editor focus is measured.</p>
<table><tr><th>Action</th><th>Focus p95</th><th>IME request p95</th><th>IME reported p95</th></tr>
{''.join(keyboard_rows)}</table>
<p>Build fingerprint: <code>{html.escape(report.get('binarySha256','not established'))}</code></p>
<p><a href="report.json">Raw report and per-run samples</a>. Preserve noisy/failed controls;
compare identical environments and frozen builds, not the fastest isolated trial.</p></html>"""
    (output / "report.html").write_text(content, encoding="utf-8")


def new_report(args):
    return {
        "platform": args.platform, "fixture": None, "configuration": None, "scenarios": args.scenarios,
        "renderer": args.renderer if args.platform == "pwa" else None, "firstUse": args.first_use,
        "warmup": args.warmup, "holdMs": args.hold_ms if args.platform == "pwa" else None,
        "subscriptionMs": args.subscription_ms, "transcriptMs": args.transcript_ms,
        "transcriptStrokes": TRANSCRIPT_STROKES,
        "revealStrokes": REVEAL_STROKES,
        "firstComposerTapUnwarmed": "composer-empty",
        "driverSha256": digest(__file__), "complete": False, "trials": [], "errors": [],
        "physicalDisplayPresentationVerified": False,
        "measurementBoundary": "Trusted touch to semantic/layout-ready content; frame channels recorded separately.",
    }


async def measure(args, report, output, root, trial):
    """One repetition: every action in one browser, or each in its own so that all of them are the app's first."""
    for scenarios in [[scenario] for scenario in args.scenarios] if args.first_use else [args.scenarios]:
        name = f"{trial}-{scenarios[0]}" if args.first_use else str(trial)
        result = await browser_trial(args, root, output, name, scenarios=scenarios) if args.platform == "pwa" else \
            await asyncio.to_thread(android_trial, args, output, name)
        report["trials"].append(result)
        report["fixture"], report["configuration"] = validate_trials(report["trials"])
        current_hash = web_build_fingerprint(root) if args.platform == "pwa" else digest(args.apk)
        if current_hash != report["binarySha256"]:
            raise ValueError("The build changed while it was being benchmarked; discard this run")
        write_report(output, report)


async def finish(args, report, output, root):
    slowed = await browser_trial(args, root, output, "known-stall", True) if args.platform == "pwa" else \
        await asyncio.to_thread(android_trial, args, output, "known-stall", True)
    report["slowdownControl"] = slowed
    validate_trials(report["trials"] + [slowed])
    rows = [row for trial in report["trials"] for row in trial["rows"]]
    report["controls"] = controls(rows, slowed["rows"][0])
    report["complete"] = len(rows) == len(args.scenarios) * args.repeats and report["controls"]["known120MsStallDetected"]
    if not report["complete"]:
        report["errors"].append("The collector did not detect its known 120 ms UI/content stall")
    report["repeatable"] = report["controls"]["repeatable"]


async def run_pair(args):
    """Reference and candidate, taking turns so that whatever else the machine does falls on both."""
    args.output.mkdir(parents=True, exist_ok=False)
    builds = []
    for name, root in (("reference", args.web_root), ("candidate", args.candidate_root)):
        (args.output / name).mkdir()
        builds.append((name, root, args.output / name, new_report(args)))
    failed = False
    try:
        for _, root, _, report in builds:
            report["binarySha256"] = web_build_fingerprint(root)
        for trial in range(args.repeats):
            for _, root, output, report in builds if trial % 2 == 0 else reversed(builds):
                await measure(args, report, output, root, trial)
        for _, root, output, report in builds:
            await finish(args, report, output, root)
        changes = scenario_changes(builds[0][3], builds[1][3])
        (args.output / "comparison.json").write_text(json.dumps(changes, indent=2), encoding="utf-8")
        for change in changes:
            def pair(key):
                before, after = change[key + "BeforeMs"], change[key + "AfterMs"]
                return "" if before is None or after is None else f"  {key} {before:.0f} -> {after:.0f}"
            print(f"{change['scenario']:20} ready {change['readyBeforeMs']:.0f} -> {change['readyAfterMs']:.0f} ms"
                  f"{pair('firstChange')}{pair('mostlyShown')}{pair('worstStall')}{pair('secondInputDelay')}{pair('typingDelay95')}"
                  f"  {'repeatable' if change['repeatable'] else 'NOT REPEATABLE'}"
                  f"{', every run quicker' if change['readySeparated'] else ''}")
    except Exception as error:
        failed = True
        print(f"{type(error).__name__}: {error}")
        for _, _, _, report in builds:
            report["errors"].append(str(error))
    finally:
        for _, _, output, report in builds:
            write_report(output, report)
    reports = [report for _, _, _, report in builds]
    if failed or any(report["errors"] for report in reports):
        return 1
    return 0 if all(report["repeatable"] for report in reports) else 3


async def run(args):
    args.output.mkdir(parents=True, exist_ok=False)
    forwarded = False
    report = new_report(args)
    try:
        if args.platform == "pwa":
            report["binarySha256"] = web_build_fingerprint(args.web_root)
        else:
            report["binarySha256"] = digest(args.apk)
            device = Android(args)
            tools = args.adb.parent.parent / "build-tools"
            candidates = list(tools.glob("*/aapt2.exe")) + list(tools.glob("*/aapt2"))
            if not candidates:
                raise ValueError("The Android SDK's aapt2 is required to verify the isolated APK before installation")
            badging = subprocess.check_output([str(sorted(candidates)[-1]), "dump", "badging", str(args.apk)],
                                              text=True, timeout=30)
            if not re.search(r"^package: name='com\.lumi\.mobile\.smoothness'", badging, re.MULTILINE):
                raise ValueError("Refusing to install anything except the isolated com.lumi.mobile.smoothness APK")
            device.adb("install", "-r", str(args.apk), timeout=120)
            device.adb("forward", "--no-rebind", f"tcp:{args.port}", "tcp:47692")
            forwarded = True
        for trial in range(args.repeats):
            await measure(args, report, args.output, args.web_root, trial)
        await finish(args, report, args.output, args.web_root)
    except Exception as error:
        report["errors"].append(str(error))
    finally:
        if forwarded:
            try:
                Android(args).adb("forward", "--remove", f"tcp:{args.port}")
                Android(args).adb("shell", "am", "force-stop", "com.lumi.mobile.smoothness")
            except Exception as error:
                report["errors"].append(f"Benchmark cleanup failed: {error}")
                report["complete"] = False
        write_report(args.output, report)
    if report["errors"]:
        print("\n".join(report["errors"]))
        return 1
    for scenario in args.scenarios:
        rows = [row for trial in report["trials"] for row in trial["rows"] if row["scenario"] == scenario]
        outputs = [row["renderOutputGaps"]["gapP95Ms"] for row in rows if row["renderOutputGaps"] is not None]
        output_text = f"{statistics.median(outputs):6.1f} ms" if outputs else "single redraw (no cadence)"
        actionable = [row["measurement"].get("inputToActionableMs") for row in rows]
        actionable_text = f"  actionable {statistics.median(actionable):7.1f} ms" \
            if scenario.startswith(("switch-", "open-")) and all(value is not None for value in actionable) else ""
        shown = "".join(f"  {key} {value:.0f} ms" for key, value in
                        ((key, median_of(rows, read)) for key, read in SHOWN.items()) if value is not None)
        print(f"{scenario:20} ready {statistics.median(row['measurement']['inputToReadyMs'] for row in rows):7.1f} ms"
              f"{actionable_text}{shown}"
              f"  content gap95 {statistics.median(row['contentFrameGaps']['gapP95Ms'] for row in rows):6.1f} ms"
              f"  output gap95 {output_text}")
    return 0 if report["repeatable"] else 3


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--platform", choices=("pwa", "android"), default="pwa")
    parser.add_argument("--web-root", type=Path)
    parser.add_argument("--browser-exe", type=Path)
    parser.add_argument("--adb", type=Path)
    parser.add_argument("--serial")
    parser.add_argument("--apk", type=Path)
    parser.add_argument("--port", type=int, default=47692)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--warmup", type=int, default=1)
    parser.add_argument("--filter", default="")
    parser.add_argument("--width", type=int, default=390)
    parser.add_argument("--height", type=int, default=844)
    parser.add_argument("--dpr", type=float, default=0, help="Native Chromium scale override; 0 uses the display's own scale")
    parser.add_argument("--cpu-rate", type=float, default=1, help="PWA-only Chromium CPU slowdown after startup (1 = native)")
    parser.add_argument("--refresh-hz", type=float)
    parser.add_argument("--workerframes", choices=("0", "1", "clock"), default="0")
    parser.add_argument("--renderer", choices=("ordinary", "threaded"), default="ordinary",
                        help="PWA only: threaded runs the render worker that Android Chromium gets, from a two-runtime publish")
    parser.add_argument("--first-use", action="store_true",
                        help="PWA only: each action is the first thing done in its own fresh browser, with no warmup")
    parser.add_argument("--hold-ms", type=int, default=0,
                        help="PWA only: how long a tap's finger stays down. Its times still count from when it landed")
    parser.add_argument("--candidate-root", type=Path,
                        help="PWA only: a second build, measured in turns with --web-root")
    parser.add_argument("--subscription-ms", type=int, default=0,
                        help="PWA only: the in-memory PC answers a chat's subscription this many ms late")
    parser.add_argument("--transcript-ms", type=int, default=0,
                        help="PWA only: the in-memory PC answers transcript reads this many ms late")
    parser.add_argument("--compare", nargs=2, type=Path, metavar=("BASELINE", "CANDIDATE"))
    args = parser.parse_args()
    if args.compare:
        changes = compare_reports(*(json.loads(path.read_text(encoding="utf-8")) for path in args.compare))
        args.output.mkdir(parents=True, exist_ok=False)
        (args.output / "comparison.json").write_text(json.dumps(changes, indent=2), encoding="utf-8")
        for row in changes:
            actionable = f"  actionable {row['actionableBeforeMs']:.1f} -> {row['actionableAfterMs']:.1f} ms" \
                if row["actionableBeforeMs"] is not None and row["actionableAfterMs"] is not None else ""
            print(f"{row['scenario']:20} ready {row['readyBeforeMs']:.1f} -> {row['readyAfterMs']:.1f} ms{actionable}"
                  f"  content gap95 {row['contentGap95BeforeMs']:.1f} -> {row['contentGap95AfterMs']:.1f} ms")
        return 0
    if args.platform != "pwa" and (args.first_use or args.candidate_root or args.hold_ms or args.renderer != "ordinary"):
        parser.error("--first-use, --candidate-root, --hold-ms and --renderer apply only to the PWA")
    if not 0 <= args.hold_ms <= 250:
        parser.error("--hold-ms must be 0-250: a finger that stays longer is a long press")
    if args.renderer == "threaded" and args.workerframes != "0":
        parser.error("Any --workerframes value turns the render worker off")
    if args.first_use:
        args.warmup = 0
    if args.repeats < 3 or not 0 <= args.warmup <= 5:
        parser.error("At least three repetitions and 0-5 warmups are required")
    if not 1 <= args.cpu_rate <= 20 or (args.platform != "pwa" and args.cpu_rate != 1):
        parser.error("--cpu-rate must be 1-20 and applies only to the PWA")
    prefixes = [value.strip() for value in args.filter.split(",") if value.strip()]
    args.scenarios = [scenario for scenario in SCENARIOS if not prefixes or any(scenario.startswith(p) for p in prefixes)]
    if args.platform != "pwa":
        args.scenarios = [scenario for scenario in args.scenarios if scenario not in PWA_ONLY]
    if not args.scenarios:
        parser.error("The filter must match real scenarios")
    if args.platform == "pwa" and (not args.web_root or not args.browser_exe):
        parser.error("PWA requires --web-root and a pinned --browser-exe")
    if args.platform == "android" and (not args.adb or not args.serial or not args.apk):
        parser.error("Android requires --adb, --serial and an isolated benchmark --apk")
    if not 0 <= args.subscription_ms <= 10000 or not 0 <= args.transcript_ms <= 10000:
        parser.error("Simulated network delays must be between 0 and 10000 ms")
    if args.platform == "android" and (args.subscription_ms or args.transcript_ms):
        parser.error("The in-memory PC's simulated network reaches the PWA only")
    return asyncio.run(run_pair(args) if args.candidate_root else run(args))


if __name__ == "__main__":
    raise SystemExit(main())
