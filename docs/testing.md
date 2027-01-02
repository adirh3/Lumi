# Automated QA

The [critical user journey catalogue](critical-user-journeys.md) lists the
release-critical success, failure and recovery paths, their observable
acceptance criteria, and the boundary between current coverage and future work.

Lumi keeps merge validation deterministic. `Category=CoreQA` selects existing
desktop and mobile tests for settings snapshots, session configuration, prompt
platform policy, onboarding, approval rules, SQLite persistence/search,
interactive responses, context curation, mobile framing/trust/pairing, and
loopback client/server flows. The report contract and async test-dispatch
regressions are included too. The curated set also exercises editor state,
edit/regenerate interruption failures, stopping attached work, assistant/session
readiness, background-job dispatch/editing, and management create/save/discard/
delete behaviour. These are component or headless UI tests, not additional
headed user journeys. No account secrets, live model inference, microphone,
external website, timing SLA, or screenshot baseline is required by this gate.

The plugin-resume regression uses the real Copilot runtime with scripted inference
and a per-test runtime home in both Debug and Release. It calls the SDK directly
and checks warm/cold resume, native history, and kept, replaced or cleared plugin
directories without a live account or a Lumi recovery workaround.

## Local commands

Run from the repository root with PowerShell 7.2 or newer:

```powershell
pwsh tools\Test-LumiQa.ps1 -Suite Core
pwsh tools\Test-LumiQa.ps1 -Suite Headed
```

Run the end-to-end connector suite on Windows without a Copilot account:

```powershell
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj -c Release --filter "Category=ConnectorIntegration"
```

The suite drives the real Lumi send path and bundled Copilot runtime with scripted
inference and local MCP servers. It checks direct and proxied stdio, HTTP connector
discovery from a workspace and an installed plugin, invocation arguments and results,
and whether enabled and opted-out connectors stay that way after an idle session
is resumed. If the runtime defers the connector's schema, the scripted model uses
native tool search, including after opt-out. A search result alone never counts as
a successful invocation.

For the on-demand Windows desktop memory budget and retention workload:

```powershell
pwsh tools\memory\Test-LumiMemory.ps1
```

It defaults to Fast: one fully populated chat/history/page pass and a post-GC owner/bloat
checkpoint. It uses isolated SQLite data, optimized code with explicitly opted-in diagnostics, natural-use
main/child private residency and a separate forced-GC retention pass. The
[memory diagnostics guide](../tools/memory/README.md#one-command-desktop-memory-check) documents
the exact workload, budgets, copied-profile mode, strict completion requirements and limitations.
This headed/host-sensitive budget check is not part of deterministic CoreQA.

For a calibrated same-snapshot regression comparison, record once with
`pwsh tools\memory\Test-LumiMemoryRegression.ps1 -Mode Record`, then run
`pwsh tools\memory\Test-LumiMemoryRegression.ps1 -Mode Compare`. It archives a reference build and compares
interleaved fresh reference/candidate processes; regression and absolute-budget verdicts are
separate. See the [baseline workflow](../tools/memory/README.md#repeatable-regression-baseline).
Without an explicit mode that command also runs the fast health screen, reusing its saved
snapshot when present; it does not issue a statistical baseline verdict.

The standalone `memory-qa.yml` workflow adds scheduled/manual synthetic Fast coverage and
memory-contract tests on Windows. It reports failures directly but is advisory: it is not a
dependency of PR validation or release publication. Initial hosted results must establish
runner-specific behavior before considering a required RAM gate.
Its explicit `-Policy CI` fails only coarse large-memory guardrails (1,024 MiB resident,
2,048 MiB private commitment, 200 MiB post-GC managed). Smaller owner/cache-count/500 MiB goal
findings remain advisory; missing work always fails. Strict local defaults are unchanged.

Both commands build what they need. `-NoBuild` reuses an existing build: Release
for Core by default (`-Configuration Debug` selects Debug), always Debug for
Headed. `-ResultsDirectory <path>` changes the output parent; every invocation
creates a unique run directory, so stale reports cannot produce a green result.
On Linux run the headed command inside `xvfb-run -a dbus-run-session -- pwsh`.
Use `-ArtifactsPath .mcp-run\qa-local` to build separately from a running Debug
instance; pass the same path with `-NoBuild` when reusing that build.

The component command runs desktop and mobile in separate test hosts. A failing
exit code, missing TRX, zero tests, unexecuted tests, or skipped tests fails QA.
`tools\qa-core-coverage.json` independently registers the selected test methods
for each project. Missing or unregistered methods fail even when other cases
pass, so a lost category marker cannot silently reduce the gate. Parameterized
cases do not need individual entries or brittle count floors. The PowerShell
validator has positive and negative regression tests in `QaCoreCoverageTests`.
`summary.json` includes both results and links naturally to the adjacent TRX and
logs. The script returns nonzero on an incomplete run; it does not retry tests.

## UI work budgets

Run `pwsh -NoProfile -File tools\Test-LumiUiWork.ps1` from the repository root.
PR validation runs the same command once on Windows x64. These are **operation
counts, not timings**: listening to Avalonia diagnostics changes the cost of
each operation. Use the [mobile smoothness benchmark](#mobile-smoothness-benchmark)
or desktop responsiveness harness for latency, scrolling and pauses.

The runner builds `Category=UiWork` xUnit tests in the two existing test projects.
It uses separate Release outputs under `.mcp-run\ui-work-annotated`, enables
XAML source locations and the in-memory PC, and turns on Avalonia diagnostics
only in the test hosts. A normal build or CoreQA run does not enable the guard.
Use the runner rather than filtering an ordinary test binary: it also checks
that every scenario in `tests\UiWork\budgets.json` reported exactly once.
Missing measurements, skipped tests, incomplete runs and exceeded limits fail.
The report keeps valid measurements even if another test fails or emits a malformed record.

- Desktop: attach What's new (fixed 1.2 catalog), a populated Settings Appearance
  page and a formatted Markdown answer in a 1060 x 760 headless Skia window.
  Every expected highlight tile must be visible and laid out.
- Mobile: mount Settings alone, then in a separate 390 x 844 shell tap Settings,
  Appearance, Back and Appearance again. The destinations must be hit-testable
  and the second visit must reuse the controls. Check realized rows at both
  ends of a 120-chat drawer and activate a conditional rule without rematching.

Each run writes a fresh `TestResults\ui-work-*\summary.json`, with adjacent
desktop/mobile TRX files and logs. CI uploads these with the Windows test results.
Pass `-CompareWith <previous-summary.json>` to show count deltas and the largest
increase by stylesheet. Only a passing reference with the same platform, probe
and simulated PC is accepted. Windows runs must also agree on Mica support
because it adds a choice to Appearance. A comparison never sets or changes a limit.

`checks` counts selector-bearing style attachment attempts, not selector
subexpressions or direct control-theme lookups. `appSelectors` counts distinct
application rules actually visited. `conditional` counts results that can
activate later. `Details.Sheets` separates application checks, rejections and
conditional matches; `Inactive` shows examples not observed active during that
action, **not** rules proved safe to remove. `resources` counts lookup requests,
not dictionary probes. `measures` includes detached sizing probes, while
`maxAttachedMeasures` counts the most measurements of one attached control.
`hiddenControls` is the logical control count beneath the hidden Settings detail.

Limits are inclusive, reviewed ceilings. A zero is enforced; `null` records a
counter without gating it (the animated Settings entry takes a variable number
of layout passes). When UI, fixture or Avalonia changes are intentional, check
the rendered content and source breakdown, repeat on fresh test hosts and
justify any limit changes in the same review. Tighten limits after improvements;
do not regenerate them from the candidate. To add a scenario, verify its visible
result, emit a named `UiWorkSample` and register the same counters in the budget
file. The guard covers those interactions only, not the whole application.

## Native Android share intent regressions

The Debug APK accepts the `lumi.share_regressions` launch extra to run
`AndroidShareIntentRegressionChecks` on real Android `Intent`/`ClipData` objects.
It checks mixed supported/rejected URIs, caption lists, clip captions alongside
files, repeated captions and error-only shares, without uploading or sending.
Use an isolated Preview APK/emulator, force-stop that Preview package first, then
launch its main activity with `--ez lumi.share_regressions true`.
Success logs `LUMI_SHARE_INTENT_REGRESSIONS_OK cases=5` under `LumiShareTests`;
a failed assertion throws with the failing requirement. This check is Debug-only;
the regular mobile test project covers share destination selection and drafts.

## Mobile smoothness benchmark

`tools\mobile-smoothness\benchmark.py` drives the **same mobile views and deterministic,
paged in-memory PC** in Android and the PWA. It never pairs with a real PC, reads a
saved mobile profile, sends a model request, or changes a user's chats. The fixture
has 1,800 chats, 6,000 logical turns, 72 models across providers, projects, and jobs.
Only the production-sized initial transcript window is generated and loaded:
plain conversation, rich markdown with compact work, and long highlighted code.
The logical code history is tens of megabytes; it is not constructed in memory.

The catalog covers transcript/chat-list/model-list **touch scrolling and flings**,
switching to a different plain/rich/code chat, sending a short or multiline draft,
opening model/project/title sheets,
and moving between Chats, Jobs, Customize, and Settings. `open-rich` opens a chat when
none is open, `chat-back` returns to the list, and `settings-appearance`,
`settings-defaults` and `settings-back` open a page of Settings and leave it.
`stream-back` and `stream-settings` leave a chat while a long answer keeps arriving.
On the PWA, `rapid-return` taps Settings and 150 ms later the place it came from, and
`type-plain` types a sentence at 70 ms a key; both keep that pace whether or not the app
has answered. Setup, warmups and initial
scroll positioning are excluded. Model opening uses a draft, as the compact
composer exposes its model while composing. Measured input goes through Chromium's
trusted touch injection or Android's native touchscreen input, not command execution
or direct scroll-offset changes.
A page counts as ready once its content could be used: laid out, drawn, and on top where a
finger would land. One that is only bound or measured doesn't pass. The clock starts when
the tap or key happened, not when a busy app heard of it.
The host marks the input batch finished only after every injected tap/stroke has
completed. A quiet gap between strokes cannot end recording early; settling and
coverage checks run after that marker. Multi-stroke content cadence includes
gesture boundaries, so read it alongside UI-frame gaps and input/readiness
latency rather than treating every content gap as a UI-thread stall.

On the PWA, `--subscription-ms N` and `--transcript-ms N` make the in-memory PC
answer a chat's subscription and its transcript reads N ms late (at most 10,000),
as a PC across a real network would (URL: `?subscription-ms=N&transcript-ms=N`).
Like the desktop, it answers an unchanged latest window without its turns. A switch
records two times: `inputToReadyMs`, when the opened chat is shown, and
`inputToActionableMs`, when the PC has also confirmed that transcript, so sending,
editing, answering and paging are allowed. A chat shown from the read made alongside its
subscription is visible before it is actionable; the run settles from the later
mark. Setup and switching allow for the two network waits, and a send for its
three successive reads, in addition to the 15-second action budget. The delays
stay in the measurements. `--compare` rejects reports whose simulated delays differ.

Transcript scrolling uses four consecutive real strokes, including their fling,
so it crosses turns that were not built during setup rather than only moving within
one already-built answer. Composer scenarios cover a blank chat and each transcript
kind. Native Android EditText and PWA DOM input events are observed at their host
boundary because those editors do not route their touches through the Avalonia canvas.
`composer-empty` runs first in each fresh app, without a focus warmup, to retain
the first keyboard-opening cost. Other composer cases are warmed as configured.
This is an app-cold tap, not a claim that Android's separate keyboard service or
the device itself was restarted.

`--filter switch,send,scroll-reveal-cold` targets the conversation path. Switches
time the selected chat's data, laid-out last turn, uncovered viewport and readiness
separately. These milestones can overlap. The presentation trace follows the new
hosts, not just controls that existed when the tap was armed.

`send-plain` and `send-rich` prepare a focused draft at the end of a full page.
The measured tap hits the production Send button. The in-memory PC confirms the
request ID after 400 ms, then sends work, a streaming answer, a text delta and
completion through the event stream at the mobile stream interval. With simulated
network delays, the fixture also allows for the transcript round trip after
confirmation and after the first answer, before advancing the script. It drops whole
exchanges to stay within the page budget and renumbers turns as `RemoteProjector`
does. The plain case rolls twice. A run needs the optimistic bubble with Thinking,
confirmation, appended text while streaming and the final answer in order, with
the keyboard closed and the tail settled. The scripted response time isn't a
model-speed measurement. Android starts with the real IME open; a desktop browser
does not simulate an OS keyboard. `send-work` is an agent's turn: two steps, an
answer with a list, a table and code that arrives in pieces, then the steps folding
away above it. Read its blocked time and worst stall, not only when it is ready.

`--filter scroll-reveal` specifically measures presentation hitches, not just
motion within an already-built answer. A mixed, bounded page includes questions,
submitted forms, file chips and the cards of Lumi's work. Twelve real
strokes must cross at least three new turns in `scroll-reveal-cold`; the retained
case first visits the page and must return to at least three turns with no cold
builds. Missing coverage fails the action. Each turn's cold/retained activation
and measured layout duration are correlated with frame timestamps in `presentations`.
These diagnostics do not claim that a layout ending is the physical display's paint.

For a native-versus-browser CPU comparison, the opt-in `prepare-layout-costs`
control operation takes the same scenario as `prepare` and returns
`preparationPresentations`: measured turn-layout durations, item kinds and visual
counts during setup. Using `scroll-reveal-retained` visits the bounded mixed page,
including its initially cold controls. Match view size, scale, content, rendering-library
versions and control counts before comparing costs. This is a layout diagnostic,
not trusted-input scrolling or an FPS measurement; ordinary `prepare` does not
enable this extra observer.

For manual phone diagnostics, stage `tools\mobile-smoothness\phone-perf.mjs`
beside `main.js` in a **copy of a published preview**. Copy its `index.html` to
`diagnostics.html` and change only that page's module entry point to
`./phone-perf.mjs`. Start an isolated Debug host with that web root; the host
indexes assets at startup. Do not change the ordinary entry point or offline
asset inventory. The **Perf** menu records the next touch and exports renderer,
backing-store, frame timing, and main-thread long-task summaries. Canvas draw
batches and worker updates are separate observations, not physical display FPS.
The report stays in that tab and contains no chat content or credentials.

The [profile-guided publish](development.md) replays the synthetic phone actions
on each compiled renderer. The two test runtimes are bundled together under
`ordinary\replay\publish\wwwroot` in the artifacts folder. Use
`?smoothness=1&transcript-ms=200` there to match the publisher's simulated PC,
never on the clean publish. Scheduled and manual PR Build runs also
check the clean bundle in Firefox on Windows and Safari on macOS with
`tools/mobile-smoothness/check_worker.py`. The temporary Firefox profile enables
WebGL 2 on GPU-less Windows runners so it can use WARP. On GitHub's three-core
Macs, CI enables Safari's remote layer tree and GPU-process DOM rendering together.
Safari 27.2 otherwise stalls handing an `OffscreenCanvas` frame to the page and
loses the WebGL context. These are runner settings, not changes to Lumi's renderer.
Both browsers must show pairing-screen pixels above the native code field in
both the canvas and viewport screenshots, without graphics recovery. The check
also verifies the active native image against each loader, shared memory, reload
and `?renderer=copy-free`. Firefox also starts with `Atomics.waitAsync` disabled and must
open the ordinary build without a retry. To run locally with Selenium 4, Pillow
and the appropriate driver, pass `firefox` or `safari` and the combined `wwwroot`
to the script. This loopback check does not pair a device.

To qualify the actual render worker, use the [two-runtime Release publish](development.md)
and pair Chrome or Firefox at `/app/` to an isolated Debug desktop. The document
should be isolated, load its versioned worker assets without navigation and
visibly draw the chat. For a WebKit trial, open the versioned entry in
`render-worker-entry.json` on the same private HTTPS origin. Check the running
renderer after each launch: `getDotnetRuntime(0).runtimeBuildInfo.wasmEnableThreads`
must be true. A fallback is not a worker pass, even when it feels as fast.
Keep WebKit opt-in until Safari passes on an actual paired iPhone.
Return from Home and Recents without a new document; kill the browser process
and reopen to check the chat, scroll
position and unsent draft. With the gateway cookie missing but the Microsoft
account still signed in, a fresh launch should restore access before starting
the paired client. A verified local runtime may start while that check runs.
If the gateway is unreachable, the cached shell should open promptly.
After first launch and after an update, compare the automatically populated
cache to `service-worker-assets.js` by URL and hash. Restart with both the network
and HTTP cache unavailable. Check the normal renderer and `?renderer=copy-free`
against the same installed service worker. Neither should request WASM from the PC.
Reconnect after an offline launch and check for updates. Refresh a paired chat
with and without a draft. Inspect the first frame and the handoff: no composer or
conversation should appear over the logo. Measure when the real messages appear,
not just the splash, runtime download or first input. Check that the real editor
retains the draft and accepts typing without sending.

For the phone's copy of the PC, check both the native app and the web app with a
synthetic PC. Nothing may be stored before the user agrees to keep chats. Then
agree, wait for the recent chats to be read ahead, and end the process rather than
closing it. Start again with the network off: the same chat, reading position and
draft should show, other kept chats should open, and an unread one should say that
it opens once the PC answers. Send must look and be unavailable. Bring the PC back
without touching the phone: the open chat should be confirmed by version instead of
downloaded, and send should light up. Turn the setting off and unpair, and check
the app's data folder (`chats`) or IndexedDB (`lumi.phone-copy.v1`) each time.
`PhoneCopyTests`, `MobileConnectionEfficiencyTests.LocalFirst.cs` and
`PhoneCopyStore.test.mjs` cover the same contract without a device.
A running page with an expired gateway session
should wait for **Sign in again** without navigating on its own. Exercise the title and model sheets,
keyboard editing, chooser cancellation and a small upload. Check that a staged
update does not reload an open page and that a live graphics failure offers
a reload to the copy-free renderer instead of automatically discarding a draft.

### Build and run

Use optimized, explicitly instrumented builds. Normal Release builds do not include
the fixture or its control endpoint. Debug builds can verify scenarios but are not
an optimized performance baseline.

```powershell
python -m pip install -r tools\mobile-smoothness\requirements.txt

# For a full-AOT reference, publish to a NEW directory. Never mix reference and candidate assets.
dotnet publish src\Lumi.Mobile.Browser\Lumi.Mobile.Browser.csproj `
  -c Release -p:LumiMobileSmoothness=true -o C:\bench\reference-pwa

python tools\mobile-smoothness\benchmark.py --platform pwa `
  --web-root C:\bench\reference-pwa\wwwroot `
  --browser-exe "C:\Program Files\Google\Chrome\Application\chrome.exe" `
  --output C:\bench\pwa-reference

# Both renderers in one site: publish the threaded runtime, then bundle it into the ordinary one.
dotnet publish src\Lumi.Mobile.Browser\Lumi.Mobile.Browser.csproj -c Release `
  -p:LumiMobileSmoothness=true -p:LumiPwaRenderWorker=true `
  --artifacts-path C:\bench\obj-worker -o C:\bench\reference-worker
dotnet publish src\Lumi.Mobile.Browser\Lumi.Mobile.Browser.csproj -c Release `
  -p:LumiMobileSmoothness=true -p:LumiPwaWorkerRoot=C:\bench\reference-worker\wwwroot `
  --artifacts-path C:\bench\obj-ordinary -o C:\bench\reference-dual

# Two builds in turns: the first time each page opens, on the threaded renderer.
python tools\mobile-smoothness\benchmark.py --platform pwa `
  --web-root C:\bench\reference-dual\wwwroot --candidate-root C:\bench\candidate-dual\wwwroot `
  --browser-exe "C:\Program Files\Google\Chrome\Application\chrome.exe" `
  --renderer threaded --first-use --repeats 5 --filter nav,settings `
  --output C:\bench\pwa-first-use

# Opening chats from a PC across a network (compare only reports with the same delays).
python tools\mobile-smoothness\benchmark.py --platform pwa `
  --web-root C:\bench\reference-pwa\wwwroot `
  --browser-exe "C:\Program Files\Google\Chrome\Application\chrome.exe" `
  --filter switch --subscription-ms 230 --transcript-ms 470 `
  --output C:\bench\pwa-reference-network

# The APK has its OWN com.lumi.mobile.smoothness package and in-memory settings.
# Use android-arm64 for a phone, android-x64 for an x64 emulator.
dotnet publish src\Lumi.Mobile.Android\Lumi.Mobile.Android.csproj `
  -c Release -f net11.0-android -r android-x64 -p:LumiMobileSmoothness=true `
  -p:AndroidSdkDirectory="$env:LOCALAPPDATA\Android\Sdk" `
  -p:JavaSdkDirectory="$env:JAVA_HOME" -o C:\bench\reference-android

python tools\mobile-smoothness\benchmark.py --platform android `
  --adb "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe" `
  --serial emulator-5554 `
  --apk C:\bench\reference-android\com.lumi.mobile.smoothness-Signed.apk `
  --output C:\bench\android-reference

python -m unittest discover -s tools\mobile-smoothness -p "test_*.py"
dotnet test tests\Lumi.Mobile.Tests\Lumi.Mobile.Tests.csproj `
  --filter "FullyQualifiedName~MobileSmoothness"
```

The driver verifies the isolated APK's package with the SDK's `aapt2` **before**
installing it, forwards a loopback-only diagnostic port, and stops only that
benchmark package afterwards. The emulator/device must already be booted and
unlocked. It does not start, reset, reconfigure or kill other emulators.
The simulator also supports `--mobile-smoothness --isolated --device "Pixel 8 Pro"`
for inspecting the shared fixture; its window is not an Android/PWA timing result.
Folded and docked-sidebar layouts are both supported. Android screenshots explicitly select
the default logical display's active physical screen; the app's native clock uses
`CLOCK_MONOTONIC`, as SurfaceFlinger's presentation timestamps do, not elapsed time including
deep sleep. This matters on a real foldable that has been running for days.

Mobile performance changes must preserve the existing glass, blur, shadows and stock Avalonia
scroll gestures. `MobileModelPickerTests` checks that reopening an unchanged picker does not
allocate in proportion to catalog size, while catalog and pin changes still update its rows.
`ChatInitialBottomTests` checks that retained transcript turns receive structural updates when
they return to the viewport. These are CPU-work and correctness checks, not proof of device FPS:
scrolling and sheet-open smoothness still need the Android benchmark on the target device.

For style ownership changes, render both the intended control and an unrelated control
with the same class. The former should keep its styling, including focus or pressed states;
the latter should keep its default styling. `ChatStyleScopeTests`, `PopulatedTemplateRenderTests`,
and Strata's `TextBoxFocusVisualTests` cover examples on desktop, mobile, and shared templates.
For deferred content, check that its controls are absent before use, as
`AWorkCardBuildsWhatItHoldsOnlyWhenOpened` does. Keep documented Strata parts in their control's template
namescope so host `/template/` overrides and `TemplateApplied` handlers still work.

Navigation regression tests also check that the pill resizes within a steady layout footprint,
its labels keep their shaped text during the glide, and only a fully covering, resting phone
drawer suppresses painting the mounted chat. Drawer movement and unfolded layouts restore it.
Hidden places bars stop requesting frames and rejoin the window's motion when shown again.
The keyboard hide/show regression pauses a glide on Jobs and Settings, checks it stops while hidden,
then verifies that dismissing the keyboard restores the selected place's highlight and label.
Strata's motion tests also check that the switch-knob bounce changes pixels without remeasuring its row.

`--filter scroll`, `--filter switch`, `--filter send`, `--filter popup`, `--filter nav`, and
`--filter composer` select
catalog prefixes (comma-separated). The default is three fresh app/browser runs
with one unmeasured warmup per action. `--repeats` cannot be less than three.
Before arming an action, setup waits up to 15 seconds for its rendered target to become
touch-reachable; a covered target fails instead of receiving replayed or synthetic input.
PWA reports also say what was on the screen and how long the app was busy. The compositor's
own frames give the first change after the tap and when nine tenths of the way to the final
picture was shown. A stall is a wait for the next UI frame, **including the first**: a slow
first open is mostly that one. The report adds how late a second tap was heard, the wait for
each typed letter, the page's own long tasks and CPU time per browser process. In a chat, the light
behind the conversation moves for up to a second and counts towards that last tenth: when a chat's
numbers look odd, look at the trace's own screenshots.

`--first-use` runs each action as the first thing done in its own fresh browser, without a
warmup; the default measures returning to it. Report the two separately: WebAssembly compiles
a function when it is first called, so they have different costs. A fresh browser also compiles
each graphics program the app draws with, which one that ran the app before has on disk: for
a returning user, first use is somewhat quicker than reported. `--candidate-root` takes a
second build and measures the two in turns, which puts whatever else the PC does on both.
It writes a report for each and `comparison.json`, where `repeatable` keeps the usual 20% limit
and `readySeparated` says every run after was quicker than every run before.

A tap here lifts its finger at once. A real one stays down for about 50 to 150 ms, and that is
when a pressed look has to show: measure it with `--hold-ms 80`, where the first change counts
from the touch. The browser treats this time differently too. Chrome puts off whatever a page
posts through its scheduler for 100 ms or until the finger lifts, so only a held finger shows all of it.

`--renderer ordinary` (the benchmark default) selects the single-threaded renderer.
`--renderer threaded` selects the render worker: **any** `workerframes` query value,
even 0, turns that off, so the default never measures it. It needs a two-runtime publish,
sends an Android user agent and Lumi's cross-origin isolation headers, and fails unless the page
ran the threaded runtime on the worker's WebGL 2 canvas. Its app runs outside the browser's main
thread, so read UI stalls, page long tasks and rendered frames separately. A long stall there can
be two shorter ones: while the worker is still drawing a frame, Avalonia lays out the next one
without calling the page's frame callback, and a tap can get in between. It is still Chrome on
a PC's processor and GPU, not a phone.

The PWA uses an actual headed browser surface with a fixed 390 × 844 CSS/DIP
app viewport, not emulated browser DPR. `--width`, `--height`, and an optional
native Chromium `--dpr` override select a form factor. `--workerframes 1` exercises
bitmap worker presentation separately from the benchmark's ordinary-renderer default.
`--cpu-rate 2` applies Chromium's 2× CPU slowdown **after** startup to stress
main-thread work. This isn't a particular phone's CPU. The measured viewport
identity includes the slowdown and the renderer where the browser exposes it.
`--workerframes clock` (URL: `?workerframes=clock`) keeps the worker clock,
touch resampling and retained drawing buffer, but presents the WebGL canvas
directly without copying it to the worker. This is the fallback for the bundled
render worker on Android Chromium. Desktop Chromium and compatible Firefox also use the bundled
render worker, but fall back to ordinary rendering without the Android clock.
`workerframes=0` disables both worker paths.
`--refresh-hz`
can require a known refresh mode instead of silently accepting a different one.
PWA trials also record `controlAndCanvasReadyMs`: cold app navigation until its diagnostic
channel and canvas geometry are ready. Each trial uses a fresh browser profile and uncompressed
localhost assets; this is not browser-process startup, first visible paint, or mobile-network
download time. Compare published Brotli asset sizes separately from that local loading metric.
Adjacent UI observations with the same clock timestamp are coalesced into one instant
(the latest state), never counted as extra frames. Reports keep the raw observations and
`coalescedUiSamples`; backwards timestamps and insufficient distinct samples still fail.

### What the numbers mean

- **Input to content ready:** the real touch's arrival in the app to the first
  frame opportunity where the intended destination has valid layout/content.
  It includes the normal loading path, not the setup. It is **not hardware
  input-to-photon latency**; scanout, touch-controller delay and pixel response
  require an external camera or platform presentation trace with content correlation.
- **Content frame gaps:** `contentOffset` tracks the on-screen displacement of a
  visible transcript turn between UI frame opportunities, switching anchors after
  measuring each step. It drives scroll latency, travel, cadence and settling.
  A layout correction above the reader can change the raw `offset` without
  moving any words. Chat and model lists use their scroll offsets. A busy UI
  cannot look smooth merely because an unrelated glow
  keeps drawing. `rateHz` is intervals divided by elapsed seconds for the channel
  in question. Only for scroll actions is the content channel the rate of moving
  updates; on taps it records UI opportunities. Scrolling also records travel and
  the unbuilt fraction of the viewport clear of the floating bars
  (p95, maximum and time-weighted exposure); a short blank interval cannot disappear
  simply because it occupies less than five percent of the samples.
- **Send motion:** `inputToReadyMs` is the optimistic bubble, not the scripted reply.
  `historyShift` tracks the previous answer's bottom on screen, subtracting the
  moving keyboard/safe area. `historyOvershootDip` is its largest reversal after
  moving up. `largestHistoryStepDip` includes intentional space for new rows too.
  `tailError` and `bubbleBottom` are relative to the reading edge above the
  composer. `sendMotion` reports peak absolute tail error, downward backtracking
  over one DIP, missing bubble samples after its first appearance, and replacements
  of its visual host. These are layout samples, not compositor-only transforms.
  A raw offset can change by a whole page while the same words stay still.
- **Composer/keyboard:** real touch to the first UI frame observing editor focus,
  native IME request and the
  OS-reported keyboard inset are separate timings. The latter is not the first
  visible keyboard pixel or a measurement of the keyboard service's animation.
  Composer readiness additionally waits for the inset animation to settle and
  verifies that the laid-out composer is above the keyboard; the first tiny
  inset is not misreported as a fully ready keyboard/composer.
  A desktop-hosted PWA has no soft keyboard: its focus latency is measured, while
  keyboard timings are explicitly unavailable. Android must actually request and
  report an open keyboard or the action fails; hardware-keyboard-only runs do not pass.
- **Rendered output:** Android's actual presentation timestamps for the exact
  Avalonia SurfaceView, collected from SurfaceFlinger; PWA WebGL command batches
  and the headed browser's compositor swaps are separate channels. Neither a
  JavaScript/worker clock nor a GL call count alone is called physical-panel FPS.
  A discrete action with only one redraw has no frame-cadence statistic, not
  a fictitious zero. Continuous scrolling requires multiple rendered frames.
- **Refresh-relative pacing:** gaps, missed-refresh estimates, over-50-ms hitches,
  and excess-gap time accompany readiness, not just average FPS. Raw timestamp
  samples, per-action JSON, native surface dumps/browser traces and before/after
  content screenshots are retained, including failures.

The PWA calibrates its clock on a separate visible animation before loading Lumi,
checks actual canvas/DPR geometry, and rejects hidden/throttled runs. Android
requires one unambiguous app surface and rejects a changed refresh mode or an
incomplete/wrapped frame collector. Both verify that the gesture changed real
content, preserve production paging, and run a **known 120-ms stall**: recorded
frame gaps must span its exact injected interval. Missing input, missing frames,
unreachable controls, incorrect destinations, timeout, malformed output, or
changed build bytes produce incomplete evidence, never a pass.
Android rejects a polling gap long enough for SurfaceFlinger's 128-frame history
to wrap. A disconnected/invalid loopback diagnostic request is logged and closed
without disabling the controller for the next run.

### Comparing changes

Freeze a reference build **with the same harness** before optimizing. Use the same
device, browser binary/version, viewport, scale, renderer, refresh mode, fixture,
warmups and categories, without concurrent builds/tests or another workload.
Repeat reference/candidate runs in alternating order when quantifying a gain;
do not compare desktop-browser rates directly with phone/emulator rates.

```powershell
python tools\mobile-smoothness\benchmark.py `
  --compare C:\bench\pwa-reference\report.json C:\bench\pwa-candidate\report.json `
  --output C:\bench\comparison
```

The report retains repeatability separately from completion: per-scenario
content-gap p95 spread exceeding 20% is noisy, not a certified improvement.
Discrete actions also require repeatable input-to-ready latency; regular frame
opportunities alone cannot certify highly variable chat switching or keyboard opening.
For sends, the range of each motion measure must be within 20% of its median
or one DIP of layout rounding, whichever is larger. Missing bubble frames and
replacements must match exactly. `unstableSendMetricsByScenario` identifies
inconsistent measures; `comparison.json` includes worst cases as well as medians.
Per-action repeatability is retained alongside the overall result.
Comparisons reject incomplete evidence, mismatched collectors/environments and
unstable runs. **Exit 0** is a complete, repeatable run; **1** is incomplete or
invalid evidence; **3** is a completed but non-repeatable run. Keep failed/noisy
controls rather than selecting the fastest trial or relaxing the threshold.
This host-sensitive development benchmark is not a new required PR/release gate.
Fixture/build configuration comes from the app that actually ran, not a driver
label. Warmup settings, geometry, runtime identity and refresh cadence must agree
across every trial, not only the first. The visible-motion, send, switch and
conditional read observations require the v12 fixture on both builds. Freeze new matching
references rather than comparing older reports to the new collector.

Touch moves may be coalesced while the UI is busy. The driver requires a real
scroll gesture and sufficient travel, not an artificially high delivered-move
count that would reject the very stalls being measured. The known stall is
injected after sampled gesture activity begins, and verified against its exact
frame interval.

## Gemini provider routing

The Gemini provider regressions run the bundled Copilot runtime without a live
account or paid inference:

```powershell
$env:LUMI_INTEGRATION_TESTS = '1'
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter FullyQualifiedName~GeminiProviderSessionIntegrationTests
```

They check the exact Google inference URL with and without a trailing slash,
the connection-check tool call, a resumed chat, and direct native HTTP against
a loopback server. Responses are synthetic: these checks establish routing and
session behaviour, not a particular Gemini model's availability to a real key.
The fixture includes Google tool-call thought signatures and logs the assistant
tool history sent after the tool result and after resume. It does not emulate
Google's metadata validator, so a green routing check is not a compatibility pass.

On November 13, 2026, a live check with SDK 1.0.33 and CLI 1.0.111 used a
dedicated Google Free-tier project. `gemini-3.5-flash-lite` passed the real
connection tool check, streaming, a warm follow-up, two resumes of the same
session, and another tool call after resume. The direct Google request and all
observed inference requests returned 200. In an isolated Debug Lumi profile,
the same account passed the UI's connection verification without skipping it,
then answered in a fresh chat, ran a tool, and continued the same native
session after an application restart with its earlier tool result and context.
The Copilot-hosted `gemini-4-carbon` also answered and ran a tool in a fresh
chat. These checks do not establish that every Gemini model or conversation works.

The runtime retained Google's thought signature for the immediate tool result
but omitted it from that completed exchange after resume. Google accepted that
resumed history in the live test; the missing metadata alone does not establish
that this continuation fails. Google may list a model unavailable to a project:
in the earlier free-tier check `gemini-2.5-flash` returned 404 for new users.

## Desktop transcript benchmarks

### Document geometry

`TranscriptDocument` is a per-surface DIP index, not a scroll controller. A stored exchange
occupies one band until hydrated. Its turns, like live turns, have individual slots; an edit
or roll elsewhere must not replace them. Eviction keeps only the aggregate height. Fixed
height and soft wraps sum separately, so changing the column width invalidates measured
status without scanning the document. Estimates are not proof that content is visible.
Capture a reading anchor from the visible, actually shown turns **before** a batch, and
restore it once after the batch; the decision whether to follow the tail is outside the index.
At exactly zero, Home keeps the origin even if a later exchange finishes first. Once the
reader moves a fraction of a DIP, a real visible row again takes precedence.
Keep the logical offset fractional. With layout rounding on, snap the band's translation
once at the reading area. Rounding each turn separately at half a pixel can alternate
the gaps between 7 and 9 instead of 8. Check actual adjacent bounds
(`HalfPixelScroll_MovesMeasuredTurnsTogetherWithoutChangingTheirSpacing`), not just the index.

`TranscriptViewport` is the direct logical child of the desktop shell's native scroll presenter.
Its offsets and **full** viewport are in DIPs; only paging subtracts floating chrome. Each attached
window has its own `TranscriptSurface`, index, measurements, controls and reveal. The shared
`TranscriptHistory` reads SQLite exchanges demanded by any window; `TranscriptTurns` contains
built exchanges and live turns, not the visual membership. Check `TranscriptViewport.Realized`
for mounted controls and `ShowsContent` for completed turns. Each `TranscriptTurnControl`
is the item panel, not a cache on the model. A sub-agent run uses its own turn control
inside a physical scroller. Layout prioritizes the reading area between the floating controls.
It can yield between items and parsed Markdown groups behind the opening reveal, off screen
or during a cold stored-page replacement, never publishing a partial turn's height. The
4 ms work slice (16 ms for a replacement screen) limits **starting** work: an individual
template, table or interactive block can still take longer. `LUMI_TRANSCRIPT_DEBUG=1` reports
slow slices and whether a row is still being prepared, alongside the exchange timings;
keep tracing off for matched runs. While dragging the logical
viewport's thumb, check the actual message and pointer positions: a change above the reader
**must** change the raw offset by the same amount. The rail retains the grabbed geometry until
release and applies further movement relative to the compensated offset. After release only the
thumb eases back to the current geometry; the content must not move.

`Offset` records the latest input synchronously. For a move of at least a readable page
whose middle isn't already mounted, the panel takes the newest destination behind pending
input, not a queue of views the pointer has passed. If the render thread hasn't processed
the previous replacement, the same ticket takes the latest position at the next animation
pulse before layout. A processed composition batch isn't proof of a draw. History changes
cannot promote that work ahead of input. `LayoutOffset` describes the band actually laid out.
If the new reading area is entirely in SQLite, the panel keeps the previous screen until real
data arrives or a read fails. Don't count it as an arrival: wait for `HasPendingOffset` to
clear and measure coverage.
Changing chat or losing the viewport releases pending work. A semantic jump explicitly
requests its turn, and a jump within an already measured long answer needs no new band.

The viewport requests history out to 0.65 screens on either side. It builds ahead in the
direction of movement (0.40 screens, 0.04 behind), and still measures retained rows behind
the reader. A departing idle message can supply an attached shell for a matching incoming
row **in the same window**. Across layout slices, each departing shell needs a specific
unbuilt match; there is no detached pool. Compare `Turn`, `GetHostedItem` and the bound
text, not only control identities. A transfer must not carry over Markdown, a source card,
selection, copy feedback or open work. The UI harness reports transfers separately from
new controls. The first measure of a transferred row must use the incoming body's height,
even before Avalonia's next layout pass. Fenced code is selectable immediately and can
receive colors later, without moving the selection.

### Reader intent and navigation

`ChatScrollPolicy.Generation` identifies the latest reader action in a window. A changed native
offset cancels a jump immediately; layout compensation and a nested scroller consuming the input
do not. Only reaching the actual end or explicitly going to latest resumes following. The
physical `StrataChatShell` path still has its own bottom tolerance. Verify sub-DIP motion with
`IsFollowingTail`, `HasNewContent` and `CurrentDistanceFromBottom`, not a scrollbar's rounded
edge flag.

Keyboard steps and the rail both address a `TranscriptTarget` (a turn or a stored exchange,
optionally naming a card). They, message links, quotes, form sources, search and Workspace use
`ChatView.TranscriptNavigation` to realize the destination, open any folds, bring it through
nested clips and place the message, card or matching line. The ticket covers the SQLite read
too: rapidly selecting different destinations shares the viewport's two-read limit and skips
abandoned work without canceling another window. Check the final visual Y, not just the offset.
Ctrl+F keeps cumulative hit counts per stored exchange; scrolling in and out of results doesn't
rebuild the hit list. In My Lumi, check that sent bubbles match and hidden cues and progress do not.

When switching desktop chats, compare the message's position relative to the reading line,
not the scroll offset of the whole transcript. The window keeps just a message ID and a vertical
offset. Check returning after work folds above the message or its exchange returns to storage.
Text reflow inside a message can change which words occupy that offset. New input wins over a
pending restore, and a chat left at the bottom still follows new text. Phones, and another
computer's chats in a window, come back the same way (`MobileResumePosition`), after a restart too.

The index records which subtrees contain messages, receipts or cards. A dense rail coalesces
overlapping marks for drawing only. `DenseRail_AnUndrawnMessageCanStillBePreviewedAndClicked`
checks an actual pick between painted ticks, and the 50,000-row document test measures index
work. For selection, hold the mouse still at either edge of the **uncovered** viewport. An
inner clip should scroll first, selected text should remain copyable after scrolling far away,
and Escape should release off-band controls without a further scroll.

```powershell
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj -c Debug --filter 'FullyQualifiedName~TranscriptDocumentTests|FullyQualifiedName~TranscriptViewportTests|FullyQualifiedName~ChatViewScrollBehaviorTests|FullyQualifiedName~ChatViewReplyWiringTests|FullyQualifiedName~UserMessageNavigationTests|FullyQualifiedName~CompanionHistorySearch_|FullyQualifiedName~TailRoll_MovesOlderExchangesIntoHistory' --logger 'console;verbosity=detailed'
dotnet test Strata\tests\StrataTheme.Tests\StrataTheme.Tests.csproj --filter 'FullyQualifiedName~StrataChatShell|FullyQualifiedName~ChatScrollPolicy|FullyQualifiedName~StrataTextSelection|FullyQualifiedName~StrataTranscriptRail|FullyQualifiedName~StrataMarkdownReattachRebuild'
```

The independent list and range oracles check randomized splices, position lookups and
resizes. The Debug tests also bound tree visits (search steps and aggregate repairs) for
1,000 and 50,000 exchanges and repeated ordered tail rolls. They measure index work,
not frame timing, native resource release or the cost of creating views.

### Sealed profiles

[Prepare and keep both sealed profiles](../tools/memory/README.md#sealed-transcript-workloads).
Build Debug once per revision (`dotnet build src\Lumi\Lumi.csproj -c Debug`) and archive its
**whole** output directory, including Strata and native dependencies. Use the same machine,
screen, scale, theme, build configuration and flags. Run one headed workload at a time.
Example from the repository root in a fresh PowerShell session, with `$root` from preparation:

```powershell
$exe = (Get-Item src\Lumi\bin\Debug\*\win-x64\Lumi.exe).FullName
function Measure-History($kind, $label, [string[]]$options) {
    $snapshot = (Get-Item "$root\$kind\*\profile\Lumi").FullName
    $run = Join-Path $root ("$label-" + [guid]::NewGuid().ToString('N'))
    pwsh tools\memory\Test-LumiMemory.ps1 -PrepareOnly -SnapshotPath $snapshot -OutputRoot $run
    if ($LASTEXITCODE) { throw 'Snapshot validation failed' }
    $env:LUMI_APPDATA_DIR = (Get-Item "$run\*\profile").FullName
    $env:COPILOT_HOME = Join-Path $env:LUMI_APPDATA_DIR 'Lumi\copilot-home'
    & $exe --no-background-jobs --history-harness --history-label $label --history-output "$run\report.json" @options | Out-Host
    if ($LASTEXITCODE) { throw "Check $run\report.json (exit $LASTEXITCODE)" }
}
Measure-History Everyday fidelity-small @('--history-fidelity','--history-top','5')
Measure-History Huge fidelity-large @('--history-fidelity','--history-top','5')
$ids = '00000000-0005-0001-0000-000000000001,00000000-0004-0001-0000-000000000001,00000000-0002-0001-0000-000000000001'
Measure-History Huge page @('--history-chats',$ids,'--history-scroll-steps','4')
Measure-History Huge retention @('--history-chats',$ids.Split(',')[0],'--history-scroll-steps','260','--history-passes','3')
Measure-History Huge strokes @('--history-chats',$ids,'--history-touchpad','--history-gestures','3')
Measure-History Huge continuous @('--history-chats',$ids,'--history-continuous','--history-gestures','3')
foreach ($streams in 0,3) {
    $env:LUMI_APPDATA_DIR = Join-Path $root ("ui-$streams-" + [guid]::NewGuid().ToString('N'))
    $env:COPILOT_HOME = Join-Path $env:LUMI_APPDATA_DIR 'Lumi\copilot-home'
    & $exe --no-background-jobs --ui-perf-harness --ui-perf-filter 'chat-open,chat-switch,transcript-scroll' `
        --ui-perf-running-chats $streams --ui-perf-output "$env:LUMI_APPDATA_DIR\report.json" | Out-Host
    if ($LASTEXITCODE) { throw "UI run failed: $LASTEXITCODE" }
}
# Opt-in only. Compare identical filter, order and streams on both builds.
$env:LUMI_APPDATA_DIR = Join-Path $root ("frames-" + [guid]::NewGuid().ToString('N'))
$env:COPILOT_HOME = Join-Path $env:LUMI_APPDATA_DIR 'Lumi\copilot-home'
& $exe --no-background-jobs --ui-perf-harness --ui-perf-filter 'chat-open,transcript-scroll,transcript-frames' `
    --ui-perf-iterations 3 --ui-perf-warmup 1 --ui-perf-running-chats 3 `
    --ui-perf-output "$env:LUMI_APPDATA_DIR\report.json" | Out-Host
if ($LASTEXITCODE) { throw "Frame run failed: $LASTEXITCODE" }
```

- History compares every stored exchange, including opened folds, and the live tail with a
  whole-chat build. It includes content digests, receipts, timestamps, tool results, sources,
  companion bubble grouping/reactions, the Agents index and Workspace rows. In fidelity mode
  the on-demand side passes through the geometry index: a cold outline plus the live tail,
  expanding and releasing one exchange at a time. `indexedTurns` counts checked builder turns;
  each nonempty band must resolve by its midpoint, and eviction must release the slots without
  moving the extent. This checks the projection, not pixel equivalence. `differentLines`
  counts all mismatched positions, not just the first one reported. A semantic mismatch
  exits 3; a failed index invariant or missing evidence exits 1.
- For timing, `openMs` is dispatcher readiness; `openSettledMs` requires the latest viewport
  covered, full transcript opacity and a rendered composition batch. Coverage is the union of populated turn bands,
  clipped to the reading area, allowing normal spacing and short documents. Missing rows,
  placeholders and unmeasurable geometry aren't content. At most 2% may remain empty at a
  settled stop (five-second deadline). This is geometry, not a test of glyphs or scanout.
- Page runs take up to six 0.85-viewport steps per `--history-scroll-steps` unit **per direction**.
  Inspect `reachedEdge`; a bounded sample isn't an end-to-end traversal. Compare `samplesOver50Ms`
  and `stallMs` together with `distanceDip` (offset changes, excluding layout compensation),
  steps and viewport height. Dispatcher starvation isn't input latency. `--history-passes N`
  (2–10, pages only) keeps each chat open for N complete round trips and fails if either
  edge isn't reached. Each entry in `passes` has both directions and their post-GC samples:
  compare mounted/active hosts, hydrated messages and exchanges, cold exchanges retaining
  a seed (`coldSeeds` should be zero), and managed and private commitment after warmup.
  These samples aren't natural-use RAM; use the sealed memory checks for that.
- Strokes use 120 Hz synthetic wheel reports with a pause for content. Continuous mode sends
  the same strokes without pauses and measures fill once per direction. A previous page
  still on screen during a seek isn't blank, but only the requested offset counts as filled.
  Check actual against
  requested travel (the legacy `Px` fields are DIPs), `unfilled`, blank share, input delay,
  callback intervals and long gaps. On a physical monitor, verify the active refresh rate
  and add e.g. `--history-refresh-hz 60` to both arms. This fixes the scoring interval;
  `observedFrameMs` is still recorded and still rejects throttling. Keep the display session,
  other visible windows and machine load comparable. Compare `motionMs` and `motionFrames`
  with `droppedFrames` (an estimate from callback gaps, not measured scanout). For each
  callback gap over 50 ms, `longFrames` reports its start, duration, reports due, how many
  of those were handled before the gap ended and their worst input delay. A callback gap
  need not be a blocked input queue. `hitTargetChanges` counts changes beneath the simulated
  pointer, **not** native hover restyles. `messageHoverEntriesDuringScroll` counts actual
  message pointer entries during motion; `unmutedHoverEntriesDuringScroll` counts those
  without both hover and tooltip suppression. Zero entries means no native hover coverage.
  `MovingViewport_ReusesOnlyOffscreenShellsAndQuietsHoverOnNewRows` drives a real pointer
  over the message template in the headless host. A throttled run has no valid dropped-frame, hitch or
  smoothness score. Even unthrottled RDP callbacks aren't evidence of physical 60/120 Hz cadence.
- The UI harness uses its own seeded workload. Chat opens and both switches in a pair include
  rendered coverage; scroll actions reset to the end before timing. Compare like-for-like
  `window`, `transcriptReadiness`, running chat counts and completed iterations, not historical
  reports that timed placeholder movement. Keep failures and raw data local.

### Interpreting transcript frames

The opt-in category adds `transcriptFrames` per measured iteration. A tiny non-interactive
adorner records an immutable layout sample on the UI thread and timestamps it when the
renderer executes the draw operation. This is not physical display presentation. Compare
the unpaced 12-jump burst (`frames-roundtrip`) with `frames-landings`, which waits for an
actual covered draw at **each** endpoint. The burst can legitimately skip obsolete targets;
the second workload cannot. `frames-scrub` feeds 96 independently timed positions at 120 Hz,
reversing halfway. `frames-live` scrolls while the displayed Markdown streams and completes;
it checks the rendered text, neighboring message identity, actions and unseen-content state.
Both paced cases require covered intermediate draws in both halves. Missing input observations
or a missing final covered draw fail the run.

- `input` times an Input-priority marker following each unpaced movement, or the delay from
  the scheduled report to its handler for paced motion. The original Background probe remains
  a **starvation** metric: work at Input priority can keep it waiting for an entire gesture.
- `drawGaps` measures time between draws including the first wait. `drawnTargets` counts
  distinct requests that reached layout and drew. `coveredTargets` and `coveredGaps` require
  fresh destinations within the 2% coverage limit, not repeat draws of the same position.
  `firstDraw` and `firstCovered` time the corresponding delivered requests from when they were
  due. `finalFillMs` is the last request's time to its first covered draw.
- `missingContentMs` integrates the fraction actually empty over the time that frame remained
  on screen. `offTargetDraws` and `offTargetMs` separately identify samples still showing
  previous geometry. A stale but filled screen is neither a blank screen nor a successful
  landing. These measures can overlap; don't add them.

## Real headed workflows

The Debug responsiveness harness (`dotnet run --project src\Lumi\Lumi.csproj -- --ui-perf-harness --ui-perf-filter navigation`)
includes first-open and repeated Jobs navigation with 24 synthetic jobs (scheduled digests
and paused watchers), rather than measuring an empty overview. Jobs builds a bounded first
page per group and fills toward the viewport while scrolling; its editor is built only when
opened. Component coverage in `ManagementPageLifetimeTests` checks that filtering keeps
this bound, all cards remain reachable, and deferred editors preserve drafts. Multi-group
coverage resumes scheduled jobs after the Paused group has fully loaded, checking that
Enabled fills independently without scrolling. Each gallery measures its own end against
the viewport, so later groups cannot suppress it and offscreen groups still stay bounded.

`navigation` opens every page for the first time and again. `page-items` opens a job, project,
skill, agent, memory and connector: for the first time, on a fresh visit to the page, and once
more. A page that builds its editor only when something opens has to win that back here.
`settings-pages` opens each page of Settings and types into its search. The report's JSON has
one value per iteration in `interactionMs`, and beside it:

- `dispatcherAvailableMs`, how long a `Background` callback posted just before the action waited:
  when the UI thread first had room for other work. It doesn't show that anything was drawn, and
  an action that paces its input can let it run before the first of it. `interactionMs` covers
  the whole action, and only `transcriptFrames` records what was drawn.
- `gcPausesMs`, how long the garbage collector stopped the app. One pause can cost more than
  the action it lands on.

The first page opened in a process also pays for code that later ones share. Compare a page
with the same pages opened before it, over several fresh starts of both builds in turns.

The headed suite starts the actual Debug application on a native desktop host.
It uses existing named controls and Avalonia button automation peers, not OS
pointer coordinates or a second implementation of the application:

| Scenario | Independent assertion |
| --- | --- |
| Navigation | Manage projects opens from the drawer; the actual Skills/Projects section buttons change the destination, and Customize remembers it. |
| Project editor | All three inputs use the actual textboxes; the saved project and the index on disk contain the name, instructions, and working directory, and the editor is no longer dirty. |
| AI Features | Every switchable feature and its persisted setting match all-on and all-off; the actual summary is checked at both transitions. Titles start on and finish off, so the live disk check and restart verify a genuinely changed preference. |
| Chat streaming | Input goes through the real composer and a real Copilot runtime. A loopback model holds a partial response until it appears in the actual transcript. |
| Deny | A native file tool cannot write while waiting; clicking Deny leaves no file. |
| Allow | Clicking Allow releases that same native tool path and writes the exact expected contents. |
| Persistence | The application's own autosave stores every completed reply while Lumi is still running. The harness never saves the chat or index after user actions. |
| Process restart | A second process opens the same isolated profile and verifies all automatic-AI flags, project/chat metadata, completed replies, file effects, and the saved transcript in the actual viewport. |

Only the model's OpenAI-compatible streaming responses are scripted. Copilot
still owns sessions, streaming events, tool execution, and native approvals.
Automatic AI features are disabled and only a loopback account/model is
configured. Unknown model requests fail the fixture. The test never sends into
an existing chat and never uses the developer's normal Lumi profile.
The only harness-initiated index save is initial fixture preparation, before the
application UI is constructed. Project/settings save assertions and the live
SQLite checkpoint are read-only observers of production saves.

Text is looked up only in the active chat's transcript. Visibility requires
positive intersection with the window and its clipping ancestors, including
the scroll viewport; a realized buffered turn below the viewport does not pass.
Interactions bring their controls into view before invoking the actual buttons
or updating text inputs. `QaUiVisibilityTests` exercises offscreen, clipped and
transparent controls, and `QaSmokeAssertionTests` rejects partial feature states
and missing, streaming, wrong-role or substring-only persisted replies.

The fixture is Debug-only and its controls do not ship in Release. The pure
options/report types are compiled in both configurations for unit testing, like
the existing UI performance report types.

Headed runs emit a screenshot for each completed scenario, JSON with expected
and executed scenario IDs, separate stdout/stderr, process IDs, architecture,
and the CI commit SHA. Missing, duplicate, failed, unexpected, or unfinished
scenarios fail the report; successful process exit alone is not sufficient.
The second launch uses a separate process ID and cannot seed a replacement
transcript. Timeouts are failures, not skips.

A third launch uses a different fresh profile with `AutoSaveChats=false`. It
must complete the same preceding UI scenarios but fail **only** the live
persistence checkpoint. The driver checks the exact case set, exit status,
failure location and autosave diagnostic; arbitrary failures do not pass this
control. Its nonzero application exit and `complete:false` report are expected,
and the parent summary records `expectedFailure: persist-checkpoint`. If a
future harness saves the transcript itself, that negative launch goes green
and the overall QA command fails. This oracle check runs in Extended UI QA,
not in the merge gate.

## GitHub Actions

`pr-validation.yml` keeps the existing required **Validate** check, solution
builds, Strata validation, Android APK build, PWA publish/JavaScript checks, and
platform-sensitive runtime checks. It runs CoreQA and native CLI/voice packaging
and update-channel checks on Windows x64/ARM64, Linux x64/ARM64, macOS Apple
Silicon, and macOS Intel. ARM64 uses `windows-11-arm` and `ubuntu-24.04-arm`
native runners. The longer Windows desktop batches and
complete mobile suite run nightly, or via **Run workflow > full_suite**.
The end-to-end connector suite runs separately on the same Windows lanes and
publishes `connectors.trx` alongside the other results.
This removes account/native/animation-sensitive tests from the ordinary PR
critical path without deleting their broader coverage.
After a successful build, independent test steps still run if another suite
fails, so the same run reports CoreQA, packaging and platform-specific results.
Any failed suite still fails the required **Validate** check.

The Copilot SDK checks the native runtime against the release's SHA-256 manifest.
CoreQA exercises the desktop download task against loopback servers, including
expired redirects, permanent errors and a deadline shared across retries.
The packaging tests start the runtime, check protocol 4 and begin and
cancel both sign-in methods without contacting GitHub. Requesting an actual
device code is a separate opt-in integration test (`LUMI_INTEGRATION_TESTS=1`);
it cancels the flow without authorizing an account.
Tests and headed UI actions themselves are never retried to obtain a pass.
Scroll-position regressions settle the chat-open reveal before capturing their
baseline, rather than relaxing their viewport-preservation assertions.
The browser cookie-reset check waits for the document to observe the completed
native-store deletion; it never repeats the clearing action.
The browser's focus-restoration regression runs the actual generated type/fill/
clear setter immediately before scrolling, and requires the offset to remain
after four rendering opportunities rather than accepting one transient sample.
It also checks blur validation, exact field values, type-then-Enter, page-managed
focus and the initial reveal of an offscreen input, including a nested scroller.
Editing first reveals the field with nearest-edge scrolling, then focuses it
without implicit scrolling; restoring focus also suppresses implicit scrolling.
The Strata image-viewer cancellation check waits for asynchronous cleanup to
return its semaphore permits before asserting that none remain in use.

`browser-native-validation.yml` is displayed as **Extended UI QA**. It runs
nightly and on manual dispatch on all six native desktop targets. Each job runs
the headed workflows/restart check, then the existing real native-browser,
docking, screenshot, platform-contract, and Windows WebView2 checks. It is
deliberately separate from the PR **Validate** dependency graph: a graphics
runner problem or a broad QA finding is reported, not hidden with
`continue-on-error`, and does not unnecessarily block an unrelated merge.

Both workflows publish desktop QA evidence after a successful build, even if a
test fails. A failed build skips test artifact uploads because no tests ran.
The QA runner writes an Actions job summary, and UI artifacts explicitly omit
the isolated profile directory.

The **Release** workflow calls this same Extended UI QA workflow at the release
commit, in parallel with the PWA and Android builds. All six native targets
must pass before `create-release` creates the draft release; final
publication also depends explicitly on that QA result. Failures, cancellations
and timeouts cannot be bypassed by a successful packaging job. Dry runs include
the same gate but never sign/publish a desktop release. QA receives only a
read-only repository token, not the release-signing secrets. Each release
passes a unique concurrency group, so nightly/manual QA and other release runs
cannot cancel its checks.

Windows packages cross-publish `win-x64` and `win-arm64` on the existing x64
signing host; Linux packages build natively for `linux-x64` and `linux-arm64`.
Each uses an explicit Velopack runtime and a distinct channel. Existing x64
feeds remain `win` and `linux`; ARM64 uses `win-arm64` and `linux-arm64`.
macOS retains `osx-arm64` and `osx-x64`. All desktop uploads merge onto the one
pre-created draft, and publication waits for every architecture. Dry-run
artifact names include the runtime identifier so packages cannot overwrite one
another.

To exercise a candidate branch before merging:

```powershell
gh workflow run pr-validation.yml --ref <branch>
gh workflow run browser-native-validation.yml --ref <branch>
gh workflow run release.yml --ref <branch> -f version=1.0.0 -f dry_run=true
```

Schedules run the default branch. An extended workflow result is not a
release-package certification: this suite tests a headed Debug app, not the
installer or a signed/trimmed artifact. Android currently has build, protocol,
and client coverage; there is no claim of Android device/emulator UI coverage.
PWA merge checks cover the profiled publish, fixture replays and JavaScript
contracts. Browser automation does not replace paired phone, offline or resume checks.

For changes to rich-reply parsing, open a synthetic chat in the **Release AOT** PWA in both
the default Android renderer and `?renderer=copy-free`. Include an incomplete card that finishes
normally and a completed reply containing a malformed card. Check that the surrounding text
appears and that typing a draft and reopening the chat restores it. A still-visible canvas or a
passing desktop parser test does not prove the WebAssembly UI survived a parsing error.
For crash recovery, stop the runtime in an **isolated** browser fixture with a saved draft.
Retry the same failure twice: neither failure should cause a navigation on its own. **Back to
chats** must not request the failed transcript, even if the desktop still has it selected;
choosing the chat explicitly should restore the saved draft without sending it.

Microphone capture, hardware/OS permission prompts, and real-device or packaged
upgrade testing remain separate coverage gaps. Live model/agent assessments
are not merge gates and are not used as substitutes for coded assertions.

## Maintaining coverage

Add a focused regression beside its existing component tests. Mark a method or
an entirely portable, deterministic fixture with `[Trait("Category", "CoreQA")]`
only when it is safe without accounts or special host state, and register its
fully qualified method name in `tools\qa-core-coverage.json`. Adding/removing/
renaming a selected method or changing its category requires reviewing that
catalog too; changing theory arguments does not. Do not move a
flaky test into CoreQA or add retries to make a gate green. Keep native/Skia
dispatcher tests in their existing isolated processes.

Headless pointer tests must flush window layout before locating generated list
containers and measuring click coordinates. Draining dispatcher queues alone
does not guarantee that the next layout pass has realized those containers.
Tests that select a checkout wait for that selection's automatic Git refresh;
starting a duplicate refresh can leave native Git processes using the fixture
directory during cleanup.

Add headed scenarios in `QaSmokeHarness`, register their IDs in
`QaSmokeReport.ScenarioIds`, and assert outcomes rather than incidental control
positions, model prose, or elapsed time. Use a named control or an existing
automation peer. Changes to the scenario/report contract have focused tests in
`QaSmokeContractTests`; incomplete evidence must keep failing.
