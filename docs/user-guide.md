# Feature and usage reference

[Back to the README](../README.md) | [Contributing](../CONTRIBUTING.md) | [Development reference](development.md)

**Version scope:** this guide describes the `main` branch, including work not yet
in a public release. The [latest release notes](https://github.com/adirh3/Lumi/releases/latest),
not this branch's feature descriptions, identify what is available in the
published download.

Quick links: [AI accounts](#ai-accounts), [voice input](#voice-input),
[connectors](#customize-and-discover), [mobile](#mobile-conversations),
[Dev Tunnels](#private-mobile-web-app-with-microsoft-dev-tunnels),
[tool approvals](#tool-approvals).

## Features

- **AI accounts** — GitHub Copilot is the default. Use its agent with a ChatGPT Plus or Pro plan, OpenRouter, Poe, API credits or local models. Or connect Claude Code, Google Antigravity for Gemini, Grok Build (Cursor) or another compatible agent to run chats with its own account.

- **Streaming chat** — Real-time streamed responses with tool call visualization, reasoning display, and typing indicators
- **Separate chat windows** — Open a chat in its own window from its title menu or the sidebar's right-click menu. Separate windows use the main window's glass chat surface and full header: title, context, running work, coding checkout and Workspace controls. An open browser follows the chat into its new window; one you closed stays closed. Rename, pin, tag and move the chat there; renaming and worktree-deletion choices stay in that window. Forking a chat or managing tags opens the main window.
- **Result-first replies** — While Lumi works, its two latest progress updates stay in view, without the answer's actions, model and time. Older updates and finished steps fold into **Earlier work**, even when you reopen a running chat. Once the answer arrives, the updates fold with the rest of the work (tool calls, loaded skills, answered questions, finished agents) into one "Worked for 1m 42s" row above it, where they read in a quieter gray, while a plan card stays in view. Reading or managing another chat appears alongside the other tool calls, without a separate chat chip. A turn that ends without an answer folds its work the same way but keeps its last update in view. Open the row to see every step in order: it glides open (unless animations are off), and long work scrolls inside a bounded area that builds its steps a screen ahead as you scroll, so even hours of work open at once; in-chat search and reply jumps open it for you. Lumi tells updates from answers using the model's own labels (GPT) or the tool calls a message started (other models), and older chats read the same evidence from their history: a message followed by tool calls or by a later message was an update, so a turn stopped mid-work never shows its last update as the answer
  You don’t have to stay in a chat for its work to fold. Reasoning closes when it finishes streaming, and a plan row Lumi held open closes when the turn ends. Background commands can stay visible past the answer and fold when they finish. Finishing work doesn't close details you opened to inspect.
- **Reply actions** — A compact footer below each answer groups its model name with copy, Share prompt, reply, and a more-actions menu for formatted copying and branching. The quiet actions stay discoverable without moving the answer; hovering over its timestamp shows the full date, time, and UTC offset. Missing snippet models use the recorded model for that turn; genuinely missing historical metadata is marked "Model not recorded" rather than guessed from the current model picker
- **Select and copy** — Drag across paragraphs, lists, tables, code and adjacent messages, with edge scrolling and Shift-click extension. Right-click keeps the selection highlighted. Ctrl+C (Cmd+C on macOS) supplies both readable text and rich formatting; the context menu has one **Copy as** group for Plain text, Markdown and Rich text, each copying the selection or the message when nothing is selected. The footer's copy button always copies its whole message, and **Select message** / Ctrl+A selects that message. On desktop and mobile, **Copy** at the top of a quoted draft copies just that draft as plain text, without the quote markers. Cards, comparisons, charts, confidence, sources and interactive blocks become ordinary headings, lists and tables with current values instead of raw widget JSON; Markdown keeps Mermaid fences, while rich copying includes the rendered diagram when available. File and skill context still travels when pasted into Lumi
- **Reply to** — Ask about a specific part of an answer: select any words in Lumi's reply and tap the floating **Reply** pill (or hover a message and choose **Reply**). The quote rides along above your message, and clicking it jumps back to the highlighted source
- **Ask Lumi** — Open the chat title and choose **Ask Lumi**, or select words in an answer and choose **Ask** (long-press on a phone). On desktop, including when viewing another computer, you can also right-click selected text, a message, a table or empty space. You can ask while Lumi is still writing without interrupting the reply. The down chevron minimizes the side chat to an **Ask Lumi** button that brings back your questions and draft. Closing it (× or Esc) or switching chats clears it. On a phone or another computer, the connected PC answers using its **AI Features** settings. It must support Ask Lumi and have confirmed the open chat.
- **Comments** — Note several parts of an answer at once: select words in Lumi's reply and choose **Comment** beside **Reply**, then write your note right there (**Enter** saves, **Shift+Enter** starts a new line, **Esc** cancels). Commented words stay highlighted; click them to change or remove the note. Your comments gather above the message box as "2 comments · Sent with your next message", where you can change any of them in place, remove one, clear them all or click an excerpt to jump back to it. They all go with your next message, even when you type nothing else
- **Glass composer** — The composer is a floating glass card over a pane of clear frost the width of the conversation: messages blur softly as they slide beneath it, and nothing else changes as you scroll. No tinted band switches on, nothing peeks out beside it, and Lumi's glow always shines through. Focusing it draws Lumi's Strata line under what you write. **+** holds everything a message can bring in: files and photos, your three most recent chats (or **All chats**), skills, agents, connectors and a project. **Skills** and **Connectors** stay one click away beside it. **+ → Agents** lists your agents; the one you choose answers and shows as a chip. The microphone beside send dictates, and the send button stops Lumi while it works. Chats you bring in are read when you send (their recent messages) and show as pills on your message that open the chat; type `#` for chats and files, `/` for skills or `@` for agents without leaving the keyboard. Start a line with `1.` or `-` and each new line (**Shift+Enter**) goes on with the list, numbering it for you; a new line on an empty item ends it
- **Agents** — Create custom agent personas with their own system prompts, skills, and tools
- **Sub-agent status** — When you reopen a chat, Lumi checks Copilot's records for work that still looks active. If there is no matching live task or recorded outcome, its badge shows **Stopped** without recording a cancellation. A confirmed outcome can replace that badge later. Opening the chat never starts or restarts work. Paired phones use **Stopped** for interrupted, idle, or unverified runs.
- **Skills** — Reusable capability definitions in markdown that teach the assistant new abilities
- **Customize & Discover** — One place to set up agents, skills, connectors (MCP servers) and projects, plus Discover: browse and install GitHub Copilot plugins from plugin marketplaces and add connectors from MCP registries
- **Sharing** — Share reusable prompts, skills, agents and MCP servers as readable files or compact chat codes; preview what travels, personalize prompts for your own setup, and review capabilities before importing
- **Projects** — Organize chats with custom instructions that shape Lumi's behavior; switch between them from the project switcher at the top of the chat list and set them up in Customize → Projects. Coding projects can optionally update their default branch once daily, including nested submodules at the exact commits recorded by the project (not their latest branch tips). Uncommitted files, staged submodule changes, and unrecorded local submodule commits block automatic updates; already-current branches can still initialize or repair their submodule checkouts
- **Memories** — Persistent facts extracted from conversations, remembered across all sessions; review and edit them in Settings → Memories
- **Briefs** — Each night Lumi reads the day's chats, writes down where each project stands and tidies its memories; every new chat in a project starts with its brief, so it picks up where the earlier ones left off, and offers the plans it holds as starters under **For you**. Read, correct or clear them in Settings → Memories, where they're a group of their own, or open one from its project's page
- **New chat ideas** — A new chat greets you with ideas in tabs: **For you** (your project's plans, the starters you keep coming back to, and a few for the time of day) and categories such as Plan, Shop, Learn, Write, Money and Code, six in each, always in the same place. A starter fills in the composer instead of sending, with its blanks (like *[where?]*) ready to type over; Tab moves to the next. Your starters sit on the composer: **Just chat** and the projects and agents you start chats in most, which start on your default model (so a new model reaches them by itself), after the ones you keep. Keep one, or the setup you picked with the pin on its dashed capsule, or make one with **+**: the card a kept starter has, filled from your chat, where you choose where it starts (Just chat, a project or an agent), its worktree, a model and effort of its own if you like, a name and an icon (say, *UI dev*: Lumi in a worktree on Opus), then **Add starter**, without changing your chat; one project can have several. Right-click a starter, or use its **⋯**, to keep, rename, change or stop suggesting it; a kept one's model and its effort are chosen as in the composer's model picker. When they outgrow the composer, the rest gather into a stack whose shelf unfolds them, with **+** at its end; the starters you keep always hold their places on the row, and when the starter your chat uses is in the stack, the stack lights up. Chats waiting on you gather in one quiet capsule at the top. Your phone's new chat offers the same ideas and setups, made for touch ([details](#mobile-conversations))
- **Background AI model** — One configurable model for internal AI helpers, with cost-first Auto selection independent of chat and job models
- **Context awareness** — Lumi assembles context from the active project and its brief, agent, time of day, user name, skills, and memories into every interaction
- **System tray** — Minimize to tray with global hotkey for instant access. On macOS, clicking the Dock icon or opening Lumi again restores the hidden window and keeps the current chat, draft, and maximized or full-screen state. Quit and operating-system shutdown still exit normally when minimize-to-tray is enabled.
- **Charts** — Inline interactive charts (line, bar, donut, pie) rendered in chat. Point at a chart, or tap it on a phone, to read its values; its quiet toolbar switches it to a table, copies its data or opens it full screen
- **Image galleries** — Open an inline image and use the arrows or Left/Right keys to browse the pictures in that reply on desktop. On a phone, drag the fitted image sideways to bring the next or previous photo into view, or flick to turn the page. A small drag snaps back; a zoomed-in image pans instead. Image attachments have their own gallery within the same attachment list; other files still open normally.
- **Interactive answers** — Native forms, checklists and step-by-step guides, selectable choice cards, option explorers for researched products, stays, and plans (cards or a sortable table, filters, details, and side-by-side comparison), what-if calculators (bill split, budget, savings, loan, recipe), and practice quizzes with hints and feedback
- **MCP Apps & canvases** — Connector-provided interactive apps and Copilot canvas extensions open in Workspace, with lightweight reopen cards in the transcript. App tool calls reuse the chat's Copilot connection; canvas behavior and data stay with the extension.
- **CSV previews** — Preview CSV and TSV files as clean, themed, read-only tables with sortable/resizable columns, row search, footer stats, full-value tooltips, and row copying
- **Localization** — English, Hebrew, Spanish, Brazilian Portuguese, Simplified Chinese, German, French, Japanese, Korean, Arabic and Russian. Choose a language in Settings and restart to apply it; Hebrew and Arabic use right-to-left layouts.
- **Make it yours** — Settings → Appearance: a Light, Dark or System theme that spreads across the window from where you pick it, eight accent palettes that recolor buttons, selection, your messages, Lumi's glow and Lumi's icon in the app and the tray, the window material, text size (**Ctrl** and the mouse wheel, or **Ctrl** with **+** and **−**, change it from anywhere; **Cmd** on macOS), density and how brightly the presence glows — each shown at once in a live preview, with **Restore default look** one click away
- **Voice input** — Local, multilingual dictation on Windows, Linux and macOS: asks once before its one-time download, listens instantly with a live waveform, and shows your words as you speak
- **Desktop notifications** — Toast notifications when responses complete in the background
- **Phone notifications** — The Android app and the mobile web app hear about finished replies and questions only while you're away from the PC; tapping one opens the chat, and a finished reply offers Lumi's suggestions to send right from the notification ([details](#phone-notifications))
- **Welcome & setup** — A guided first run shows what Lumi can do, connects your AI, looks at what you work on (only the sources you allow) and sets up projects from your repositories and document folders, turns a few quick answers into memories, and ends with first tasks tailored to you. Replay it anytime from Settings → Profile → Welcome Tour
- **Visible startup** — A localized loading window appears before the main UI is built: Lumi's mark puts itself together in your accent over a slowly turning glow and keeps moving while Lumi starts (it stands still with animations off). On Windows, when Lumi opens on its welcome screen or the welcome tour, the loading window grows into Lumi's window and the mark glides into the welcome logo; minimized launches stay silent, onboarding screens are created only when needed, and Copilot connects after the first frame

### Voice input

Tap the microphone beside the send button. The first time, Lumi asks before setting voice typing up:
**Download and start** fetches the speech model that suits this computer once — Whisper
large-v3-turbo (575 MB) with a dedicated graphics card or Apple silicon, Whisper Small (191 MB)
otherwise — shows its progress and starts listening as soon as it's ready; **Not now** downloads
nothing and asks again next time. Closing the progress with the microphone keeps the download going
without listening by itself; **Cancel** stops it.

Listening starts at once — the model loads while the microphone already records, so nothing said is
lost. The composer becomes a voice bar: a breathing dot, the time, a live waveform of your voice, the
language it listens for and **✕**, and send steps aside for the microphone's **✓**. The words heard
so far appear in quiet text where they will land, and each phrase joins your draft when you pause.
Tap **✓** to finish and keep the text, press **Enter** to finish and send everything heard, or press
**Esc**/**✕** to discard the dictation and put your draft back as it was (unless you edited it
meanwhile). Dictation appends to your current draft and never sends on its own. Editing an earlier
message, switching chats or leaving the composer stops pending voice work without inserting text into
another chat.

The language pill picks what Lumi listens for, and the choice is remembered. **Auto-detect** lets the
first clear phrase of a dictation set its language, which keeps short words from being misheard as
another language and makes the live preview fast. Choosing your language avoids mixing up similar
ones (Whisper can hear Hebrew as Arabic, for example) and applies from the next words; your own
languages — Lumi's, your computer's and, on Windows, the ones you type — come first, and all 99 of
Whisper's are under **More languages**.

Lumi uses bundled SDL audio capture and Whisper speech recognition on x64 and ARM64 Windows, Linux
and macOS, and speech never leaves the computer. Whisper runs on the GPU through Vulkan on x64
Windows and Linux and through Metal on Apple silicon; elsewhere, without a Vulkan driver, or on
processors without AVX2 it runs on the processor. A pause of just over a second ends a phrase; pauses
are found relative to the room's own noise, so dictation keeps up with a quiet microphone or in a
noisy room. Before Whisper hears a phrase, a small speech detector (Silero VAD) checks that it holds
speech, so a fan, a hum or typing never turns into invented words such as "Thank you." The model and
the detector are downloaded together into `Lumi/voice` under Lumi's app-data directory and checked
against their pinned sizes and SHA-256 before they are used; a cancelled, stalled or damaged download
leaves nothing behind, a model already there keeps being used, and a model that fails to load is
removed so voice typing can be set up again. Later use works offline. No speech API key, paid speech
service, FFmpeg, or separately installed recorder is required.

Allow microphone access in your operating system's privacy settings and select the intended default
input device in sound settings. Windows needs the Microsoft Visual C++ 2022 redistributable used by
Whisper. Linux needs a working PulseAudio server (including PipeWire's compatibility service) with
`libpulse0`, or ALSA with `libasound2`/`libasound2t64`, plus `libstdc++6`, `libgomp1` and glibc 2.31
or newer; with `libvulkan1` and a Vulkan GPU driver, Whisper runs on the GPU. Both Intel and Apple
Silicon macOS packages include a microphone usage description and the hardened-runtime audio-input
entitlement. For macOS microphone permission testing, launch the packaged `.app`; `dotnet run` uses
the terminal/.NET host's privacy identity instead of Lumi's app bundle.

When something stops dictation, a card in the composer says what to do: a microphone that can't be
opened or only sends silence (muted or blocked) offers **Try again** and, on Windows and macOS,
**Microphone settings**; hearing no words, a failed download and other errors each explain
themselves. Typing instead puts the card away.

### MCP Apps and Copilot canvases

When a connector tool supplies an MCP App (`_meta.ui.resourceUri`), or the agent
opens a Copilot canvas, a card appears under that tool call and the app opens in
the Workspace (it is also listed under **Apps & canvases**). Lumi shows the app's
loading state, then the app itself, or what went wrong with **Try again**. The
header reloads the app and, for a canvas, **Close canvas** ends its instance;
closing the Workspace only hides it. A card reads **Showing** while its app is on
screen.

MCP Apps receive the tool's input and result through the standard MCP Apps
bridge, along with Lumi's theme as the standard host style variables (colors,
fonts and radii), so apps that use them match Lumi in light and dark. Refresh
buttons and app-only tools use the same connector connection. Apps can send text
messages to their chat (labelled with the app's name) and supply explicit,
bounded context for its next turn. Text tool output remains available without a
web interface.

Canvas extensions use the runtime's discovery, launch profiles, actions and
open/close events; a canvas belongs to the `open_canvas` call that opened it.
JavaScript extensions need **Node.js 20+ on PATH**. Lumi launches them with
`COPILOT_HOME` set to its own Copilot folder, where its sessions are kept, so an
extension that stores data beside the session finds it again after a restart.

A chat saves only what identifies each app and what its tool exchanged; the
interface is fetched again from the chat's session when the app opens, resuming
that session if needed. Saved cards never replay the original tool.

The viewer uses one browser profile for all apps, separate from Lumi's normal
browsing profile. MCP App HTML runs behind a different-origin sandbox with its
declared content security policy; the bridge accepts only supported, chat-scoped
operations. This isolates the interface, **not** an MCP server or extension
process. Canvas code remains executable local code and should come from a
trusted source. The desktop viewer uses WebView2 on Windows and the existing
native browser on Linux/macOS (macOS 14+). Desktop loopback canvas URLs are not
forwarded to the phone; the phone retains the ordinary tool summary.

The no-auth smoke-test fixtures are the official
[Basic Vanilla JS](https://github.com/modelcontextprotocol/ext-apps/tree/main/examples/basic-server-vanillajs)
and [System Monitor](https://github.com/modelcontextprotocol/ext-apps/tree/main/examples/system-monitor-server)
MCP Apps, and Awesome Copilot's
[Draw canvas](https://github.com/github/awesome-copilot/tree/main/extensions/draw).

The bundled bridge is built from `tools\EmbeddedApps` with `npm ci` and
`npm run build`. Its generated JavaScript and dependency license notices live in
`src\Lumi\Assets\EmbeddedApps`; ordinary .NET builds do not require npm.

### AI accounts

Open **Settings > AI & Models > AI accounts**, or use **Choose the AI behind Lumi**
during onboarding. **GitHub Copilot** is listed first. To connect another account,
choose **Add an account** and select GitHub Copilot or ChatGPT again. Each login is
listed separately. Add as many supported accounts as you need without signing out
of the ones already connected. Adding a GitHub account leaves the original account
and its allowance in place. **Use as default** sets the account for new chats.
Without a GitHub sign-in, the first connected account becomes the default so Lumi can work.

On desktop, the GitHub Copilot account shows the amount used out of the reported
allowance and when it resets (midnight UTC on the first of the month), with a link
to GitHub for billing details.
Inside a chat, open the context ring in the desktop header to see **Copilot AI
credits**. On Android or in the web app, tap the chat title to see the same
figure in Chat Details (or on My Lumi's card). This is the chat's reported GitHub
Copilot model usage, not a dollar charge, remaining allowance, or a measure of how
full the context window is. The row says when usage is partial or wasn't reported
and is hidden for chats that have only used your own accounts. Other AI accounts
and Lumi's separate background helpers aren't included.

Accounts other than GitHub Copilot are stored as endpoints with their models.
**Endpoints & models**, at the bottom of the AI accounts card, edits those same
endpoints by hand for what the guided setup doesn't ask: a base
URL, wire API, a key from an environment variable, or per-model limits. **Use only your
own accounts**, beside it, disables GitHub Copilot inference, including in chats
that are already running. It doesn't sign you out of GitHub.

**Claude** and **Gemini** run on their makers' own agents, Claude Code and Google
Antigravity, with the plan you have there. Choose **Connect**: Lumi downloads the
agent from its maker and opens its sign-in, and never sees your password. Its models
then join the model picker for new chats, with Lumi's tools, skills and connectors. If
Claude Code is already signed in on this computer, there is nothing to sign in to.
**Add an AI account > More agents** lists dozens of others, and **Your own agent** takes
any command that speaks the Agent Client Protocol (ACP).

For a **Grok or Cursor plan**, select **Grok Build (Cursor) → Connect**. Lumi downloads
the [unified CLI](https://docs.grok.com/build/whats-new) from its maker. Choose
**Grok Build** and sign in on the page it opens, or follow the link in its terminal.
Then choose one of the models it offers in a **new chat**. Its sign-in and
settings stay separate from your own CLI. Your plan determines which models are
included; [some usage costs extra](https://docs.grok.com/x-subscription/usage-limits).
**Grok API** is a separate option for developer API keys. For automatic [AI Features](#ai-features),
choose a different account. Chats already started on a legacy Cursor or Grok agent
stay on that agent.

In regular chats, Claude Code reads your personal `CLAUDE.md`, rules and user settings.
Your Claude rules can further restrict what it can do. Gemini picks up your personal
`GEMINI.md` and `AGENTS.md`, rules and skills from `.gemini`. Both keep Lumi's
approvals, connectors and sub-agent controls. Lumi doesn't turn on your personal
startup hooks or import another CLI's chat history. Background AI features don't
receive these personal instructions.

If a project defines its own Antigravity connectors in `mcp_config.json` or a portable
plugin's `mcp.json`, or imports plugins through `plugins.json`, Gemini can start
connectors you didn't choose in Lumi.
Lumi names the conflicting file instead of starting Gemini there. You can still use
another agent in that folder. The same applies to project hooks in `hooks.json`:
Gemini can run those scripts without checking your approval rules, even the
rules that still apply in Full access.

A chat stays on the agent it started with, and can't run in the sandbox there. My Lumi
moves to another one with its next message, and takes its latest messages along.
Claude and Gemini can also run [AI Features](#ai-features), without a second account.
Choose a connected agent to update it, sign out, start new chats on it, or disconnect it.
Its chats stay, and go on once you connect it again. For **Your own agent**, use the
same program and arguments. If the agent can't reopen a conversation, Lumi gives it
the earlier messages with your next one.

External agents support **Stop** rather than **Pause**. If an agent can't take a
message during a reply, the message waits in the queue. Queued messages keep the
agent model and reasoning effort you chose when you sent them. You can also choose
an agent as the default for new chats from **Chat defaults** on your phone.
Switching a new draft to an agent without strategies keeps the draft and clears the strategy.

You can ask a chat to delegate to an enabled model from any of your connected
accounts. The parent keeps its selected model; the subagent can use another
account. Unique model names and deployment IDs are accepted as shorthand. If
GitHub Copilot is enabled, a bare name that matches a Copilot model refers to Copilot.
Changes to your accounts or their model lists apply before the chat's next turn.

The model picker shows just **GitHub Copilot** or **ChatGPT** when you have one
account with that provider. If you add another, the headings identify each account,
even when both offer the same model. Pick from the account you want to use in that
chat. Two chats can use different GitHub Copilot accounts at the same time.
Changing accounts in a chat takes effect on the next turn without starting a new chat.
If the selected GitHub account becomes unavailable, Lumi stops before sending and
asks you to sign in or pick another. Even if only one account remains, the picker
names it so you can choose it explicitly. Pinned models stay at the top and show their
account's name.

The picker opens with search focused: type any combination of model name, ID or
provider (for example, `opus claude` or `gpt 5.4`). Each model takes one line, with
a check on the current model and its cost (when the catalog reports one) and
context size aligned on the right; hover a row for its capabilities and its pin
button. The pin beside search shows only pinned models. One highlight follows both
the pointer and Up/Down, Enter chooses the highlighted model, Ctrl+P (⌘P on macOS)
pins or unpins it, and Escape closes the picker. Reasoning effort and context
window choices sit in a compact footer under the list; hover either for its name.
An existing chat keeps its selected model when Lumi reconnects. Lumi checks the
active named Copilot model before each new turn, including on an already-open chat.
If you pick another model during that check, Lumi checks your latest choice before sending.
If the runtime hasn't applied the selection, Lumi tries to apply it and shows an error
instead of sending on the previous model. The reply footer uses the model reported for
that reply when available.
The list only renders nearby rows and reuses unchanged contents on reopening.
Its frosted backdrop samples the pixels beneath the picker rather than redrawing
the whole window. In-window picker blur, selection behavior and the normal
platform renderer (including native window backdrops) are retained. The entrance
uses a short, subtle scale/fade rather than vertically stretching the whole menu;
visible row templates are built once, and the host refresh runs after the click.
If loading the model catalog times out at startup, a successful later picker
refresh restores the connection status and model lists on desktop and phone
without restarting active chats or resetting their model selections.

**Copilot Fusion** appears once, at the top of the GitHub Copilot section on
desktop and phone, below any pinned favorites. Select it, then use the
existing effort control to choose **Standard**, **High** or **Max**, according
to what Copilot makes available for your account. These select Copilot's native
model routing, not a concrete model's reasoning effort. Desktop, phone and
AI-feature model menus use the same grouping. Saved tier choices stay with the
chat, and choosing its Fusion row again does not reset its effort. A pin keeps
Fusion together rather than pinning each level separately. In AI Features,
**Auto** still means automatically choosing the helper model, not Fusion.
Older chats saved as **Auto** keep Copilot's reported default level. If Copilot
cannot activate a requested level, Lumi shows a warning with the level that
remains active; the reply can continue without stopping the session.
Fusion rows do not claim a fixed context size or cost multiplier because the
models used can vary. Models unavailable through Copilot's SDK cannot be enabled
by adding their names to Lumi's picker.

**Settings > AI & Models > Model > Response detail** chooses **Concise**,
**Balanced**, or **Detailed** for chat replies, with **Balanced** as the default.
The setting affects supported GPT models; other
models may ignore it. It is separate from reasoning effort and does not change
automatic AI features such as titles or follow-up suggestions. A reply already
running finishes normally; the next reply uses the new choice.

The Debug UI responsiveness harness includes a **Model picker** category:
`dotnet run --project src\Lumi\Lumi.csproj -- --ui-perf-harness --ui-perf-filter model-picker`.
It measures opening, reopening, searching and scrolling a synthetic 64-model
catalog through the real composer; reports use dispatcher latency, not
input-to-pixel timings.

**Add an AI account** opens a searchable gallery grouped by how you connect: sign
in with your account, plans and credits, developer API keys, apps on this
computer, or a custom compatible endpoint. Each connection follows the same three
steps:

1. **Account** — continue in the provider's official browser sign-in where
   available (ChatGPT, OpenRouter, Poe, NanoGPT), or open the provider's key page and paste
   a key. Local apps only need their server address.
2. **Model** — Lumi discovers models, prioritizes tool-capable and listed-free
   options, and carries the provider's context-window metadata. New lists start
   with nothing selected; explicitly choose the models you want. Refreshing keeps
   your selections, including manually added IDs. If the provider does not expose
   a model list, Lumi opens manual model entry instead.
3. **Ready** — **Connect** makes one small AI request and a read-only tool call
   through the actual Copilot runtime before saving by default. Only the first
   selected model is tested, and the request may use a little plan allowance or
   API credit. **Skip the model check** saves without that request; the result
   explicitly says model access and tool support were not verified. Local
   configuration validation and secure-key storage still apply. Skipping is
   opt-in each time you add or manage an account.

Each account row shows its billing source and default status. Select it to manage
its models, replace its key, or open usage and billing; the **⋯** menu also offers
**Use as default** and **Disconnect**. Selecting an already connected provider in
the gallery opens its existing connection instead of adding a duplicate.

For a self-hosted **Custom provider** on another machine, prefer HTTPS. If the
server only offers HTTP, select **Allow unencrypted HTTP** before discovering
models or saving the account, including when managing an existing HTTP endpoint.
HTTP does not encrypt chat content or API keys. The confirmation resets when
you change the address or reopen the dialog; it does not change the saved
endpoint or interrupt existing chats. HTTP on localhost needs no confirmation.

When a provider reports supported reasoning-effort levels and a default, Lumi
stores the levels supported by the Copilot runtime and exposes the effort selector for that model. OpenRouter's
`reasoning.supported_efforts` metadata is supported. Reasoning tokens alone do
not imply adjustable effort. For an existing connection, **Manage models >
Refresh models** updates configured models' reasoning metadata without a new
inference request or changing their selection; unreported manually configured
capabilities are retained.
The `none` effort is not offered because the runtime omits that request
field rather than forwarding an explicit off setting to the provider.

Connections include ChatGPT, OpenRouter, Poe, NanoGPT, MiniMax M Plan, Mistral, Ollama
Cloud, Microsoft Foundry, standard model APIs, and local Ollama/LM Studio. The provider cards explain
the billing source and restrictions: **Claude API** does not reuse Claude Pro/Max,
**OpenAI API** bills API credits (use **ChatGPT** for a ChatGPT plan), and **Gemini API** does not reuse Google AI
Pro/Ultra. Poe uses eligible Poe subscription/add-on points. Restricted consumer
OAuth tokens and unsupported coding-plan keys are not imported.

**Gemini API** uses Google's OpenAI-compatible Chat Completions route. Its base
URL is `https://generativelanguage.googleapis.com/v1beta/openai`, with
`/chat/completions` appended for inference; it does not use the Responses API.
For a 404, check the exact model ID and its availability to the API key's
project, not only the base URL. A valid key does not grant access to every
deprecated model; check Google's [model availability and deprecations](https://aistudio.google.com/docs/deprecations)
and retry a currently available text model from the refreshed list.

Google may list models that are unavailable to a particular project, and the
free tier has its own rate limits. The connection check verifies that the chosen
model can answer and use a tool; skipping that check does not guarantee either.

**ChatGPT** is listed right under GitHub Copilot, in the gallery and as
**Continue with ChatGPT** in AI accounts. It uses OpenAI's
[Sign in with ChatGPT for open-source apps](https://developers.openai.com/siwc/token-sharing-open-source):
approve Lumi on OpenAI's page and eligible usage counts toward your ChatGPT plan
instead of API credits, with your plan's limits; manage it at
[chatgpt.com/settings/usage](https://chatgpt.com/settings/usage), also linked from
the model picker ("Using ChatGPT plan · Manage usage"). Lumi registers itself with
your account, signs in with PKCE on a loopback address, validates OpenAI's ID token
and lists the models your plan offers. Only the rotating refresh token is saved,
in the OS credential store (required for ChatGPT). Chats reach ChatGPT through a
local bridge that adds a fresh access token, so tokens never reach the Copilot
runtime or its session files. The bridge keeps requests within the plan route's
contract (stateless and streamed, without unsupported parameters or hosted tools,
with session-affinity headers for prompt-cache reuse, and with tools in the
"responses lite" form the newest models take), completes the final response from
the streamed items, and explains plan errors such as a reached usage limit. An
expired sign-in asks you to continue with ChatGPT again; **Disconnect** also
revokes the sign-in at OpenAI.

**Microsoft Foundry** supports a resource API key or keyless Microsoft Entra ID
for chat models in onboarding and Settings. Paste the Foundry/Azure OpenAI
resource endpoint, its `/openai/v1` URL, or an Azure chat-completions deployment
URL. Lumi normalizes the address to `/openai/v1` and selects the deployment
when the URL names one. A pasted Chat Completions URL does not change the request
format: newer models can require Responses for tool calls.

For **Sign in with Microsoft**, enter the resource tenant ID and the client ID of
an approved Entra public-client desktop app configured with the `http://localhost`
redirect URI and delegated access for Foundry inference. Or select **Use Azure CLI
account** after `az login` in the resource's tenant. Personal and work accounts
both work when they are recognized in that tenant and have the resource's Azure
inference role. No API key is needed or saved. Use **Reconnect** to renew sign-in
or switch an existing Foundry connection from an API key to Entra ID without
removing its models. Lumi won't silently use a different account. Browser tokens are cached in
OS-protected storage; Azure CLI manages its own sign-in.

Lumi tries the v1 model list and shows models under the account's provider group.
You can enter the exact deployment name when listing is unavailable or catalog IDs
differ from deployment names. The selected
model/deployment is tool-call checked unless you explicitly skip verification.
Responses is the default for new Foundry connections, supporting tool calls with
reasoning on newer GPT deployments. Chat Completions remains available for other
deployments, including directly on the model step; saved request formats are
preserved. Azure resource billing applies, not Microsoft 365 Copilot.
Foundry's model list does not report reasoning-effort levels. For recognized
model IDs, Lumi uses Microsoft's documented model-specific levels; GPT-6 Luna
with Responses offers Low, Medium, High, X-High and Max. Reported or explicitly
configured effort lists take precedence. Arbitrary deployment aliases and unknown
models need their capabilities configured in **AI accounts → Endpoints & models**.
For an older connection, **Refresh list** or save it again to add known reasoning
metadata; this does not require a GitHub subscription.
GPT-6.2 Astra on Responses also gets its picker defaults on already connected
accounts: Low through Max reasoning and **Default** (272K input tokens) or
**Long context** (922K input tokens). Long requests can cost more; explicit
model limits and configured effort lists take precedence.
Entra connections are for chat inference. Foundry image generation still uses a
resource key. Azure resource browsing, Foundry Agent Service and legacy model
inference endpoints are outside this preset; existing manual BYOK remains available.

Keys are stored in Windows Credential Manager, macOS Keychain, or Linux's
libsecret credential store when available. If secure storage is unavailable,
Lumi requires explicit consent before saving a key as plaintext. Browser sign-in
users can give that consent on the model step without copying a key manually.
API keys, authorization codes, and tokens are not shown in connection errors. Disconnect
removes the local connection and stored key; removing authentication from a
connection also removes its saved OS key. Disconnect does not cancel the provider's
subscription or revoke its key remotely (a ChatGPT sign-in is the exception: it is revoked). Existing chats remain available. If the
disconnected account was the default, GitHub Copilot becomes the default again
when you are signed in and Copilot requests are allowed. Otherwise Lumi uses a
remaining enabled, unexpired external model, or leaves the default unset when no
account is ready. Onboarding personalizes its conversation and first tasks only when
an allowed GitHub account or a usable external model is connected; otherwise it uses
its built-in questions and suggestions.

Lumi never purchases credits or connects another paid provider automatically.
Default fallbacks stay within accounts you have already connected. Provider-side
paid overage and auto-reload settings still apply. A model catalog entry is not a
guarantee of paid entitlement or reliable tool use.

The **Default model** in **Settings → AI Features** controls Lumi's own AI features such as
titles, suggestions and memory processing. An explicit choice takes precedence. **Auto** uses the cheapest
usable Copilot model while GitHub is signed in, even if another account is the
chat default. Without a GitHub sign-in, or with **Use only your own accounts**
turned on, Auto uses your preferred API account model, or your default chat agent if you
don't have one and the agent supports AI features. Stale or removed connections fail
explicitly instead of sending context to GitHub; an explicit Copilot background
choice is still blocked by **Use only your own accounts**. Existing Copilot and manual
BYOK configurations remain editable under **AI accounts → Endpoints & models**.

### Image generation

Ask a chat for an image ("draw a poster for…", "make this photo look like a watercolor")
and it creates or edits one. The model decides whether you see it: an image it makes for you
appears in its reply, while images it makes only as material for other work (frames for a video,
a texture for a page) stay in its steps. Every created image shows as a thumbnail on its step,
opens in the chat's preview, and is listed in the **Library** under created files.

Chats use **GitHub Copilot's** image model whenever Copilot is signed in, whichever model the
chat itself uses; each image uses AI credits on that account. With **Use only your own
accounts** on, or without Copilot, an account that serves the OpenAI Images API creates them
instead: OpenAI, Microsoft Foundry, Gemini, xAI or a compatible custom endpoint. Lumi picks the
account's newest image model unless you choose one, and the provider bills that account. Either
way the model sees one `image_generation` tool with the same description and arguments.

**Settings → AI & Models → Image generation** turns it on or off, says what creates images
now, chooses between Copilot and your accounts, picks an account's image model, and turns on
Copilot's visible "Made with AI" mark. **Add image account** opens the account dialog at the
providers that create images and asks only about images: pick the provider, give its key (and
for Microsoft Foundry its endpoint), and Lumi lists the account's image models, or a Foundry
resource's image deployments, with the newest picked. An account can be connected for images
alone. Any account added or managed under **AI accounts** shows the same **Create images with
this account** switch when its provider can create images. A change applies to new chats and to
chats when their session next starts.

### Interactive answers

Lumi can choose a native control when it makes the next step easier. Every control shares one
calm card language: an icon tile and title, the content, and a single action row. Short status
(progress, selection count, "Needs your input") sits in a pill or beside the actions instead of
repeated footnotes.

- **Forms** collect related text, numbers, dates, selections, and preferences in one place, with
  validation before **Continue**. Short option sets become one-tap chips, numbers show their unit or
  currency inline, and dates open a calendar. A single question still uses the existing question card.
- **Checklists** save the items *you* checked, with an optional quantity or time beside each item
  and a progress ring. Set `numbered` for a **step-by-step guide**: steps are numbered and the next
  unchecked step is highlighted. **Help with the rest** (or **Help with the next step**) sends only
  the unchecked items; a user checkmark never claims that Lumi executed or verified a task.
- **Choices** are selectable cards you can **Use selected** or **Compare** (two or more). A filter
  appears for longer lists; filtering is local and does not discard selections.
- **Option explorers** hold the options Lumi researched for you — TVs, hotels, flights,
  restaurants, plans — when they share details such as price, rating, or specs. Options appear as
  picture cards, or as a table you can sort by any column when there are many without pictures.
  Pictures come from each option's link, the way a messaging app previews a link you share (or
  from a photo Lumi found); an option whose site offers no preview shows its initials instead. On
  your phone, your PC finds the pictures and sends them along, so the phone never visits those sites.
  **Filters** are built from the details: chips for short values (a panel type, a neighborhood),
  **Must have** chips for features, and sliders such as *Up to $1,500* or *4.5 and up*; search
  narrows them further. Open an option for its photo, summary, pros and cons, and full details, and
  step through options with the arrows (or the arrow keys). Tap **+** on up to four options to
  **Compare** them side by side: the best value in each row is marked and a short bar shows where
  each one stands, and **Only differences** hides the rows they share. **Continue with selected**
  and **Help me decide** send your picks to Lumi; when your filters leave two or fewer options,
  **Find more like these** asks Lumi to research more that match them. Views, filters, sort, and
  picks are saved with the answer; they are never a purchase or a booking.
- **Calculators** recalculate locally with a headline result: bill splitting, a monthly budget with
  an allocation bar, savings projections with a growth chart, a fixed-rate **loan/mortgage**
  payment with its principal/interest split, and recipe quantities in kitchen-friendly fractions.
  **Use these numbers** sends the inputs and computed results. Savings and loan figures are
  illustrative and exclude taxes, fees, insurance, and inflation.
- **Quizzes** save answers, revealed hints, checked feedback, and position; options turn green or
  red when checked and a score summary appears at the end. **Discuss results** submits the
  completed quiz; checking answers does not make a model call.

Meaningful edits are saved with their original answer and survive reopening or restarting.
When the task needs input before it can proceed, **Request Input** (`ask_input`) presents a form
or shortlist marked **Needs your input** and waits. Submitting returns the inputs to the **same
task as a tool result**, without a new user message; the card then collapses to a one-line
summary marked **Sent**, with **View inputs** for the exact values. **Cancel** ends it gracefully;
Stop, session loss, and restart expire the request, which keeps a summary of the draft but cannot
silently start a new task.

Actions on a completed answer start a new turn, shown as a **compact action receipt**: a
right-aligned bubble in your message color with an icon for the action, a short summary, and
**View inputs** for the exact submitted snapshot. Beneath it, **Show original** jumps to the source
control and a quiet status shows *Working…*, *Needs attention*, or *Stopped* (nothing once the
reply is ready). Later source edits never rewrite that snapshot. Status is not a claim that an
external purchase, booking, or background task succeeded. Forks retain the snapshot with correct
source links and do not inherit live work.

Only explicit action buttons submit input, through the existing chat/tool flow.
They do not consume an unrelated composer draft or authorize purchases, messages, or destructive
changes. Actions wait while the assistant is busy or paused; local exploration remains available.
Desktop and mobile share the controls. Touch forms use larger targets and bottom-sheet choices;
older desktop hosts remain usable for local previews but cannot save or submit the new interactions.

The LLM-facing schemas and selection guidance live in `SystemPromptBuilder`. Native JSON fences
are `form`, `checklist`, `results`, `calculator`, `quiz`, and `explorer`, with a stable `id` unique
within the answer. Definitions are declarative; arbitrary scripts or formula execution are not
supported. Malformed completed definitions show an explicit error and their source rather than
silently becoming an empty response.

For isolated Debug inspection, run
`dotnet run --project src\Lumi\Lumi.csproj -- --debug-interactive-controls`.
The UI Lab creates synthetic control and action-receipt chats in the harness's isolated data directory, never in normal
history. Reuse that `LUMI_APPDATA_DIR` to verify state across a restart.

### CSV file previews

Choose **Preview** on a CSV attachment or file in the Workspace/Library to open a
spreadsheet-style table. Column headers stay visible while scrolling; row numbers
stay pinned and keep their original record positions when filtering or sorting.
Click a header to sort (numeric columns sort numerically), drag its edge to resize,
and search across every cell. Row/column counts and separator information sit beneath
the table. For files without column names, right-click the table and choose **Use
first row as data**; the same menu switches back to using the first row as headers.
Hover a cell to see its full value; select rows and press **Ctrl+C** (**Cmd+C** on
macOS) to copy them with headers.

Comma, semicolon, tab, and pipe separators are detected automatically, including
Excel's `sep=` directive. Quoted separators, escaped quotes, multiline fields,
empty cells, and Unicode BOMs are supported. TSV files use tabs. Like other text
previews, the viewer reads at most 100,000 characters; large files show a notice
and only complete records, never a misleading partial row. **Refresh** reloads
the file, and **Open** still opens it in its default app. Previewing never edits
the source file.

### Navigation

The bar at the bottom of the sidebar has five places: **Chats**, **Library**, **Jobs**, **Customize**
and **Settings** (`Ctrl+1`–`Ctrl+5`, `⌘1`–`⌘5` on macOS; `Ctrl+,` / `⌘,` also opens Settings). The open
place is highlighted and named when the sidebar is wide enough; a narrower sidebar shows icons only,
and the collapsed sidebar shows the same places as a rail.
Only the translucent navigation pill blurs the chats beneath its rounded bounds; around it they stay
sharp and fade out toward the sidebar's bottom edge. There is enough space at the end of the list to
bring the last chat fully above the navigation.

Mouse **Back** and **Forward** (also `Alt+Left` / `Alt+Right` or the keyboard's browser keys)
follow navigation throughout the desktop app: chats and project filters, the places in the bar,
Settings pages, Customize editors, Memories categories and details, Discover lists and details,
Library filters and previews, and Jobs. A new destination replaces forward history; deleted items
are skipped. History keeps the latest 200 destinations rather than retaining every visit throughout
a long session. These navigate pages, not undo edits. The embedded browser keeps its own history.

If you open an existing conversation while drafting in **New Chat**, **New Chat** or **Back**
brings your text, attachments and referenced chats back in the same window, separate from the
conversation's draft.

On desktop, switching back to a chat in the same window returns you to your place in the message.
Leave a chat at the bottom to keep following new messages.

**Keyboard navigation in Chats.** Press **F6** to cycle between the chat list, conversation, and
message box; **Shift+F6** goes the other way. Hidden areas are skipped. In the list, **↑/↓** move
across date groups and **Home/End** move to the first or last loaded row without opening it.
Press **Enter** to open the focused chat and start typing. **Ctrl+Shift+I** (**⌘⇧I** on macOS)
opens or closes notifications, expanding the sidebar if necessary. **Tab** reaches the waiting
chats and the available actions. **Esc** closes the card and returns focus to the bell.

Scroll up through a long reply and **↑ Back to your message** appears below the chat header.
Hover to preview what you wrote, or click to read from there. Scroll down and the button disappears.

In the conversation or an empty message box, **Page Up/Down** page through the transcript.
With a draft, use **Alt+Page Up/Down** (**⌥Page Up/Down**) to keep typing where you left off.
Use **Home/End** with the conversation focused via F6, or **Ctrl+Home/End** (**⌘Home/End**) in an empty message
box, to jump to the beginning or the latest reply. **↑/↓** in an empty message box scroll by a
small step; **Ctrl+↑/↓** (**⌥⌘↑/↓**) jump between your messages. **Ctrl+L** (**⌘L**) returns
focus to the message box. See **Settings → General → Keyboard** for the shortcut reference.
The chat title menu also shows the shortcuts for **Duplicate chat** and **Open in new window**.
To start a separate conversation, right-click the **New Chat** pencil in the sidebar and choose
**New Chat in New Window**.

Grayscale text antialiasing is scoped to exposed and floating glass surfaces: every sidebar section,
the navigation bar and collapsed rail, the chat header and composer, follow-up chips and the paused bar,
the search palette, and glass title/composer pickers. Glass popup content opts in itself, whether hosted
in the window's overlay or a native popup. The window roots, chat island/transcript body, workspace,
opaque management pages and ordinary opaque popups keep their renderer defaults; switching to a solid
window material does not force grayscale onto those areas.
This changes only glyph smoothing, not font hinting, baseline alignment or text layout. Grayscale can
look slightly softer than LCD subpixel antialiasing at small sizes on low-DPI displays, so it is not a
window-wide default. Chip and selection fills still provide contrast independently of text rendering.

- **All chats** above the chat list opens one shelf for projects, tags and status. Search and
  **New chat** sit beside the heading. If you've set up **My Lumi**, its face, last message and
  time stay above the heading, whichever project you're viewing.
  Recent projects stay at the top. Scroll to browse, or search projects and tags and press Enter.
  In a short window, scroll the tags and statuses separately below the projects.
  For a quick look, hold the button and slide over a choice. The list previews matching chats
  without opening them or marking replies read. Release over a choice to pick it, or outside to
  cancel. Clicking outside the shelf, moving focus away or pressing Esc closes it.
- **Combine filters.** Pick *Review* and *Bug* to see chats with either tag across projects.
  Add **Working** to see only the ones in progress, or choose a project to narrow the list further.
  You can select several tags, one status and one project. Counts update as chats change. Click
  a selected tag again to remove just that tag. The **×** in the sidebar clears tags and status
  first, then the project. **Clear filters** in the shelf returns straight to **All chats**.
  Clicking a project name or tag on a chat row opens the chat without filtering.
- **Chat list density.** In **Settings → Appearance**, choose **Comfortable** to see the project
  and tag below the title, or **Compact** for one line per chat. Hover over a chat or move
  keyboard focus to it in Compact to see the details. Pinned chats show a pin on the right, and
  the mark at the end of a row says the chat is working, waiting for you, unread or paused.
- **Group by status** replaces the date headings with **Needs you**, **Working** (including paused
  and background work), **Unread** and **Read**. Pinned chats stay first and sub-chats stay with
  their parent. With the **Unread** filter on, opening a chat updates the count but keeps its row
  in place until you switch chats. Lumi remembers the grouping, not your temporary filters.
- **Projects** keep related chats together. The shelf remembers your chat and scroll position in
  each project. Choosing a project in the new-chat composer sets it for that chat without narrowing
  **All chats**.
  Set up projects in **Customize → Projects**. A project's gear on the shelf opens its settings;
  **New project** and **Manage projects** open that section too.
- **Archive chats.** Right-click a chat or open its title menu and choose **Archive**.
  It moves with its parent and sub-chats into **Archived**, below the active chats.
  This section starts collapsed and follows the same project, tag and status filters.
  Choose **Unarchive** to bring the family back, preserving its pins and history.
  Archived chats remain searchable and their running sessions and jobs continue.
  Opening an archived search result expands the section without unarchiving it.
- **Chat tags** are colored tag icons with a name. In Comfortable, narrowing the list to a project
  hides the repeated project name but keeps the tag. Right-click a chat and choose **Tag** to apply or remove a tag,
  or **Tag → Manage tags** to edit your tags. Each chat can have one tag.
- **Memories** is a Settings page, listed under **Profile**. Settings reopens on the page used last,
  so it reopens Memories if that is where you left it. Its **Briefs** group, with its own chip beside the
  categories, holds Lumi's own account of where each project stands, and one across projects, which new
  chats start with. **All** shows the one across projects and the three most recently updated; **Show all**
  or the chip lists every brief, and search finds brief text too. Open one to read it, correct it (Lumi
  keeps your edits unless newer chats show they're out of date) or clear it; **Update now** reads the chats
  since the last review without waiting for the night. A project's page links to its brief. **Settings →
  AI Features → Daily Briefs** turns them off.
- **Settings** lists its pages under a search box and your profile card. Search finds a setting by its
  name (forgiving a typo), the words of its description, or the choices it offers — `ocean` finds the
  accent color, `compact` the density. Clearing chats or memories and resetting settings ask once more
  in a bar at the bottom of the page; Esc cancels.

### Customize and Discover

**Customize** (the fourth place in the bar, `Ctrl+4`, `⌘4` on macOS) gathers everything that sets up how
Lumi works: **Discover**, **Agents**, **Skills**, **Connectors**, [**Sources**](#sources-windows)
(Windows) and **Projects**, listed at the top of its
sidebar with how many of each you have. What you pick while chatting (an agent, skills, connectors) or
switch to in the chat list (a project) is set up here. It reopens on the section used last; choosing the
open section again returns to its overview. Connectors are MCP (Model Context Protocol) servers: Lumi's UI
names them by what they do, and keeps "MCP" for the protocol, config files and registries.

**Discover** finds things to add, from sources you control under **Sources**:

- **Plugins** come from *plugin marketplaces*: Git repositories with a `marketplace.json`
  (`.github/plugin/marketplace.json` or `.claude-plugin/marketplace.json`), the format GitHub Copilot,
  VS Code and Claude Code share. Lumi lists, installs, updates and removes plugins through the GitHub
  Copilot runtime, so they are the same plugins the Copilot CLI sees in `~/.copilot`. The runtime's
  marketplaces appear automatically; add any other with `owner/repo` or a Git URL. Copilot downloads a
  marketplace's whole repository to add it, so a large one can take many minutes: while it runs, Sources
  shows what has downloaded so far and for how long, and **Cancel** stops the download, after which
  Copilot removes what it left. A download that makes no progress for five minutes is stopped the same
  way. For a marketplace added at a branch, tag or commit (`owner/repo#ref`), Cancel and a stalled
  download only stop Lumi waiting: Copilot keeps downloading it in the background, and Sources lists it,
  or says why it failed, once Copilot finishes. Closing Lumi also stops it, and Discover clears what an
  interrupted add left once nothing has written to it for ten minutes.
  A plugin's page
  previews what it brings — skills, agents, MCP servers and whether it has hooks —
  read from its repository before you install.
  Catalog details and GitHub previews may be unavailable for private Git sources that use a different
  identity than the signed-in Copilot account. **Refresh** fetches marketplace catalogs again.
  If a marketplace refresh fails, the error stays visible across the gallery filters; its
  **Retry** fetches the marketplaces again before restoring any available-version hints.
  When a version cannot be determined, the plugin page
  says so and offers **Update from source**, not a claim that it is current or that an update exists.
  This action can install a different version; it is not a read-only check. Only a proven newer
  version gets the update badge. Managed plugins cannot be updated here.
  Update errors leave the displayed installed version unchanged. Lumi does not stop running chats or
  connectors to force an update; an in-use or access-denied failure needs investigation before retrying.
- **Connectors** come from *MCP registries* that serve the official registry API (`/v0.1/servers`).
  GitHub's MCP Registry (`https://api.mcp.github.com`) is the default; add others the same way.
  Adding one creates a normal Lumi connector: the hosted endpoint when the server offers one,
  otherwise its package through `npx`, `uvx`, `dnx` or `docker`. A connector that needs keys or values
  opens in the connector editor to finish setup. Lumi never installs runtimes; a missing one is named on
  the connector's page.

What installed plugins bring shows up in the **Skills**, **Agents** and **Connectors** sections, grouped by
plugin, next to items from your GitHub Copilot folder. These are read-only because they update with
their source: **Make a copy** creates an editable Lumi item, and **Manage in Discover** updates or
removes the plugin. New chats load installed plugins automatically, and plugin MCP servers start like
other servers Copilot discovers. With the default connector selection, a first message includes connectors
discovered during session startup, even if the composer's list is still loading.

The runtime describes skills to the model only up to a character budget and lists the rest by name alone,
so Lumi raises that budget (`SKILL_CHAR_BUDGET`, 40,000 characters
unless you set your own) to keep a large plugin from hiding every skill installed after it. Lumi declines
MCP sampling requests (a server asking to borrow the chat's model), which the C# SDK can't yet carry out;
answering at once lets servers such as Azure MCP fall back to explicit commands instead of waiting forever. In Debug builds run with `LUMI_APPDATA_DIR`, plugins install into
that folder's `copilot-home` instead of `~/.copilot`, and marketplace downloads go to its `copilot-cache`
instead of the shared Copilot cache, so testing never changes your real Copilot setup.

#### Setup suggestions

Well-known setups live in one catalog (`SetupScenarios`): each names an official plugin, the app names or
work-site domains that point to it, and a starter prompt. Microsoft 365 is the first, adding Microsoft's
`workiq@work-iq` plugin from `microsoft/work-iq` (hosted Work IQ connector and Microsoft-maintained skills, no
Node.js needed) through the normal plugin installer. An existing installation is reused, and one the user
turned off stays off.

Lumi suggests at most one setup, as a small row on the new-chat screen: welcome considers the apps and sites the
user let it read, and an ordinary start checks local app names once (never history, messages or documents;
off when welcome's app source was declined). Microsoft 365 additionally requires a work/school account
registered by the current Windows user. The app source permits this local registration check too; it reads
no account names, credentials or tokens. Device-only Entra join, AD domain membership, Office/Teams apps and
work-site visits alone do not qualify. Without positive evidence, including a failed check or on macOS/Linux,
Lumi skips the automatic Microsoft 365 suggestion. Declining the app source skips the registration check and
the Microsoft 365 suggestion even when websites are allowed. **Set up** or **×** answers it for good
(`HandledSetupSuggestions`), and **Try it** opens a new draft with the starter prompt, never sending it. Every
setup stays under **Customize > Discover > Set up in one step**, regardless of registration. Sign-in,
licensing and organization permissions are checked by the connector when it is first used; a local registration
is not a guarantee of Work IQ access.

### Connectors in a chat

The composer's **Connectors** button shows how many connectors are on in the chat ("Off" when none are), and its
tooltip says so in words. It opens the chat's connector list, in the window like the model picker:

- **Search** filters by name, by what a connector is, and by where it comes from. When nothing matches,
  **Search Discover** looks the same text up in Discover's connector registries.
- Connectors are grouped like the Connectors page, **Yours** and **From plugins & Copilot**, and each says
  in one line what it is: your description, "Runs on this computer", "Online service", "From the azure
  plugin", "From this project". Commands and URLs stay on the connector's page.
- A switch turns each connector on or off for this chat only; clicking anywhere on the row does the same.
  The line above the list counts what is on and offers **Turn all on** / **Turn all off**.
- Typing searches, `↑`/`↓` move through the list, `Enter` switches the highlighted connector and `Esc`
  closes. Nothing is highlighted until you move or type, so a stray `Enter` changes nothing.
- **Find more** opens Discover's connectors, and **Manage** opens Customize > Connectors. Without any
  connectors the list invites you to find some, and while Lumi is still discovering them it says so.

If **Starting connectors…** is taking a while, choose **Skip remaining** beside it to continue the
reply. Lumi stops the pending connections for this session without changing your saved choices.
Ready connectors stay connected, though Copilot may not offer their tools until your next message.
To retry a skipped connector now, switch it off and back on in **Connectors**.

### When a connector can't start

A connector that fails in a chat never interrupts the conversation. The composer's connector button gets
a small amber dot, and its tooltip says how many connectors need attention. Opening the button's list puts
those connectors first, each with a plain one-line reason ("Couldn't start: “npx” wasn't found on this
computer.", "Couldn't connect: access was denied (401).") and two actions:

- **Fix with Lumi** opens a new chat, in the same project and checkout, that asks Lumi to find the root
  cause, fix it and check that the connector starts. The request stays short; the complete error and the
  connector's settings travel as an attached report, with credentials removed and environment variables
  and headers listed by name only. Connectors with a problem stay off in that chat so they can't hold it
  up, and the chat you were in, its draft and its work are left alone. When the repair turn ends, the
  original chat shows "Reconnects with your next message" and rebuilds its session on that message, which
  picks up both setting changes and fixed files. A repair that is still running is reopened instead of
  starting a second one.
- **Details** reveals the full technical error, selectable and copyable.

States that need nothing from you — signing in through the browser, still starting, about to reconnect —
read as quiet status lines without the dot or the action. A connector's status lasts as long as the
session that reported it, so unrelated changes never make a broken connector look healthy. When Lumi
changes a connector's environment variables or headers with `manage_mcps`, an entry such as
`KEY=[REDACTED]` keeps the saved value instead of overwriting it, and a placeholder inside an argument or
address is refused rather than saved over the real value.

### Sharing prompts, skills, agents and MCP servers

**Share** (editor header, or right-click an item) opens a card with a receipt of what leaves the
computer. A skill is shared as a standard Agent Skills `SKILL.md` (slug `name`, Lumi's display name
and icon under `metadata`), so it works in Claude Code, Codex, Cursor and Gemini CLI; **Send to**
installs it as `<skills folder>/<name>/SKILL.md` for those tools when they are present, and
**Save to folder** writes the same layout anywhere (for example a repo's `.github/skills`). An agent or
MCP server becomes a `*.lumi.md` capability pack: readable markdown whose tagged code blocks carry the
agent, its skills and its MCP servers (as a standard `mcpServers` config).

Secrets never travel: environment variable and header values are left out (only their names are
shared), and credentials inlined into arguments or URLs are replaced with `<REDACTED>`. **Import**
(sidebar, empty state, or drop a file on the Skills, Agents or Connectors page) accepts Lumi packs,
any `SKILL.md` or skill folder, and MCP JSON from Claude Desktop, VS Code or a README. It shows a
receipt first — the exact commands and URLs, the keys you will need to add, and anything reused or
renamed — and adds nothing until you confirm. Imported MCP servers arrive turned off with empty
values, invisible characters that could hide instructions are removed, and existing items are never
overwritten.

**Copy for chat** (editor header, share card, or right-click) is the quickest way to hand something to
a teammate in Teams, Slack or any chat. It copies a short message with a *Lumi code*: `lumi1.` followed
by the same redacted text, Brotli-compressed and base64url-encoded behind a 4-byte SHA-256 check, in a
code block (rich HTML for editors that support it, a fenced block for everything else). Codes are about
half the size of the text, survive wrapping and chat formatting, and a code that was cut short is
reported as damaged instead of being half-imported. Use normal **Paste** (`Ctrl+V`), not **Paste as
plain text**, to keep the code block. Teams provides its code-copy action on sent code blocks, not
while drafting. When the teammate copies it and switches back to
Lumi, a notice offers **Preview**, which opens the same import receipt. Lumi only reads the clipboard
when its window is activated, only looks for its own codes and packs, never offers your own copies or
things you already have, and can be turned off under **Settings › General › Sharing** (off by default
on macOS, which warns when apps read the clipboard). On Windows, this automatic check reads plain
text in the background, so a slow clipboard owner cannot freeze Lumi when you switch back.

**Share prompt** (on a completed reply or in its context menu) turns the visible
conversation through that result into an editable, standalone task. It uses the configured background
model in a separate tool-free helper session, respecting BYOK routing and rate limits; it never sends in,
forks, or changes the source chat. Final refinements, quoted context and answered questions are
included. Credentials, personal paths and email addresses are removed from the bounded source
snapshot; file-format hints are retained so input/output formats are not lost. Files, raw tool
results, memories and project/agent instructions are not sent to the
helper. Review the AI draft and any personal details before sharing.

**Copy for chat** preserves the prompt's inputs and setup notes; **Copy prompt text** works in
other assistants; **Save file** writes a readable `*.lumi.md`. A recipient can paste the code in the
composer or open **Import**, preview the complete prompt, and choose their own files/folders and
values. **Use prompt** opens a fresh, unsent chat draft and attaches only their selected files.
No sender configuration, skills or MCPs are installed. Every runnable prompt includes a setup check
for the recipient's OS, available tools, prerequisites and permissions, including unsupported
platforms and secure authentication. Source attachments are never included automatically.
Prompt packs use format version 2; older Lumi versions show an update-required message.
Existing skill/Lumi/MCP packs remain version 1 and their sharing/import behavior is unchanged.

### AI Features

**Settings > AI Features** is the one place for every way Lumi uses AI on its own. Each feature says
what it does, when it runs and what it reads, and carries its switch and its model. Features that run
by themselves (chat titles, follow-up suggestions, automatic memories and daily briefs)
can be turned off one by one, or all at once from the summary at the top; Ask Lumi, Share prompt drafts and the
welcome tour run only when asked, so they have no switch. Every feature runs on the **Default model**
unless you choose a model for it in its row. The page also lists the AI that is set up where it is
used: Auto-review (an approval mode, in **Permissions**) and on-device dictation. **AI & Models** and
**Privacy & Data** link to it.

Code review, test writing, code explanations and project analysis use the chat agent and Copilot's
native agents rather than separate Lumi coding-helper tools. Existing built-in coding instructions
and tool selections are updated on startup; older tool calls keep their transcript labels.

| Feature | When it runs | What the model does |
|---|---|---|
| Chat titles | A new conversation starts, when automatic titles are enabled | Produces a short title from the first user message |
| Follow-up suggestions | An eligible assistant reply completes | Proposes three short next messages in your own voice: first the answer to the reply's offer or question (it always reads the reply's ending, where those are), then the most likely next requests. When a reply stops mid-work ("Now let me check the logs:"), the first is usually **Continue**. In a project it also reads the requests you usually send there, ranked by this chat and recency, and reuses your wording when one fits ("Commit and push to main"); chats outside projects don't use them. |
| Automatic memories | A completed exchange contains potential lasting facts, when auto-save is enabled | Saves, updates, or removes personal facts and durable project conventions using restricted memory tools |
| Daily briefs | Once a night at 05:00 (or at the first chance after it), for each project with chats that day and then once across projects, when Daily Briefs is on; or on **Update now** | Reads the day's chats with read-only chat tools (for a project you've used in the last two weeks, also chats where you name it: one outside projects can start its review, one in another project only adds to a review that happens anyway), rewrites the project's brief as a few short paragraphs on where it stands and is heading, keeps up to three of your own plans from it as the project's new-chat starters, and repairs, merges or removes memories with evidence from the chats (only with automatic memories on). A missed night is caught up a day at a time, three days on the first run and at most a week |
| Onboarding personalization | The first-run getting-to-know-you step, prefetched once the user allows a look around (or skips it) | Turns a short local summary of projects, known apps, top sites and recent-file counts — never paths or document contents — into Lumi's first words, three tailored questions and three first tasks in one tool-free call; built-in fallbacks apply when it is unavailable |
| Reusable prompt drafts | You choose Share prompt on a completed reply | Turns the bounded, redacted conversation snapshot into a portable task |
| Ask Lumi | You send a side question | Answers from recent chat messages, any selected text and recent exchanges in the popup. It uses no tools and doesn't add the question or answer to the chat. |

The default is **Auto**, including for existing profiles. It selects the lowest estimated
Copilot AI-credit cost for a standard **1K input + 1K output** token sample, normalizing each model's
reported input/output prices by its billing batch size. This is a comparison baseline, not a
per-request quote: actual usage depends on tokens, reasoning, and caching. When no usable model
reports comparable token prices, older catalogs use billing multipliers instead; zero beats paid
models in that mode. Token prices and legacy multipliers are never mixed as if they had the same unit.
Equal-cost choices prefer the newest **GPT Luna** version, then other lightweight model names,
with a stable model-id tie-breaker. Disabled or not-yet-enabled models are excluded. When no
usable model reports a comparable cost, Auto prefers the newest GPT Luna, then a lightweight name; Settings
marks the cost as unavailable rather than claiming a known price. A missing catalog/model produces
an error, never a silent fallback to an expensive default.

You can choose **Claude** or **Gemini** as the default for all AI features, or just for
one, such as Ask Lumi. These requests count toward your plan's limits. Each runs in a
separate, temporary session without access to the chat's tools or working folder. Automatic
memories and daily briefs get only the tools they need to read and update their data. Agents
that can't enforce these restrictions stay available for chats but don't appear in these pickers.

On Copilot and API accounts, one-shot sessions are disposed and deleted; suggestions
keep one serialized, warm helper and use the SDK's transient no-tools query API. Each query carries
its own instructions and bounded context (the reply's beginning and end, the request before it, the two
exchanges before that, and in a project its name and your usual replies there) without adding a conversation turn, so
unrelated requests do not accumulate in the helper's history. The helper is replaced if it expired
or its resolved model, provider, or capabilities changed. Auto re-evaluates the shared catalog and uses its
existing five-minute refresh policy; Settings shows the current automatic model. Changes apply to
the next helper request without interrupting current work or changing any chat's selected model.

**BYOK** helpers use the
same endpoint, credential store, capability overrides, and per-model rate limiter as chats.
**Use only your own accounts** blocks Copilot inference, but allows your API accounts
and supported agents. Auto does not guess private-provider prices or silently inherit the
source chat's model, including for Share prompt.

Actual chat turns, scheduled job/chat-event wakes, and orchestrated chats retain their chat or
explicitly overridden models. SDK-owned subagents, web search, and context compaction remain
under the main session/SDK's policy, not this internal-helper setting. Memory maintenance and
the launchpad's choice of starters use deterministic local logic, not LLM calls; the starters a
project's brief holds are written by the nightly daily-briefs review.

### Programmatic tool calling

**Settings → Chat → Sessions → Programmatic tool calling** is off by default. Turn it
on to let Copilot chain tool calls in a short program (`run_program`) instead of going
back to the model after every step. Tool availability, approvals, and sandbox rules
still apply. Changes take effect on the next turn without interrupting ongoing work.

### Copilot telemetry and idle sessions

Lumi disables the bundled Copilot runtime's optional client telemetry, including during sign-in, and
sets `EnableSessionTelemetry = false` on created, resumed and helper sessions. This is separate from
local session journals, chat persistence, model requests and provider-side usage/accounting.
Lumi does not configure an OpenTelemetry exporter.

Lumi checks for idle sessions once a minute and releases them after one hour by default. Change
**Settings → Chat → Idle session timeout (minutes)** to keep them warm for a shorter or longer time;
the new timeout applies on the next check.
Copilot's automatic idle timeout is disabled: Lumi explicitly releases an unused native session
and clears its local handle while retaining the saved session ID, transcript, draft and selection.
This includes visible idle chats as well as cached chats. Active/background work, queued sends,
questions, approvals, pending session operations and a visible app or canvas protect their sessions.
When further work needs the session, Lumi resumes the saved ID through its normal setup path.
Model-only changes on a closed session are saved for that next use rather than loading its history.
The warm suggestion helper uses the same timeout, is released under its request gate, and is
recreated on demand. One-shot helpers keep their existing dispose-after-use lifetime.
Idle release does not stop the shared Copilot process or clear the displayed transcript.
Foreground sends, background sends and resends restore an expired native session using its saved
ID; only genuinely unavailable native history falls back to a new session with text replay.
Edits restore the live session before rewinding its history, and pending external-skill activations
are retried on the restored handle even when its session ID did not change.

### Previewing chats

On desktop, rest the pointer on a chat in the sidebar to see an excerpt from its latest finished
assistant reply and whether Lumi is still working, paused, or waiting for you. This reads the
existing reply without opening the chat, marking it as read, or making another AI request.
If Lumi finishes a reply while the card is open, the card updates in place.

### Needs you

The bell at the top of the Chats sidebar shows how many chats need you, or how many are unread
when nothing needs an answer. Open it to see **Needs you** requests first, followed by unread
replies, without moving your chat list. An amber dot marks pending requests and an accent dot
marks unread replies. **Mark all as read** clears unread marks, never pending requests.
Each row has a chat title and at most one line of secondary text. Pending
requests show a short hint about the ask (not the full command for an approval); screen readers
also receive the full title, project, request kind and state. They cover every project, even when
the chat list is filtered.
A chat with both a pending request and an unread reply appears once, as Needs you.
The unread-only row limit and overflow count are applied after those overlaps are removed.

Lumi's icon on the **Windows taskbar** and **Mac Dock** shows this too. A blue count shows chats
with new replies, and an orange one takes its place with how many chats need an answer. Both stop
at **9+**. Work in progress leaves the icon plain, so a badge always means there's something for
you. Press **Ctrl+Shift+I** (**⌘⇧I** on macOS) in Lumi to open the inbox.

Open a row to continue in its original chat and answer with the conversation in view.
Opening or reading a chat clears its unread state, not its pending request. Only an answer,
cancellation or expiry clears Needs you, including when handled in another window or on a phone.
Approval request times are shared across windows. Returning through navigation history restores
your unsent prompt and project as usual.

### Unread chats

Right-click a sidebar chat and choose **Mark as unread** to add it to the unread
inbox without leaving your current conversation. For unread chats, the menu
instead offers **Mark as read**, which clears only that chat's mark without
opening it. Closed/open envelope icons distinguish the two actions. Opening the
chat or choosing **Mark all as read** also clears the mark. Like automatic unread
indicators, these marks last for the current app session.

A reply that finishes while you're away stays unread on both devices, even if
you left that chat open on the PC. When its transcript is visible, clicking, typing
or scrolling in that window marks the reply read, even if your first action is to
switch chats or start a new one. This doesn't clear a chat you deliberately marked
unread. A reply behind search, a chat loaded by a background job, and a phone
notification don't count as reading the chat.

On the Android app or mobile web app, press and hold a chat in the list or tap
the title of an open chat to find the same actions. The mark updates the PC's
unread inbox and the phone's list. **Mark as unread** from the open chat returns
to the list on a phone-sized screen. A mark from either device stays through background refreshes,
even on a wide screen where the chat stays visible, and clears when you reopen
the latest activity or mark it read. Older desktop hosts do not offer these
actions, and older phone apps cannot clear a manual mark.

### Resuming chats after backend history errors

For `400 input item ID does not belong to this connection`, click **Try again** or send
your next message normally. Lumi replaces the unusable backend session and restores
context from the saved user, assistant, and system messages as text. The visible
transcript is kept; native tool/image history is not replayed. This also repairs
chats whose error was saved by an older Lumi version as a same-session retry, and
works for background and remote sends without first opening the chat. Unrelated
errors retain their existing retry behavior; authentication and quota failures
still require their normal resolution.

### Copilot housekeeping notices

Automatic image-pruning notices (`image_limit`) stay out of the chat transcript
and activity status when Copilot supplies no remediation action or link. They
remain available in diagnostics. Image-limit warnings with an action or link,
all other warning categories, and actual image-processing errors keep their
existing visible handling.

### Follow-up suggestions

On desktop, click a suggestion to send it immediately. Right-click it to put its full text in the
composer without sending, ready to edit. This replaces any text already in the composer.

### Reuse a prompt

Lumi can finish a phrase from a short, single-line prompt you've sent more than once in the same project
(or outside projects if you're not in one). You can start in the middle or use your own opening. For example,
if you often send “Review the current changes”, typing “Please check the curr” suggests “ent changes” in muted text.
Press **Tab** on desktop or tap **Use** on your phone to append just the suggested text without sending.
Keep typing to ignore it, or press **Esc** on desktop to dismiss it.
Matching runs on your PC without an AI model; your paired phone asks the PC for a match.

### Chat header and coding chats

The floating header shows the chat's state; the composer holds what your next message can still
change, its project included. If you scroll up while Lumi works, click the live step to jump back.
When space is tight, the step becomes a down arrow (hover for details), and the tools move below
the title if they can't fit beside it.

- **Title pill** — the chat's mark, title and project open the chat menu. Once the chat has
  context, the pill's second half is a ring that fills with the context window; it turns amber
  and shows the percentage from 75%. Click it for the window's details, what fills it, and
  **Compact now**.
- **Running pill** — what still runs in the chat (see Background work).
- **Git pill** (coding projects) — the branch and whether the chat works in your folder
  (**Local**) or its own **Worktree**. Click it for the folder, what changed, and ways to open
  the folder (terminal, file explorer, IDE) or copy its branch and path. Its second half,
  **+added −removed**, opens the changes.

In a new chat the checkout is a choice for the first message instead: a chip beside the project
on the composer. Its card offers **Local** (your folder, with its changes), **Worktree** (starts
clean from your last commit) or an existing worktree. With the first message the chip moves into
the header, since a chat's checkout stays as it started. Its project can still change: choose
another one on the composer (or **Move to Project** in the chat menu) and the chat moves there,
its next message taking that project's instructions and folder.

### Pause and resume chats

While a chat is working, **Pause** sits beside Stop on the composer, and in its
sidebar context menu. Idle chats have no pause
control, and the title bar stays clear. A paused chat gets a pause marker in the
sidebar and a paused bar of the composer's glass above the composer, with **Resume**
and **Cancel task**: its badge breathes slowly while the chat holds, and the Strata
line runs along its foot while it is still pausing. Your draft stays editable.
Messages submitted while paused are visibly queued until the chat resumes, and so
are messages queued above the composer before the pause (see below).
That queue survives app restarts, retaining message order, attachments, and replies.

The small wave beside the notification bell counts active chats, including chats with work still
running in the background. When only paused chats remain, a pause symbol shows their count instead.
Open the bell for **Pause all chats** or **Resume all chats**. The number beside each action
shows how many chats it affects across all projects and windows, regardless of your filters.
You can also right-click **New Chat** for these actions. New chats are not automatically paused.

Pause interrupts the SDK's current turn, cancels its attached shell/agent tasks,
and confirms they are no longer running before showing **Chat paused**.
Interrupted tool cards settle as **Stopped**; completed tool cards remain
completed. Tool-completion callbacks are never held open by pause.

Resume uses the SDK's `session.sendMessages` with an **empty message batch**.
It runs over the existing session history without adding a user message or
sending a synthetic "continue" prompt. This resumes the task from preserved
conversation state, not a frozen process instruction pointer; interrupted
commands may be retried by the agent. Pause during initial setup holds submission
instead, so the original prompt is still sent only once on resume.

Pause intent and pending continuation are saved with chat metadata. Resume after
a restart reattaches to that original SDK session and continues its history.
If the original session cannot be restored, Lumi reports the failure instead of
silently creating a replacement. Sends from another chat or device are rejected
with a clear paused-chat message until resumed.

If a reply started but did not finish, opening the chat on desktop shows
**Reply interrupted** above the composer, including after a restart. Choose
**Resume** to continue in the original session, or send a new message instead.
Lumi never resumes an interrupted reply automatically. The notice clears when
Lumi finishes a follow-up or recovers the completed answer after reconnecting.
Stopping only background work after a completed reply does not show this notice.

### Steer or queue while Lumi works

Type `/` in the composer on desktop or mobile to find strategies alongside skills, or open
**+ → Strategy**. Choose **Autopilot** (keep working without another prompt), **Parallel**
(delegate independent steps), or **Research** (produce a report with sources). Choosing one adds a
chip to the draft without sending it. Write your request and send normally, or use the chip's **×**
to remove it before sending.
Autopilot and Parallel can be used together. Research runs on its own and requires a GitHub Copilot
model. Chips stay with their own draft when you switch chats and apply to just the message you send.
If a reply is already running, a message with a chip can't steer it. Desktop queues the draft;
on mobile, the send button becomes **Stop & send** to start a fresh turn, and **Add to queue** in
its menu queues the draft as the desktop does. You can still stop the running session and keep
the draft from the mobile send menu.

Before asking you to decide, Lumi should explain why the choice matters and what each option
changes, unless that’s already clear. If you ask for clarification in the card or in chat, Lumi
should answer in the conversation before asking again.

When Lumi is waiting for one choice or form, you can type in the composer instead. Sending
closes the card and starts a new turn without submitting it. If several requests are open,
sending a message won’t dismiss them. Approvals still require an explicit decision.

While Lumi is otherwise replying, **Enter** steers the message into the running reply. **Ctrl+Enter**
(**Cmd+Enter** on macOS; **Ctrl+Shift+Enter** when Ctrl+Enter is the send key) queues it
instead, and right-clicking the send button offers **Send to steer**, **Add to queue** and
**Stop & send** (**Alt+Enter**). The menu lists each choice with its shortcut. Queued messages wait,
numbered in sending order, in a strip above the composer, not in the transcript, so the
reply still being written never appears beneath them. Each one offers **Steer now**,
**Edit** (back into the composer, ahead of anything already typed there) and **Remove**.
From the composer, **Alt+↑** (**⌥↑** on macOS) selects the newest queued message; then
**Enter** steers it now, **E** edits it, **Delete** removes it, **↑**/**↓** move between them
and **Esc** returns to the composer. When the reply finishes, the oldest enters the
transcript and is sent as the next turn. When chat history is saved, queued messages survive a
restart. If a reply is interrupted and can be resumed, the queue stays above the composer; choose
**Resume** to finish the reply before the queued messages send in order. Clicking **Stop** during
a running reply sends the next queued message without resuming that reply. If a failed reply
cannot be resumed, the queued messages enter the transcript marked **Not delivered**.

### Sub-chats

A sub-chat is a side conversation that belongs to another chat: a focused subtask, a question that
would derail the main thread, or work to run beside it. Right-click a chat in the sidebar (or open
its title menu) and choose **New sub-chat**. It starts in the parent's project, checkout, agent and
model, with the parent attached to your draft, so its first message brings the parent's recent
conversation along and Lumi knows what the sub-chat is for. A first message sent from your phone, a
job or another chat brings the parent the same way. **Sub-chat of …** at the top of its transcript
opens the parent. Sub-chats are one level deep: **New sub-chat** on a sub-chat adds one beside it,
under the same parent. Lumi can start one too, when a task splits into focused pieces
(`manage_chats` `create` with `subChat: true`).

In the sidebar, sub-chats sit under their parent, newest first, and the family moves up the list
together. The pill beside the parent counts them: click it, or click the open parent again, to fold
them away (**←** and **→** fold and unfold too). A folded pill shows the most urgent state among the
chats it hides and takes the accent while the chat you're in is one of them. Search lists each
matching chat on its own.

A family stays together. Sub-chats follow their parent's pin and project: a sub-chat can't be pinned,
its menus don't offer **Move to Project**, and moving a parent takes its sub-chats along. Choosing
another project on a sub-chat's composer takes it out of the family. **Move to top level** turns a
sub-chat into an ordinary chat. Deleting a parent asks first, says how many sub-chats go with it, and
deletes them too; deleting a sub-chat keeps its parent. Forking any chat makes a top-level chat.

On your phone, the chat list nests sub-chats the same way, with the same pill to fold them, search
names each sub-chat's parent, and a sub-chat's header names its parent under the title. Press and
hold a chat, or open its details from the header, for **New sub-chat** (your computer creates it at
once and the phone opens it) and, on a sub-chat, **Move to top level**; its details also link to the
parent. Deleting a parent from the phone says how many sub-chats go with it, and your computer
deletes them only if there are still that many; if the number changed, the phone says how many
there are now, and deletes them when you confirm again. Sub-chats on a phone need an updated
Lumi desktop; an older phone lists them as ordinary chats and can't delete a chat that has
sub-chats.

### Factory

For something too big for one reply, give Lumi the goal and let a team of chats work towards it for
days or weeks. In a new chat, or a main chat, choose **+ → Strategy → Factory**, or type `/factory`
followed by the goal. In an existing chat, the conversation stays where it is and that chat becomes
the manager. A chat manages one Factory. Come back to it for the next delivery, or start a separate
chat for another Factory. The manager and workers need models that support **Pause** so you can
hold the whole team at once. External agents that only support **Stop** can still run ordinary chats.

Describe the outcome you want, not a list of tasks. Lumi looks at what is already there, asks about
choices that matter and proposes what you would get, in order. It asks before starting work. Each
delivery is something you can try, use or judge. It can update an existing file; if you want to keep
separate versions, say so.

You talk to one chat all along, and it is an ordinary one: ask how it is going, change your mind, add
an idea. The manager adapts the plan and keeps the decisions the team will need later.
When the manager is free it hears a worker at once. While it replies, reports wait; your queued
messages come first, then the manager reads the waiting reports together. The worker updates line
still counts each report and opens to show who said what. **Ask Lumi** uses the visible conversation,
not the team's internal reports. Lumi writes to you when there is something to try, to decide or to know.

If a worker updates the plan after the manager has read its progress report, the manager gets
another chance to check the result when the worker finishes. While a worker is busy, it hears about
changes to the work it has in progress after its next successful tool call. This doesn't undo an
action already underway.

The **Factory** page sits beside the chat. It shows the goal, each worker and the step it is on, the
deliveries with the work inside the one being made, and the decisions that stand, yours included.
Workers handling a request or waiting for your input come first, followed by those with background
activity. On a large team, you can scroll the worker list without moving the plan.
Click a delivery to see its result, its files and the work that went into it. Click a worker or a piece
of work to open that worker's chat: the page stays where it is and marks the worker you are with, and
**Manager** takes you back. If you close the page, the header of each of these chats still shows who is
working, and a click there brings the page back.

The manager can reuse a worker when its earlier work helps, or start a fresh chat for a different
problem, a new approach or an independent check. Workers are [sub-chats](#sub-chats), folded under
the Factory in the sidebar. Open one to see everything it does, and write to it whenever you like.
A worker's reply notifies you only when you wrote to that worker; questions and approvals always
reach you. Workers start with the Factory's approval mode. Each runs its own model session, so a
bigger team uses more. **Move to top level** takes a worker out of the team and keeps its chat.

The Factory page shows **Pause** only while the manager or a worker has work running, including in
the background. **Pause** on the page or in the manager's chat holds the whole team; in a worker's
own chat it holds just that worker. **Resume** in a worker's chat lets just that worker go on.
Its reports wait until you resume the manager. Use **Resume** on the Factory page or in the
manager's chat for the rest. **Cancel task** in the manager's chat ends only the work still held
by that team pause. If Lumi was closed or lost its connection while the team worked, the chat offers
**Resume**; nothing runs again until you choose it.

On your phone or in a window connected to another computer, start a Factory the same way:
choose **+ → Strategy → Factory** or type `/factory` before the goal. On the phone, tap the team
icon in the chat header to open the Factory. Tap a worker to read its chat, or a delivery to see
its result and open its files. **Back** takes you to the chat's Workspace, then back to the conversation.
In a wide desktop window the page opens beside the chat and stays with you as you switch workers.
The connected computer runs the team, even after you put your phone away.

### Coordinate other chats

When you ask Lumi to work with another chat, it uses `manage_chats`. The tool finds the chat by ID
or exact title and does not switch the chat you're viewing.

- `send` starts a new turn and accepts `model`, `reasoningEffort`, and `strategy`. A Strategy applies
  only to that message; a model override changes the target chat's model going forward. `create`
  accepts the same options for its initial message. A chat can also start with `instructions` that
  apply across turns in that chat alone. For example, a worker can look after finances throughout
  a project even though its first `message` asks only for an opening budget.
- `queue` adds a message after the reply a chat is writing, or starts it at once if the chat is ready.
  It never waits for the answer.
- `steer` guides a reply in progress without restarting it. Lumi reports whether it submitted,
  queued, or couldn't deliver the message. `stop` ends the target's active work.
- `status` shows live blocking questions and their IDs. `answer` uses that ID to submit text or
  listed choices on your behalf. It doesn't submit forms or grant tool approvals.
- `edit` moves an existing chat with `project` (ID or exact name), or removes it from its project
  with `clearProject: true`. It keeps the same chat and conversation, and updates the sidebar
  without resetting the pages you've already loaded.

### Programmatic access

Keep Lumi Desktop running. [ACP editors](#from-an-editor-or-acp-client) can ask to connect
directly in Lumi. For a script or HTTP client, go to **Settings → Permissions → Programmatic
access**, choose **No project** (text by default) or a project with a working folder, then
**Create & copy key**. Save the value securely; Lumi keeps only its digest. Use a separate
key for each integration.

Each connection or key can list, read, rename, continue and delete only its own chats.
The app can read later messages you add to those chats in Lumi. **New Chat** starts a
separate conversation even if the app's chat is empty. The app can choose a model
from your accounts (normal usage charges apply). Without a pick, new chats use the
default model. If that's an agent's, only a shared project uses it, and only Claude or
Gemini; other chats use your GitHub Copilot or model account's default.
They appear in Lumi without switching your open chat. **Revoke** in Programmatic access stops
that integration’s current requests and leaves its chats in Lumi. Without a key or a connected
editor, the local HTTP listener stays closed. Phone pairing is independent.

The client can select a Lumi agent and its linked skills. Project access also shares project
instructions and enables coding tools. API chats start in **Ask first**, with the existing
rules and project sandbox. A folder is **not** a sandbox. These chats do not get your personal
memories, other chats, desktop or browser controls. Only use trusted clients.

#### From the command line

Use the Lumi executable (full path if not on `PATH`). Set `LUMI_API_TOKEN` in the client
process, not on the command line. For example, in PowerShell immediately after copying a key:

```powershell
$env:LUMI_API_TOKEN = Get-Clipboard -Raw
lumi ask "Give me three names for a podcast"
$reply = lumi ask --json "Explain event sourcing in one sentence" | ConvertFrom-Json
lumi ask --session $reply.sessionId "Show a small example"
git diff --staged | lumi ask --jsonl --project Demo --agent "Coding Lumi" "Suggest a commit message"
```

`--project` checks the key's project by name or ID. `--agent` is for new chats. Plain output
is the complete final answer; `--json` includes `sessionId`, `text` and `stopReason`.
`--jsonl` streams updates and ends with a `result` record. Errors go to stderr with a nonzero
exit status. Pass `--wait` to answer a question or approval in Lumi; otherwise a blocking
request stops the turn with `interaction_required`.

#### From an editor or ACP client

Configure the editor to launch `lumi acp` on the same computer, under the same OS account
as Lumi Desktop. For example, add a [custom agent in Zed](https://zed.dev/docs/ai/external-agents):

```json
{ "agent_servers": { "Lumi": { "type": "custom", "command": "lumi", "args": ["acp"] } } }
```

Choose **Connect to Lumi** in the editor. Approve only a request you just started: the
client can supply a display name, but Lumi checks the launching program independently.
Choose the project to share, or leave **No project**
selected. **Allow once** covers this connection and its chats until the editor disconnects.
**Allow and remember** also lets the same program reconnect and resume those chats. Lumi
offers it only when it can identify a matching launcher. It remembers the app’s executable
path and fingerprint, not a reusable key. Moving or updating the program can require a new
approval. If several versions are listed in **Programmatic access**, **Connected** marks
the grant currently in use. A script or an unidentified launcher can still use **Allow once**.

Lumi speaks [Agent Client Protocol v1](https://agentclientprotocol.com/protocol/v1/overview)
over stdio. After `initialize`, try `session/list`, `session/options` or `session/new`.
On `-32000` (authentication required), offer the `lumi` method from `authMethods`. Call
[`authenticate`](https://agentclientprotocol.com/protocol/v1/authentication) with
`{"methodId":"lumi"}` and retry after success. Only this explicit request opens the desktop
prompt. The editor never receives a Lumi key. For unattended clients or clients without a login
UI, setting `LUMI_API_TOKEN` in the agent process still works.

Use an absolute local directory as `cwd`. **No project** works across folders without
enabling built-in tools or workspace discovery. Project access requires the exact project
folder, with no automatic checkout or fallback. Use `session/prompt` to send, `session/update`
to receive streamed updates and `session/cancel` to interrupt the current reply. Prompts
accept text and `resource_link` references. Links are not automatically fetched. Answers and
tool status stream back; respond to approvals in Lumi, not in the client.

**History.** `session/list` returns the app's sessions newest first. Optionally filter by
absolute `cwd` and pass `nextCursor` back as `cursor` for the next page. `session/load`
takes `sessionId`, the original `cwd` and `mcpServers`. It replays user and assistant text
and tool names and statuses through `session/update` before it replies. Tool arguments,
outputs, internal reasoning and sub-agent messages stay in Lumi. Use `session/resume`
instead if the editor already has the transcript. `session/close` cancels this connection's
prompt and releases the session without deleting it; attached background work can finish.
`session/set_title` takes `sessionId` and `title` and returns the stored title, even for
a session that isn't open.

**Configuration.** `session/options` takes `cwd` and optionally `sessionId`. It previews
the available choices without opening a chat. Pass `configOptions` on `session/new`,
`session/load` or `session/resume`, for example
`[{"configId":"model","value":"…"},{"configId":"reasoning","value":"high"}]`.
Use the returned values, not labels. Choices apply in order and stale initial choices are
ignored. On an open session, `session/set_config_option` takes `sessionId`, `configId`
and `value` and returns the full updated list. Model choices depend on the project and
the chat's runtime; reasoning and context window choices depend on the model. While you
edit a message in Lumi, initial model settings are ignored and explicit model changes
return `session_editing` until you finish or cancel the edit.
`session/set_mode` also works for editors using `modeId`. Interactive and, when available,
Autopilot apply to prompts from the app, not your composer or approval settings.

When `agentCapabilities.sessionCapabilities.delete` is present, send
[`session/delete`](https://agentclientprotocol.com/protocol/v1/session-delete) with
`{"sessionId":"…"}` to delete the chat and its history from Lumi, even without resuming it
first. This does not undo file changes. Success returns `{}`, including when the session is
already gone or isn't in this app's history. Finish or stop active work first. Chats with
sub-chats or linked jobs must be deleted in Lumi.

Send `mcpServers: []` unless you need a client-supplied stdio connector. On `session/resume`
you can also omit `mcpServers` for no connectors. On the first prompt
and each subsequent turn that uses these connectors, Lumi asks before starting their programs.
Check the absolute executable, arguments, working folder and environment variable names.
Approving runs code on your computer, even without a project. Environment **values**
are not displayed. The client supplies this configuration again on resume; it is never
installed in Customize. An agent with its own connector allowlist cannot take client connectors.

#### From any local HTTP client

Use the address shown in Permissions (normally `http://127.0.0.1:8250`; set `LUMI_API_PORT`
for CLI or ACP clients if different). No browser access, remote binding or phone token is
needed or supported. Send UTF-8 `application/json` with a `Content-Length` (up to 1 MiB)
and `Authorization: Bearer <key>`. A single request can create a chat and run its first turn:

```python
import os, requests

headers = {"Authorization": "Bearer " + os.environ["LUMI_API_TOKEN"]}
url = "http://127.0.0.1:8250/chats"
reply = requests.post(url, headers=headers, json={"message": "What is a closure?"}, timeout=120)
reply.raise_for_status()
print(reply.json()["text"])
```

- `POST /chats`: send `message`, optionally `sessionId` to continue, `agent` for a new chat,
  `project` to check the project, and `waitForInput: true` to wait for a person in Lumi.
  With **Auto-Save Chats** off, chats started directly by `/chats` or `lumi ask` stay in
  memory. An explicit `/sessions` setup still reserves a session ID.
- `POST /sessions`: create a session without sending a message, or supply `sessionId` to
  reconnect. Returns `sessionId`. Include `cwd` and `configOptions` (even `[]`) to receive
  the current options too. Client connectors require `waitForInput: true` and must be
  supplied with each `/chats` request.
- `POST /sessions/list`, `/sessions/options`, `/sessions/configure` and `/sessions/title`:
  use the parameters above for listing, previewing options, setting an option and renaming.
- `POST /sessions/load` with `sessionId` and the same setup options streams `user`, `text`
  and `tool` events, then a `result` with the session details. `POST /sessions/close`
  with `sessionId` releases an idle session. To interrupt a prompt over HTTP, use `/cancel`.
- `POST /sessions/delete` with `{"sessionId":"…"}`: delete an idle chat as above. Returns
  `{}` or HTTP 409 for a busy or paused chat (`session_busy`) or one with sub-chats or jobs
  (`session_linked`).
- For streaming, send `Accept: text/event-stream` on `/chats`. Each `data:` record is JSON:
  `started` includes `turnId`, then `text` deltas, `tool` status and `input` notices, followed
  by `result` (the authoritative answer) or `error`. `POST /cancel` with `{"turnId":"…"}`
  stops that turn only. The original request reports `stopReason: "cancelled"`.

Only one prompt can run in a chat at a time. An HTTP 409 can mean `session_busy` or
`interaction_required`. A disconnected client may already have started work: check the chat
before retrying. Completion means the assistant has answered, not that all background work has ended.

### Edit an earlier message

**Edit** on one of your messages puts it back in the composer, where you can change its text,
attachments, skills or model. A bar above the composer says what sending does, and everything
after the message fades, since sending replaces it. The send button turns into a check: press it
(or Enter) to update and resend, or press **Cancel** (or Esc) to leave the message as it was.
**Preparing edited message…** appears above the composer while Lumi stops any remaining work
and rewinds the conversation.
The normal reply controls return when the new turn starts.

When Lumi changed files since that message, the bar also offers **Undo Lumi's changes to N
files**, on by default: each file goes back to how it was before the message, so the new request
starts from there. **Review** lists the files and what will happen to each (restored, removed or
brought back) before anything changes; untick the offer to leave your files as they are.

Lumi puts back its own changes from copies the chat's session saved, not from git. A file you
changed yourself since Lumi did is left as it is. After sending, the message shows what happened,
such as **Undid changes to 3 files · 1 kept**; click it for each file. The offer appears in chats
started with this version, and not while Lumi still works in the background or when a new session is
already queued for the chat. Very large files have
no saved copy and are left as they are. Editing from the phone changes only the conversation.

### Background work

Running connectors can report Markdown progress, such as Work IQ's search updates. Their
tool rows keep a compact plain-text summary; open a row to read the full formatted update,
including lists, links and code. The update refreshes live and disappears when the tool ends,
without changing its result, error or terminal output.

When Lumi finishes replying while commands, delegated agents or other tasks keep
running, the chat header's running pill says what still runs (**2 running**), with a
face for each agent and a terminal for commands. While Lumi replies, the same pill shows
the agents at work and opens them on the Workspace's **Agents** page.
Once Lumi is ready, open it to see each running task with a live clock and what it is doing right now:
a command's newest output line, an agent's latest step, or a task's progress message.
Click a command to show its newest output lines, or an agent to open its run on the
Workspace's **Agents** page, the same view its row in the chat opens. The list updates
in place while it is open, so an expanded command keeps streaming. While the session is
still active, **Stop session** cancels the work Copilot tracks for that chat, including
detached background commands. If Copilot can no longer stop a detached command (once Stop
has interrupted a running reply), the reply still stops, and the command stays listed as running,
through later replies, until it ends, with a note that Copilot can't stop it.

For work that should outlast a reply, ask Lumi to create a background job. You can see its
status and last result in **Jobs**. A script job can wait or poll for an event such as a
failed PR check. It runs once and wakes the linked chat when it exits, unless the script
explicitly skips the wake. To keep watching after a wake, Lumi needs to start another job.

Scripts can write ordinary output (including JSON), or write a single JSON object to stdout:
`{"invoke":true,"message":"CI failed"}` to wake with a summary or
`{"invoke":false,"reason":"Nothing changed"}` to skip. Lines beginning with `LUMI_INVOKE:`
or `LUMI_SKIP:` on either stream take precedence over JSON; ordinary stderr diagnostics don't.
On Windows, the `powershell` interpreter is Windows PowerShell 5.1 (`powershell.exe`),
not PowerShell 7 (`pwsh`).

### Sources (Windows)

A source lets Lumi work with a website directly, in any chat: “Check my Gmail”, “What's on my calendar tomorrow?”,
“What did Noy write on WhatsApp?”, “Draft a reply to Casey”. Just ask; you don't need to name the source. Lumi comes
with Gmail, Outlook.com, Google Calendar, YouTube and WhatsApp, and can add others for you.

**Accounts.** Lumi first looks for a sign-in in its own browser. If there is none, it asks in the chat, and
**Sign In** opens the site's own page beside it. Sign in there and choose **Use this account**; your request then
continues. Never put a password in a chat. **Customize → Sources** lists your accounts, what each source can do and
the jobs that watch it. Disconnecting an account pauses those jobs; it doesn't sign the website out.

**What a chat sees.** Counting keeps contents out of the chat. Asking for the items, or to read one, shares them
with that chat's model, and a mail Lumi opens may be marked as read. New emails, replies, events and WhatsApp messages
are left open for you to review, unless you ask Lumi to send an email from Gmail without review. If Lumi can't tell
whether an action went through, it says so instead of repeating it.

**Watching.** Say “Whenever Noy emails me, tell me the subject”, or choose **Create job** on a source's page. Under
**Jobs**, a source job says which lists it watches, their inputs, whether new or updated items matter, and
conditions such as *subject contains Lumi*. **Match by meaning** adds a yes/no question (“Is this a bug report?”)
that Copilot's decision model answers for each item from its fields; an item it can't judge from those counts as a
match. This may use credits and needs GitHub Copilot.
**Preview** shows what matches now without waking anything. The first check only notes what is already there. Checks
run on your PC while Lumi is running, at least three minutes apart, so something that appears and disappears between
checks can be missed. In Gmail, every new message counts, also in a conversation you know, but your own replies don't.
In Google Calendar, a repeating event counts once, when it is added.

**WhatsApp.** Scan the code with your phone to connect. Lumi reads the recent messages without opening a chat, so nobody
sees them as read or sees you online. It leaves out locked chats, and archived ones unless you name them. It never sends
a message; you do. WhatsApp's terms don't allow unofficial automation, and it can block numbers for it. Lumi says so
before you connect, so connect it only if you accept that.

**Adding a website.** When you open a useful list in Lumi's browser, such as another inbox, Lumi can offer to save it
as a source. You can also ask (“Save this directory so I can find people by office”) or use **Customize → Sources →
New source**. Lumi writes the integration and tries it. It runs as JavaScript in your signed-in browser, so only use
code and sites you trust, and only where the site permits it. Some sites block the built-in browser or draw their
content in ways it can't read. When a site changes, ask Lumi to fix its source.

On your phone, **Customize → Sources** shows what the PC has connected, and **Jobs** what each job watches. You can
ask, choose accounts and pause jobs there; signing in happens on the PC.

### My Lumi

My Lumi is a Lumi of your own that you text like a friend, in one conversation. It is off until you meet it:
choose **Meet My Lumi** at the top of the chat list (or Settings → Profile → **My Lumi**), give it a name (it
is called Lumi until you rename it), a face — Lumi's mark, an emoji on a colour, or a photo — and a manner
(warm, playful, crisp or professional). Beside your choices it already stands as you make it, its face in a glow of
its colour, typing a hello the way the manner you chose talks, with what it can do. Choose **Say hello** and its
chat opens with it typing its first message, in that name and manner. Its chat then stays pinned above your chats.
On desktop, its conversation's ambient glow uses the colour from its profile when ambient presence is on.

It talks in short messages, as bubbles: yours on the right, its own on the left. Each reply is one message, the way a
friend texts; it sends a second only when it has a second thing to say. After a pause (or on a new day)
the time sits over the next message, and your newest message says how far it got — Sending…, Delivered, then
Seen once My Lumi has taken it. Hover one of its bubbles and its quick reactions rise over the bubble's corner, one
click away; beside any bubble its time and actions appear, to reply to that message, edit one of yours or copy it
(on the phone, long-press to react, reply or copy). It hears of your reactions with your next message and of an edit
right away. It reacts too, and doesn't answer what needs no answer. While it works it can tell you so
("checking 👀") and you can keep writing, as in any chat. For bigger work, My Lumi keeps its message to you short
but briefs the chat doing the work with the goal, relevant decisions and limits. You can open that chat from its
card and see how it stands; when it finishes, My Lumi tells you how it went — or that it ran into trouble.
Updates from other chats wait until My Lumi finishes answering you. Open **chat updates** to see
who reported what. Several updates can share a line, even if they arrived separately. When there's
nothing new to tell you, the line updates without a notification. Your reminders still arrive as before.

Now and then it shares a picture, a card or a file, each as a message of its own,
and numbers come as a chart you can read and switch to a table. It sets its own reminders and check-ins as
background jobs when you ask, or offers to when something is worth following up, and it keeps Lumi tidy: tagging
chats, moving them into projects and suggesting projects. While **Automatic Memories** is on (Settings →
AI Features), what you tell it about your life, plans and preferences is remembered, as in any chat. It keeps up with your recent
chats and where your work stands, so you can talk about them without explaining. It can do anything a Lumi chat
can, and asks for approval as your approval settings say.

The ⋯ in its header edits its name and face, opens its settings or stops what it is doing; a new name or manner
counts from its next message, in the same conversation. Settings → Profile → **My Lumi** also picks the model it
talks on (your default model until you choose one) and turns it off: its follow-ups pause, nothing wakes it and your
conversation waits for when you turn it back on. A paired phone shows the same chat as bubbles, pictures included, first among
your pinned chats; tap its name there to see its card — its face, how it's doing and its manner — or to stop what
it is doing. Editing one of your messages from the phone changes it in place, as on the PC. Its **+** attaches
files straight away, or, on a phone that can take a photo (the Android app or a mobile browser), offers
**Files and photos** and **Take photo**.

### Watching another chat finish

A job watching **Finished** (`idle`) or all events also wakes its chat when the other chat stops
to ask a question. This wake is for the question, not the completion instructions. Even a one-shot
job keeps watching for the result. If someone answers before the watching chat is available, Lumi
skips the question wake. Forms and approval requests don't trigger it.

### Jobs that report only changes

A job that watches for something, such as an approval or a build, doesn't need to post a reply
every time it runs. In the job's editor, **When a run finds nothing new** offers three choices:

- **Post a reply** (default): every run replies, as for digests and reminders.
- **Update one status line**: a run that finds nothing new leaves only a compact row with the
  job's name, when it last checked, how many checks found nothing, and a one-line status. Later
  quiet runs update that row in place instead of adding to the chat.
- **Stay silent**: a run that finds nothing new leaves no trace in the chat.

A run with news always replies normally. Each run reports whether you should hear about it (the
job's condition is met, or it could not check) and gives a one-line status; the next run receives
that status to compare against. While a run is still checking, its row reads **Checking…**. A run
that fails, is stopped, or needs your approval or an answer always shows, whatever the setting.
Quiet runs don't mark the chat unread, notify, or wake chat-event jobs that watch it. Several jobs
in one chat can use different settings; each status-line job keeps its own row. The job's page on
the Jobs tab shows its latest status, when it last checked and when it last had news.

This setting is for time and chat-event jobs. A script job already decides when to wake its chat,
so it has no such setting; use one when a simple check can tell whether something changed, and a
time job when deciding takes judgment or Lumi's tools. When you ask Lumi to watch something, it
picks the setting from your request or asks you once.

### Desktop motion

Focusing the glass composer brings it forward: the whole composer, glass, text and tools together, grows
from just under full size to full size about its bottom edge, starting gently and landing softly, while its
shadow deepens and its rim brightens. It moves on the render thread, so nothing is laid out again and
nothing around it moves, and you always write at full size. The + menu and the composer's lists keep it
forward. Lumi's Strata line draws under what you write at the same time, from left to right, then a
travelling highlight crosses it for two seconds before it rests; refocusing replays it. It stays just as
clear, with no ring, and, in a chat at rest, the presence light behind it brightens in one slow fade. Newly sent messages and live assistant
replies rise into place once, without moving transcript layout or replaying on
history rebuilds, paging, or chat switches. Section navigation and the header's pills use the
same short, interruptible motion, and the welcome-to-chat handoff has no delayed fade.
The existing **Show Animations** setting disables the new message/section entrances and the composer
focus motion (the composer then stays at full size and the line appears at once), and keeps the ring
around the send button still while Lumi works.

### What's new after an update

The first time Lumi opens after an update, a **What's new** card shows what came out since the version
you last saw, however many updates you skipped (on your first update with it, everything since Lumi 1.0).
The release's headline leads — this time Lumi on your phone, with **Connect your phone** to set it up, or
**Phone settings** when a phone is already paired — and the other highlights follow, each with a link to
where it lives, such as the image settings or the Jobs page. **Got it**, ✕, Escape or a click outside the
card closes it, and it doesn't come back for that version. **Release notes** opens the full notes on
GitHub, and Settings → About → **What's new** shows the latest highlights again whenever you like. A new
install starts with the welcome tour instead, and builds you run from source never show it on their own
(`--whats-new`, or `--whats-new-from 1.0.1` to start from a version, previews it without changing what
you've seen).

### Devices

Open **Settings → Devices** on each computer and choose the same network.
This choice applies both to finding computers and to incoming access,
including from phones. Looking for other computers doesn't turn on incoming access.

**Device name** is how this computer appears in Lumi on your other devices.
Give it a name like “Office PC”, or clear the field to follow the system name.
Renaming it in Lumi doesn't rename the computer itself or require pairing again.

- **Tailscale:** connect both computers to the same tailnet. Lumi checks online
  computers on its default port, 47653.
- **Dev Tunnel:** use the same Microsoft account on both computers and keep the
  tunnel private. On a computer you only use to connect, select **Dev Tunnel:
  install if needed and sign in** below the connection choice or in the
  switcher if prompted. This doesn't start a second tunnel. If you start several
  computers together, leave Devices open while they come online. The list checks
  again after setup. You can also use **Refresh** in the switcher.
- **Local Wi-Fi:** use only a trusted private network. Traffic is unencrypted.

Turn on **Make this computer available** on the computer you want to reach.
This both lists it and lets other devices request a connection. Turn it off
to stop incoming connections, including phones, without forgetting pairings.
You can still use this PC to connect to others. Choosing **Off** instead of a network
also stops discovery and removes the switcher. Switching a shared PC to another
network asks first, disconnects its devices and leaves sharing off on the new network.

If you already allowed phone access before Devices, your paired devices can
still connect privately. Choose **Make this computer available** to list it or
**Pause incoming access** to disconnect them. Neither choice deletes the pairings.

Choose the destination under **My computers** or open **This PC** in the
title bar. Only computers on the selected network appear. Saved connections stay
available even when the computer is hidden or offline. For a direct connection
on Tailscale or Wi-Fi, **Can’t find a computer?** accepts the address and port.

The first time you select a computer, its main Lumi window shows a **Connection request**.
You can switch windows or use Remote Desktop to approve it without losing
the pairing screen. Use **Cancel** or **Esc** to stop pairing.
Compare the four digits on both screens. Only if you started the connection
and the numbers match, choose **Allow & remember** on the destination. You don't
type this number. Rejecting, dismissing, or letting the request expire after
two minutes grants nothing. Discovery by itself never asks for access.

If needed, choose **Use a code instead** and enter the six-digit code from
**Access this computer → Pair a computer → Show pairing code** on the destination. The code is
single-use and expires after five minutes. Either method grants access to
chats, jobs, customization, memories and chat defaults.

The title bar shows the selected computer, with a pulsing dot while it connects.
When you switch back to a recent computer in the same window, you can read the last
chat and write a draft while Lumi checks for updates. Sending waits for that computer
to confirm the chat. These previews stay in memory, not on disk.

**Use another computer’s browser.** On the Windows PC with the tabs, open
**Settings → Devices → Access this computer** and turn on **Allow viewing and
controlling signed-in browser tabs** for the paired computer. This permission is
off by default for computers. Both copies of Lumi need to support it, and the
connection must use Tailscale or a private Dev Tunnel, not local Wi-Fi.

On the other computer, switch to that PC and open a chat with a browser. Click
the **globe** in the chat header or **Browser** in its Workspace. The desktop
tab strip controls the actual tabs on that PC. Click in the page to type, scroll
or drag. With the page focused, **Esc** goes to the website, so you can dismiss
a dialog without closing the browser. You can paste text into a focused field;
Lumi doesn’t sync clipboards.
Click the address to copy it, or use the pencil to enter a new address.
While Lumi is working, choose **Take control** before interacting and **Let Lumi
continue** when you’re done. Closing the pane stops viewing without closing the
tab. Only one device can view a chat’s browser at a time. The sharing PC can
**Stop sharing** in the browser toolbar or turn off the permission in Devices.

**Jobs**, **Customize** and **Settings**
stay on that computer. So do the chat's projects, agents, models, workspaces and
uploaded files. Select **This PC** to return to local settings such as appearance
and device connectivity. Drafts stay with each computer, work keeps running,
and an unavailable computer never redirects your message to another one.
If a chat there needs a [tool approval](#tool-approvals), its card is here too: answer it
on either computer or on your phone, and it is settled on all of them.

**Ask Lumi on another computer.** Stay in your current chat and say, for example,
“Ask Lumi on Office PC which build finished last” or “Ask my laptop how much space is free.”
Lumi can list the computers you've paired on the selected network. If two have the same
name, tell Lumi which one you mean. The other computer must be available and both copies
of Lumi must support this feature. You don't need to make the asking computer available.

The other Lumi gets the message, not a copy of this chat. It answers in a new chat there,
labelled with the sending computer, using its own tools, model and permissions. Its answer
comes back here. You can follow up in the same conversation or ask whether it's finished.
If you send your own message in that chat, the asking Lumi can no longer use the old
question to read the next reply or send a follow-up there.
If it needs your input or approval, open that computer in **Devices**. Stopping the wait
doesn't stop work it already accepted. In **Settings → Permissions → Rules**, choose
**Use one of Lumi's abilities → Paired computers** to control access separately from local chats.
For an agent with a limited tool set, select **Ask Lumi** under **Customize → Agents → Tools**.

This is different from **Ask Lumi** on selected text, which stays a temporary, tool-free
side conversation about the open chat.

Another computer's chats look and work as this one's do: the same new chat, header,
composer, menus and keys, and My Lumi's own setup. The **Workspace** button in the header opens
the chat's Workspace beside it, with its plan, agents, Git changes, files and sources, and it stays
open from chat to chat until you close it. In a narrow window it opens over the chat instead, and **Back**
returns to it. Hiding the chat list on one computer hides it on the other.
A few things need that computer itself: its Library, apps, canvases and window screenshots in
the Workspace, an agent's own steps, and chat actions such as **Fork**, **Share** and **Archive**.

On Android, keep your existing pairing or use the Android setup below. Tap the
computer name above your chats to switch. Choose **Tailscale**, **Dev Tunnel** or **Local Wi-Fi**
in the picker. A connected Tailscale or Dev Tunnel PC with Devices enabled can
suggest other available Lumi computers on the same network. On Tailscale,
select a computer and approve there once, or scan its own phone invitation.
For a new Dev Tunnel computer, choose **Android setup** for instructions,
then scan that computer's **Android app** QR and sign in. Once paired, tap
its name to switch directly.
Notifications follow the selected PC.
Removing a saved connection from the switcher only forgets it on this device.
To revoke access, expand **Access this computer** on the computer you connected
to and choose **Revoke** beside the device.

In the **web app**, tap the computer name above the chats. The connected
computer looks for other available Lumi web apps on its selected network.
On Dev Tunnel it checks its saved connections too. A computer must answer
and offer its own web app to appear. If a refresh fails, you can still use
the last list this page received. After you switch, the new computer supplies
the list.
Tap **Refresh** to look again, or **Can’t find a computer?** to enter its
Lumi web address. Choosing a computer opens its own web app. A Home Screen
installation may open it in a browser tab. The new computer handles its own
sign-in and pairing; the browser reuses a pairing saved at that address.
The first computer doesn't relay chats or need to stay online afterwards.
Your current text draft stays with the computer you left. Finish actions or
clear work the browser can't restore, such as unsent attachments, before switching.

### Mobile conversations

On Android and the mobile web app, scroll up through a long reply and tap **↑ Back to your message**
below the header to read from the start. The button disappears when you reach your message or scroll down.

When My Lumi is on, its avatar, name, and latest message sit just below the project picker,
above chat history. It stays there whichever project you choose. Tap it to open your
conversation.

With an updated desktop, tap **Meet My Lumi** there or open **Settings → My Lumi** to set it
up from your phone. Choose its name, face (Lumi's mark, an emoji and color, or a photo), and
manner, then tap **Say hello**. Afterward, tap its name at the top of its chat (or open
**Settings → My Lumi**) to change its face, name, manner, or the model it talks on; the model sits
right under its name. Tap **Save** when you're done. You can also turn it off there without
deleting its conversation. Your choices are shared with the PC and other paired devices. In a
desktop window that shows another computer, the same choices open in the desktop's own dialog.

In the mobile app or web app, **Settings → Send with Enter** lets Enter send a message on
that device; it is off by default. When it is on, Shift+Enter inserts a new line. This
choice is independent of the desktop's send-key setting.

Sending in an older chat brings it back to the top of your recent chats, below pinned chats.
While the list is open, replies and background activity update rows without continually reordering them.

If Lumi is waiting for just one choice or form, tapping the arrow sends your message immediately
instead of submitting the card. Otherwise, tap the arrow while Lumi is replying to steer it. Press and hold the
arrow instead (or right-click it with a mouse) for a menu that opens from it, above your draft:
**Send to steer**, **Add to queue**, **Stop & send** and **Stop session**. While a starter still
has blanks, the arrow moves to the next blank and the menu waits until they're filled in; Back
closes it. **Add to queue** puts the draft in the PC's queue, to be sent as the next turn after the
current reply, just as queuing it on the PC does. Queued messages appear above the phone's composer,
oldest first, with **Steer now**, **Edit** and **Remove**, as on the PC. **Edit** first copies the
whole message to the phone, then has the PC take it out of the queue and returns it ahead of any
current draft. Until the PC confirms it took the message out, its row keeps the copy: if the answer
is lost, or the request doesn't reach the PC (say, the tunnel asks you to sign in again), tap **Edit**
again, even after switching chats or signing in again in the web app. A message the PC has already sent
stays sent and leaves no copy. Editing is not offered for a message carrying files, a reply, comments or chat
references added on the PC, or one with a strategy, which the phone's composer cannot take back
whole. A message with a strategy has no **Steer now** either: it waits for the reply, as on the PC.
**Steer now** also requires a chat open on the PC and an agent that can take messages
during a reply. If the PC turns down a queued message
(say, the chat was just paused), it returns to the composer ahead of anything you typed since,
with its files. **Stop & send** interrupts the current work and sends the draft as a fresh turn.
**Stop session** stops the work and keeps the draft; with no draft, the square in the composer
does the same. If a steered message is still waiting to take effect, **Send now** beside it
interrupts the current turn and sends that same message as a fresh turn. **Send now**, queuing and
the queue controls require an updated Lumi desktop; older PCs keep the send actions they support.

After a reply, Lumi's suggested replies from your PC sit as a row of pills on the composer; swipe
sideways for more. On a tablet, an unfolded phone or a wide browser window, the pills widen to show
more of each suggestion, but never so far that the next one stops peeking in; a long suggestion
gives up a little width when it must. Tap one to send it as it reads, just as clicking a suggestion
does on the desktop, or long-press it to put its words in the composer and edit them first.
Suggestions step aside while you write, attach files, read an older transcript window, answer a
question, or Lumi is working. They follow the desktop's **AI Features → Follow-up suggestions**
setting.

Press and hold a word in Lumi's answer (or double-tap it) to select it right where it is, as
in other phone apps; keep your finger down and slide to grow the selection word by word, even
across paragraphs, then drag either handle to adjust it. A bar floats beside the words with
**Copy**, **Reply**, **Comment** and **Select all**; it steps aside while you scroll and comes
back once the page settles, and a tap anywhere else or Back lets go of the words. **Reply**
quotes the words above the composer ("Replying to Lumi"), and your next message answers them;
**Reply** under an answer quotes the whole answer, and the quote's ✕ cancels it. **Comment**
opens a sheet to write a note on the words, which stay marked in the answer; tap marked words
to change or remove their comment. Comments gather in a bar above the composer that opens the
list of them, and your next message takes them all, even with nothing typed, just as comments
do on the desktop. Your messages show what they replied to and the comments they carried.
Replies and comments need an updated desktop host; with an older one the bar offers **Copy**
and **Select all**. In the desktop simulator a right-click does what a long press does.

Long-press your message to open **Copy**, **Edit**, or **Select text**. As in other
phone apps, the page dims around the pressed message and a compact menu floats beside
it; touch anywhere else or press Back to close it. **Edit** opens an editor sheet and
keeps your current composer draft and attachments untouched: change the message, then
choose **Save and resend** to replace it and the messages after it, or **Cancel** to
leave the conversation unchanged. The editor scrolls long messages within the space
above the keyboard, keeping both actions in view. Editing needs an updated desktop host
and is unavailable for text truncated on the phone. **Select text** selects the whole
message in place, with the same handles and bar. Ordinary touch scrolling never starts
text selection.

Lumi's native Android app is distributed as an official APK on
[GitHub Releases](https://github.com/adirh3/Lumi/releases/latest), not through Google Play
or any other app store. In **Settings > Devices**, make the PC available, choose
**Android app** and scan the QR on a phone you trust. Install the matching APK
if needed, return to the setup page and tap **Open Lumi**. Check the address
and continue in Lumi. On local Wi-Fi, confirm you trust the network first.
The invitation pairs the phone without entering a code or approving a second
time on the PC. **Open Lumi** falls back to the official APK download if the
app isn't installed, never an app-store listing.

The QR expires after five minutes. If installation takes longer, show a new QR.
For **Dev Tunnel**, use the QR, not a typed address. Tap **Sign in with Microsoft**
in Lumi, use the computer owner's account in your browser, then tap **Open Lumi**.
On Tailscale and local Wi-Fi, the QR and fallback code work only once between them.
The copied setup link contains only the address, not the invitation. On these
networks you can also enter the PC's address manually and approve the request on the PC.

From another Android app, choose **Share > Lumi** to bring one or more files, a link,
or text into Lumi. Choose an existing conversation from the list (or search for it),
or start a new one. The shared content is added to that conversation's draft without
replacing text or files already there. Edit or add your message, check the attachments,
then tap **Send** yourself: sharing never sends a message automatically. **Cancel** in
the conversation list discards a share before choosing its destination. Pair with your
PC first if needed; file uploads use the same 64 MB per-file limit as the file picker.
If a notification takes you away from the chooser, the share stays pending until you
return to the conversation list or search and explicitly choose its destination.
An unsupported file is reported individually; other files and accompanying captions
remain available in the draft.

Announced files appear as file chips at the end of the reply that closes their turn (on
their own when a turn has no closing reply), without changing transcript paging or download permissions.
Inline screenshots are also available when that exact raster-image file was successfully
read by a `view` tool call in the same chat, even if it was not announced as an attachment.
Arbitrary markdown paths, failed reads and unrelated files remain unavailable remotely.
Unchanged transcript refreshes retain image downloads and resolved cache paths instead of
cancelling them or replacing visible images; unsuccessful downloads can retry on a later refresh.
The mobile chat drawer follows live desktop ordering and read state while retaining
loaded history pages. New chats use the desktop launchpad's exact tabs of starters, For you
and usual setups, including project, agent, model, reasoning effort, and local/worktree
choice. The desktop selects them from the whole chat index, not the mobile history page.
Selecting one keeps the current draft and attachments and creates no chat until Send.
Setup selections apply only to that chat and do not change global desktop model defaults.
Before the first send, a branch icon and **New worktree** subtitle beneath the mobile
chat title indicate worktree mode. Tap the title to change it; existing chats keep
their usual header.
Older desktop hosts show an update hint instead of inventing different templates.
Mobile and desktop sends use assistant readiness, not background-session activity.
A ready session applies pending configuration changes through same-ID resume without
stopping background work. Queued follow-ups drain when the assistant becomes idle,
not only when every background task finishes.
Explicit external model selections stay with a queued message even if the composer
changes before delivery, including automatic steering.
Question cards keep the selected answer in the phone's display state, including
multiple choices and typed answers, so rebuilding the view retains the answer receipt.
Mobile attachments show their original filenames instead of PC upload paths, and
background-job wakes appear as compact events with instructions and output in a
details sheet. Both presentations also work with older desktop hosts.
Larger attachment selections are parsed before display limits are applied, so the
omission notice does not expose the underlying upload-path instructions.
Android clears transient keyboard geometry on backgrounding and reads fresh native
IME insets on resume, so cached keyboard bounds cannot lift the composer to the top.
New chats show the desktop-resolved reasoning effort and context-window selection for
the chosen model. Older desktop hosts remain compatible and show **Set by desktop**
when they do not provide that metadata; unsupported settings are labelled explicitly.
The phone's model sheet lists models as the desktop picker does: pinned models first in
the order they were pinned, then GitHub Copilot and each connected account with the newest
models first, each row with its cost, context size and any status such as **Needs enabling**.
Every row has a pin: pinning on the phone pins the model on the PC, so the desktop's pickers
and every paired phone list it first, and a pin made on the PC reaches an open phone at once.
A pin the PC refuses springs back with the reason. Reasoning effort and context window stay
docked under the list on a tall screen and scroll with it on a phone held sideways. Older
desktop hosts keep the earlier sheet without pins or row details.
If backgrounding interrupts a send acknowledgement, resume checks for the original
request ID in the desktop transcript before clearing its draft or adopting its new chat.
This confirmation is read-only: it does not resend the message, and newer draft edits
are preserved. Android uses the managed HTTP transport so stopping a live connection
does not leave foreground reconnection waiting on a native streaming read.

If the mobile web app stops unexpectedly, the browser shows a recovery screen instead of
automatically reloading the same chat. **Back to chats** opens the list without loading the
previous conversation, even if it is still open on the PC. A saved draft comes back when you
choose its chat, or **New chat** for an unsent first message. **Reload Lumi** retries the screen
you selected. If the render worker itself failed, either button uses the fallback renderer.
Neither action unpairs the phone or resends a message. Tapping a notification opens its chat;
only tapping a suggestion can send it. The last keystrokes before a crash may not have been saved.

To save battery, the phone keeps one quiet connection and only asks for what changed.
A short app switch (file picker, share sheet, another app for under a minute) keeps
the live stream if it still responds. Lumi gives the background update and resume check
five seconds in total; if the old stream can't be restored, Lumi replaces it without
interrupting a reconnect that's already underway. Reopening later starts a fresh
stream without waiting on the old connection. It skips the handshake, and the startup
snapshot omits the chat list, library and settings the phone already holds.
On Android, if the PC doesn't start answering the first connection request within
two seconds, Lumi retries after about a second. A response already arriving and
the next attempt keep their normal time limits, even on a slow network.
Reopening a chat whose transcript has not changed returns no transcript body. Opening a
chat reads its latest messages while the phone subscribes to it, so they appear without
waiting for the subscription; sending, answering, the message actions and loading earlier
or newer messages wait the moment it takes the PC to confirm they are up to date. Sends
and uploads finish even if the app is backgrounded mid-request. Answers stream to the
phone at most every 150 ms, with each batch written in one network flush, and status
and chat-list pushes leave out unchanged plans, pickers and rows. Streamed text is merged
by position, so an answer never loses or repeats a chunk while a transcript is loading.
Retries back off from 1 second to 1 minute and stop after 3 minutes without reaching the
PC; a returning network or **Retry** reconnects at once. Older desktops keep the previous
behavior. **Settings → Connection activity** shows the phone's request and stream counts.

The phone's chat list does not reshuffle while it is on screen. Live updates change rows
where they are (running, unread, title, preview); new chats appear at the top, pinning
moves a chat, and the desktop's most-recent-first order returns when the list is opened
again, filtered or reloaded after a reconnect. Like the desktop sidebar, a chat you send to
moves up. A running chat no longer updates the list at every agent step: the phone hears
when it starts and finishes, or when something its row shows changes. When a chat can enter
or leave a tag or status filter, Lumi refreshes the pages you have loaded, keeping chats
that stay in the same group in place.

The phone app is laid out like the desktop, in its calm graphite. The desktop's text is Segoe UI,
which may not ship outside Windows, so the phone bundles **Inter 4** (rsms/inter, SIL Open Font
License), the typeface of modern product interfaces, in Regular, SemiBold and Bold. It is used for
all of the phone's text, the conversation, the composer and the web app included: neutral surfaces,
with the accent kept for the main action and live work. Inter's lowercase stands as tall as
Roboto's, so its sizes are Android's own: body text is 16 dp (Android's 16sp), secondary text 14.5
and captions 13, which is also the floor for words anywhere in the app; icons are Android's 24 dp.
Your messages are spaced as the desktop's bubbles are, at 1.33 of their size whatever that size is.
On Android the whole scale follows the phone's own **Font size** setting, converted as Android
converts its own text (large text grows less), which Avalonia does not do by itself; **Settings →
Appearance → Text size** makes Lumi's text smaller or larger on top of it, on every platform. Its places are the desktop's:
**Chats**, **Jobs**, **Customize** (agents, skills, connectors and projects) and **Settings**
(with **Memories**), on a glass pill centred in the thumb zone; the open place always wears its
name. Moving to another place glides the highlight over to it while the names trade places, as the
desktop's bar does. The glide sets off with its first frame and eases in over the next few, so a page
building the first time it shows can't make it jump. The new place's page takes over in place: the
chat list no longer slides across the screen for it. The chat list is titled **Lumi**. My Lumi's last message
sits above the **All chats** heading, with search and **New chat** beside the heading. When the list
is docked, **New chat** stays in the conversation's title bar. The chat list
is home: it opens first, a chat opens over it, and Back or a swipe from anywhere returns to it.

The bell beside **Lumi** shows waiting requests, or the unread count if nothing needs an answer.
Tap it for the first eight chats across all projects, requests first, then unread replies. Tap a
row to open that chat. Like the filters, the list opens beside a docked chat list. The bell needs
a PC that sends the notification list; it doesn't depend on phone push notifications.
With a PC that supports it, the bell also shows the same active or paused count as on the PC.
Open it to pause or resume all chats across projects, not just the ones loaded on the phone.

Tap **All chats** to search projects and tags. On a phone the filters open from the bottom.
On an unfolded Fold or tablet they open to the right of the chat list, leaving it in view.
Tap a project to switch straight to its chats,
or choose several tags and one status, then **Show chats**. **Bug** and **Review** match either
tag; adding **Working** narrows those matches to chats doing work, paused or running in the
background. Counts cover the whole project, not just what the phone has loaded. Close the sheet
without applying to keep the current list, or tap **Clear filters** to return to **All chats**.
Search follows the current filters, even when you return to your search with Back.
**Group by status** is off by default. Turning it on replaces dates
with status headings, keeping pins first and sub-chats with their parent. The phone remembers
this choice separately from the PC. Tap **×** by the heading to return to **All chats**.
With an older PC the heading still switches projects.

Switching projects filters history without moving the open chat, even while a message is
sending. For a blank chat it also selects the destination until the first send starts;
choosing **All projects** clears that destination. A chat with no project uses no project's
instructions, even if the PC's sidebar is viewing one. Its own saved checkout is kept independently
of the project.
Each chat title gets a line to itself. Hold a chat to see its project and tag with its actions.
A dot pulses while Lumi works and
stays while a reply waits, a ring marks background work and a pause sign marks paused chats.
The open chat wears the desktop's neutral wash and short accent pipe.
Search results keep a second line with the chat's project, tag and last reply, to recognise a
match by. A chat's header is the desktop's: a glass title pill with the chat's mark, its title and,
in the room the title leaves, its project, which opens its details sheet (it also pins, renames
and deletes the chat). There **Context window** says how full it is and opens the desktop's card,
with what fills it and **Compact now**. When Lumi is ready but something it started still runs, a
pill under the bar says what; tap it to follow each command and agent, or to stop them. **Pause**
sits beside Stop while Lumi works, and a paused chat waits for **Resume** on any of your devices.
The title pill fills the bar between Back (or the list's toggle) and the chat's buttons, **Workspace** and
**New chat**, which is always the bar's top right: beside a docked list, New chat leaves the list for the chat's
bar. A chat that takes a moment to load breathes its outline over
the canvas, with no box of its own over Lumi's glow. Customize lists its sections, with counts, on one card above the section's
items; every item opens: your own agents, skills, projects and memories in the editor, and
Lumi's built-in agents and skills, connectors and jobs on a read-only page with their full
instructions or command from the PC. Connectors and jobs switch on and off right on their row,
grouped on cards like settings (Jobs counts how many are on and paused), and a job's page opens
the chat it runs in. From 700 dp wide (an unfolded Galaxy Z Fold, a tablet) every place keeps its
list beside its content, as the desktop's sidebar does. As on the desktop, lists rest on the graphite
canvas, and wherever something sits beside it, what is open (the chat, a place's page, a file) rests
on the canvas as an island: a step lighter in dark (near-white in light), with a rounded rim, one small
gap clear of the status bar, the cutout, the gesture area and the keyboard, and no line drawn between
list and island; the list's header shares its line with the island's. Alone (on a phone, a folded
Fold, or with the chat list hidden) it is the whole screen in the island's colour, and hiding or
showing the list settles the chat into the screen, or lifts it out again, as the list slides. A
book-posture fold splits at the crease, and a phone held sideways keeps one pane with one-line chrome.
Where the chat keeps 480 dp beside it, the plan, an agent's run and sources open as a panel on the right, one
gap from the chat's island, with the chat and composer still live; below 1200 dp the chat list steps
aside while the panel is open.
With a keyboard, Ctrl+K searches, Ctrl+N starts a chat, Ctrl+B shows or hides the list,
Ctrl+1–4 open the places and Ctrl+, opens Settings; a secondary click on a row opens the same
actions as a long press.

**Workspace**, beside **New chat**, shows everything Lumi did in the chat, as on the desktop: the plan and how far
it is, agents, jobs, the repository's changes, files, edits, skills, links, sources, your messages and what
Lumi set out to do along the way. Tap a kind at the top to see only that, or search all of it. A row opens what it names: a file, a
diff, what an agent answered, a web page, or its place in the chat. On a phone the Workspace covers the
chat and Back leads from a page to the Workspace, then to the chat; where two panes fit it opens beside the chat. It
follows along while Lumi works. Each kind lists up to 200 rows. A **+** after the count means there are more on the PC.
Apps, canvases and window screenshots stay on the PC. The button appears once the PC's Lumi is recent enough to offer it.

The phone's **Settings** open with you and the PC it belongs to (your initial on the accent, then
the PC and whether it answers), and below them its pages, each saying what it holds: the look, how
many memories, the version. **Appearance** makes Lumi yours on the phone, and a live preview, a small chat
in the real bubble, text size and glow, shows every choice at once: the theme (**System**,
**Light** or **Dark**, each drawn as a little chat in that look); the desktop's eight accent
palettes, which recolor buttons, selection, your messages and Lumi's glow; Lumi's own **Text
size**; and **Lumi's glow** behind the chat (off, subtle, balanced or vivid), with an opt-in to
let it drift and breathe while Lumi works, which costs battery. **Restore default look** puts only
the look back; the language stays. **Connection** opens on the PC and whether it answers, **About**
on Lumi itself and its version.

Open **Settings → Chat defaults** on the phone or web app to choose a default AI model and
its **Model effort** (when supported), set the preferred response length, or turn follow-up
suggestions on or off. These settings are shared with the connected PC. The model and effort
defaults apply to new chats; existing chats keep their model. You can still pick a different
model for an individual chat in its composer.

A conversation on the phone wears the desktop's transcript glass at touch size, and so does one
with another computer in a desktop window, at the desktop's own size. Lumi's work is the desktop's own
cards: thinking, steps and groups are line-icon glass chips that say what Lumi is doing, then what it
did and how long it took, and a card at work lists the steps under way or the plan as it advances. While
Lumi goes on, earlier steps fold behind **Earlier work**, except a card you have open, which stays where it is. A
turn's finished work folds behind **Worked for …**, updates included, as on the desktop: once
Lumi stops, a turn without an answer (steered, stopped or cut off) folds up to its last update,
work still running in the background stays in view, and the thinking behind an answer folds with
the work even when it was recorded after it. Among assistant messages, only progress updates fold;
every recorded part of an answer stays visible, even when a turn contains several assistant messages.
A chip opens where it stands, onto its steps, and each step onto its details or its console output;
work scrolls with the page, so a finger that starts a scroll on a card opens nothing. What a chip or a
**Worked for …** line holds comes from the PC when you open it, and a thought or a console follows along
live only while it is open, which keeps chats quick to open and easy on battery and data. In a desktop
window, another computer's chat also opens by itself a thought while it is being written and a command
left running, as that computer's Lumi does. The files a turn
changed are listed under it, with the lines each gained and lost. With a PC that hasn't been updated yet,
the phone shows the same cards from what that PC sends. An agent's line opens onto what it was asked and what
it answered; its own steps stay on the PC. Open an answer's sources chip to see the pages and their
excerpts. The phone asks for the excerpts only when you open the list. Files appear as chips too,
with the chat's plan after the last answer and its model and time beside copy and share, whose glyphs sit a short
step apart as the desktop's do while each keeps a full touch target. A question Lumi asks is the
desktop's question card in touch mode: each option, the reply field and its send button are full
touch targets at the body size. Your messages carry their
time as the desktop's bubbles do and use the width beside a narrow gutter. Every place's list
scrolls under the floating places, as the chat list does. The pill is the desktop's navigation pill
in the desktop's materials: the surface at 40% under an unbroken hairline and a small shadow, with the
open place's accent glow inset concentrically. On mobile, only the pill frosts the rows passing beneath
it, so they show through as softened shape and colour; around it they stay sharp and fade out toward
the screen's edge. Every popup is glass as the desktop's
menus are: the page shows through the sheet as frosted colour and light, behind a light dim.

The composer shows what the next message carries, as the desktop's does: the chat's project,
agent and skills as quiet chips above the message, each with a small tile in its kind's hue, in
new and started chats alike. Connectors are tools the chat may use rather than what a message
carries, so, as the desktop keeps them behind its Connectors button, the phone keeps them behind
**+**. A chip opens its picker. **+** opens a sheet with files and photos and one row each for the
agent, project, skills and connectors, saying what is chosen now. On a phone or tablet, in the Android
app or the web app, the sheet also offers **Take photo**: it opens the phone's own camera, and the photo
you keep is attached as a picked one is (named like `IMG_20261207_175238.jpg`), with nothing left behind
on the phone. Backing out of the camera attaches nothing. Lumi itself asks for no camera access, since the
camera app takes the shot; a browser may ask once for its own camera permission. The web app offers it
where the mobile browser can open its camera for a file (Chrome, Samsung Internet and Firefox on Android,
Safari on iPhone and iPad); desktop browsers keep **Files and photos** only. An agent or project is one
choice that closes its picker; skills and connectors switch on and off in place. The pickers list
what the PC has (connectors that are on), and keep a skill or connector the chat already uses even
when the PC no longer lists it, so it can be taken off. Every change reaches the PC as the
desktop's menus do, and `@`, `/`, `$` and `#` still work while typing. Type `#` and choose a chat
to reference it right where you're writing, on your phone or PC. A chat chip appears with the
attachments. Delete the inline reference or remove the chip to leave that chat out of the message.
**+** and send are
two discs of one size at the composer's ends, in the desktop's line glyphs: send is quiet until
there is something to send, Lumi's gradient once there is, and to stop while Lumi works the quiet
disc a shade stronger, its square in the theme's own ink, with a breathing ring. The model sits beside send, as on the desktop, and opens its picker: the
models by provider, then the reasoning effort and context window as the desktop's segments. The
chat's own settings (plan, Git changes, workspace, pin, rename and delete) open from its title.

The iPhone PWA fills the Home Screen app's full viewport; Safari tabs instead follow
the dynamic browser toolbar height. Backgrounds run edge to edge, while controls
respect the notch and home indicator, including after rotation and resume.
The browser composer keeps the same small bottom gap as Android instead of sitting
above a blank home-indicator strip. Its inner padding keeps its controls clear of the
indicator; other surfaces retain the full safe area, and keyboard spacing is unchanged.
The browser's measured safe areas remain authoritative instead of being overwritten
by native resize notifications. Keyboard overlap is measured against the actual
canvas only while an editable field is focused, so browser resizing, zoom, or a
dismissed keyboard does not add a second bottom gap. In iPhone Home Screen apps and
Safari tabs, Lumi keeps the chat anchored and uses the visible height above the
keyboard toolbar. Android browsers resize the app above the keyboard, as Android
apps do, instead of panning the whole page up to the editor.
Pairing and other browser fields scroll into view when the keyboard reduces their
available space, keeping the keyboard open and the caret in place.
When you reply, comment or edit a message, the browser keeps the caret in the visible
editor. Text fields use at least 16 CSS pixels to avoid Safari's automatic focus zoom
without disabling pinch zoom.
Browser chrome and startup backgrounds follow the selected Light, Dark, or System theme.
The .NET 11 PWA needs a browser with
[WebAssembly exception references](https://caniuse.com/mdn-webassembly_exceptionsfinal):
Chrome or Edge 137+, Samsung Internet 30+, Firefox 131+, or Safari/iOS 18.4+.
If Lumi won't open on an older browser, update the browser (or iOS for Safari).
On Android, the native app does not have this browser requirement.

The Release PWA uses ahead-of-time compiled WebAssembly. The mobile transcript realizes
only turns near the viewport while retaining the full loaded page and offscreen streaming
updates, avoiding eager layout of every markdown answer when opening a conversation. Turns
about to be seen are built at once. Just beyond them, Lumi prepares one item or part of a
Markdown answer at a time. When you pause to read, it can prepare the next two turns in the
direction you're scrolling, within the same loaded page. Past a viewport and a half, a
prepared turn stays attached but hidden at its reserved
height: returning reuses its styles and templates instead of attaching them again. Hidden
markdown defers updates until it becomes visible, and leaving the bounded transcript page
releases its turn controls.
When you switch chats, Lumi shows what the phone already has while the PC confirms or
replaces it (see [Chats on your phone](#chats-on-your-phone)). Nothing is sent, answered or
marked read on the strength of the phone's own copy.

The ordinary browser renderer shares a thread with layout and .NET, so per-frame work
is kept small: native browser editors are only updated when their position, text or options
actually change (open sheets are tracked rather than searched for after every layout pass),
code blocks lay out highlighted code as one text with colour ranges instead of one element per
token (shaped once per content, with one run style per colour), and the drawer and search
results are one virtualized list of headers and rows, so row controls are recycled across date
groups. The PWA runtime uses a 16 MB young generation, so garbage collections interrupt
scrolling and typing about a third as often. Glass surfaces reuse their Skia filter and paint
objects from frame to frame.
Island elevation uses Skia's rounded-shadow masks instead of filtering a pane-sized image,
avoiding large temporary textures on wide, high-DPI screens such as an unfolded Fold.
The rounded content clip and rim remain; switching places also keeps the hidden chat's
geometry until it is shown again rather than flattening and rebuilding it.
Lumi uses a 128 MiB Skia resource-cache budget per GPU context on desktop, native Android,
both browser renderers and the mobile simulator. This gives high-DPI surfaces and glass-filter
intermediates more room to be reused. It is not an upfront allocation or a hard cap on total
graphics memory: resources still in use and buffers outside the cache can exceed it. Rendering
resolution and quality are unchanged.

On compatible Chromium and Firefox browsers, Lumi can draw on a separate thread
while it handles input and lays out the page. This needs WebGL 2 and a secure,
cross-origin isolated connection. If the render worker cannot start, Lumi opens
with the ordinary renderer instead. If the browser closes during startup, reopening
Lumi temporarily skips that worker. Safari and browsers on iPhone and iPad use
the ordinary renderer by default. If Lumi stops while you're working, it offers
to reload rather than automatically discarding an unsent draft.

`/app/?workerframes=clock` explicitly selects the copy-free worker clock on compatible
Chromium browsers (its frame clock adapts the MIT-licensed
[flutter_shim](https://github.com/aumb/flutter_shim) approach). Use `workerframes=0`
to disable both worker paths, or `workerframes=1` to
compare the old bitmap-copy path with a renderer status badge. The badge reports worker
ticks and bitmap updates, not display FPS. All three overrides survive cache recovery
and app reload without clearing pairing. Normal launches show no diagnostic badge and
do not record or upload profiling data.

Mobile uses Strata's short, interruptible rise-and-fade motion for chat switches, new chats,
page returns and Library categories; native forms and pairing steps fade without moving
their input overlays. Sent bubbles and fresh live
replies/activity arrive once; initial history, paging, server echo reconciliation and
offscreen arrivals do not replay message entrances. Adding an item keeps the existing
turn's controls alive, and entrances only change opacity/transforms, not transcript layout.
Touch feedback eases on the button surface while its full-size hit target stays fixed;
history selection remains instantaneous to avoid a previous-row highlight flash.
Sending still shows the local bubble and Thinking before network I/O; motion never delays
send, Stop, steering, or the native keyboard.
Entrances run on the render thread, so queued UI work cannot consume their playback time or
shift scroll anchors. Picking a different chat from the full-screen list goes straight
to the conversation's entrance, without waiting for a second slide. Swiping the list
and returning to the chat already on screen keep their usual movement. The new
conversation appears when its visible messages are ready. Rendered-pixel tests check
partial-opacity frames and visible travel.
Chat details and the model picker live in the shell's modal overlay, alongside the project picker,
not inside the conversation's clipping and layout subtree. The overlay follows the conversation
pane's bounds, including docked navigation and foldable insets, while keeping the chat's native
editor behind the sheets through dismissal.

Tap the model name in the composer, or open **Chat title → Model**, to change the model or
reasoning effort while Lumi is replying, even if the chat isn't open on your PC. Reasoning effort
takes effect from the next step, with a brief confirmation in the chat. Picking a model closes
the picker. The change normally waits for the reply to finish; tap **Switch now** above the
composer to interrupt the current step and continue the same work with the new model, including
when switching between GitHub Copilot and your connected accounts.

The mobile conversation is an unlimited canvas: history runs edge to edge underneath the floating
top bar and composer, resting clear of both. Everything that floats over moving content is one
material, the composer's floating glass: the composer, the top-bar buttons and title pill, the
project lens, the places, jump-to-latest, the working and background-work pills, connection and
update notices, and the search field all share the same tint, the same frost (Strata's
`StrataBackdropBlur`, light enough that text passing beneath is a soft blur while Lumi's presence
settled behind the composer still glows through), a rim lit from above, and the same quiet
elevation: a tight contact shadow, a soft pool just below and a one-pixel highlight inside the
top edge. A press lowers a surface and lifts its tint. Glass buttons and fields are drawn 44 DIPs
tall inside their 48-DIP targets. As on the desktop, history passing under the top bar softens
under a frost and a light veil that cover the bar and fade out just below it, visible yet never
legible; beneath the composer, which spans the conversation, a scrim frosts only the gesture
area. The chat list and every place's page veil their headers the same way.
Mobile uses one continuous, theme-aware presence field, following the desktop choreography:
it gathers at the welcome greeting, rises into the live answer while working, and settles
back behind the glass composer when an existing chat is idle. There is no separate composer
light. The resting field is steady rather than a continuous animation, as bright as Settings →
Appearance → Lumi's glow sets it, and gone when the glow is off.
Continuous presence drift and breathing are off on mobile by default, including while working,
unless the user lets the glow animate while Lumi works;
focus travel and event pulses remain finite. Typing and loading indicators animate only
while active and visible. The cached chat is hidden on other pages without being unloaded,
and application backgrounding pauses lifecycle-managed activity across the shell. The
presence follow timer stops when covered/backgrounded and shortly after the turn settles.
The Settings
and Search pages also scroll under their floating headers. Glass surfaces share one lit keyline and
soft elevation; their blur is painted before the tint and border so the chrome stays
crisp instead of being filtered into itself. At rest no
scrim is drawn, so idle screens spend no extra GPU time. A settled final answer offers one-tap
**Copy** (confirmed on the tap, before the clipboard write completes) and, on Android, **Share**
through the system share sheet. Finished work collapses to a compact "Worked for …" disclosure.
Initial history counts that disclosure once, not every hidden preamble and activity step,
so tool-heavy chats still open with several recent prompts and replies. Expanding it keeps
the original steps available; older history and retained source text remain bounded and paged.
Large history pages shrink at whole-turn boundaries to stay within the response limit.

A new mobile chat opens on the desktop's launchpad, made for touch. Chats waiting on you (a question,
a reply you haven't read) gather in one quiet capsule at the top whose sheet opens them. Lumi's mark
sits in the presence over the greeting, your name in the accent, with the line the desktop shows
beneath it (in a project, where its brief says the work stands). The desktop's tabs follow, **For
you** and then Plan, Shop, Learn, Write, Documents, Money, Computer and Code, on a strip whose pill
slides to the tab you tap; the open tab's six starters are the desktop's glass capsules, centred
line by line, each with its icon and its blanks in the accent, two sharing a line where they fit.
Switching tabs never moves the tabs under your finger. A starter never sends: it fills the composer
and selects its first blank, and the send button becomes **Next blank** until each blank has had its
turn, then sends. The PC notes which starters you pick, so **For you** learns your habits on either
device.

Your starters sit on the composer they configure, within the thumb's reach, as on the desktop:
the ones you keep, then **Just chat** and the projects and agents you start chats in most (each
marked by the icon you gave it, else its project's initial on the project's own hue or its
agent's glyph). Tapping one checks it and shows its project and agent on the composer; tapping
it again puts back the draft it replaced. When no starter fits your chat, a dashed capsule shows
where it starts, with a pin that keeps it. The row shows as many as fit your screen; the rest
gather into a stack whose speed dial rises above it, and the round **+** (or the dial's **New
starter**, or the dashed capsule) opens a new starter: the sheet a kept starter has, filled from
your chat. Tap **Starts in** to pick Just chat, a project or an agent, set its worktree, model and
effort, name it and give it an icon, then **Add starter**; your chat stays as it was. The
starters you keep hold their places: one you pick from the stack takes a suggested one's place,
or, without room, stays in the stack, which lights up to show it's there. Hold
a starter, or tap **⋯** on the lit one, for the desktop's choices: keep, rename or stop suggesting
one Lumi learned; change a kept one's name, icon, worktree, model or effort, or remove it. Changes are
saved on the PC, so the desktop's new chat shows them too. The welcome gives way to the keyboard,
and when the screen is too short for all of it, drops the mark so the greeting, starters and
setups stay in view. Paired with a PC from before these ideas, the phone shows that PC's three
setups and its starters for the hour.

Mobile popups are floating glass sheets. Only the popup is frosted: it blurs the content
beneath its own surface and slides with it, while the page around it stays sharp behind a
light dim. Headers are a title, an optional one-line explanation and a 48-DIP close button,
so sheets carry no redundant Done buttons. Rows are calm and consistent: an optional leading
icon, a trailing check for the current choice, a chevron with the current value for
navigation, and red only for destructive actions; confirmations use pill buttons. Chat details
is titled by its chat ("New chat" before the first message). Projects, models, chat
preferences/actions, Library confirmations, job details, plans, sources and
interactive-answer pickers share this light/dark-aware design. Sheets retain their system-bar
and keyboard insets, project choices stay in the navigation pane on hinged Fold layouts, and
project lists remain virtualized. Date pickers use readable, rounded day cells with 48-DIP row
height; their seven-column layout adapts to compact cover displays instead of clipping the
last days.

Android Back dismisses the topmost full-screen viewer or sheet before navigating. Settings,
Search, Jobs and Customize return to the screen that opened them, including an open conversation;
the chat list remains the app's home. Library editors still confirm before discarding a draft.
Deleted conversations are skipped when returning through Back history.
Pinch and move your fingers to zoom and pan photos and diagrams in one gesture. Once zoomed in,
lift one finger to keep dragging with the other. You can drag a zoomed photo past the screen
edge to inspect its borders in the center of the viewer. In chat, use two fingers on an inline diagram
so one-finger swipes still scroll the conversation. Double-tap an image to zoom or fit it;
double-tap a diagram, or use **Fit** in full screen, to reset its view. Viewer actions have
48-DIP touch targets and stay clear of the system bars, and native text editors step aside
while a viewer is open.

Tables in an answer are sized to what their columns hold: short values such as numbers and dates
keep a narrow column, and words wrap rather than break. A table that fits your screen shows whole;
a wider one scrolls sideways as a whole, with a soft shadow at each edge where more waits, while a
swipe up or down always scrolls the conversation. Under each table, its tools copy it or open it
full screen, where it scrolls both ways under its header row, in landscape too.

On your phone, tap an attachment in a sent message or a file Lumi shared to open it in the
chat's preview pane. The PC must still have the file; Lumi clears phone uploads after seven
days. Images fit the pane and zoom with a pinch or a double-tap; Markdown reads as formatted
text; in the web app and native Android app, HTML renders as an interactive page in a
sandbox isolated from Lumi and its pairing credentials; code is highlighted (very long files as
plain text); text wraps; and a long press selects text in Markdown, code and text files as in
Lumi's answers, where **Select all** then **Copy** takes the whole file;
CSV and TSV files use the desktop's parsing rules, with a fixed header and right-aligned numbers.
PDF pages are drawn as they approach the screen, both on Android and in the web app. Recordings and
videos play in the pane if the device supports their codecs. SVG drawings switch to **Source**,
JSON and XML to a collapsible **Outline**, and a ZIP opens as folders and file sizes without
extracting anything. TIFF, HEIC and AVIF pictures depend on the available decoder.

**Word, Excel and PowerPoint.** Open a `.docx`, `.xlsx` or `.pptx` to read it without Office
or a third-party upload. The original stays on the computer. The viewer is read-only: fonts and
complex layouts can differ, and Excel shows saved results without recalculating formulas. On a
narrow screen switch Word documents and slides to **Reader** for reflowed text, then **Original**
for the page layout. Reader is a text extraction, not a reproduction of the document. It can
include speaker notes and review comments. Select text or cells to copy them, **Ask Lumi**, or
**Comment**. If a selection is too large, Lumi asks you to select less rather than quoting
only part of it. A question or comment goes into this chat's draft, not straight to the model.
Tap the draft's quote or the file icon beside a comment to reopen its file.

Documents over the mobile viewer's 24 MiB limit, protected or complex documents and unsupported
formats can still be opened in another app or saved within the file transfer limit. For a document
such as an older `.doc`, **Ask Lumi to convert to PDF** prepares an editable request. Nothing
is converted until you send it. A known unsupported type isn't fetched just to show its actions.
On a phone the preview covers the chat and Back returns to it. Where two panes fit (the
Galaxy Z Fold7's unfolded screen, a tablet) the chat moves into the chat list's place and the
file opens beside it, the two meeting at the fold or either side of a hinge; the composer stays
usable, and ✕, Back or showing the chats closes the file and brings the list back. The chat's **Git changes**
(from its title or its Workspace) open in the same place: its folder, branch and submodules, and the changed files as the
desktop's tree. Tap a file for its diff, and use the arrows at the top to go through the rest. A floating
bar offers **Open with** another app, **Share** on Android and **Save** a copy; in the browser
app, **Download** saves the original file and **Share** appears when the browser supports sharing
that file type. Some browsers disallow sharing HTML; use **Download** there. HTML previews use
the complete file rather than a truncated source listing. Long text, code and Markdown are built
a part at a time as they near the screen, so even a long report opens at once; a very long file shows its beginning
(100,000 characters, 2,000 rows or 200 pages) and says so.

**On another desktop in Devices**, previews use the same desktop viewer as local files, including
the interactive CSV table, image gallery and any Windows preview handlers installed on the computer
you're using. HTML runs in a separate browser on Windows, not in the other PC's signed-in session.
Share referenced pictures, styles and scripts in the chat as well; sharing a report doesn't grant
access to its folder. If a linked file is missing, share it and select **Refresh** to read the
report again from the other computer. For a report uploaded from a phone, attach its linked
files to the same message and give each a unique name. **Open a copy**
and **Save** work on this computer, never on the remote original. The transfer limit is 256 MiB
between current desktops and 64 MiB on phones and older hosts; attached images have a separate
20 MiB limit.

Preview every popup without pairing, network calls or real chat data:

```powershell
dotnet run --project src\Lumi.Mobile.Desktop\Lumi.Mobile.Desktop.csproj -- --popup-preview --device "Pixel 8 Pro"
```

This Debug-only simulator fixture always uses an isolated local profile. Its preview selector
opens the existing production sheets and interactive form/date pickers; the device selector
switches between phone, landscape, tablet and Fold layouts.

Preview the whole app — chats in every state, a conversation with a plan, and each place's
items — on local fixture data, for example on the Galaxy Z Fold7's unfolded screen:

```powershell
dotnet run --project src\Lumi.Mobile.Desktop\Lumi.Mobile.Desktop.csproj -- --design-preview --device "Galaxy Z Fold7 — open"
```

The device selector includes the Fold7's cover (412×960 dp), its unfolded screen at the default
and a larger display size (984×1092 and 750×832 dp), book and tabletop postures, and a large
landscape tablet; the readout shows how many panes the layout uses.
Open the fixture chat's **Plan** to try a local image and diagram in the production full-screen
viewers without pairing or downloading anything. Try the CSV table, Markdown, source code or
`Notes.zip` in the simulator. The Android app also has sample Word, Excel and PowerPoint files,
a PDF, an SVG drawing and a short recording. Tap a file, or start with one open:

```powershell
dotnet run --project src\Lumi.Mobile.Desktop\Lumi.Mobile.Desktop.csproj -- --design-preview --open-file fold-layout-metrics.csv
```

A Debug Android build opens the same preview on Android's own renderer (where the glass and the
typeface can differ from the simulator's), for example on an emulator; add
`--es lumi.open_file fold-layout-report.pdf` to open a file, drawn by Android's PDF renderer:

```powershell
adb shell am start -n com.lumi.mobile/crc6470d511f2159c9bd9.MainActivity --ez lumi.design_preview true --es lumi.theme Dark
```

### Use the PC’s browser from your phone

When you first pair the Android app or web app with a Windows PC over Tailscale or a private
Microsoft Dev Tunnel, browser access is on by default. The device can view and control signed-in
tabs in Lumi, not the rest of the desktop. Browser access isn’t available over unencrypted local Wi-Fi.

Already paired devices keep their setting. To change it on the PC, open **Settings → Devices →
Access this computer** and switch **Allow viewing and controlling signed-in browser tabs** on or
off for that device.

When a chat has a browser, tap the **globe** in its header, or open a running browser
step and tap **Live browser**. Nothing streams until you ask.
The page fills the phone, or opens beside the conversation on a tablet or unfolded phone.
It’s the same tab on the PC, not a copy: changing a form, following a link or closing a tab
affects the PC too. Only one device can view that chat’s browser at a time.

- Tap, swipe, pinch to zoom, or hold and drag. Use the keyboard button to enter text;
  the return button inserts what you typed, or presses Enter if the input is empty.
  Standard dropdowns and date fields open a picker on the phone. If a list is too
  large to send, Lumi asks you to choose on the PC rather than showing a partial list.
- Tap the address to copy it or go somewhere else. The tab count opens the tab switcher.
  If the PC is showing the page, its layout wins. Otherwise, switch between the device and
  desktop layouts with the phone/monitor button.
- While Lumi works, choose **Take control** to let the current browser action finish first.
  **Let Lumi continue** releases the browser. A browser action waiting on you won’t be
  blindly repeated on the changed page.
- **Comment** lets you tap an element or outline a region for your next message. Send it
  before leaving the browser session on the PC. For a file field, choose a file on the phone.
  The site receives the file's name, with unsafe characters removed or replaced.
  A completed download on the PC offers a copy on the phone, in the tab it came from.

Close the view to return to chat without closing the PC’s tab. Leaving the chat or putting the
app in the background stops viewing. The PC can **Stop sharing** in the browser toolbar or
withdraw the device’s permission in Settings. If the view disconnects, check the page before
repeating an action. Operating-system prompts, some protected pages and browser audio aren’t
streamed; continue on the PC for those. You can still switch tabs from a protected page.

### Dictation on your phone

The Android app and the mobile web app have a microphone beside send, and your PC does the
listening: the phone streams what you say to the PC while you speak, the PC turns it into text with
the same on-device speech model as its own [voice input](#voice-input), and the words land at the
end of your draft to check before you send. Nothing is installed on the phone.

- **Hold or tap.** Hold the microphone to record and let go to finish, as in a messaging app; slide
  toward **Slide to cancel** to throw the recording away. A quick tap keeps recording hands-free
  until you tap the microphone or **✓**; **✕** discards. Leaving the chat (for another chat, the
  chat list or another page) or switching away from Lumi finishes the recording, and its words still
  land in the draft they were said for, never in another chat.
- **The first time.** If the PC hasn't set voice typing up, the phone offers to download the speech
  model to the PC, saying how large it is; nothing downloads until you agree. The phone shows the
  progress, and the download carries on on the PC if you close it.
- **Microphone access.** Android, or the browser, asks the first time; the next press records. If
  access was refused, the phone says how to allow it again, and a device with no microphone says
  so. The web app offers the microphone only on a secure address: Tailscale HTTPS, a Dev Tunnel, or
  the PC itself.
- **When the PC can't be reached.** What you said is kept, and **Try again** sends it again; if you
  moved to another chat meanwhile, **Try again** waits in the chat you dictated in. A PC that
  restarted meanwhile hears it again from the start.

The desktop simulator takes `--voice-file <16 kHz mono 16-bit WAV>` to play a recording as if it
were spoken; without it, the simulator records the PC's own microphone. A Remote Desktop session
has one only when its client sends it along (Remote Desktop Connection: **Local Resources → Remote
audio → Settings → Record from this computer**, then reconnect).

### Chats on your phone

The Android app and the mobile web app work the same way: they show what the phone already has,
and your PC then confirms or updates it. After pairing, Lumi asks once whether to **keep your chats
on this phone**. The switch stays in the phone's **Settings → Connection**, with how much is stored.

- **With it on.** Lumi opens straight on the chat you left, messages included, before it reaches the
  PC. The phone keeps your chat list, your 20 most recent chats and every chat you open, with the
  earlier pages you read and the pictures in answers. When the PC can't be reached you can still read
  them, search and filter the list, and write drafts.
- **What waits for the PC.** Sending, answering a question or approval, editing, and anything else
  that changes something. Send stays quiet until the PC has confirmed the chat on screen. A chat the
  phone doesn't have says so, and opens by itself once the PC answers.
- **What it doesn't keep.** Files Lumi shared, the pictures My Lumi sends you, and what a step, a thought
  or a **Worked for …** line opens onto, which comes from the PC. A reply still being written when you left
  shows as it stood until the PC says how it went.
- **For how long.** Up to 64 MB of conversations and 64 MB of pictures; the chats you left alone
  longest go first. A chat you delete goes with its pictures. One deleted on the PC while the phone was
  away goes when you next open it, or within seven days.
- **Where.** In the app's own storage: a private folder on Android, left out of its backups and phone
  transfers, or the browser's storage, which the browser may clear. Lumi sends it nowhere, and adds no
  encryption beyond your device's own. Turning the switch off, disconnecting the PC, or removing the
  phone on the PC deletes it.
- **With several computers.** The switch is for all of them, and the limits are for each. The Android app
  keeps every computer's chats apart: switching deletes nothing, and a computer you remove from the phone
  takes only its own.

Either way, the app reopens on the screen, chat and reading position you left, with the text of every
unsent draft. With the switch off, a chat's messages wait for the PC after each start.

### Phone notifications

The Android app and the mobile web app tell you about the same moments the desktop notifies
about — a finished reply, a question, a form or an approval — but only while you're away from
the PC, the way Teams and Slack hold mobile notifications while you're active at your desk.

- **Turning them on.** After pairing, Lumi offers once to turn them on; they also live in the
  phone's **Settings → Notifications**, which can send a test (in the web app the test also says
  whether the browser received it). Android, or the browser, asks for permission once. While
  they're on but not allowed — as for a web app installed from the browser, which the browser
  may treat as a new app — Lumi asks again with one tap each time it opens, or, when they're
  blocked, says where to allow them. The phone's Settings also says when the PC can't send them:
  its own switch is off, or its Lumi is too old. On the PC, **Settings → Devices → Phone
  notifications** turns them off for every phone, sets **Away after** (1, 2, 5 or 10 minutes
  without keyboard or mouse; 2 by default) and sends a test; a paired phone that can hear them
  shows **Notifications on** in the device list.
- **Several phones and browsers.** Each phone, and each browser on it, pairs on its own, and the
  PC notifies every one that has notifications on. A web app is listed on the PC by its browser,
  such as **Samsung Internet (Android)**.
- **When the phone hears.** Locking the PC, or disconnecting its remote session, counts as away
  at once; otherwise **Away after** decides. What happens while you're at the PC waits: if you
  step away without having dealt with it, the phone hears about it then. A reply you saw on the
  PC never goes out, while a question waits until it's answered anywhere. Something that
  happened more than 10 minutes before you left stays quiet. With Lumi open on the phone, 30
  seconds without input on the PC is enough. A chat open on the phone's screen doesn't notify;
  one behind the phone's chat list still does.
- **In the notification.** Each chat shows one notification, from Lumi or the chat's agent; a
  newer one replaces it. Tapping it opens the chat, where you answer. In the Android app, reading
  or answering on any device takes it down everywhere; in a browser it stays until it's replaced,
  dismissed or you open the chat in the web app. Android's lock screen shows a notification's
  words only if Android is set to show sensitive content there; otherwise it shows "Lumi finished
  a reply" or "Lumi needs you".
- **Answering from the notification.** A finished reply brings Lumi's follow-up suggestions
  (Settings → AI Features), so its notification can wait a few seconds, at most 15, while Lumi
  writes them. In the Android app (Android 12 and later) they're chips marked with Lumi's sparkle,
  beside **Reply** to type your own: what you pick or type goes to the chat without opening Lumi,
  once the phone is unlocked, and shows as your message under Lumi's until Lumi starts on it. A paired
  watch shows them as buttons below its reply, and sends the one you pick without unlocking the
  phone. Android's own generated replies are left out, so the suggestions are Lumi's. In the web app on
  Android, the first two are buttons; picking one opens Lumi on the chat with it in the composer
  and sends it as soon as the chat has loaded (changing it first keeps it from going, and a draft
  you left in that chat stays as it is instead); if the chat can't load, it stays in the composer
  for you to send. Safari's notifications have no buttons, so on iPhone and iPad a tap opens the
  chat.
- **In the Android app.** There is no cloud service: while notifications are on, the app keeps
  one quiet connection to the PC over the same private link (Tailscale or local Wi-Fi), as
  Android's remote-messaging foreground service with a silent **Connected to** notice you can
  hide in Android's settings. It checks in every 15 minutes, reconnects at once when the network
  returns, backs off while the PC is out of reach, and comes back after the phone restarts or
  Lumi updates. **Questions and approvals**, **Finished replies** and the connection notice are
  separate Android channels. Each chat is an Android conversation, as in chat apps: an avatar of
  its own (the first letter of its title, on a colour of its own) with Lumi's badge, a place with
  your other conversations, and Android's conversation choices, such as **Priority**, when you
  long-press it. Long-pressing Lumi's icon offers recent chats too. Turning notifications off, or
  forgetting the PC, removes them.
- **In the web app.** The PC sends each notification through the browser's own push service —
  Google's for Chrome, Edge and Samsung Internet, Apple's for Safari, Mozilla's for Firefox — as
  standard Web Push: encrypted so only that browser can read it, signed with a key the PC keeps,
  and delivered even with Lumi closed. Nothing runs on the phone meanwhile, and Lumi runs no
  server or account of its own. Browsers allow this only on secure (https) addresses, so it needs
  either **Tailscale HTTPS** (opt-in from **Settings → Devices → Web app** when using Tailscale) or
  **Microsoft Dev Tunnel** (plain Wi-Fi addresses are http); on
  iPhone and iPad, Lumi must first be added to the Home Screen. **Settings → Notifications** says
  which applies. Turning notifications off forgets the browser on the PC. Some browsers accept a
  subscription but never deliver to it (Edge for Android currently does this); the test then
  says the notification hasn't arrived, and another browser on the same phone works.
  Lumi provides the same round artwork as the native launcher for the web notification's large
  icon. The browser and Android still choose the small status-bar icon's monochrome tint.

The desktop simulator takes `--notifications` (or `--notifications-denied`) to show these
settings and run the real stream, writing what a phone would show to
`simulated-notifications.log` in its data folder; Debug desktop builds take
`LUMI_DEBUG_PRESENCE=away|locked|present` to stand in for leaving the desk.
### Lumi tool availability

You can ask Lumi to manage its own preferences and plugins. For example:

- **“Switch Lumi to the system theme and turn off follow-up suggestions.”**
  `manage_settings` lists supported keys, searches by familiar terms like
  “font size” or “reply length”, and shows current values, defaults and choices.
  Model choices identify the account when the same model is available through
  multiple Copilot accounts. You can change or reset one preference at a time.
  With **Use only your own accounts** on, resetting the default model selects
  the first usable model from those accounts, or leaves the setting alone if
  none is available. The tool covers appearance,
  chat, notifications, default models and automatic AI features, not credentials,
  permissions, sandbox rules or remote access.
- **“Find a plugin for calendar planning and tell me what it adds.”**
  `manage_plugins` searches ten results at a time, shows which plugins are
  installed and can filter by that status. Even a direct Copilot installation
  or a plugin no longer listed by a marketplace can be found and inspected.
  Ask **“Which plugin marketplaces do I have?”**
  (`marketplaces`) or **“Add github/copilot-plugins and show me its plugins”**
  (`add_marketplace`, then `search`). A source can be a GitHub `owner/repo`,
  a credential-free HTTPS Git URL, or an absolute path to a marketplace folder.
  Adding a source doesn't turn on its plugins. `remove_marketplace` won't
  remove default or managed sources or force-uninstall dependent plugins.
  `refresh_marketplaces` refreshes one or all sources and checks installed
  marketplace plugins for newer versions without installing updates. If a
  version can't be verified, Lumi reports that rather than assuming it's current.
  You can also ask to
  install, update, enable, disable or uninstall a specific plugin. Plugins are
  shared with Copilot CLI and can run code. Only install ones you trust.
  Managed plugins are read-only; folder-backed plugins can be turned on or off
  rather than updated or uninstalled. Copilot checks the chat's project or
  worktree when listing plugins and deciding whether they can be turned on or off.

Both tools follow the agent's tool selection and **Lumi's settings and data**
approval rules. Approval cards show the action and target, including the
requested value when changing a setting. Their definitions load on demand through Copilot tool search,
not in the initial chat prompt. Chats offering either tool use search even for
small tool sets, so eligible connector tools can also load on demand. Lumi
still preloads its everyday tools on creation and resume, and helper sessions
keep their own restricted tool lists.

### Private mobile web app with Microsoft Dev Tunnels

The Android app and the mobile web app both work over a **private Microsoft
Dev Tunnel**, without Tailscale on the phone. In **Settings > Devices**, choose
**Dev Tunnel** and make the computer available.

The connection selector has **Off**, **Tailscale**, **Dev Tunnel** (Microsoft
sign-in) and **Local Wi-Fi**. Retry appears only when a private tunnel actually needs attention.

With **Tailscale → Web app**, scan the single-use QR code to pair. A copied
link opens Lumi without granting access: tap **Request approval** and compare
the numbers, or choose **Use a code instead**.
The default HTTP link travels inside Tailscale's encrypted connection;
both devices need Tailscale. If Tailscale isn't ready when Lumi starts, Lumi
retries detection in the background without changing existing pairings.
If Lumi finds a private HTTPS route already serving it, it uses that instead.
Otherwise, the optional HTTPS section explains how to
enable browser caching and push notifications. If needed, a tailnet admin enables
**HTTPS Certificates** once in Tailscale DNS settings before you choose **Use HTTPS**.
Lumi then runs a private Serve session on a separate port, without changing your
existing routes or the Android app address. Switching origins requires pairing
again in the browser; use the new link when adding Lumi to your Home Screen.

**Local Wi-Fi → Web app** also works over HTTP. Unlike Tailscale, local Wi-Fi HTTP
is unencrypted; only use it on a trusted network. Neither HTTP link supports
browser push notifications or service-worker caching.

Desktop setup is guided after selecting **Dev Tunnel**:

1. Lumi reuses the official CLI in its portable `tools\devtunnel` subdirectory
   or on `PATH`. If none is installed, it first asks **Install Microsoft Dev
   Tunnel?**, with **Install & continue** and **Cancel**. No download starts
   without approval. Cancel or dismiss the dialog to leave it uninstalled;
   Retry asks again. Existing installations skip this prompt.
   After approval, the matching Microsoft binary is downloaded into
   `tools\devtunnel` under Lumi's user-data directory. No administrator access,
   system installation, or PATH changes are needed.
2. If Microsoft sign-in is missing or expired, choose **Sign in with Microsoft**.
   Lumi runs the CLI's normal interactive login. On Windows, this uses Microsoft's
   account broker, as `devtunnel login` does in a terminal. The sign-in process
   retains a hidden console context so the CLI can locate Lumi's visible parent
   window; management and hosting commands remain windowless. No terminal is shown.
   Complete sign-in with the account you want to use on the phone.
   Personal Microsoft and Microsoft Entra accounts work; GitHub authentication
   is not accepted for this connection. Lumi does not wait for silent Windows
   authentication or launch an interactive login during unattended startup.
   If the desktop sign-in cannot open, expand **Having trouble signing in?** and
   choose **Use browser instead**. This explicitly requests a device-code flow;
   the trusted Microsoft address and code are then shown with Open/Copy actions.
   The CLI can also fall back to this flow itself if its native broker is unavailable.
   Device codes are not forced as the primary method, which also preserves support
   for organizations that block device-code authentication.
   Sign-in is requested only when needed, not offered as an unnecessary re-login
   on a working connection. Microsoft's CLI replaces its cached login when a new
   sign-in starts; canceling that operation leaves sign-in pending, while the saved
   link and Lumi device pairing remain intact.
   If Windows cannot decrypt the Dev Tunnel CLI's saved Microsoft sign-in, choose
   **Reset and sign in**. Lumi moves the unreadable Microsoft cache aside as a
   backup, then opens Microsoft sign-in. If the sign-in was already repaired
   elsewhere, Lumi reuses it without prompting again. A reset doesn't delete your
   tunnels, change your saved link or unpair phones.
   The visible sign-in flow allows up to 15 minutes for account selection and MFA,
   rather than canceling a still-valid Microsoft code after five minutes.
   **Cancel setup** cancels the owned operation without closing your browser.
3. When the tunnel is ready, choose **Android app** or **Web app** under **Connect your phone**
   to issue a single-use invitation for the phone.
4. Scan the QR and sign in with **the same account**. If sign-in returns you to the
   plain address, scan a fresh QR. In the web app you can also request approval
   on the PC or use the fallback code.
5. For Android, tap **Open Lumi** after installation. Check the address in Lumi,
   tap **Sign in with Microsoft**, then **Open Lumi** in the browser. Keep the
   browser and the app in the same Android profile. After setup you use the
   native app, including its offline copy, notifications and file picker.
   If you were away long enough for access to expire, tap **Sign in again**
   in Lumi. This reconnects the same pairing; it doesn't require a new QR.
   If the computer revoked the phone while it was offline, scan a fresh Android
   QR and confirm pairing again. Canceling or failing sign-in keeps the old
   local copy. Successful replacement clears only that computer's local chats
   and drafts, not the chats on the computer or any other pairing.

Only the current setup step is shown. Browser fallbacks and error details stay
collapsed until needed. Once connected, the setup card is replaced by the
available phone apps. This happens on startup and when remote access
is re-enabled, not only when the connection method is first selected.
The open Devices settings page brings the QR and pairing-code panel into view
when it is ready; background setup does not navigate away from another page.
If the web assets are missing, setup says that the tunnel is connected but
browser access needs the web app package. Desktop switching still works.
Installation and connection tips are available on demand.

Downloads use fixed HTTPS URLs from Microsoft's official Dev Tunnel distribution
account, with redirects disabled, size/time limits, and an executable-format check.
On Windows, a valid Microsoft Authenticode signature is also required before the
download is installed or executed. The verifier uses Windows PowerShell's built-in
security module, not inherited PowerShell Core or user module paths.
Other platforms authenticate the distribution
through Microsoft's HTTPS endpoint; they do not claim Windows signature verification.
The executable is published only after verification; canceled or failed downloads
are discarded. Turning off remote access cancels download/sign-in, without closing
the user's browser. Credentials remain in the CLI's standard platform credential
store, not Lumi settings. Existing installed versions are not silently upgraded.
Automatic acquisition supports Microsoft's Windows x64 binary (including Windows
ARM64 emulation), macOS x64/ARM64, and Linux x64/ARM64 binaries. Linux still needs
the system credential-store dependencies required by Microsoft's CLI (such as
`libsecret`); Lumi does not install system packages with administrator privileges.
For other systems, an existing CLI on `PATH` remains usable.

Lumi creates or reuses only its own profile-specific tunnel and verifies that
**both the tunnel and its HTTP port have no additional access grants before
hosting**. Unexpected ports, protocols, permissions, account changes, or cluster
relocation stop setup rather than silently changing the access policy.
It never enables anonymous or organization/tenant-wide access or reuses a
tunnel with unknown permissions. The phone can remember a short-lived Microsoft
**connect-only** credential for the PC's private tunnel. The PC issues it only
on the active tunnel to a paired phone or, during Android setup, to the holder
of a current QR invitation. Android protects it with the system Keystore and
renews it through the PC while connected. The browser does not share its cookies
with the Android app.
An already-paired browser gets it on its next successful connection; no new code
or separate setting is needed.
It authorizes reaching the tunnel, not reading chats or running commands: those
still require the separate Lumi pairing. Revoking a device closes its live
streams and denies private data and renewal immediately; an already-issued
tunnel credential can reach the gateway until it expires. No host, management
or Microsoft account credential is given to a phone.

The PWA manifest link uses `crossorigin="use-credentials"` so Edge/Chromium
includes the signed-in Microsoft session when checking installability. Browsers
otherwise fetch even a same-origin manifest without cookies and receive a sign-in
page instead of the manifest. No manifest or icon is made public for installation.

When Microsoft sign-in returns a top-level browser navigation to a Lumi API URL,
the server sends the browser to `/app/` instead of displaying the raw pairing
error. Only GET document navigations receive that handoff; API fetches, streams,
and commands still require the paired-device token, and the tunnel/network
checks still run first.

Lumi uses a dedicated Home Screen icon on iPhone and iPad, and separate normal
and maskable icons on Android. If an existing shortcut keeps an old or generic
icon after you update Lumi on your computer, open the current `/app/` link in
your browser and add it to the Home Screen again. Check the new shortcut before
removing the old one.

On HTTPS or localhost, Lumi automatically saves the web app on your device the
first time you open each version. It prioritizes the renderer and language you're
using, then downloads the backup renderer and remaining fonts in the background.
This can take a few hundred MB of browser storage. If interrupted, Lumi can
finish the download next time you open it or reconnect. The browser can reclaim
this space. Plain HTTP LAN addresses don't support this cache.

Once saved, the app can start locally without downloading WebAssembly again.
Refreshing still starts the runtime and reconnects to the PC. The loading screen
shows no conversation or editor. The app cache never includes chat history,
pairing responses, event streams, commands or downloaded files. Your chats are kept
apart from it, and only if you agree: see [Chats on your phone](#chats-on-your-phone).

On a fresh launch through a private Dev Tunnel, the installed app opens its
verified local shell first. If the browser has lost its tunnel session, one
same-origin background request presents the remembered connect credential
while a verified local runtime starts, or before a runtime download. A slow
tunnel or a sleeping PC doesn't hold back an app that is saved on your phone: it
opens and connects when it can.
Normal API and event-stream requests still use the
device's Lumi pairing. The browser renews its credential while it can reach
the PC (Microsoft currently issues it for about 24 hours). If both the browser
session and the credential have expired, or site data was removed, Microsoft's
normal sign-in is needed again. An unavailable PC is not a reason to sign in.
With browser storage available, Lumi restores the last
screen, chat, reading position, and the text of your message drafts. The chat's
messages come from the copy on your phone if you keep one, or else from the PC.
Returning to a running app does not repeat the launch check. If Android reclaims
the browser's graphics context in the background or during a fold change, Lumi
reloads automatically on return behind its splash screen and restores your chat
and draft (falling back to a manual reload prompt only if graphics fail
repeatedly). If the PC becomes reachable after an offline launch, a challenged
connection read can restore the tunnel in the background too. The open app never
navigates or repeats a send or upload to recover. If the remembered credential
can't restore access, it offers **Sign in again**. Lumi does not copy or extend
Microsoft's cookies, and the device stays paired.

The web API transport explicitly includes same-origin browser credentials, uses
Fetch `cache: no-store`, and keeps redirects manual. This applies to every live
request, including reconnects and event subscriptions, so browser HTTP caches
cannot reuse an earlier gateway denial after sign-in is renewed.

The manifest requests **focus-existing** launch behavior, so browsers that
support it bring an open Lumi window forward without navigating it again. This
is a browser-dependent hint, not a guarantee on Android: Edge/Android may still
reload or recreate the page, and Android can discard background apps. Resuming
an existing page no longer performs duplicate lifecycle handshakes. Browser
theme/status-bar colors follow Lumi's Light, Dark, or System preference.
In Android browsers that support native close requests, system Back dismisses
Lumi's topmost page or sheet without reloading. From the chat list, Lumi lets
the browser or Android handle Back normally.

The PWA checks for content-versioned updates on launch, resume and network recovery.
New builds download and integrity-check their startup files before activation.
Downloads use individual integrity-checked cache
adds, with at most four in flight: Safari can reject a multi-file cache operation
even when every asset can be downloaded and cached individually. Every startup file
must succeed before the worker can activate. A retry creates a fresh registration if
a failed first installation left the previous registration without a worker;
it does not clear pairing or existing caches. An **Update ready** banner keeps
the current app usable. The browser applies the update after its old app pages
close, or you can choose **Update now** when only one Lumi window is open.
Lumi asks before restarting over unsent work. The current text draft is saved
locally, but attachments, other drafts, question replies and edits may be lost.
**Keep editing** cancels; active uploads, sends, downloads and remote actions
still need to finish. Update failures offer **Try again**.
Restarting the desktop with unchanged PWA
assets only reconnects; it does not reinstall the bundle or reload the app.
The refresh URL is a recovery fallback, not the normal update flow.

The browser prepares its attachment picker in the background without holding
the splash open. It releases a canceled picker so **+** remains usable after
dismissing the photo/file menu.
Answers submitted from the phone also update the existing desktop question card
immediately, without switching chats or submitting the answer again.

If an open app's tunnel sign-in expires, **Sign in again** appears in the
connection banner and in **Settings > Connection**. It reaches the gateway
without rebuilding the app cache. **Reload web app** remains a separate cache
repair action.

The explicit reload goes through a small, non-cached recovery document. It
unregisters only Lumi's `/app/` service-worker registration before opening a
fresh document, so a browser retaining an older controller does not reload the
same stale runtime. It does not clear cookies, pairing, browser storage, or
verified static caches, and it does not navigate other open app windows.
The recovered document coordinates activation of the waiting update. Older
verified framework caches are retained while other app pages remain open, so
those pages keep their loaded runtime and drafts; subsequent new launches use
the current build instead of depending on the browser retiring an old page.
If recovery fails, the page displays the failed step and the browser's error
message, while keeping pairing and verified caches intact.

In a mobile browser on a secure address, Lumi offers once after connecting to
add itself to the Home Screen. **Install Lumi** opens the browser's install
dialog when the browser makes it available; otherwise **How to add Lumi** shows
the manual steps. Dismissing the sheet, including swiping it away, remembers
the choice. **Settings > Add Lumi to Home Screen** can reopen it. The offer
does not appear in an installed web app, the native Android app, or a desktop
browser. An install suggestion and a notification suggestion never appear
together; after an automatic install suggestion, notifications wait until a
later launch.

**Install as app** does not guarantee a separate Android application identity:
the browser decides whether it creates a packaged PWA or a browser-hosted
shortcut, and it controls the Recents icon. Authentication-protected manifests
and icons may limit packaging by services that cannot use the browser's sign-in
cookies. Lumi keeps those assets private; it does not expose the tunnel publicly
to force an install icon. Reinstall from the current signed-in `/app/` page after
updating, but do not treat that as a guaranteed fix for Edge's Recents icon.

This mode binds Lumi's listener to **loopback only** (`127.0.0.1` and, when
available, `::1`). Both addresses reach the same Lumi window, even with a
separate Debug profile running alongside the installed app. It disables LAN discovery and
does not fall back to LAN or Tailscale if setup or hosting fails. Browser requests
are restricted to their original origin and do not follow authentication
redirects with Lumi credentials. Host-header validation is not relaxed to allow
arbitrary public hostnames.

The URL is reachable at Microsoft's public gateway, but Lumi is **not publicly
accessible**: Microsoft requires the owner's browser session or a short-lived
connect credential. The desktop app obtains its own credential through the owner's
Microsoft CLI sign-in; it doesn't use a browser's session.
HTTPS terminates at Microsoft's gateway and the relay connection to the PC is
encrypted; this is not Tailscale's device-to-device WireGuard trust model.
Do not manually broaden the managed tunnel's access rules or issue/share tunnel
access tokens. Keep the PC awake and Lumi running; the phone cannot reach a sleeping
or powered-off PC.

The tunnel ID, Microsoft service cluster, and actual listener port are saved, so
reconnecting and restarting keep the same link and browser pairing. A saved port
conflict is shown explicitly instead of silently publishing a different URL.
Lumi enables the access link only after saving the route and port. A local save
failure asks you to check disk space and folder access; it is not treated as a
relay outage, and a manual retry saves again before hosting.
Turning off remote access or switching transport stops the owned relay immediately
but retains the private tunnel resource for reuse. Its idle expiration is configured
to 30 days. Microsoft automatically extends this inactivity window with activity;
Lumi does not run a separate renewal timer. If the PC remains inactive long enough
for Microsoft to expire the resource, Lumi recreates the saved route in its original
cluster when available.

Transient relay failures and the initial cached-account check are retried
automatically with capped, cancellable backoff, including Microsoft's
`NoNetwork` / `no_network` broker errors after offline startup or a network change.
Explicit interactive sign-in is never automatically repeated, and missing or
expired credentials still require user action.
Network changes rehost the same route. Settings show **Reconnecting**
instead of a usable link while the relay is down; **Reconnect** retries without
rebinding the local listener. Lumi observes the CLI's live relay-close, restored,
and terminal host-error messages instead of waiting for the process to exit.
The CLI can recover in place; if its recovery stalls for 90 seconds or reports a
recoverable terminal host error, Lumi replaces only its owned host through the same retry
path. A previously connected host can hold expired in-memory credentials, so
Lumi first relaunches it to reacquire credentials from Microsoft's credential
store. If fresh setup still requires authentication, Lumi asks for explicit
Microsoft sign-in rather than repeatedly restarting or opening login unattended.
The listener, saved link, phone pairing, and running chats remain unchanged.
An explicit "another host has connected" conflict instead stops automatic
recovery and shows an error. Stop the other host before manually retrying; Lumi
does not automatically reclaim the tunnel from it.
On the phone, Microsoft's gateway session can expire separately from Lumi pairing.
On launch, the browser can renew the gateway session before Lumi opens. While
Lumi is open, it keeps the current screen in place and shows **Sign-in required**.
Choose **Sign in again** to open the gateway with the tunnel owner's Microsoft
account. Live chat data and actions still need both a valid gateway session and
Lumi pairing.

If the browser stopped the app in the background, Lumi restores its last screen
and current message draft from that browser's local storage, then reconnects to
reload the chat at its saved reading position.
It does not keep a local copy of the transcript, attachments, or unsaved form
answers. Disconnecting or re-pairing clears the saved screen and draft.
An app update stays ready until the old app has closed or you choose **Update now**.
Long-lived web requests use the CLI's disabled relay request timeout; Lumi's own
request/body limits and SSE silence deadlines remain in force.

Dev Tunnels is a Microsoft preview service without a production SLA. Tailscale and
explicit local-network connections are unchanged and remain available separately.
Developer builds need the browser assets published to the desktop executable's
`remote-web` directory (or `LUMI_REMOTE_WEB_ROOT`); release packages include them.

If the phone browser loses its graphics context, Lumi shows an explicit **Reload Lumi**
dialog rather than silently discarding an unsent draft. Recovery dismisses message text
selection, owns keyboard focus and suspends native text editors until reload.

### Lazy MCP initialization

In **Settings > AI & Models > Connectors**, enable **Fast Connector Initialization**, then
**Lazy Connector Initialization** (off by default). Changes apply to new sessions; existing
sessions keep their configuration. Chats in a project whose [sandbox](#sandbox) is on start
their local connectors directly, in the sandbox, whatever these settings say.

The first connection starts the real local MCP server and learns its initialization
metadata and complete tool definitions. Saved catalogs have **no age expiry**.
Later connections can use an older, last-known snapshot: the proxy answers
`initialize`, ordinary `tools/list`, and `ping` without starting that server.
The first real operation, such as `tools/call`, activates or joins the shared
backend and checks live discovery against the catalog that client saw before
forwarding the operation. Each client keeps its own stable discovery view, even
when clients share one running backend. Tool results are never cached, and tool
calls are not replayed after an uncertain failure.

Use **Refresh Connector Tools > Refresh catalogs** in the same settings group to clear
stored catalog snapshots and mark current chats for safe reconnect on their next
turn, preserving their session history and preferences. Active work finishes
normally: refresh does not force an interruption or kill a busy backend.
Ordinary last-owner cleanup may still stop a backend as usual. Refresh is an
explicit user action, never a timer; catalogs are rediscovered when chats reconnect,
not eagerly by the button itself.

This is deliberately conservative:

- Only tools-only stdio servers with a supported protocol version and a recognized
  client initialization are eligible. Notification-capable SDK tool servers are
  accepted: the proxy advertises `tools.listChanged: false` for its stable client
  view, rather than promising live tool-list updates. Use explicit refresh to
  request a new catalog.
- Remote HTTP servers, resources/prompts/other unsupported capability kinds, roots,
  and unknown client extensions retain eager initialization in this iteration.
  Copilot's advertised sampling and MCP Apps/task support are accepted when warm-up
  succeeds without callbacks; advertising client support does not mean a
  tools-only server uses it.
- Only successful, complete, unpaginated `tools/list` responses to absent/empty
  parameters (or an optional progress-correlation token) are cached. Backend
  pagination remains eager; cursors are not reused across sessions.
- Before a cached tool call is forwarded, validation checks the selected tool's
  **full advertised contract**, server name, negotiated protocol, and instructions.
  A server version change, tool-list reordering, or unrelated tool additions alone
  do not block that call. If validation fails, the operation is not forwarded;
  refresh and reconnect to rediscover the server.
- MCP does **not** promise cross-run catalog stability. Package dependencies,
  external sign-in state, and remote configuration can change without changing the
  launch configuration. Descriptions can therefore remain stale until the server
  is needed or an explicit refresh is requested; reuse is not a freshness guarantee.
- Cache keys include the configuration, working directory, effective launch
  environment, client initialization profile, and identifiable executable/script
  file stamps. Cache files contain server discovery metadata, not configuration
  credentials or tool-call arguments/results, in Lumi's `mcp-discovery` app-data
  directory. Missing, corrupt, oversized, or unreadable cache data falls back to real
  discovery. Storage failures are logged without failing a successful MCP response.

Current 2025 protocol versions are tested; newer/unknown protocol versions remain
unsupported by lazy discovery. This is not a claim of full MCP 2026 support.
The proxy rejects the newer `server/discover` request with method-not-found without
starting or binding a backend, so Copilot can fall back to the supported
`initialize` handshake with its actual client profile.
Servers requiring bidirectional client callbacks still need direct Copilot
connections (turn off Fast Connector Initialization); lazy mode does not add live
callback forwarding.

Package-launcher text on stdout (for example, NuGet credential-provider startup
messages) is logged and retained as redacted diagnostics rather than failing the
MCP connection. Malformed JSON-RPC, process exits, and initialization timeouts still
fail explicitly; startup failures include the recent captured output.

## Tool approvals

How much Lumi does on its own is one choice, enforced by GitHub Copilot's native permission
controls (Microsoft.Copilot.SDK **2.0.14**, runtime **1.0.127**), never by asking the
model to check first. Lumi only chooses them and installs them again on every session create and
resume, because the runtime keeps neither rules nor session approvals across a resume.

| Mode | Native control | What happens |
|---|---|---|
| **Full access** (default) | `allow-all` mode | How Lumi has always worked: commands, file edits, connectors and Lumi's abilities run without asking. Never and Always-ask rules still apply. |
| **Auto-review** (Preview) | `assisted` mode | GitHub Copilot's reviewer checks each request against what you asked; Lumi runs what it approves (with a receipt) and asks you about the rest, showing the reviewer's reason. Each check is an AI request on your account. The runtime ships the reviewer as an experimental feature, so Lumi turns on its `AUTO_APPROVAL` flag (`COPILOT_CLI_ENABLED_FEATURE_FLAGS`, keeping any flags you set); it only unlocks this mode, so chats in other modes never call the reviewer. With **Use only your own accounts** on, or when the reviewer is unavailable, the chat asks like Ask first. |
| **Ask first** | `manual` mode | Lumi asks before commands, file edits, connectors and its own abilities. Reading files in the chat's folder doesn't ask, as in Copilot's own apps. |

**Where it's set:** the welcome tour explains the modes with a live demo and preselects Full
access; **Settings → Permissions** sets the default; **Customize → Projects → Approvals** sets a
project's mode and rules; the shield beside the model picker sets one chat's mode (**Follow
default** returns it to its project or the default). A chat's own choice wins over its project's,
which wins over the default. Existing chats, projects and jobs have no choice of their own, so they
keep Full access until the user changes something.

**Rules** (Settings → Permissions, everywhere or for one project): **Always allow** and **Never**
become native session rules for a command prefix, file edits or reads (optionally a path), a
connector or one of its tools, or a Lumi ability (browser, desktop apps, web pages, Lumi's settings
and data, other chats, paired computers). Never wins even in Full access. **Always ask** becomes the native
managed-settings Ask layer, which requires a person even in Full access; it is fixed when a session
starts, so changing one rebuilds that chat's session before its next turn.

**Approval cards** appear in the chat that owns the request, on the PC and on every phone or computer
that shows the chat: the exact command, the file and its diff, the connector with its arguments, or the
Lumi ability. A command too long for the card is whole under **Details**. **Allow**, **Allow for this chat**,
**Always in _project_**, **Deny**, or Deny with a note that reaches Lumi as feedback. The first answer
settles the request everywhere. Remembering
uses Copilot's native session approval and saves an Allow rule only after the runtime accepts the
answer; every open chat takes it on at once. **Settings → Permissions → Remembered** lists and
forgets them: each time Lumi applies a chat's policy it clears the session's own approvals and
installs the saved rules again, so a forgotten approval stops applying even in an open chat.
Always-ask, sandbox-escape
and unrecognized requests offer only a one-time answer (unrecognized ones can only be denied); **Allow
all** in the waiting bar leaves sandbox escapes to their own cards. A bar
above the composer and an amber shield on the chat row show what is waiting; answered cards fold
into receipts. Stop, session release, disconnect and closing the chat retire waiting requests
without answering them.

**When nobody is there:** turns driven by jobs or other chats are unattended until they settle.
**Wait for me** (default) pauses and notifies; **Skip that action** answers the runtime's native
"user not available" and leaves a receipt. Turns sent from the composer or the phone app, and
Regenerate or Edit, wait for you.

**Boundaries:** approval decides *whether* an action runs, not what it can reach: this is not a
sandbox. Once allowed, a command, browser or desktop action, or in-process Lumi tool runs with your
account's access (unless its project sandboxes commands, below), and a connector acts on its own service. Existing foreground-consent and
platform-capability checks are unchanged. Lumi tools that only look or talk to you (for example
`ask_question`, `announce_file`, `lumi_browser_look`, `ui_inspect`) carry the native
`skip_permission` flag and never ask, though a Never rule still blocks them; connector tools that
declare themselves read-only don't ask in Ask first. Website and memory rules aren't offered,
because the runtime's URL rules don't cover Lumi's own browser and fetch tools. Cloud sandboxing
and the Interactive/Plan/Autopilot agent modes are separate runtime features these controls don't
configure. Application helper sessions (titles, suggestions, memory, daily briefs and onboarding)
keep their own restricted tools. GHCP and external-account routing are unchanged.

### Sandbox

Projects can run the commands their chats start inside Copilot's local OS sandbox (Microsoft
eXecution Container). It needs a recent Windows 11 update, macOS 15 or later (Seatbelt), or Linux with
bubblewrap 0.5 or later (internet access there also needs slirp4netns, util-linux 2.35 or later,
iptables and `/dev/net/tun`). It's process containment, not a VM: commands run on this computer with your
tools, but reach only what the sandbox allows. It works with or without a GitHub account.

**Where it's set:** like approval modes, in two places. **Settings → Permissions → Sandbox** is your
default: **Sandbox projects by default** (off on a new install), **Internet**, and **Folders in every
project**. **Customize → Projects → Sandbox** chooses for one project: **Your default**, **On** or
**Off**, the same for **Internet**, and folders of its own on top of yours. Your default reaches only
projects with a folder; chats outside projects run in your home folder and are never sandboxed.
When on, commands reach the project folder (a worktree chat, its own checkout) read and write, plus
the listed folders, each **Read & write**, **Read only** or **Blocked** (a folder inside one the
sandbox reaches, such as secrets in the project; Blocked wins wherever it's set). **Internet** lets
commands download packages and reach online services; local network stays open, since Windows needs
it for name resolution and git sign-in. Both pages say when this computer can't run the sandbox, or one of
its features, with the runtime's reason. Lumi also lets commands read the folders of the chat's
skills, plugins and context folders, and the runtime adds its own: temp, toolchains on `PATH` and
the git folders of a worktree.

**What it covers:** shell commands, file search and local connectors run contained; Copilot's own
file tools check the same policy. A sandboxed project's chats don't use **Fast Connector
Initialization**, which would start local connectors in Lumi's own process, out of the sandbox's
reach: they start with the chat, in the sandbox. A chat that started before its project's sandbox
was on starts again at its next message; if it's working, its local connectors stop until then. Lumi's own browser, desktop control and web tools run inside Lumi
itself and aren't sandboxed, and neither are remote connectors. Signed in to GitHub, sandboxed
`git` reaches GitHub through the runtime's credential proxy; `gh` may need to run outside the
sandbox. Secrets in environment variables and files the sandbox can read are not hidden.

**In a chat:** the approval shield's popover shows the sandbox with a switch, so one chat can turn it
off (until turned on again) without changing the project, and **Sandbox settings** opens the
project at its sandbox. The shield's tooltip says when commands run in the sandbox.

**When something needs more access**, the runtime asks and only a person answers, in every mode:

| The runtime offers | The card offers |
|---|---|
| A folder the sandbox could reach (a file tool outside it) | **Allow for this chat** or **Always in _project_**: the sandbox reaches that folder (read, or read and write) and the request runs inside it. The folder is kept with the chat or the project, so later sessions reach it too; the popover's **Forget** drops a chat's. |
| Running outside the sandbox (a detached command, a blocked fetch) | **Run outside sandbox** once, or **Turn off sandbox for this chat**. |
| A retry with fewer limits (a blocked command) | **Retry with fewer limits**: file and process access is recorded instead of blocked, the network policy still applies, and if it is still blocked the runtime runs it outside. |

A command the sandbox blocks without an offer simply fails; the runtime tells the model so, and the
model says so. Lumi sends the policy with every session create and resume, because the runtime keeps
none of it across a resume, and applies changes to a live session at once. An organization's managed
policy can still require the sandbox.

In an isolated Debug profile, `StartDebugPermissionProbeCommand` (on a fresh chat) raises three
real native requests — a command, a new file and a Lumi tool — without sending a model message.
