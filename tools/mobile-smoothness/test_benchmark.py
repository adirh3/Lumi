import asyncio
import base64
import io
import copy
import json
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

from PIL import Image, ImageDraw

import benchmark


class MeasurementTests(unittest.TestCase):
    def test_cadence_is_refresh_relative_and_does_not_hide_a_stall(self):
        row = benchmark.cadence([0, 10, 20, 120, 130], 10)
        self.assertEqual(9, row["missedRefreshes"])
        self.assertAlmostEqual(4000 / 130, row["rateHz"])
        self.assertEqual(100, row["gapMaxMs"])
        self.assertEqual(1, row["hitchesOver50Ms"])
        for stamps in ([], [0], [0, 1], [0, 1, 1], [0, 2, 1], [0, 1, float("nan")]):
            with self.assertRaises(ValueError):
                benchmark.cadence(stamps, 10)
        self.assertEqual(500, benchmark.cadence([10, 510], 10, minimum=2)["gapMaxMs"])

    def test_surface_collector_counts_actual_presentation_not_ready_or_desired_times(self):
        period, frames = benchmark.surface_frames(
            "8333333\n1 10000000 9000000\n2 0 20000000\n3 9223372036854775807 30000000\n4 40000000 39000000\n")
        self.assertAlmostEqual(8.333333, period)
        self.assertEqual([10, 40], frames)
        for text in ("", "0\n", "no access", "8333333\n1 2\n", "8333333\n1 x 3"):
            with self.assertRaises(ValueError):
                benchmark.surface_frames(text)
        name = "SurfaceView[com.lumi.mobile.smoothness/MainActivity](BLAST)#148"
        self.assertEqual(name, benchmark.surface_name(name))
        self.assertEqual(name, benchmark.surface_name(f"RequestedLayerState{{{name} parentId=147}}"))
        self.assertEqual([110, 120, 130], benchmark.rendered_window([90, 110, 120, 130, 140], 100, 125))

    def test_compositor_trace_requires_unique_action_boundaries(self):
        events = [{"name": "start", "ts": 1000}, {"name": "end", "ts": 6000}]
        events += [{"name": "Display::DrawAndSwap", "ph": "X", "ts": time}
                   for time in (0, 2000, 3000, 4000, 7000)]
        self.assertEqual([2, 3, 4], benchmark.trace_swaps(events, "start", "end"))
        with self.assertRaises(ValueError):
            benchmark.trace_swaps(events + [events[0]], "start", "end")
        with self.assertRaises(ValueError):
            benchmark.trace_swaps([], "start", "end")

    def test_android_capture_selects_the_active_default_display_on_a_foldable(self):
        displays = (
            'Display id 0: DisplayInfo{"Built-in Screen", state ON, uniqueId "local:4630946449689556883"}\n'
            'Display id 1: DisplayInfo{"Cover", state OFF, uniqueId "local:4630946872173396372"}\n'
        )
        self.assertEqual("4630946449689556883", benchmark.default_physical_display(displays))
        for invalid in ("", displays + displays, displays.replace("state ON", "state OFF"),
                        displays.replace("local:4630946449689556883", "virtual:other")):
            with self.subTest(displays=invalid), self.assertRaises(ValueError):
                benchmark.default_physical_display(invalid)

    def test_native_sampling_rejects_a_gap_that_can_wrap_the_surface_history(self):
        benchmark.check_surface_poll(.25, 1000 / 120)
        benchmark.check_surface_poll(1, 1000 / 120)
        with self.assertRaises(ValueError):
            benchmark.check_surface_poll(1.1, 1000 / 120)
        with self.assertRaises(ValueError):
            benchmark.check_surface_poll(2.2, 1000 / 60)

    def test_scrolling_requires_content_change_not_an_animated_header(self):
        def png(image):
            output = io.BytesIO()
            image.save(output, "PNG")
            return output.getvalue()
        image = Image.new("RGB", (390, 844), "white")
        header = image.copy()
        ImageDraw.Draw(header).rectangle((0, 0, 390, 100), fill="black")
        with self.assertRaises(ValueError):
            benchmark.verify_motion(png(image), png(header), True)
        moved = image.copy()
        ImageDraw.Draw(moved).rectangle((20, 300, 350, 500), fill="black")
        self.assertGreater(benchmark.verify_motion(png(image), png(moved), True), .1)
        with self.assertRaises(ValueError):
            benchmark.verify_motion(png(image), png(Image.new("RGB", (400, 844))), True)

    def test_stable_runs_and_a_known_slowdown_are_separate_controls(self):
        def row(gap, maximum=20):
            return {"scenario": "scroll-rich",
                    "contentFrameGaps": {"gapP95Ms": gap, "gapMaxMs": maximum},
                    "measurement": {"injectedStallMs": 0}}
        slowed = row(30, 130)
        slowed["measurement"]["injectedStallMs"] = 120
        slowed["measurement"]["injectedStallAtMs"] = 15
        slowed["measurement"]["frames"] = [{"timeMs": value} for value in (0, 10, 140, 150)]
        good = benchmark.controls([row(16), row(17), row(16)], slowed)
        self.assertTrue(good["repeatable"])
        self.assertTrue(good["known120MsStallDetected"])
        unstable = benchmark.controls([row(16), row(40), row(16)], slowed)
        self.assertFalse(unstable["repeatable"])
        self.assertFalse(benchmark.controls([row(16)] * 3, row(16))["known120MsStallDetected"])
        slowed["measurement"]["injectedStallAtMs"] = 200
        self.assertFalse(benchmark.controls([row(16)] * 3, slowed)["known120MsStallDetected"])

    def test_missing_actions_never_pass_as_zero_cost(self):
        with self.assertRaises(ValueError):
            benchmark.validate_measurement({"measurement": None}, "scroll-rich")
        with self.assertRaises(ValueError):
            benchmark.compare_reports({"complete": False}, {"complete": False})

    def test_send_distinguishes_a_jump_from_keyboard_motion_and_paging(self):
        measurement = {
            "scenario": "send-plain", "complete": True, "inputToReadyMs": 10, "startMs": 0, "activeEndMs": 80,
            "inputToConfirmationMs": 25, "inputToStreamMs": 60, "inputToReplyMs": 70,
            "softKeyboardExpected": True, "bubbleReplacements": 0,
            "frames": [{"timeMs": i * 10, "keyboardInset": inset, "offset": offset, "blankFraction": 0,
                        "bubbleBottom": y, "tailError": 0, "historyShift": 0}
                       for i, (inset, offset, y) in enumerate([
                           (280, 9000, None), (160, 8880, -10), (0, 8720, -10), (0, 7510, -10),
                           (0, 6550, -50), (0, 6550, -50), (0, 6570, -70), (0, 6610, -110)])]}
        state = {"fixture": "fixture", "configuration": "Release", "loadedTurns": 23, "measurement": measurement}
        def motion():
            return benchmark.summarize(state, 10, [0, 10, 20], .2)["sendMotion"]
        self.assertTrue(all(value == 0 for value in motion().values()))
        measurement["frames"][1]["historyShift"] = 110
        for frame in measurement["frames"][2:]:
            frame["historyShift"] = 70
        measurement["frames"][3].update(tailError=65, bubbleBottom=55)
        measurement["frames"][4]["bubbleBottom"] = None
        measurement["bubbleReplacements"] = 1
        self.assertEqual({"largestHistoryStepDip": 110, "historyOvershootDip": 40,
                          "peakTailErrorDip": 65, "bubbleBacktrackDip": 65, "missingBubbleFrames": 1,
                          "bubbleReplacements": 1}, motion())
        for field in ("inputToConfirmationMs", "inputToStreamMs", "inputToReplyMs"):
            for invalid in (None, measurement["activeEndMs"] + 1):
                with self.subTest(field=field, value=invalid), self.assertRaisesRegex(ValueError, field):
                    benchmark.validate_measurement(dict(state, measurement=dict(measurement, **{field: invalid})), "send-plain")
        measurement["frames"][-1]["keyboardInset"] = 100
        with self.assertRaises(ValueError):
            motion()

    def test_switch_cannot_finish_on_a_drawer_or_empty_layout(self):
        measurement = {
            "scenario": "switch-code", "complete": True, "inputToReadyMs": 90, "startMs": 1, "activeEndMs": 150,
            "inputToTranscriptMs": 25, "inputToTailMs": 80, "inputToUncoveredMs": 70, "inputToActionableMs": 130,
            "frames": [{"timeMs": i} for i in (40, 100)]}
        state = {"loadedTurns": 24, "measurement": measurement}
        benchmark.validate_measurement(state, "switch-code")
        for field in ("inputToTailMs", "inputToUncoveredMs"):
            with self.subTest(field=field), self.assertRaises(ValueError):
                benchmark.validate_measurement(dict(state, measurement=dict(measurement, **{field: 120})), "switch-code")

    def test_intermittent_send_motion_cannot_hide_behind_stable_timing_or_medians(self):
        def report(overshoots):
            rows = [{
                "scenario": "send-plain", "fixture": "fixture", "configuration": "Release",
                "measurement": {"inputToReadyMs": 30}, "contentFrameGaps": {"gapP95Ms": 16},
                "renderOutputGaps": None,
                "sendMotion": {"historyOvershootDip": overshoot, "missingBubbleFrames": 0, "bubbleReplacements": 0}
            } for overshoot in overshoots]
            return {"complete": True, "controls": benchmark.controls(rows, None),
                    "scenarios": ["send-plain"], "fixture": "fixture", "configuration": "Release",
                    "trials": [{"refreshMs": 16, "rows": [row]} for row in rows]}

        before = report([20, 20, 20])
        jump = report([0, 0, 110])
        self.assertFalse(jump["controls"]["repeatableByScenario"]["send-plain"])
        with self.assertRaisesRegex(ValueError, "unstable"):
            benchmark.compare_reports(before, jump)
        after = report([0, 0, .5])
        change, = benchmark.compare_reports(before, after)
        self.assertEqual(0, change["historyOvershootDipAfter"])
        self.assertEqual(.5, change["historyOvershootDipWorstAfter"])
        for key in ("missingBubbleFrames", "bubbleReplacements"):
            rows = [trial["rows"][0] for trial in copy.deepcopy(after["trials"])]
            rows[-1]["sendMotion"][key] = 1
            with self.subTest(key=key):
                self.assertFalse(benchmark.controls(rows, None)["repeatable"])

    def test_comparisons_reject_unmatched_measured_workloads_and_later_trials(self):
        trial = {
            "viewport": {"width": 390, "height": 844}, "refreshMs": 1000 / 60,
            "device": "phone", "build": "os-build",
            "rows": [{
                "scenario": "switch-plain", "fixture": "fixture-v1", "configuration": "Release",
                "measurement": {"inputToReadyMs": 300, "inputToActionableMs": 450},
                "contentFrameGaps": {"gapP95Ms": 20}, "renderOutputGaps": None}]
        }
        reference = {
            "platform": "android", "fixture": "fixture-v1", "configuration": "Release",
            "driverSha256": "driver", "scenarios": ["switch-plain"], "warmup": 1,
            "complete": True, "controls": {"repeatable": True},
            "trials": [copy.deepcopy(trial) for _ in range(3)]}
        candidate = copy.deepcopy(reference)
        changes = benchmark.compare_reports(reference, candidate)
        self.assertEqual(1, len(changes))
        self.assertEqual((450, 450), (changes[0]["actionableBeforeMs"], changes[0]["actionableAfterMs"]))
        for field in ("subscriptionMs", "transcriptMs"):
            candidate = copy.deepcopy(reference)
            candidate[field] = 470
            with self.subTest(field=field), self.assertRaises(ValueError):
                benchmark.compare_reports(reference, candidate)
        for field in ("fixture", "configuration"):
            candidate = copy.deepcopy(reference)
            for value in candidate["trials"]:
                value["rows"][0][field] = "different"
            with self.subTest(field=field), self.assertRaises(ValueError):
                benchmark.compare_reports(reference, candidate)
        for field, value in (("warmup", 0), ("holdMs", 80), ("renderer", "threaded"), ("firstUse", True)):
            candidate = copy.deepcopy(reference)
            candidate[field] = value
            with self.subTest(field=field), self.assertRaises(ValueError):
                benchmark.compare_reports(reference, candidate)
        candidate = copy.deepcopy(reference)
        candidate["trials"][1]["viewport"]["width"] = 412
        with self.assertRaises(ValueError):
            benchmark.compare_reports(reference, candidate)
        candidate = copy.deepcopy(reference)
        candidate["trials"][1]["refreshMs"] = 1000 / 120
        with self.assertRaises(ValueError):
            benchmark.compare_reports(reference, candidate)

    def test_composer_focus_does_not_claim_a_soft_keyboard_on_a_desktop_browser(self):
        measurement = {
            "scenario": "composer-code", "complete": True, "inputToReadyMs": 20,
            "startMs": 1, "activeEndMs": 40, "inputToFocusMs": 18,
            "softKeyboardExpected": False, "frames": [
                {"timeMs": 10, "offset": 0, "blankFraction": 0},
                {"timeMs": 30, "offset": 0, "blankFraction": 0}]
        }
        state = {"loadedTurns": 24, "measurement": measurement}
        benchmark.validate_measurement(state, "composer-code")
        measurement["softKeyboardExpected"] = True
        with self.assertRaises(ValueError):
            benchmark.validate_measurement(state, "composer-code")
        measurement.update(inputToKeyboardRequestMs=2, inputToKeyboardReportedMs=15)
        benchmark.validate_measurement(state, "composer-code")

    def test_stable_frames_do_not_certify_variable_chat_switch_latency(self):
        rows = [
            {"scenario": "switch-code", "contentFrameGaps": {"gapP95Ms": 16},
             "measurement": {"inputToReadyMs": ready}}
            for ready in (300, 310, 700)]
        result = benchmark.controls(rows, None)
        self.assertFalse(result["repeatable"])
        self.assertFalse(result["repeatableByScenario"]["switch-code"])
        self.assertGreater(result["readySpreadByScenario"]["switch-code"], .20)
        rows = [
            {"scenario": "switch-code", "contentFrameGaps": {"gapP95Ms": 16},
             "measurement": {"inputToReadyMs": 300, "inputToActionableMs": actionable}}
            for actionable in (500, 510, 900)]
        result = benchmark.controls(rows, None)
        self.assertFalse(result["repeatableByScenario"]["switch-code"])
        self.assertGreater(result["actionableSpreadByScenario"]["switch-code"], .20)

    def test_a_chat_switch_must_prove_the_opened_chat_became_actionable(self):
        measurement = {
            "scenario": "switch-plain", "complete": True, "inputToReadyMs": 200,
            "inputToTranscriptMs": 80, "inputToTailMs": 120, "inputToUncoveredMs": 190,
            "startMs": 0, "activeEndMs": 700, "frames": [{"timeMs": 10}, {"timeMs": 30}]}
        state = {"loadedTurns": 24, "measurement": measurement}
        with self.assertRaises(ValueError):
            benchmark.validate_measurement(state, "switch-plain")
        measurement["inputToActionableMs"] = 150
        with self.assertRaises(ValueError):
            benchmark.validate_measurement(state, "switch-plain")
        measurement["inputToActionableMs"] = 450
        benchmark.validate_measurement(state, "switch-plain")

    def test_busy_ui_coalesced_moves_remain_measureable_but_no_gesture_is_invalid(self):
        state = {
            "loadedTurns": 16,
            "measurement": {
                "scenario": "scroll-rich", "complete": True, "error": None,
                "inputToReadyMs": 16, "inputToScrollMs": 16, "startMs": 0, "activeEndMs": 32,
                "travel": 270, "gestureUpdates": 2,
                "frames": [{"timeMs": time, "offset": -time, "contentOffset": -time, "blankFraction": 0}
                           for time in (0, 16, 32)]
            }
        }
        self.assertEqual(2, benchmark.validate_measurement(state, "scroll-rich")[0]["gestureUpdates"])
        state["measurement"]["gestureUpdates"] = 0
        with self.assertRaises(ValueError):
            benchmark.validate_measurement(state, "scroll-rich")

    def test_summary_records_the_fixture_and_build_that_actually_ran(self):
        state = {
            "fixture": "actual-fixture", "configuration": "Debug", "loadedTurns": 16,
            "measurement": {
                "scenario": "scroll-rich", "complete": True, "error": None,
                "inputToReadyMs": 16, "inputToScrollMs": 16, "startMs": 0, "activeEndMs": 32,
                "travel": 270, "gestureUpdates": 2,
                "frames": [{"timeMs": time, "offset": -time, "contentOffset": -time, "blankFraction": 0}
                           for time in (0, 16, 32)]}}
        result = benchmark.summarize(state, 16, [0, 16, 32], .2)
        self.assertEqual("actual-fixture", result["fixture"])
        self.assertEqual("Debug", result["configuration"])

    def test_equal_clock_samples_are_one_observation_without_hiding_backwards_time(self):
        state = {
            "fixture": "fixture", "configuration": "Release", "loadedTurns": 16,
            "measurement": {
                "scenario": "scroll-rich", "complete": True, "error": None,
                "inputToReadyMs": 16, "inputToScrollMs": 16, "startMs": 0, "activeEndMs": 32,
                "travel": 270, "gestureUpdates": 4,
                "frames": [{"timeMs": time, "offset": offset, "contentOffset": offset, "blankFraction": 0}
                           for time, offset in ((0, 0), (16, 0), (16, 160), (32, 270))]
            }
        }
        result = benchmark.summarize(state, 16, [0, 16, 32], .2)
        self.assertEqual(1, result["coalescedUiSamples"])
        self.assertEqual(3, result["uiFrameOpportunities"]["frames"])
        self.assertEqual(3, result["contentFrameGaps"]["frames"])
        self.assertEqual(4, len(result["measurement"]["frames"]))

        state["measurement"]["frames"][2]["timeMs"] = 15
        with self.assertRaises(ValueError):
            benchmark.summarize(state, 16, [0, 16, 32], .2)

    def test_layout_compensation_is_not_a_content_update(self):
        frames = [{"timeMs": time, "offset": offset, "contentOffset": position, "blankFraction": 0}
                  for time, offset, position in [(0, 0, 0), (16, 110, 110), (32, 315, 110), (80, 415, 210)]]
        state = {"fixture": "fixture", "configuration": "Release", "loadedTurns": 16, "measurement": {
            "scenario": "scroll-rich", "complete": True, "inputToReadyMs": 16, "inputToScrollMs": 16,
            "startMs": 0, "activeEndMs": 80, "travel": 210, "gestureUpdates": 2, "frames": frames}}
        result = benchmark.summarize(state, 16, [0, 16, 32, 80], .2)
        self.assertEqual(4, result["uiFrameOpportunities"]["frames"])
        self.assertEqual(3, result["contentFrameGaps"]["frames"])
        self.assertEqual(64, result["contentFrameGaps"]["gapMaxMs"])

    def test_reveal_workload_proves_cold_builds_and_retained_return_separately(self):
        state = {"loadedTurns": 16, "measurement": {
            "scenario": "scroll-reveal-cold", "complete": True, "error": None,
            "inputToReadyMs": 16, "inputToScrollMs": 16, "startMs": 0, "activeEndMs": 32,
            "travel": 3000, "gestureUpdates": 4,
            "frames": [{"timeMs": time, "offset": -time, "contentOffset": -time, "blankFraction": 0}
                       for time in (0, 16, 32)],
            "presentations": [{"turnId": str(i), "phase": "cold"} for i in range(3)]}}
        benchmark.validate_measurement(state, "scroll-reveal-cold")
        state["measurement"]["presentations"].pop()
        with self.assertRaises(ValueError):
            benchmark.validate_measurement(state, "scroll-reveal-cold")
        state["measurement"]["scenario"] = "scroll-reveal-retained"
        state["measurement"]["presentations"] = [{"turnId": str(i), "phase": "retained"} for i in range(3)]
        benchmark.validate_measurement(state, "scroll-reveal-retained")
        state["measurement"]["presentations"].append({"turnId": "cold", "phase": "cold"})
        with self.assertRaises(ValueError):
            benchmark.validate_measurement(state, "scroll-reveal-retained")
        self.assertEqual(12, benchmark.stroke_count("scroll-reveal-cold"))

    def test_a_wait_for_the_first_frame_is_a_stall_like_any_other(self):
        self.assertEqual({"worstMs": 300, "over50Ms": 2, "blockedMs": 260}, benchmark.ui_stalls(100, [400, 410, 470]))
        self.assertEqual({"worstMs": 10, "over50Ms": 0, "blockedMs": 0}, benchmark.ui_stalls(100, [90, 110, 120]))
        with self.assertRaises(ValueError):
            benchmark.ui_stalls(100, [90])

    def test_the_filmstrip_tells_a_first_change_from_content_that_is_really_shown(self):
        def frame(lit):
            image = Image.new("RGB", (100, 100), (20, 20, 24))
            ImageDraw.Draw(image).rectangle((0, 0, 99, lit - 1), fill=(220, 220, 230)) if lit else None
            return image

        progress = benchmark.visual_progress(
            [(0, frame(0)), (90, frame(0)), (120, frame(2)), (180, frame(60)), (260, frame(100))], touched=100, end=300)
        self.assertEqual({"frames": 3, "firstChangeMs": 20, "halfShownMs": 80, "mostlyShownMs": 160, "longestStillMs": 80},
                         progress)
        # A tap that comes straight back changes the screen without travelling anywhere.
        back = benchmark.visual_progress([(0, frame(0)), (30, frame(40)), (60, frame(0))], touched=10, end=100)
        self.assertEqual((20, None), (back["firstChangeMs"], back["mostlyShownMs"]))
        for shots in ([(0, frame(0))], [(50, frame(0))]):
            with self.assertRaisesRegex(ValueError, "no frame around"):
                benchmark.visual_progress(shots, touched=10, end=100)

    def test_the_filmstrip_reads_only_the_app_out_of_the_compositors_frames(self):
        image = Image.new("RGB", (640, 480), "white")
        ImageDraw.Draw(image).rectangle((0, 0, 194, 421), fill="black")
        png = io.BytesIO()
        image.save(png, "PNG")
        event = {"name": "Screenshot", "ts": 5000, "args": {"snapshot": base64.b64encode(png.getvalue()).decode()}}
        (at, shown), = benchmark.filmstrip([event, {"name": "Screenshot", "ts": 1}, {"name": "Other", "ts": 2}],
                                           viewport=(1280, 960), app=(390, 844))
        self.assertEqual((5, (195, 422)), (at, shown.size))
        self.assertEqual([(0, 0)], [band for band in {shown.convert("L").getextrema()}])

    def test_typing_waits_for_the_text_of_each_key_not_for_any_update(self):
        updates = [{"timeMs": 10, "length": 1}, {"timeMs": 90, "length": 3}]
        self.assertEqual([10, 60, 20], benchmark.typing_delays([100, 130, 170], updates, offset=100))
        with self.assertRaisesRegex(ValueError, "every keystroke"):
            benchmark.typing_delays([100, 130, 170, 200], updates, offset=100)

    def test_a_held_finger_lifts_on_time_even_if_the_page_has_not_answered(self):
        class Page:
            def __init__(self):
                self.log = []

            async def send(self, _, params):
                self.log.append(params["type"])
                if params["type"] == "touchStart":
                    await asyncio.sleep(.2)
                    self.log.append("answered")

        for hold_ms, order in ((0, ["touchStart", "answered", "touchEnd"]), (40, ["touchStart", "touchEnd", "answered"])):
            with self.subTest(hold_ms=hold_ms):
                page = Page()
                asyncio.run(benchmark.browser_input(page, "nav-jobs", {"target": {"x": 1, "y": 1}}, hold_ms))
                self.assertEqual(order, page.log)

    def test_a_second_tap_must_be_answered_before_the_return_can_count(self):
        measurement = {"scenario": "rapid-return", "complete": True, "inputToReadyMs": 400, "startMs": 1,
                       "activeEndMs": 500, "secondInputMs": 150, "frames": [{"timeMs": i} for i in (40, 100)]}
        benchmark.validate_measurement({"loadedTurns": 0, "measurement": measurement}, "rapid-return")
        for missing in (None, 401):
            with self.subTest(missing=missing), self.assertRaisesRegex(ValueError, "second tap"):
                benchmark.validate_measurement(
                    {"loadedTurns": 0, "measurement": dict(measurement, secondInputMs=missing)}, "rapid-return")

    def test_the_page_must_prove_which_renderer_it_ran(self):
        ordinary = {"threads": False, "isolated": False, "workerCanvas": None, "workerAssets": False, "worker": "normal"}
        threaded = {"threads": True, "isolated": True, "workerCanvas": "webgl2", "workerAssets": True, "worker": "normal"}

        def identify(identity, expected):
            async def evaluate(*_):
                return identity
            return asyncio.run(benchmark.page_identity(SimpleNamespace(evaluate=evaluate), expected))

        self.assertIs(ordinary, identify(ordinary, False))
        self.assertIs(threaded, identify(threaded, True))
        for identity, expected in ((ordinary, True), (threaded, False), (dict(threaded, workerCanvas="webgl"), True),
                                   (dict(threaded, threads=False), True), (dict(threaded, isolated=False), True),
                                   (dict(threaded, workerAssets=False), True), (dict(threaded, worker="clock"), True)):
            with self.subTest(identity=identity, expected=expected), self.assertRaisesRegex(ValueError, "did not run"):
                identify(identity, expected)

    def test_each_renderer_replays_its_own_profile_and_only_clean_builds_ship_together(self):
        import publish_pwa

        replayed = []

        def build(command, *, check):
            # Stand in for the SDK: make each image identify its runtime, profile and fixture.
            options = dict(arg[3:].split("=", 1) for arg in command if arg.startswith("-p:"))
            root = Path(command[command.index("-o") + 1]) / "wwwroot"
            framework = root / "_framework"
            framework.mkdir(parents=True)
            image = "dotnet.native.test.wasm"
            (framework / "dotnet.js").write_text(image)
            if "WasmAotProfilePath" not in options:
                (framework / image).write_bytes(b"interpreter")
                return
            profile = Path(options["WasmAotProfilePath"]).read_text()
            runtime = "worker" if options["LumiPwaRenderWorker"] == "true" else "ordinary"
            self.assertEqual(runtime, profile)
            kind = "fixture" if options.get("LumiMobileSmoothness") == "true" else "clean"
            (framework / image).write_text(f"{kind} {profile}")
            if "LumiPwaWorkerRoot" in options:
                worker = benchmark.native_wasm(Path(options["LumiPwaWorkerRoot"]))
                (root / "worker").write_bytes(worker.read_bytes())

        async def exercise(directory, *, threaded, recording):
            renderer = "worker" if threaded else "ordinary"
            if recording:
                return renderer.encode()
            root = directory / "publish" / "wwwroot"
            replayed.append(benchmark.native_wasm(root).read_text())
            if not threaded:
                self.assertEqual("fixture worker", (root / "worker").read_text())

        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(publish_pwa.subprocess, "run", build), \
                mock.patch.object(publish_pwa, "run_fixture", exercise), mock.patch("builtins.print"):
            base = Path(directory)
            publish_pwa.publish(base / "artifacts", base / "output", None)
            root = base / "output" / "wwwroot"
            self.assertCountEqual(["fixture worker", "fixture ordinary"], replayed)
            self.assertEqual("clean ordinary", benchmark.native_wasm(root).read_text())
            self.assertEqual("clean worker", (root / "worker").read_text())

    def test_two_builds_take_turns_and_an_unstable_pair_is_reported_but_never_certified(self):
        order = []
        ready = {"before": [100, 102, 104], "after": [40, 90, 41]}

        async def browser_trial(args, root, output, trial, slowdown=False, scenarios=None):
            order.append((str(root), trial))
            value = 100 if slowdown else ready[str(root)][int(trial.split("-")[0])]
            frames = [{"timeMs": 0}, {"timeMs": 130}]
            return {"refreshMs": 16, "rows": [{
                "scenario": "scroll-rich" if slowdown else scenario, "fixture": "f", "configuration": "Release",
                "measurement": {"inputToReadyMs": value, "injectedStallAtMs": 5, "injectedStallMs": 120, "frames": frames},
                "uiStalls": {"worstMs": value, "over50Ms": 1, "blockedMs": 9}, "visible": {"firstChangeMs": value / 2},
                "contentFrameGaps": {"gapP95Ms": 16, "gapMaxMs": 16}, "renderOutputGaps": None, "sendMotion": None,
                "blankP95": 0} for scenario in scenarios or ["scroll-rich"]]}

        with tempfile.TemporaryDirectory() as directory:
            args = SimpleNamespace(
                platform="pwa", renderer="ordinary", first_use=True, warmup=0, hold_ms=0, repeats=3, subscription_ms=0, transcript_ms=0,
                scenarios=["nav-settings", "nav-jobs"], output=Path(directory) / "run",
                web_root=Path("before"), candidate_root=Path("after"))
            with mock.patch.multiple(benchmark, browser_trial=browser_trial, web_build_fingerprint=str), \
                    mock.patch("builtins.print"):
                self.assertEqual(3, asyncio.run(benchmark.run_pair(args)))
            changes = json.loads((args.output / "comparison.json").read_text(encoding="utf-8"))
            self.assertTrue((args.output / "reference" / "report.html").is_file())
            self.assertTrue((args.output / "candidate" / "report.html").is_file())
        self.assertEqual(["before", "before", "after", "after", "after", "after", "before", "before",
                          "before", "before", "after", "after", "before", "after"], [root for root, _ in order])
        self.assertEqual("0-nav-settings", order[0][1])
        self.assertEqual((102, 41, 51, 20.5), tuple(changes[0][key] for key in (
            "readyBeforeMs", "readyAfterMs", "firstChangeBeforeMs", "firstChangeAfterMs")))
        self.assertFalse(changes[0]["repeatable"])
        self.assertTrue(changes[0]["readySeparated"])

    def test_partial_report_is_readable_and_explicitly_incomplete(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            benchmark.write_report(root, {
                "trials": [], "scenarios": ["scroll-rich"], "platform": "android",
                "errors": ["Missing <frames>"], "complete": False
            })
            document = (root / "report.html").read_text(encoding="utf-8")
            self.assertIn("Missing &lt;frames&gt;", document)
            self.assertIn("Complete:</strong> False", document)
            self.assertTrue((root / "report.json").is_file())

    def test_pwa_report_keeps_cold_navigation_distinct_from_paint_and_interaction_times(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            report = {
                "trials": [{"rows": [], "controlAndCanvasReadyMs": value} for value in (1200, 900, 1100)],
                "scenarios": [], "platform": "pwa", "errors": [], "complete": False
            }
            benchmark.write_report(root, report)
            document = (root / "report.html").read_text(encoding="utf-8")
            self.assertIn("median: 1100.0 ms", document)
            self.assertIn("not first visible paint", document)
            self.assertEqual(report["trials"],
                             json.loads((root / "report.json").read_text(encoding="utf-8"))["trials"])


if __name__ == "__main__":
    unittest.main()
