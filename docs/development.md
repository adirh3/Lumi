# Development reference

[Back to the README](../README.md) | [Contributing](../CONTRIBUTING.md) | [Usage reference](user-guide.md)

Start with [CONTRIBUTING.md](../CONTRIBUTING.md) for tooling, a clean clone,
isolated development profiles and focused validation. This page preserves the
longer build, runtime and diagnostic notes previously in the README.

**Version scope:** these notes describe this source checkout, not necessarily the
latest packaged release. Run repository commands from the repository root unless
a command explicitly changes directory. Set an
[isolated profile](../CONTRIBUTING.md#run-with-an-isolated-profile) before launching
development builds.

Quick links: [build and runtime](#build--run), [embedded browser](#embedded-browser),
[Windows automation](#windows-computer-use-automation), [mobile development](#mobile-development),
[automated QA](testing.md), [critical user journeys](critical-user-journeys.md),
[Strata](#local-stratatheme-development), [architecture](#architecture),
[publishing releases](#publishing-releases).

## Getting Started

### Prerequisites

- Git and the [.NET 11 SDK](https://dotnet.microsoft.com/download), currently
  preview. See [required versus optional tooling](../CONTRIBUTING.md#tooling).

### Clone

```bash
git clone --recurse-submodules https://github.com/adirh3/Lumi.git
cd Lumi
```

> **Note:** The `--recurse-submodules` flag pulls the [StrataTheme](https://github.com/adirh3/Strata) UI library.

If you already cloned without submodules:

```bash
git submodule update --init --recursive
```

### Build & Run

The Copilot SDK is an official NuGet dependency: `Microsoft.Copilot.SDK`
`2.0.14`, restored from NuGet.org. Its native skill-provider API is experimental.
Avalonia is also restored from NuGet.org;
no vendored package feed is needed. No SDK submodule, source build, patch step,
feed credentials, or Node.js installation
is needed to build Lumi.

Lumi embeds the official SDK native Copilot runtime at the version selected by
the SDK (`1.0.127`). `Microsoft.Copilot.SDK`'s build targets select the assets
for each RID, verify the archive against GitHub's `SHA256SUMS.txt` and extract
the bundle. The desktop project supplies a local `DownloadFile` task for those
two requests. It retries transient failures at most twice within the original
timeout and refreshes expired GitHub redirects (HTTP 618). A permanent HTTP
error or checksum mismatch still fails the build without retrying. This
version includes the [managed MCP policy settlement fix](https://github.com/github/copilot-cli/releases/tag/v1.0.127).
Some history cursors issued by this runtime cannot be read by older runtimes after a
downgrade. Explicitly re-enabling a chat's sandbox clears the runtime's session
opt-out; ordinary policy updates preserve the opt-out. The runtime still applies
managed policy to the supplied settings.

Lumi implements the upstream `ISkillProvider` contract for native, lazy in-memory
skill loading. The native `skill` tool handles activation alongside file-based
skills, including reloads, resumed sessions and delegated agents. Lumi's skill
storage, editing and existing app-data Markdown mirrors are unchanged. Native
activation does not depend on those mirrors; no workspace `SKILL.md` stubs or
replacement loader tool are generated.

Settings -> Chat -> Personal skills adds configurable personal skill folders to
the SDK's normal discovery. Defaults cover Claude Code, Codex's legacy skills
folder, Cursor and OpenCode, honoring `CLAUDE_CONFIG_DIR`, `CODEX_HOME`,
`OPENCODE_CONFIG_DIR` and `XDG_CONFIG_HOME` when resolving those defaults.
Only existing folders are passed to the SDK; files are never copied. The same
roots feed the external skill catalog and new/resumed sessions. Removing all
entries is persisted and leaves Copilot's own standard discovery intact. Edits
and Refresh skills update the catalog and invalidate session configuration for
the next send without interrupting active work.
Settings windows sharing a profile keep the folder list synchronized without
overwriting another window's edits or clearing its draft folder path.

The selected agent's authored prompt is supplied once by the Copilot runtime,
not pasted into Lumi's system prompt a second time. Lumi preloads each linked
or chat-selected skill once by its ID, including when the same skill is selected
through both paths. Different skills with identical text remain distinct.
This applies to new and resumed sessions; agent tool restrictions and delegated
agents' native skill preloads are unchanged.

Instructions from an earlier native skill load are reused across turns while
they remain in context; fresh research still uses fresh searches. A new task
does not by itself require loading the same skill again. New skills, explicit
reloads, edits and instructions lost to compaction still use the native loader.

installed plugin directories are supplied on both create and resume because chat
sessions use Lumi's own Copilot configuration folder. CLI `1.0.114` fixed
plugin activation snapshot failures when an already-live session resumes
with those directories. Lumi uses the normal SDK resume call without stripping
plugin configuration, resetting native history, or adding a custom recovery retry.

Official [Avalonia 12.1.4](https://github.com/AvaloniaUI/Avalonia/releases/tag/12.1.4)
introduced both accepted text fixes: batched input-method selection notifications
and empty bounds for zero-length text ranges. Lumi and Strata use the official
12.2.2 packages without a custom core override, local feed mapping or runtime patch.
`Avalonia.Controls.DataGrid` is released independently and remains pinned to its
published `12.1.2` release in Lumi and Strata. The focused input and
text-layout regression tests are retained.
When switching an existing build from the former custom package, use a clean rebuild
(`dotnet build src/Lumi/Lumi.csproj -t:Rebuild`) or a fresh `--artifacts-path`.
If a locally built package occupies the same version in the shared NuGet cache,
restore with a separate `NUGET_PACKAGES` directory first; rebuilding alone will
reuse the cached package.

**GitHub sign-in and runtime:** Lumi uses the official SDK's bundled native
runtime (`copilot[.exe]` + `runtime.node` + bundled helpers) over spawned stdio,
retaining the child-process boundary instead of v2's in-process FFI host.
[Lumi's Copilot build target](../build/Copilot/CopilotCli.targets) prunes only
the duplicate in-process FFI library (`copilot_runtime.dll` /
`libcopilot_runtime.*`) and duplicate wrapper copy (`copilot-runtime[.exe]`) so
build, test and single-file publish outputs stay lean. Both protocol-4 sessions (with per-session
GitHub account isolation via `session.account.setActive`) and GitHub sign-in
(`client.Rpc.Account.Authenticate`, device-code and browser OAuth) run through
that same bundled runtime, using GitHub's first-party OAuth app and OS
credential store; `client.Rpc.Account.Logout` removes only the selected stored
user. A login inherited from the environment or GitHub CLI may be absent from
`account.list`. Returning to it, or switching accounts with extensions running,
releases the handle and resumes the same session ID. When the target isn't the
startup login, Lumi binds the account and waits for its policy before attaching
extensions on that same native session. Otherwise the runtime can supersede its
own extension policy update and reject the turn as a managed MCP failure.
If the pinned login becomes unavailable outside Lumi, bare model choices stay
bound to it and the picker offers the remaining accounts explicitly, even for
the same model. Explicitly signing out of the primary in Lumi still clears that
pin: an older chat with a bare model ID can then use the remaining default login.
Standalone runtime sessions that enable extensions receive the bundled
`copilot-sdk` folder through `SessionExtensionOptions.SdkPath`, and Lumi keeps
`GITHUB_COPILOT_INTEGRATION_ID=copilot-developer-cli` by default so the CAPI
model catalog matches Copilot CLI.
No separately installed CLI, OAuth app, token store, or Node.js installation is
required. For a mirrored build set `CopilotCliReleaseBaseUrl` to a mirror of
the SDK's release assets, including `SHA256SUMS.txt`. A path to the runtime
wrapper alone is not a substitute for the bundle.

Model discovery reads the native `models.list` RPC rather than the SDK's
connection-lifetime-cached flat helper, so the existing on-demand refresh can
actually discover new models. The targeted `DYNAMIC_AUTO_TIERS` runtime flag
also exposes account-bound routing metadata; `HYDRAFUSION_PLAN_V2` enables the
native execution plan required by Max. Models, context limits and the provider's
default Auto tier share one cached native snapshot. A legacy `auto` choice uses
that reported default, not the picker's Standard representative. Only enabled, picker-visible tiers
become choices; `auto:<tier>` is a Lumi selection token stored through the existing
model fields, not a wire model ID. Create, resume, helper sessions and live
switches send native model `auto` with its `capi.autoTier` preference. The phone
receives the same choices through the existing model-option contract.
The picker groups these tokens into one Fusion row using Strata selection
aliases. Its existing effort control selects a tier token; neither the control's
display label nor the Fusion level is copied into native `reasoningEffort`.
Saved tier tokens and normal model reasoning preferences remain separate.
Native committed tiers update session state without overwriting a newer choice
for the next message. A deferred `session.auto_tier_switch_failed` restores the
effective tier only if the failed request is still selected, and adds a
non-blocking warning without terminating the assistant or its background work.
Transient Fusion phase answers are not saved as final replies; only the native
committed assistant message enters the transcript.
Only root-agent session start, resume and model-change events update the chat's
model selection, active model and streaming reply label. A delegated agent can
use a different model; its events must not change the parent's composer or saved
model preference.
Image-only entries and the unauthenticated built-in ID inventory are not chat
models. Provider availability and account policies still apply; Lumi does not
add unavailable models.

**Updating Copilot:** choose a specific `Microsoft.Copilot.SDK` version and
update its `PackageReference` in `src/Lumi/Lumi.csproj`, then rebuild and run
`CopilotPackagingTests` and `CopilotAccountsIntegrationTests`. The SDK's own
build targets fetch and SHA-256-verify the matching native runtime bundle for
each platform automatically; no SDK is repacked and no runtime binaries are
committed.

**Agent runtimes.** A chat runs on one agent for its whole life. Copilot (with
the user's own accounts) is the default; other agents plug in behind
`IAgentService` and `IAgentSession`, which take and return the Copilot SDK's own
option, event and result types.

- `ChatViewModel.EnsureSessionAsync` builds **one** session configuration for
  create and resume: system prompt, tools, skills, agents, connectors, approvals
  and hooks. It never asks which agent will get it. An adapter delivers all of it
  or fails to open; `AnyAgentIsGivenWhatCopilotIsGiven` holds this in place.
- `AgentCapabilities` names only what a protocol can't do (sandbox, pause,
  Autopilot, native rewind and so on), never a product choice.
- `ChatSessionStore` shares an `AgentRuntimeRegistry`. A draft can change agent;
  the first message binds the chat. Copilot keeps its model IDs and
  `CopilotSessionId`; others use `agent:<runtime>[:<model>]` picker IDs and save
  `AgentRuntimeId` and `AgentSessionId`.
- My Lumi is one chat for good, so it goes along with its model
  (`AgentRuntimeRegistry.Moves`). A message already accepted stays with its runtime,
  even during setup. A message that waits for a change of runtime also keeps its
  chosen account, even if another agent reports back or the user changes the next pick.
  Its next message lets go of the old session and opens one on the other agent,
  which gets up to 40 recent bubbles (`ReadCompanionHandoverAsync`). The handover
  stays pending until that agent takes a message (`Chat.NeedsCompanionHandover`),
  even if sign-in fails. Replacing a lost session on the same runtime replays the
  stored conversation as in any other chat (`BuildSessionReplayAsync`).
- A chat that another program starts (`lumi ask`, `lumi acp`, HTTP) runs on the default
  agent only in a project the user shared, and only if the agent asks before it reads as
  well (`ChatViewModel.CanServePrograms`): Claude, Gemini and Grok Build do. Without a project such a
  chat has no tools but its own, and an agent's can't be taken away, so it stays on
  `PreferredModel`.
- Agents' models are offered wherever a new chat picks one: the composer, starters
  and paired phones (`ChatViewModel.NewChatModels`). The phone's Chat defaults and
  `manage_settings` use `SettingsViewModel.AvailableDefaultModels`, including the
  individual Copilot Fusion tiers grouped in the picker, not retired picks a chat
  remembers. The phone's model sheet asks for the agents' models
  without requesting the launchpad (`refreshAgentModels=true` on the snapshot),
  and updates as they arrive without clearing the search. A draft that inherits its
  agent follows a new default; an explicit choice stays with the draft (`DraftAgentPick`).
- An agent without a model queue uses the model and effort of the accepted message,
  even after a saved queue is reloaded (`AcceptedTurnModel`). A later pick is for
  the next message. Pause and Steer now follow the running session
  (`RemoteChatStatus.RuntimeCanPause`, `RemoteQueuedMessage.CanSteerNow`), not the next pick.
- New chats can start on an agent too (`UserSettings.DefaultAgentModel`, chosen in
  Settings or when an agent is connected), and My Lumi follows it until it has a model of
  its own (`MyLumiModel`). `PreferredModel` stays Copilot's or a model account's.
- An agent is one of the user's own accounts, so **Use only your own accounts** leaves
  it alone.
- GitHub sign-in, quota, plugins and account settings stay on `CopilotService`.

**AI features.** `AiFeatureRunner` resolves the feature's model, then the AI Features default,
independently of the source chat. Auto keeps the existing Copilot cost policy and preferred
model account fallback; with neither, it uses the default chat agent. A missing or unsuitable
choice never falls through to another account. The two pickers and `IAgentService.RunHelperAsync`
require `AgentCapabilities.HasIsolatedHelpers`: a runtime must be able to restrict an unattended
session to the tools that feature supplies. This is not guaranteed by ACP's permission modes.

Copilot and API accounts keep the SDK's lightweight sessions and warm, transient suggestion
queries. Each ACP request gets a fresh process and empty working directory. No chat, skills,
project instructions, sub-agents or connectors are attached. The private MCP server starts only
for a feature that brings tools, and permission requests for anything else are denied. Claude Code
uses an empty built-in tool list and no session persistence. Antigravity gets a temporary home
and an agent with `tools: []`; its tool metadata and history go with the directory on disposal.

`Services/Acp` runs any CLI that speaks the
[Agent Client Protocol](https://agentclientprotocol.com). Where Copilot's
runtime acts on the configuration itself, `AcpAgentSession` does it for the CLI:

| Copilot's runtime | For an ACP agent |
| --- | --- |
| System prompt, selected agent with its skills, repository instructions | The CLI's own system prompt field, or ahead of the first message (`AcpSetup`). `AGENTS.md` is included only when the CLI would cut it short |
| Lumi's tools | A private MCP server on loopback (`AcpToolServer`) |
| Skills | The prompt lists them all and a `skill` tool loads one (`AcpSkills`): Lumi's own, and those in the folders of the project, its context folders, the user's personal ones and plugins. Copilot's bundled runtime finds the folders for every agent, signed in or not, so the first message waits for it to start |
| Attached files | A link to each, and a PNG, JPEG or WebP picture of up to 20 MB itself as well, when the CLI takes pictures |
| Steering | A message sent during the reply, for a CLI that supports it, through its own request for that where it has one (`_session/steering`). It counts as taken once the agent has finished what it was saying (`AcpTurn.TakeIn`), as with Copilot |
| Connectors, including those Copilot would discover by itself | Lumi's bundled Copilot runtime opens them for every agent, in a session that is never prompted (`AcpConnectors`, `IAgentService.OpenConnectorsAsync`), so it takes no model request and needs no GitHub sign-in (only GitHub's own connector does). Sign-ins and keys stay there, and signing in, switching off, restarting and GitHub's own connector work as in a Copilot chat. One the runtime would discover by itself is opened from the runtime's own definition of it (`SessionServers`, `ConnectorSession`), because the SDK's types leave out some of that, such as the port a sign-in returns to. The CLI borrows their tools through `AcpToolServer`. It reads those only when a session opens, so a change, such as signing in, reopens it before the next message. A CLI without resume support starts fresh with the transcript. Reopening waits if it would stop a command or sub-agent. Connector apps (MCP Apps) aren't shown |
| Sub-agents | Lumi's own `task` tool (`AcpAgentSession.Subagents`) runs each in a separate session of the same CLI, with the chat's folder, model, tools, connectors, personal configuration and approvals, and tells of it in Copilot's events, so the chat shows the same cards. One in the background leaves the chat free, and its report starts the agent's next turn. Claude's and Antigravity's native delegation tools are turned away so the chat can track and stop every run. Any other agent is told to use Lumi's |
| Approval modes and rules | `AcpApprovals` applies the native rules, then the chat's mode decides or the usual card appears. For Lumi tools and connectors the decision happens once at the bridge, on the actual call, whether or not the CLI asks first. For the CLI's own tools Lumi relies on its permission requests. In Auto-review the CLI's own reviewer settles routine work. It can't know the chat's rules, so with a Never or Always ask rule the CLI asks instead. Where the request still doesn't tell what a call does, a chat with such rules asks a person |
| Tool names in the transcript | Mapped to Copilot's (`AcpToolCall`, and the vendor's `ReadTool`) |
| Model list | Read from a session that is opened for it and never prompted (`AcpAgentService.ReadModelsAsync`), so a new chat offers exactly what its session will have, with each model's efforts |
| Context and session cost | The latest `usage_update` replaces the context counts (`used`, `size`) and optional cumulative `cost`, including while opening, loading or between turns. The context card (My Lumi's profile in its chat) shows the amount in the agent's own unit. A missing cost means unknown, not zero. Starting a new session discards the old snapshot, even before the first prompt. These snapshots never add to token totals or Copilot credits |
| Commands in the background | One still running when its turn ends keeps the session alive (`KeptCommandIds`) and shows as running. The assistant can take another message, but `session.idle` waits for the commands and any turn that reports their results. Stop ends them |

A CLI gives up on a tool call after a while, but a question can wait much longer.
A Lumi or connector tool that outlasts `ToolPatience` tells the agent to go on, and
its result follows as a message in the same turn. A process that ends by itself
between turns is started again with the next message or report, in the same
conversation. If the CLI has lost the session or supports neither resume nor load,
the next message starts a new session with Lumi's own transcript. At app exit
`AcpConnection` finishes closing the agents it started, including any still closing
after a window went away. Normally it closes stdin to give the agent time to exit.
If Stop or disposal interrupts a write, it ends the agent first to unblock the pipe
and waits for the write to finish before closing stdin.

Claude's `Grep` and `Glob` can read a whole folder. A Never or Always ask rule for
something inside it applies to the search too, since the CLI cannot exclude that path.
A relative restriction can match anywhere under the starting folder. ACP applies
Always ask changes live (`TryUpdateAskLayer`); Copilot still takes them at startup.
If a running CLI needs stricter startup settings to honor a new file rule, Lumi stops that turn.

Three things about sub-agents differ from Copilot's. An agent written to have only
some tools isn't offered as one, because nothing keeps a CLI's own tools from it. One
that is done takes no further messages. What it leaves running, such as a server,
ends with it, and it is told so.

Copilot's work goes on when a chat opens its session again with another project,
agent, skill or connector. A CLI's ends with its process (`KeepsWorkOnReopen`), so
the next message waits for the sub-agents first, with **Send now** to stop them. It
doesn't wait for commands the agent left running, which end then.

**Connecting agents.** Settings → AI & Models and the welcome tour offer Claude, Gemini, Grok Build (Cursor),
the rest of the public [ACP registry](https://agentclientprotocol.com) and any command of
the user's own. `AgentConnectViewModel` leads through it, beside the model accounts of
`EasyConnectView`.

- `AgentCatalog` reads the registry and downloads an agent from its maker into
  `agents\<id>\<version>` of Lumi's app data, checked against its published checksum
  where there is one. An agent published for Node.js or uv runs through `npx` or `uvx`,
  and says so when that is missing. Claude's Windows build is only in its maker's GitHub
  releases.
- `AcpAccount` asks the agent who is signed in and offers the ways to sign in that it
  names, on its maker's page or in a terminal. Terminal methods append their arguments
  (or use a standalone `TerminalLogin` command) and login environment to that launch only, including the manual terminal command
  on Linux. Lumi reopens the agent to check the result, since it may have read the
  account only when it started.
- What is connected is saved in `UserSettings.Agents`. `AgentRuntimeRegistry` makes the
  runtimes from that at start, and again when one is connected, updated or disconnected
  (`Changed`). A chat whose agent is gone stays, and says how it can go on. A custom
  agent's id comes from its resolved program path and arguments, not its display name.

An agent works without any code for it, though one without a mode that asks (`default`)
runs chats with Full access only. A profile is for one whose modes, tools or session
settings need more than ACP says, as `ClaudeCode`, `AntigravityCli` and `GrokBuild` do
(`AgentRuntimeRegistry.Create`).

**Personal configuration.** Only a chat with `EnableConfigDiscovery` and its delegated
sessions opt in, on both create and resume. Model discovery opens a session too, so it
and chats with discovery off call `PrepareLaunch` without personal configuration. AI features keep their own
stricter `PrepareHelper` launch. Neither profile changes the user's files to configure a chat.

**Claude** runs its maker's `claude-agent-acp`, which contains Claude Code, as it is
published. It shares your own Claude Code's sign-in (`~\.claude`), except in an isolated
profile. Claude loads the `user` source (personal `CLAUDE.md`, rules and preferences),
not `project` or `local`. A personal deny rule can remove a tool. Lumi keeps the
connection, selected persona and explicit ask rules, sets `strictMcpConfig`, and turns
off personal hooks, inline skill shell commands and credential/header helper commands
for the session. Organization-managed policy still applies. Claude's own tools for
what Lumi does itself (sub-agents, skills, questions, timers, plan mode, worktrees)
are switched off per session. On Windows its PowerShell tool is
switched on, since Lumi's instructions are written for PowerShell there. Anthropic's
terms ask for its own sign-in with every method it offers, an unmodified Claude Code,
and no logos.

**Gemini** runs Google's Antigravity CLI. The first send starts
`agy acp --process-per-session` in the chat's folder, with a CLI home of its own
(`antigravity` in Lumi's app data). The sign-in is shared with your own CLI, but its
saved permissions, hooks, connectors and conversations aren't.
Lumi's `config/rules.json` and `config/skills.json` point Antigravity at your
`.gemini` instruction files, rules, skill folders and corresponding discovery
manifests. Antigravity handles activation and reads the originals. Its
`--include-default-customizations=false` doesn't exclude manifests, so sessions
without discovery use a separate `plain` home. In isolated profiles `.gemini`
and Claude's `claude` folder are under `DataStore.AppDirectory`.
The hooks Lumi keeps in that home turn away the CLI's own sub-agents, timers and
questions, and point the model to Lumi's `task`, `manage_jobs` and `ask_question`. A
project's own `.agents/hooks.json` runs without asking Lumi, even before the
chat's rules can be installed. Antigravity also adds workspace connectors to those
passed over ACP, and even a disabled server can start during discovery.
`CheckWorkspaceConfiguration` refuses to start it with workspace hooks or
server definitions, including native `mcp_config.json` and
portable Agent Plugins `mcp.json` in bundled plugins, or
with a workspace `plugins.json` importing plugins that only the CLI can resolve.
The home also has a folder per connector name, where the model looks up its
tools and which each starting process writes again. So the CLI is never told of a
connector that has no tools at the moment, or it would take them from other chats.
Its model also notes what a call is for (`toolSummary`). The CLI would refuse that in
a connector's call, so Lumi lends the tools with it and takes it out (`NoteArgument`).
The CLI's default asking mode skips
reading and the system's temporary folders, so Lumi starts it with its `strict`
setting, except in Auto-review. It reads that only when it starts, so moving a chat
into or out of Auto-review ends the CLI once no reply needs it (`Rest`). Sub-agents go
on, and the next message or report opens the same conversation in a new process. A
project that uses the sandbox can't run on it.

**Grok Build (Cursor)** uses `agent:grok`, separate from both the `xai` API account
and the old registry IDs `cursor` and `grok-build`. Only the Grok card reads the
[unified CLI](https://docs.grok.com/build/whats-new) feed (`AgentCatalog.ReadGrokAsync`).
The platform executable must match its published SHA-256. The CLI owns sign-in in
Lumi's `grok-build` directory, not the user's CLI home. Its `grok login --oauth`
command can show the link even when it can't open a browser. `GrokBuild` starts
`grok agent --no-leader stdio` per session, with native delegation and questions
off, in the normal `default` mode (`ask` is read-only). Its `config.toml` asks about
reads, searches, commands, edits and connector calls so Lumi can apply its rules.
Grok reports a folder search's approval as a read of the folder (`MayReadFolder`).
The CLI keeps its initial `_meta.rules` on resume, so Lumi sends current instructions
ahead of the first message on each open. Its `_meta.usage` reports full input and output
totals, so `GrokBuild.ReadUsageMetadata` records cache and reasoning counts as parts of
those totals, not extra tokens. No isolated AI helpers are advertised.

Debug builds can test the real CLIs without an account or its quota.
`--agents-on-copilot [model]` has a Copilot model (`gpt-6-luna` unless you name one)
answer Claude and Gemini, through the SDK and Lumi's own sign-in, in their makers' API
formats (`CopilotClaudeEndpoint`, `CopilotGeminiEndpoint`). It needs an isolated profile.
The picker still shows the makers' model names, and Claude can't use its own reviewer,
which runs on Anthropic's servers, so Auto-review asks instead. Connect them in Settings
as usual:

```powershell
$env:LUMI_APPDATA_DIR = Join-Path $env:TEMP "lumi-agents-$([guid]::NewGuid())"
dotnet run --project src\Lumi\Lumi.csproj -- --skip-onboarding --no-background-jobs --agents-on-copilot
```

`AcpSessionTests`, `AcpSubagentTests`, `AcpConnectorTests` and `AcpAgentTests` drive
a scriptable local agent (`AcpPeer`, needs Node), and connectors on this computer
that Lumi's real runtime opens and signs in to (`McpTestServer`). `AgentConnectTests`
connects an agent from a registry of its own. These opt-in checks use real CLIs:

```powershell
# A live conversation: instructions, skills, a connector, sub-agents, a picture, approvals, a question, a background command, steering, resume, My Lumi.
$env:LUMI_CLAUDE_CLI = "<path to claude-agent-acp>"; $env:LUMI_CLAUDE_TEST_MODEL = "haiku"
$env:LUMI_ANTIGRAVITY_CLI = "<path to agy>"; $env:LUMI_ANTIGRAVITY_TEST_MODEL = "gemini-4-hydrogen"
$env:LUMI_CLAUDE_COPILOT_MODEL = $env:LUMI_ANTIGRAVITY_COPILOT_MODEL = "gpt-6-luna" # Leave out to use the subscriptions.
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter "FullyQualifiedName~ARealCliRunsAWholeConversationWithoutCopilot|FullyQualifiedName~MyLumiComesAlongToARealCli|FullyQualifiedName~ARealCliRunsLumisAiFeatures"

# The full GitHub Copilot CLI as an ACP agent, offline against a loopback model.
$env:LUMI_COPILOT_ACP_CLI = (Get-Command copilot.exe -CommandType Application).Source
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter FullyQualifiedName~CopilotAcpIntegrationTests

# Grok Build 2.x against a loopback model: model/effort, tools, command denial and resume.
$env:LUMI_GROK_CLI = (Get-Command grok -CommandType Application).Source
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter FullyQualifiedName~UnifiedGrokBuildRunsLumiToolsAndResumesAgainstALocalModel
```

Build from the repository root:

```powershell
dotnet build src\Lumi\Lumi.csproj
```

On macOS/Linux use `src/Lumi/Lumi.csproj`. Before launching, follow the
[isolated-profile run commands](../CONTRIBUTING.md#run-with-an-isolated-profile);
do not run against your normal app data.

The Windows app uses the unmodified `netstandard2.0` asset already published in
FlaUI.Core 4.0.0. It has the same UIA3 automation APIs without the WinForms
highlighting overlay, which Lumi does not use. `build\WindowsAutomation.targets`
selects that asset for both compilation and runtime, preserves its package
dependencies, and removes its now-unneeded transitive WinForms framework
reference. DPAPI remains an explicit Windows package dependency. No FlaUI source
is forked, patched or repacked.

Copilot supplies its own RPC transport and exception types; `StreamJsonRpc`
belongs only to the test project's scripted peer. WebView2's build targets also
add WPF/WinForms control wrappers which Lumi does not use: the app references only
CoreWebView2 and retains its native loader. Keep partial trimming and built-in COM
support; do not remove WindowsDesktop files indiscriminately. The packaging tests
pin the app's dependency manifest, the FlaUI asset and the SDK process-exit hook,
while the browser and native-automation suites exercise the retained APIs.

Code-block highlighting is optional: Strata defers TextMate state initialization
until inside its guarded highlighting call, so a dependency-load failure is logged
and leaves readable plain code rather than failing the control's type initializer.
The markdown code-block tests exercise missing dependencies in an isolated loader.

Single-file desktop publishes keep managed assemblies in memory inside the host
binary and place native libraries, the Copilot runtime bundle and Whisper alongside it
instead of setting `IncludeAllContentForSelfExtract` or
`IncludeNativeLibrariesForSelfExtract`. Self-extraction writes lazily-loaded
assemblies into `%TEMP%\.net\Lumi`, where Windows temp cleanup can delete unlocked
DLLs while Lumi stays running. `LumiKeepRuntimeAssetsOutsideSingleFile` marks
content copied under `runtimes/` (including `runtime.node`, `copilot-sdk` and
the search helpers) `ExcludeFromSingleFile` so these files sit in
`AppContext.BaseDirectory` on every platform without `NETSDK1236`/`NETSDK1244`.

Velopack 0.0.1298 can patch files but does not create missing parent directories
for new files. The Windows and macOS release jobs compare the publish folders
with the previous full package (`Set-VelopackDeltaMode.ps1`). When a directory
is new, such as `runtimes/` on the upgrade from 1.1.0, they offer the full update
directly rather than making the client download a broken delta first. Compatible
layouts keep deltas. Linux updates patch the AppImage itself.

Desktop speech content is restricted to the build's runtime identifier (or the
SDK's native RID for an ordinary build). Its CPU, no-AVX fallback and Vulkan
variants are retained where supported; macOS keeps its Metal shader and maps
`osx-*` to Whisper's `macos-*` folders. Foreign binaries are excluded before copy
and bundling. Release publishes omit PDBs, including native Skia/HarfBuzz symbols;
build outputs still retain their symbols. Velopack already excluded PDBs, so this
last change reduces raw publish directories, not an additional installer payload.

Drawing-free UI tests reuse Avalonia's assembly headless session so cached
geometries keep one owning UI thread. Each dispatch still gets a fresh
application and services through `PerTest` isolation; dispose the test wrapper,
not the shared dispatcher. UI objects, including geometry bounds, must be
accessed inside `HeadlessTestSession.Dispatch`.

Inactive management UI, including Library, is permanently discarded by
`ManagementPage.Release`; its ViewModel, drafts, selections and matching scroll
snapshots survive. Release clears discarded Grids' row and column definitions
to disconnect their parent and inheritance links even when Avalonia's shared
layout scratch buffer retains a definition. Released controls must not be reused;
Library's app-lived artifact/index cache is not UI cleanup. The populated Library
regression in `ManagementPageLifetimeTests` exercises 2,192 chats / 6,278 artifacts,
the actual shared buffer, collection after GC, and selection/filter/scroll state.

Nightly or manually requested full Windows CI runs
`tools\Test-LumiTestsInBatches.ps1` after the Release build. Ordinary PRs use
the deterministic CoreQA gate; see [Automated QA](testing.md) for the exact
component/headed split and the release gate.
The Skia-backed `AvaloniaTextInputTests` and `AvaloniaTextLayoutTests` each run
in a fresh test host, separate from the drawing-free UI tests. Mixing these
dispatchers lets delayed callbacks from an earlier window access its controls
on another UI thread and fail an otherwise unrelated test. Keep these classes
isolated rather than retrying or skipping their failures.

The composer's real-pixel animation checks run in an isolated Skia test process;
the ordinary drawing-free headless suite skips them to avoid mixing graphics backends:

```powershell
$env:LUMI_COMPOSER_MOTION_RENDER = "1"
try {
    dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter "FullyQualifiedName~ComposerFocusLine_UsesVisibleMotionWithRealThemeBrushes"
} finally {
    Remove-Item Env:\LUMI_COMPOSER_MOTION_RENDER
}
```

### Embedded browser

Lumi's Workspace browser uses the existing WebView2 implementation on Windows
and the system WebKit browser on Linux/macOS. Native support is compiled out on
Windows; the engines keep independent initialization, tab, and disposal code.
The same browser tools provide navigation, safe element targeting, forms, JavaScript,
uploads, tabs, and actual page screenshots on all three platforms.

In the chat browser, **Comment** lets you click a page element (wheel up to its
parent, down to its child) or drag over an area. Enter saves a note, Shift+Enter
adds a line, and Esc or submitting the draft exits picking. During a capture,
the outline stays outside the crop and the toolbar shows progress. Numbered
pins follow the shared Comments tray, including any comments on answers. In the
live page, a pin follows its element through a reorder or its region inside a
scrolling panel. A pin edits or removes the note; its
source in the tray returns to the original tab while that page is open.
The page handles selection and marks, but the editor belongs to Lumi. Only a
region carries a PNG: the next message attaches its clean crop as a numbered
image alongside the page context, not the whole browser screenshot.

Windows also provides browser phase-timing diagnostics and JavaScript promise
awaiting with a bounded timeout. Windows also bounds individual WebView2 script
replies (10 seconds by default), including the wait to dispatch them on the UI
thread. The timeout does not include time spent in the tab's operation queue or
initialization. Expired dispatches are dropped; a command already sent may still
finish and is not retried. A reply timeout stops a batch without another snapshot.
If a tab stays unresponsive, close it and open a new one. Close does not wait
for page replies or replacement initialization; a blocked host UI thread can
still delay native cleanup.

Each Windows tab retains its own native window
and rounded clipping region, including after resizing or moving its chat to another window.
Native browser tools keep synchronous JavaScript
and do not expose those Windows-only options.

Coding Lumi includes all seven browser tools by default. Existing built-in Coding
Lumi agents receive a one-time tool upgrade; later permission changes are preserved.

Linux needs WebKitGTK 4.1 (`sudo apt install libwebkit2gtk-4.1-0` on Ubuntu).
The native macOS browser requires macOS 14 or later for private per-profile
storage; older macOS versions use the system browser instead.
Native browser views use a left-to-right physical-coordinate host layer in both
the main and detached windows, even when the surrounding interface is Hebrew/RTL.
This does not change the direction of webpage content.
WebKitGTK stores browser data under Lumi's app-data directory; macOS selects a
separate system-managed WKWebView data store for each Lumi app-data profile.
Cookie import uses the user's local browser profiles; unavailable keyring access and unsupported
encryption formats are reported rather than treated as a successful import.
Explicit native cookie import/reset reaches initialized tabs in the same Lumi
profile, without touching other profiles or initializing unopened tabs. Session
cookies are not continuously synchronized into future tabs.

Platform differences are intentional:

- Linux tabs have separate in-memory session cookies. Keep a signed-in workflow
  in the same tab; a new tab or popup may need its own sign-in.
- Native popups open as independent tabs, without a preserved JavaScript
  `window.opener` relationship.
- Embedded downloads are supported on Windows only. On Linux/macOS, use a
  verified direct download URL with `curl`, or the system browser. Native tool
  descriptions omit the download action, and direct requests report the limitation.

For headed regression checks, run the Debug-only fixture:

```powershell
dotnet run --project src\Lumi\Lumi.csproj -- --test-browser-native
```

It creates a fresh isolated app-data directory and a loopback-only fixture server;
it never sends Copilot messages, uses real browser cookies, registers global
shortcuts, or changes launch-at-login settings. Checks exercise the
real Workspace, navigation and actions (including waits during slow navigation),
uploads, native cookie round-trips, Settings import/reset across existing tabs,
profile isolation, tab policy, page-reported viewport
dimensions, screenshot pixels, hide/show, resizing, UI scaling, detached-window
transfer, and disposal. RTL checks cover the scaled main window and a detached
chat, including native screenshots and their expected page pixels.
It exits nonzero on failure. Add
`--browser-native-output <directory>` to collect JSON/PNG evidence, or
`--browser-native-keep-open` to leave the fixture open for inspection.
The dedicated validation workflow runs on Windows, Linux, Intel macOS, and Apple
Silicon macOS; headed results, not compilation alone, establish runtime support.
The report's `operationTimings` measures local fixture tool-completion durations;
compare the same host/configuration, not an input-to-pixel or universal website SLA.
For code ownership and maintenance invariants, see [Embedded browser maintenance](../AGENTS.md#embedded-browser-maintenance).

#### Live browser on paired devices

`live-browser-v1` is optional. On a protected connection to a Windows host, `RemoteChatStatus.HasBrowser`
advertises an existing chat browser without creating one or sending page data. Only opening the page
requests a short-lived one-use grant (`POST /lumi/browser/ticket`) with the normal device header and
the device’s separate browser permission. New phone and web app pairings default to allowed when
`RemoteProjector.OffersLiveBrowser` is true. Paired computers need `desktop-live-browser-v1` as well
(older hosts refuse computers), and start with access off. The owner can grant or revoke it per
device under Settings → Devices → Access this computer. Pairing the same device again preserves
its setting. The client offers the grant alongside `lumi-browser-v1`
during the same-origin `/lumi/browser/live` WebSocket upgrade. It never puts the pairing token in a URL.
The desktop binds the grant to its origin, pairing and chat and retains the existing owner rather than
opening the chat. Revocation, changing networks and closing the view release the stream.
The system open/save picker suspends capture until both the picker returns and the app is
active. Leaving during a transfer closes the view normally. WebView2 intercepts the file
chooser only for remote gestures, never for the lifetime of the stream.

`BrowserService.LiveView` runs capture and page-only input on the WebView2 dispatcher. The panel wins
over the offscreen device viewport. A new document, viewport, tab or control handoff invalidates prior
input. Chrome’s screencast acknowledgement and the viewer’s decode acknowledgement are independent:
`RemoteBrowserSession` retains only the latest waiting picture and allows one in flight. Binary messages
are a little-endian epoch and frame number (two 32-bit integers) followed by JPEG bytes; text messages
are bounded `RemoteJsonContext` control DTOs. Neither stream runs over chat SSE. Check the actual
WebView2 tests in `BrowserBackgroundRenderingTests` in a fresh Windows test process; `RemoteEndToEndTests`
covers the desktop chrome and tunnel, and `MobileFilePreviewTests` covers mouse, keyboard and touch input.

On Windows, the real `BrowserServiceIntegrationTests` fixture can additionally
require hardware WebGL rendering before and after native window transfers:

```powershell
$env:LUMI_WEBVIEW_GPU_CHECKS = '1'
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter FullyQualifiedName~BrowserServiceIntegrationTests
```

This opt-in records the actual renderer, completed frames, pixels and owned GPU
process, rejects software rendering, and preserves its isolated profile for
diagnosis. The ordinary fixture remains usable on software-rendering CI hosts.
Passing this short lifecycle check is not proof of blue-screen causality.

Windows chat-browser controllers remain owned by their chat, not their parent
HWND. Before an ordinary host close, Lumi hides and reparents its surviving
chat browsers to another live Lumi window, including cached chat surfaces.
Destinations must survive the entire close cascade: a closing primary and its
detached chats are excluded, and no handoff occurs if no window will survive.
Controller-window discovery excludes browsers transferred during asynchronous
new-tab creation, so a handoff cannot be mistaken for the new tab's HWND. App
exit and restart skip this handoff; a cancelled close leaves the browsers alone.
Embedded-app WebViews still
dispose with their Workspace, just as when switching away from the chat. The
headed fixture verifies the surviving chat browser's controller and page state
without disabling acceleration or supplying a test-only handoff. The native
regressions also close a real primary window with and without a surviving
secondary, and overlap a detached close with another browser's new tab.

### Sources (Windows)

A source is a saved integration with a website: a **manifest** that describes its operations and the
**JavaScript** that implements them. Chats call the operations as tools, and jobs watch its lists. Lumi never
knows how a website works; only the script does. Everything is in `Services/Sources`:

| Part | What it does |
| --- | --- |
| `Source` | The manifest and script, and what a call may take and return |
| `SourceCatalog` | The saved sources and the accounts connected to them |
| `SourceBrowser`, [`runtime.js`](../src/Lumi/Assets/Sources/runtime.js) | Runs one operation on the site: queries in the hidden tab browser script jobs use, actions in the chat's own browser |
| `SourceEngine` | Runs queries for an account, and pages through their lists |
| `SourceWatcher` | Finds what changed in a job's lists since its last check |
| `SourceFilter` | `all`, `any` and `not` over fields, plus a yes/no question for Copilot's decision model |
| `SourceTools`, `SourceAuthoring` | The agent's tools, what every chat is told, and the authoring guide |

The contract for manifests and scripts is the authoring guide itself (`SourceAuthoring.cs`), which agents load as
the `lumi-source-authoring` skill.

**Built-in sources** are pairs of files in [`Assets/Sources`](../src/Lumi/Assets/Sources). A new one needs no C#,
only the names of what it can do (`Sources_Can_<operation>`) in the string catalogs. Each was written against the real
site, whose own words and class names can be in any language or change with every release, so none of them relies on
those where the site offers something better:

| Source | Where its data comes from |
| --- | --- |
| Gmail | The rows of its search page. Its search looks at single messages and rarely says how many it found, but the page's title counts unread mail. Buttons go by the names in Gmail's code: an address counts once Enter confirms it, and Archive only hears the mouse go down and up |
| Outlook | Its search service, asked with the login of a request the page makes itself. It says how many it found, but counts on only within a session, so the next page starts from the time the last one ended |
| Google Calendar | Its search page, which says which search it shows and when it is done. At most 200 events at a time |
| YouTube | The official feed of a channel, and pages it fetches without playing anything. YouTube locks its transcripts |
| WhatsApp | The chats its page holds in memory. Opening one would mark it as read. The user stays offline to others, but WhatsApp open in Lumi's browser then asks to be used there again |

Before adding one, read the site's terms, and what the site does about it (as of December 2026):

- **Discord** closes accounts that programs use, so it isn't here.
- **WhatsApp** doesn't allow unofficial automation and can block numbers for it, so its source is `restricted`.
- **YouTube** doesn't allow automated access without its permission. Its source needs no account, follows a
  channel by its feed, and loads other pages one at a time, when someone asks.
- **Google** doesn't allow automated access against a site's robots.txt, which keeps robots out of Gmail and Calendar,
  and **Microsoft** doesn't allow "impermissible scraping". Neither says whether that covers users reading their own
  mail and calendar in their own browser, which is all these sources do.

**Tools.** `read_source` runs a query and counts by default, so contents reach the model only when it asks for them.
`act_on_source` runs an action the user asked for, in a tab of its own. `manage_sources` lists, describes, connects,
creates, updates and deletes; describing one of the user's gives its manifest and script, so any chat can fix it.
`manage_jobs` takes `sources: [{provider, operation, args?, event?, filter?}]`. They follow the normal approval
settings, in the browser group. A chat hears which sources exist with its first message, and again after they change;
its system prompt stays the same, so its cache does too. Times reach the model in the PC's time zone, whatever the
site uses.

**Jobs.** A source job is a browser job with a different probe: the schedule, saved state, delivery and retries are
the ones browser script jobs use. Its `SourceWatch` lists the feeds it follows. The first check only records what is
there. State holds fingerprints, never contents, and is saved once the chat has the matches, so a failed delivery
finds them again. A delivery has room for a day's mail; it says how many matches there were when it can't list them
all. Editing a job without changing what it watches keeps its state. When an item's fields don't tell whether it
matches a yes/no question, it counts: one item too many beats a missed one. When a list says it isn't complete, items
after the last known one are older ones that moved up, not news. A list that returns `nextCheckpoint` gets it back in
`ctx.checkpoint` at the next check and returns only what is new since. Gmail works that way: comparing its lists can't
tell a new mail from the user's own answer, because Gmail lists a conversation by its last message, whoever wrote it.
Its search looks at single messages, so `(crash) after:<last check> -from:me` can.

**Accounts.** The page has to show the connected account before anything of the script runs, and again before a
query's result is used. The source tools give models connection ids, never account names. Choosing an account and
starting a sign-in are ordinary question cards, so they also work from a phone; the sign-in itself opens the site's
page on the PC. A manifest says `restricted` when this could cost the user the account: Lumi then never connects on
its own, even if the browser is signed in, and says so on the sign-in page. An expired login pauses nothing: the job's
other accounts go on, and that one continues where it was once reconnected. An action that ends without a clear result
says it may have happened. Lumi never repeats one.

The tests serve their own pages. `SourceBrowserTests.Mailbox` and the pages in `BuiltInSourceBrowserTests` behave as the
real sites were seen to; when a site changes, change its page there first. Run the browser suites in a process of their own:

```powershell
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter "FullyQualifiedName~SourceTests|FullyQualifiedName~SourceWatchTests|FullyQualifiedName~SourceToolTests|FullyQualifiedName~SourcePageTests"
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter FullyQualifiedName~SourceBrowserTests
```

`SourceAgentTests` checks how a real model uses sources from what a user would say: answering from the source that
knows, watching for someone's messages in one source or several, a bug report or a receipt, leaving an event open to
save, and writing a source for an open inbox once the user agrees. It uses Copilot credits (`gpt-6-luna`) and
synthetic pages, never an account. Run it before and after changing a tool's description, the guidance or the
authoring guide:

```powershell
$env:LUMI_INTEGRATION_TESTS = '1'; $env:LUMI_SOURCE_EVAL = '1'
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter FullyQualifiedName~SourceAgentTests --logger "console;verbosity=detailed"
```

### Browser script jobs (Windows)

In **Jobs → New job**, pick **Browser script**, add the URL and JavaScript, choose
a schedule, and link the chat that should hear about changes. Use an optional CSS
ready selector when the page loads its content asynchronously. **Run now**
checks immediately; automatic interval and dense cron schedules are spaced at
least three minutes apart, with a little jitter. The total check timeout is
30 seconds by default (5–60 seconds). Debug builds do not run jobs automatically,
even when the Jobs page shows a next run; use **Run now** when testing there.

Write either a JavaScript body with a `return` statement or a complete
`async (state) => { ... }` function. It can read the DOM or `await` a
same-origin `fetch`. Return
`{invoke: false, reason, state}` for a baseline or no change (no model call),
`{invoke: true, message, state}` to wake the chat, or `{authRequired: true, reason}`
to pause for sign-in. `state` is an optional JSON object (up to 64 KB);
it starts as `{}`, is scoped to the job and its URL, and lives under `job-state`
in the Lumi profile, not in `data.json`. Keep IDs or cursors there, not credentials.
Messages reach the linked chat as untrusted page data. **Temporary** makes a
job stop after a wake; an unchanged run does not stop it.

An agent can use `manage_jobs` with `action: "test"` and a saved job's ID or
name to execute the real probe without waking the chat, saving state, or
changing the schedule. The JavaScript itself still runs, so test read-only probes
unless site changes are intended. `list` includes the latest failure diagnostic.

The runner shares the Workspace browser's signed-in profile but never opens a
visible tab. It serializes checks through one hidden desktop-sized WebView2 and
disposes it after 15 seconds of inactivity. Known sign-in redirects pause the
job; for other cross-origin redirects, set the final URL explicitly so the
script and its state never run on an unexpected origin. **Open in Lumi browser**
opens the site in the linked chat, so you can sign in and resume the job.

The Windows loopback integration test uses a real WebView2 and no real accounts
or model calls. Run it in a fresh test process, separate from headless UI tests:

```powershell
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj --filter FullyQualifiedName~BrowserScriptJobIntegrationTests
```

### Windows computer-use automation

Windows desktop tools use native UI Automation patterns, cached UI properties,
and provider-side search. By default, `ui_inspect` returns relevant visible
controls at every depth, with actions before long text and stable control numbers.
Deep layout wrappers therefore do not hide an app's navigation or primary action.
Use `compact=false` with `depth` for a hierarchical layout/debugging tree.
`ui_find` searches a specific name, `id:AutomationId`, or `type:ControlType`.
Window titles must be unique; inspect a named app directly instead of listing all
windows first. `ui_list_windows` also supplies explicit `hwnd:0x...` selectors and
minimized state for windows with the same title. Inspection, screenshots, and
batches restore minimized targets with `SW_SHOWNOACTIVATE`; routine window state
is recovered automatically without asking the user to restore it manually.

Desktop actions are **background-first**: native value, invoke/default-action,
toggle, selection, and scroll patterns do not deliberately activate windows or
move the pointer. Some applications may still raise their own dialogs. A control
that needs physical input reports that foreground permission is required instead
of silently interrupting the user. `ui_press_keys` and keyboard steps require
`allowForeground=true`; pointer-only fallbacks require the same explicit opt-in.

Prefer `ui_do` for a known sequence rather than a separate model turn per field:

```json
{
  "title": "Order entry",
  "steps": [
    { "action": "type", "target": "17", "value": "Morgan" },
    { "action": "toggle", "target": "24", "value": "on" },
    { "action": "click", "target": "30" }
  ]
}
```

The numbers must come from an actual inspection. Steps support `click`, `type`
(replace text, including keyboard-only editors, or set a slider position in its
own range), `keys`, `read`, `select`, `toggle`, `expand`/`collapse`, `scroll`
(`up`/`down`/`left`/`right` by page, or `top`/`bottom`), and condition-based
`wait`. `select` finds combo-box and list options without opening the drop-down,
including rows a virtualized WPF/UWP list has not created yet; click-by-name
realizes such rows too. `click` with `value` `double` or `right` sends a physical
double-click or right-click and needs `allowForeground=true`; an opened context
menu is listed in the observation, and its items can be targeted. `ui_find` also
matches values, so grid cells and rows are found by their contents. A batch validates its arguments before
acting, runs serially within one window and its owned dialogs, stops on the first
failure, and returns per-step timings plus one final observation. Set
`observe=false` when a final read/wait already verifies the outcome. Inspect the
state before retrying a failed step: it may have partially applied. Keyboard and
mouse fallbacks check foreground ownership; bulk text input leaves the clipboard
unchanged. Closed or evicted controls expire rather than having their numbers
reassigned. These tools do not bypass elevated-app permissions or inaccessible
canvas-only UIs.

Windows' UI Automation client blocks for about two seconds on each mutating
pattern call (select, toggle, invoke, expand, set value) when the target cannot
take focus: in a disconnected or locked session, and for Win32 controls whose
built-in proxies try to focus the window. Lumi therefore uses native control
messages for Win32 edits, buttons, combo boxes, list boxes, tabs, trackbars and
scroll bars, and the element's MSAA (LegacyIAccessible) interface for
selection, presses, checkboxes, tree/expander expansion and grid-cell values.
Each fast path sends the owner notifications a user action would, is verified,
and falls back to the UIA pattern. In a disconnected or locked session, background
actions and screenshots keep working, while physical input reports why it cannot
be delivered instead of claiming success.

Actions wait within their step timeout for a known target to become enabled; a
load action can therefore be followed directly by its known Apply button. Explicit
text waits still compare exact values, not guessed message prefixes. WinForms
menu items require foreground permission and verified pointer activation because
their accessibility Invoke callback can otherwise block a modal file dialog.

Native tab controls switch through the control itself, which notifies its owner
like a click; web-backed tabs use their default action. Physical activation
remains an explicit fallback.
Verify a destination-specific heading or primary action, not just the selection
highlight. The snapshot returned by `ui_do` is normally enough for the next
decision; avoid repeated equivalent searches.

#### Window screenshots and the Desktop workspace page

`ui_screenshot(title, maxWidth)` returns an actual PNG image to the model plus a
capture ID, timestamp, and image dimensions. It asks the application to render its
window without bringing it to the foreground; it does not capture other windows
covering it. Minimized windows are restored without activation. Protected or some
GPU-rendered applications may not supply a usable background capture.

For visually exposed controls without useful UIA metadata, use
`ui_click_at(captureId, x, y, allowForeground: true)`. Coordinates are pixels in
the returned image, with the origin at the top-left, not arbitrary screen
coordinates. Clicks reject changed window identity, position, size or DPI,
out-of-image points, blocked windows and covered targets. Captures expire after
two minutes, are superseded by a newer screenshot, and are consumed by a
coordinate click. Take a fresh screenshot after changing the UI. This fallback
uses the real mouse and can interrupt the user; prefer native background actions.

After desktop automation is used, the **Desktop** shortcut opens a read-only page
in the shared **Workspace** panel, with the last screenshot, target window,
action and status. It is not an embedded remote window or a live video stream.
Explicit opening requests a fresh snapshot; further action snapshots update an
already visible Desktop page. Closing it preserves the last frame but subsequent
updates do not reopen it or navigate away from another page. Each host owns and
releases its decoded image; screenshot bytes stay in memory rather than being
added to saved chat data.

#### Validating computer use from the repository

One command builds what it needs and runs every automated layer, reporting each
test and benchmark scenario individually (`summary.json` under the output folder):

```powershell
# Contract tests, real-desktop native tests, and real-model benchmarks (default tiers)
pwsh tools\automation\Invoke-UIAutomationValidation.ps1

# Only the fast, model-free layers, or a model subset repeated three times
pwsh tools\automation\Invoke-UIAutomationValidation.ps1 -Tiers Contracts,Native
pwsh tools\automation\Invoke-UIAutomationValidation.ps1 -Tiers Model -Scenarios tree,grid,wpf -Iterations 3
```

- **Contracts** — tool contracts, prompt guidance, schemas and Desktop preview
  tests; the headless preview UI tests run in their own test host.
- **Native** — `UIAutomationDesktopTests` against disposable WinForms and WPF
  fixtures, including per-step speed limits that catch missed background paths.
  When no Notepad window is open, the command also prepares a disposable file for
  the real-Notepad test and closes that window afterwards if it saved cleanly.
- **Model** — builds Debug Lumi into `.mcp-run`, launches it with an isolated,
  seeded app-data folder (never your real chats, memories or settings; it reuses
  the machine's Copilot sign-in), runs every benchmark scenario with
  `gpt-6-sol`/`low` by default, and then closes only that instance by PID.
- **BattleNet** (opt-in) — tests against a real, signed-in Battle.net; add
  `-BattleNetNavigation` for the navigation benchmark.

Skips and unattempted items never count as passes: the exit code is 0 only when
everything selected passed (2 when something was skipped; `-AllowSkips` accepts
that). Physical-input tests and scenarios need an unlocked, connected, idle
desktop and skip with the reason otherwise; background ones also run while the
session is disconnected or locked, which is itself a supported way to use Lumi.

#### Repeatable Windows desktop benchmarks

Run on an idle interactive desktop against an **isolated Debug Lumi instance**
that is signed into Copilot (the validation command above does this for you).
The suite creates a fresh chat for every case and never sends to an existing
chat. The cases cover:

- An eight-field native order form and a modal preferences dialog.
- A searchable 200-item catalog and an actual scroll-to-end acknowledgment.
- Unicode document editing through a real Windows Save As dialog and menu.
- An asynchronous report that must become ready before its action is enabled.
- Reading a reference and transferring it into a separate owned window.
- Expanding a collapsed, checkable tree to a nested city without checking rows (`tree`).
- Finding an offscreen invoice by value in a data grid and editing a cell (`grid`).
- A modal setup wizard with radio buttons, a spinner, a slider and gated Next (`wizard`).
- Recovering from an error message box by using its suggestion (`recovery`).
- Archiving a file through a right-click context menu and confirmation (`context-menu`).
- A WPF app with a 2,000-row virtualized list, slider, expander and combo box (`wpf`).
- Real Windows Notepad editing and exact saved-file verification (`notepad`).
- Real Windows Calculator arithmetic, verified from its display (`calculator`).
- Screenshot-only identification and a coordinate click on a painted target, and
  double-click/right-click delivery on painted targets (`vision`, `vision-gestures`).

The fixtures use installed Windows
PowerShell/WinForms and independent state/file assertions; the model cannot pass
by merely claiming completion. Visual cases require screenshots before and after
the action plus exact native click counters and the independently generated code.
A visual workflow may recover once with a fresh screenshot and a new capture ID;
all attempts remain in timings and `usedAdditionalAttempt` distinguishes recovery
from one-shot completion. The actual delivered click counts remain exact. Missing
tool output is never treated as proof that an attempted click was rejected.

```powershell
.\tools\automation\Run-UIAutomationBenchmarks.ps1 `
  -LumiProcessId <debug-pid> -OutputDirectory .mcp-run\uia-benchmarks `
  -Label baseline -Model gpt-6-sol -ReasoningEffort low -TimeoutSeconds 240

# Run the same command against the improved Debug PID with -Label improved.
.\tools\automation\Compare-UIAutomationBenchmarks.ps1 `
  -ResultPath <baseline-run-directory>,<improved-run-directory>
```

For repeated native-form measurements, add `-FixtureOnly -Iterations 3` to both
runs, or select a small cohort with `-Scenarios document,delayed,scroll,transfer`.
`-FixtureOnly` excludes the real apps (Notepad and Calculator). Physical-input
cases (`notepad`, `document`, `context-menu`, and the vision cases) need an
unlocked, connected desktop; unavailable input is recorded as a skip, never a pass.

The real apps never touch a window the user opened. Notepad opens the temporary
file in a new window when no Notepad window is visible, or as a tab in a window
left by an earlier benchmark (titled `Lumi-UI-Bench-…`); any other open Notepad
window means the case is skipped. `-NotepadWindowHandle <handle>` still selects
an explicitly prepared test-only window (Notepad's **File > New window**). The
runner never closes Notepad windows or kills its process. Calculator is skipped
when it is already running; otherwise the runner launches it, addresses only that
window by its `hwnd:` selector, and closes that window afterwards.

On a timeout the suite stops scheduling work. If the chat is still active or its
state cannot be confirmed, its native fixture is retained too: stop that test
chat before closing its target. This prevents a still-running model from sending
input after its intended window has been removed.

`results.json` is authoritative: it includes failures/skips, exact prompts and
model settings, independent assertions, fresh-chat end-to-end time, tool-call
counts, and recorded tool durations. End-to-end time includes model/network and
session-startup latency; it is **not** a native-input latency measurement.
Unavailable tool outputs/timings remain null. The comparer refuses speedup claims
for mismatched contracts, incomplete measurements, or cohorts containing failures.
Artifacts remain local and may contain visible window titles. The UI-only prompt
is audited, not a sandbox.
Internal `checkpoint.md` bookkeeping is permitted and counted; it cannot satisfy
any desktop task's independent success assertions.

These are representative workflows, not a guarantee for every desktop app.
The native regression suite also exercises wrong-window/duplicate-title
rejection, disabled and stale controls, partial failures, bounded waits,
minimized recovery, foreground preservation, long Unicode text, and screenshot
invalidation. Unsupported native providers, protected/elevated windows, and
applications that do not render capturable content remain explicit limitations.

Focused native regression tests use the same disposable fixture and are opt-in:

```powershell
$env:LUMI_UI_AUTOMATION_DESKTOP_TESTS = "1"
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj `
  --filter "FullyQualifiedName~UIAutomationDesktopTests"
Remove-Item Env:\LUMI_UI_AUTOMATION_DESKTOP_TESTS
```

For the real Battle.net navigation regression, keep Battle.net open and run:

```powershell
$env:LUMI_BATTLENET_UI_TESTS = "1"
dotnet test tests\Lumi.Tests\Lumi.Tests.csproj `
  --filter "FullyQualifiedName~BattleNetAutomationTests"
Remove-Item Env:\LUMI_BATTLENET_UI_TESTS

.\tools\automation\Run-BattleNetNavigationBenchmark.ps1 `
  -LumiProcessId <debug-pid> -OutputDirectory .mcp-run\battlenet-benchmarks `
  -Label before -Iterations 2
```

Repeat the benchmark against the fixed Debug PID with `-Label after`. Both use
the same `gpt-6-sol` / `low` prompt and start on Diablo IV. They only navigate to
Heroes of the Storm and read its primary action; they never press Install, Play,
Update, Pause, or Uninstall. Actual content is verified independently of the
selected-tab flag. The native test additionally checks that the default
observation includes the destination's deeply nested primary action. The script
loads FlaUI from the built validation output by default; use `-BinaryDirectory`
to select another existing Lumi Debug output directory.

Do not run desktop tests or benchmarks concurrently: Windows has one shared
foreground window and keyboard. Non-Windows builds neither expose nor advertise
the desktop tools.

### Window activation and clipboard reads

Normal composer paste preserves Markdown clipboard content verbatim and converts HTML/RTF
to editable Markdown through Strata's `ChatClipboardText` reader. Both the composer's own
paste path and `ChatView`'s host handler use it; Lumi's chat context, shared-prompt review and
file attachments retain priority, and rich text takes priority over Office's preview image.
Editor clipboard metadata or a standalone `white-space:pre` editor block preserves the original
plain-text source, including indentation, line endings and Markdown punctuation. Rich-document
conversion respects normal-weight wrappers from Google Docs without removing authored emphasis.
Ctrl+Shift+V (Cmd+Shift+V on macOS) and the input menu's Paste as plain text bypass conversion
and host context/attachment imports. Desktop enables `StrataChatComposer.HighlightsMarkdown`:
links, emphasis, strikethrough, headings and code are styled in the editable text itself. A click
places the caret; Ctrl+click (Cmd+click on macOS) opens a web link. The context menu can open
or copy the link under the pointer (at the caret for keyboard requests), without its optional
title. Drafts never fetch previews.
Punctuation and destinations stay in the source for selection, copying and sending. Fonts and
colours without a Markdown equivalent are intentionally omitted.

The automatic capability notice has a **Windows-only workaround for clipboard
retrieval that blocks the UI thread, reproduced with Avalonia 12.1.4**.
`TryGetTextAsync` can synchronously call an external OLE `IDataObject.GetData`:
an owner using delayed rendering can then freeze window activation until its
text is ready. Avalonia's Windows entry point requires `Dispatcher.UIThread`
access, so wrapping the existing Avalonia read in `Task.Run` is not supported.

Only the automatic notice uses `ClipboardHelper.GetTextForNoticeAsync`, which
reads bounded `CF_UNICODETEXT` on a worker. Explicit copy/paste, clipboard writes,
files and images, and non-Windows behavior retain their existing Avalonia paths.
This is not a replacement clipboard implementation.

Remove the Windows reader and return the notice to Avalonia when a supported
Avalonia implementation passes the delayed-render reproduction below without
blocking the UI. A version upgrade alone is not evidence that it can be removed.

The native reproduction uses a separate clipboard-owner window that advertises
`CF_UNICODETEXT` with a null handle, then waits four seconds in `WM_RENDERFORMAT`
before supplying its text. Arm it while Lumi is inactive, then focus an isolated
Lumi instance. With the original reader, a stack captured during the stall shows
`WindowBase.HandleActivated` -> `CapabilityNoticeViewModel.CheckClipboardAsync`
-> `ClipboardHelper.GetTextAsync` -> `IDataObject.GetData` on the UI thread.
With the worker reader, the wait is in `ReadWindowsText` on a worker and the UI
continues servicing requests. Refocusing without rearming is fast even with the
original reader, because the clipboard text is already rendered. Other clipboard
listeners may request the text before Lumi; gate the test owner's delay to the
target Lumi PID being foreground so that they do not consume the reproduction.
Preserve and restore the clipboard when running this manual test.

### App Icon

Lumi's icon puts Lumi between you and the model: Lumi's soft sparkle, a smaller lilac sparkle for you
floating at its shoulder, and a dot for the model on the other side. One renderer,
`src\Lumi\Services\AppIconArt.cs`, draws it.
Inside the app (the welcome screen, onboarding, the loading window and Settings → About) and in the tray
it wears the accent chosen in Settings → Appearance and changes with it; on Windows, the tray gets an icon
frame drawn for each display scale. The loading window draws the icon's parts apart (`AppIconArt.RenderPart`)
and moves them on the render thread (`Views\StartupMotion.cs`), so the motion keeps playing while the main
window is built; a Debug build started with `--startup-preview` shows only that window and keeps it open
(a click plays it again). On Windows, when Lumi starts on a welcome screen (onboarding's hello, or a new
chat) with animations on, and the user is still watching the loading window (it is still the active window
and not minimized), the main window takes over through a hand-off (`Views\StartupHandOff.cs`,
`Views\MainWindow.Arrival.cs`): it opens DWM-cloaked, so it lays out and draws out of sight; the loading
mark comes to rest, a card fades in over the loading window and grows into the main window's place, the
main window is uncloaked beneath it, and the card clears while the mark glides into the welcome logo. It
plays once per start, so relaunch an isolated Debug build to see it again. Avalonia fades a group by fading
each thing drawn in it, and restores a control's own opacity whenever it redraws it, so the hand-off never
fades overlapping layers together and fades nothing out through a control's composition opacity. Places in
the overlay layer are worked out in the window's own space (`MainWindow.InWindow`), which stays left to right
in a right-to-left window; mapping through the overlay layer itself goes wrong there, since it mirrors itself
back. Installed icons (the taskbar, Start menu, Dock, launchers and home
screens) keep Lumi's own colours.

The Windows taskbar and Mac Dock share `TaskbarStatusObserver`, `MainViewModel.TaskbarStatus`
and `AppIconArt.RenderTaskbarBadge`. A badge is only for what waits for the user. Work in progress isn't
shown: Lumi is usually working on something, and a sign that is always on says nothing. Windows gives each
taskbar button a shell overlay, at a corner the shell chooses (top right in Windows 11 build 26300, bottom
right in Windows 10). macOS has one application `NSDockTile` even when the windows are hidden. `MacOsNative`
layers `AppIconArt.CreateDockOverlay` over the application's own icon, returning the tile to AppKit when
nothing waits. Only unbundled launches set a fallback application icon.
`--debug-needs-you` previews waiting chats and new replies without a model call.
Changes to the overlay don't require rewriting the installed icons.
After changing the base art, rewrite every installed icon from a Debug build:

```powershell
dotnet run --project src\Lumi\Lumi.csproj -- --write-app-icons
```

It writes `src\Lumi\Assets\lumi-icon.png` and `lumi-icon.ico`, the icon on `installer-splash.png`
(keeping its words), the Android launcher icons with the layers of the adaptive icon that Android 8 and
later mask in each launcher's own shape (`mipmap-anydpi-v26`), and the web app's icons. The output is
deterministic, so running it again changes nothing.

### Theme reveal

Picking Light, Dark or System in Settings → Appearance, or the theme toggle on the welcome tour's first
screen, spreads the new look from what was picked (`Views\ThemeReveal*.cs`; a button opts in with
`views:ThemeReveal.Origin="True"`). A picture of the window's old look covers it first, from its overlay
layer, and the theme changes beneath it only once that frame is on screen: Windows switches the title bar and
the material behind see-through areas the moment the theme changes, so changing it first would show the new
look early. On Windows, with Lumi in front, the picture is the window as it is on screen, its material
included; otherwise the cover's frame reads back what Lumi drew beneath it and stands it on the old
background. Then a render-thread SkSL shader opens a circle of the new look whose soft edge is faintly lit in
the accent. Without a GPU the edge is a plain circle. A theme the user didn't pick in that window (the
system's, another window's, a reset) and Show animations off change it at once. MCP screenshots don't show
render-thread motion: capture the window (`PrintWindow`) or the screen while clicking a theme card through
UI Automation, which raises the button's `Click` as a real click does. A locked or disconnected session
draws only a few frames a second, so the reveal plays slowed down there.

### Window materials

On macOS, Auto requests `AcrylicBlur`, which Avalonia maps to native
`NSVisualEffectView` vibrancy. The similarly named `Blur` hint is not supported
by the pinned macOS backend and falls back to `None`. Keep the initial hints in
both window types, `WindowMaterials` and the main window's tint policy aligned.
Do not resubmit unchanged hints: this backend resets an already active hint to
`None` when it is requested again.
The native browser fixture checks the actual macOS window material through its
main-window, scaling and detached-window phases.
Solid remains opaque. Check the actual transparency level and composited screen
pixels, not only the requested hint or an Avalonia-rendered screenshot; macOS
accessibility settings can also suppress the native effect.

### Windows ARM64 rendering

Avalonia defaults to skipping Adreno on ARM64, often leaving the CPU-based
Microsoft Basic Render Driver (WARP). `Program.WindowsOptions` keeps ANGLE/D3D11
and Windows composition, but allows Snapdragon X adapters (X1, X2 and the early
741 name) in DXGI order. The [driver fix for blank windows](https://github.com/AvaloniaUI/Avalonia/issues/10405#issuecomment-2246739914)
shipped on the X series, not all older devices. Keep Avalonia's fallback for
other Adreno models. On a Snapdragon X PC, run native `win-arm64` Lumi, check
that the window paints correctly and watch `Lumi.exe`'s GPU engine in Task
Manager while scrolling a long chat. ANGLE alone does not prove GPU use:
WARP runs through it too.

### Windows Installer

Windows x64 and ARM64 releases use separate Velopack installers
(`Lumi-win-Setup.exe` and `Lumi-win-arm64-Setup.exe`) with the branded
`src\Lumi\Assets\installer-splash.png` image, configured through `--splashImage`
in the release workflow. Velopack displays progress and launches Lumi when
installation completes. This is presentation-only: installer locking, repair,
command-line options, code signing, and automatic updates are unchanged.

### Linux Release Packages

The auto-updating Linux release is an AppImage: `Lumi.AppImage` for x64 or
`Lumi-linux-arm64.AppImage` for ARM64. Make the matching file executable before
launching (x64 shown):

```bash
chmod +x "Lumi.AppImage"
./Lumi.AppImage
```

Ubuntu 24.04 requires `libfuse2t64` for AppImages (`libfuse2` on older Ubuntu releases).
If FUSE is unavailable, use the release's `linux-x64-portable.tar.gz` or
`linux-arm64-portable.tar.gz` archive matching your processor instead.
Save or rename it as `Lumi-linux-portable.tar.gz` before running:

```bash
mkdir -p lumi-portable
tar -xzf "Lumi-linux-portable.tar.gz" -C lumi-portable
chmod +x lumi-portable/Lumi
./lumi-portable/Lumi
```

[Current download links](../README.md#download) follow the latest release and are
separate from building these packages from source.

### License notices

Source builds include the repository's unchanged [MIT notice](../LICENSE) in
desktop build/publish output as `LICENSE.txt`, in Android packages as
`assets/LICENSE.txt`, and under the published PWA's `wwwroot` directory (the web
SDK may fingerprint the `LICENSE.txt` filename). The desktop notice remains a
separate file even for single-file publishes. The PWA asset manifest includes its
notice with the other web assets, so the release workflow's bundled PWA carries
it too.

Keep copyright and license notices when redistributing Lumi. Dependencies keep
their own licenses and notices; including Lumi's notice does not replace them.

### Localization

Lumi supports English (`en`), Hebrew (`he`), Spanish (`es`), Brazilian Portuguese (`pt-BR`),
Simplified Chinese (`zh-Hans`), German (`de`), French (`fr`), Japanese (`ja`),
Korean (`ko`), Modern Standard Arabic (`ar`) and Russian (`ru`). Hebrew and Arabic use right-to-left layouts.
Desktop UI text lives in
`src/Lumi/Resources/Strings/`, with `en.json` as the source catalog; the source generator exposes typed `Loc` properties,
`Loc.Get` for formatted messages, and `{loc:Str Key}` for XAML. Keep all catalogs in sync, including
format arguments across every catalog. Labels, notifications, validation errors, transcript chrome, search results and
the human-readable parts of exported capability packs use these resources.

The mobile companion uses `src/Lumi.Mobile/Localization/ChatSessionStrings.resx` and its
language-specific counterparts. PWA startup and installation pages read the same catalogs.
The standalone .NET browser runtime loads the satellite resource assemblies at startup
(`loadAllSatelliteResources`), before any UI templates resolve their text; selecting the
ICU culture alone does not load those assemblies.
Shared Strata controls keep their reusable wording in their own `InteractiveLabels`
catalog. Localize display text, not wire values, model IDs, file paths, authored prompts or user
content. Built-in capability descriptions have localized display text while their saved defaults,
stable names and user customizations remain intact. Shared capability descriptors keep their canonical
`Description` separate from the UI-only `DisplayDescription`. Model-facing management reports stay
in English; only UI callers opt into `LumiFeatureManager`'s `localizeOutput` formatting. Job schedules
likewise use canonical wording in the system prompt and translated wording in the UI.
`LocalizationCoverageTests` checks desktop
catalog/format parity, XAML keys, localized presentation, and embedded-app startup messages.
Register new languages in the desktop and mobile selectors, mobile startup normalization, PWA
startup selection and manifest generation, and Strata's label selection. Language changes take
effect after restart. Simplified Chinese is not a Traditional Chinese translation.
The browser host bundles Noto Sans SC under its SIL Open Font License so the PWA can
render Chinese without relying on browser access to system fonts. These script fonts
live in `src/Lumi.Mobile.Browser/Assets/Fonts` and are not bundled in Android or the
desktop mobile simulator; native hosts use their system font fallback. The existing
shared Inter, Hebrew and emoji assets are unchanged. The upstream Chinese font is
`notofonts/noto-cjk`'s `Sans/SubsetOTF/SC/NotoSansSC-Regular.otf`
(Git blob `fc0fda9394367c16c1af7555a2ae4d5e2e6a6f02`). Noto Sans JP
(`4af556abb9cc42e585aab777b01857246a110746`) and Noto Sans KR
(`b8c11425a25c74dac1b51b28341ff1ef379f2ffa`) come from the same
upstream's `Sans/SubsetOTF/JP` and `KR` folders and share the bundled CJK license.
Noto Sans Arabic comes from `google/fonts`, `ofl/notosansarabic`
(`f1d01edce4ebaedcbe9a06fc75fec07b304ec3df`), with its own bundled SIL license.
The browser prefers the UI language's CJK typeface while retaining all script
fallbacks so the native names in the language picker remain readable.

### Local StrataTheme Development

The current project files reference `StrataTheme` and `StrataSearch` directly from
the checked-out [Strata](https://github.com/adirh3/Strata) submodule at `Strata/`.
A separate sibling clone is **not** automatically selected.

```sh
git submodule update --init --recursive Strata
git -C Strata status --short --branch
```

For a control-library change, work inside the submodule on an appropriate branch
and coordinate the Strata change separately. Lumi records a specific Strata commit;
update that pointer only when the corresponding library change is ready, rather
than silently switching everyone to an unrelated upstream tip.

**Licensing note:** [Strata's pinned README](https://github.com/adirh3/Strata/blob/5e2350606151783611f6b7a2b0866a93464fdc52/README.md#license)
declares MIT. That tree has no standalone license file containing the full notice
(checked October 24, 2026). Lumi's license file covers this repository, not that
separate checkout; confirm the upstream copyright and full license notice when
redistributing Strata. Adding that notice upstream is a maintainer follow-up.

## Mobile development

Avalonia tries every rule of the app, of the page and of each element above a
control on every control it creates, and a phone or a browser feels it. So a rule
belongs with what it styles. "Where a style goes" in `Strata/AGENTS.md` has the
places, which rule wins over which, and the traps. On the phone:

- A card's or button's look is a `ControlTheme` with a key, shared with the desktop
  in `src/Lumi.UI/Styles` or in the page's own resources.
- The chat page has no rules for the whole page. Each group is on its part: the
  header, the composer, the sheets, the transcript (`Chat.TranscriptStyles`).
- The model picker's rules live on `ModelSheet`, the drawer and search views alone
  include `ConversationListStyles.axaml`, and each page includes `SheetStyles.axaml`
  around its sheets, where Strata's forms open theirs too (`InteractivePickerHost`).
- `MobileStyles.axaml` and `Touch.axaml` are tried on every control of the app. They
  hold only what every surface shares, and `AppWideStyleTests` counts them.

Check detached popups at their own root before moving their styles.

For the same reason the shell builds a page (`EnsureInitialized`) and a sheet's
template only when they first open. That is nearly half of the work at start, and about a
third of the pause when a desktop window switches computers. Test a page on its own by calling
`EnsureInitialized`, or by opening it as the shell does.

Mobile connection bandwidth is a feature boundary. A foreground subscription names the surfaces
that need live data: covered chats stop streaming, older history gets a freshness marker, and the
unfiltered drawer gets its first page and subsequent row patches on the same connection. The
latest transcript sends only what changed when the phone can say what it holds; otherwise it
sends a complete bounded window. The phone names each finished turn, the beginning of a long newest
one and its last rows (`RemoteTranscriptBaseline`), the PC leaves those out (`RemoteTranscriptReuse`), and
an answer the phone can't put back together is read again whole. Keep UI-only plan and picker details
versioned, and fetch large disclosures (what a card of Lumi's work holds, the rows it folded, source
excerpts, inline images) only when shown. Changes to
these paths must preserve the capability fallback for older peers. Measure compressed HTTP bytes
and request counts on the same replay and visibility scopes, not the decoded diagnostic counters.

Remote transcript windows combine paged SQLite history and the chat's live records, not the
desktop view's message list. The latest window can show a streaming reply, but its read
acknowledgement stops before that reply, even if a queued follow-up has already recorded it.

### UI pieces shared with the desktop

Each app keeps its own view models, scrolling, composer behavior and navigation. What a shared piece
looks like lives once, in `src/Lumi.UI`, and both draw it. Generic controls belong in Strata. The looks are
`ControlTheme`s with a key in `Styles` (`WorkCards`, `WorkRows`, `MessageParts`, `HeaderCards`, `Companion`), which both
`App.axaml` files merge. A piece goes through its own theme's rules only, however many of them a conversation builds.

```mermaid
flowchart LR
    Builder[TranscriptBuilder] --> Desktop[Desktop items]
    Builder --> Cards[RemoteWorkCards]
    Cards -->|work-cards-v1| Phone[Phone items]
    Desktop --> Contract[WorkContracts]
    Phone --> Contract
    Contract --> Template[Shared templates]
```

A template never fetches. It asks through its contract, as opening a card sets `IsExpanded`, and the item
behind it gets the data with a loader it was given: the desktop builds an older exchange's steps from its
stored messages (`TurnSummaryItem.DeferInnerItems`), and the phone reads them from the PC (`WorkSource`).
Nor does a template ask whether it is remote: what an app can't do yet is null in its item, and the
template leaves it out.

A conversation builds many rows, on a phone too. A part few of them have, such as a message's files or an
error's retry, goes in an `OptionalPart`, which builds it once a row has it. Hidden with `IsVisible`, it
would be styled and bound in every row. The phone's Settings builds each of its pages this way too.
A right-click menu isn't part of a row either: the list makes one when it's asked for
(`MainWindow.OnSidebarRowMenuRequested`). In the desktop's chat rows it took ten times as long to build as the row.

In an `OptionalPart`, as in any template, a rule for a class outranks a `{DynamicResource}` set on the control
itself: `Foreground="{DynamicResource Brush.TextSecondary}"` on a text loses to its class's `TextBlock.row-meta`.
Give such a color with a rule of its own.

When you bring a shown collection up to date in place, remove what left before you move or insert anything. A list
builds a moved row again, so one removal that shifts the rest up one by one rebuilds every row below it. At the end of
an agent's turn that was the whole answer.

A wait before something says that it is loading starts once the empty view has been drawn, not at the tap
(`ChatDetailView.ShowOutlineOfSlowChat`). The first drawing of a page can take longer than such a wait, and the loading
state then flashes right before content that has already come in.

| Piece | Contract | Drawn by |
|---|---|---|
| Ask Lumi: temporary side conversation, selection, composer and minimized button | `SideChatSession` | `SideChatHost` |
| Lumi's work: thoughts, steps, groups, plans, changed files, "Worked for" | `WorkContracts` | `WorkCardTemplates`, `WorkRowTemplates` |
| Messages: the user's with its quote, comments and chips, an answer's files and sources, errors, agents, job wakes, what asks for approval | `MessageContracts` | `MessageTemplates` |
| My Lumi: its bubbles, row and invitation, and the stage it is met on | `CompanionContracts` | `CompanionTemplates`, `CompanionRow`, `CompanionInvite`, `CompanionStage` |
| Chat rows and their state | `IChatRow`, `ChatStates` | `ChatRowContent`, `ChatStateMark` |
| The list of chats: its mark, folds, independently scrolling sub-chats and motion, and what a mouse, a finger and the keys do | `IChatGroup`, `ChatListSection`, `IChatListHost` | `ChatGroups`, `ChatList` |
| What waits for the user, and what narrows that list: in cards beside it (`SidebarCard`), or in a phone's sheets | `IChatInbox`, `IChatFilter` | `InboxPanel`, `ChatFilterPanel`; `ChatFilterShelf` |
| The header's title, context ring, running work and checkout, and the cards they open | `HeaderContracts` | `ChatTitleLabel`, `ContextRing`, `RunningWorkLabel`, `CheckoutLabel`; `ContextWindowCard`, `RunningWorkCard` |
| The composer: its look, and what stands in and over it | `ComposerContracts` | `Styles/Composer`, `ComposerGlass`; `PauseBar`, `ApprovalsBar`, `QueuedSendsPanel`, `MessageEditBar`, `ModelSwitchBar`, `FollowUpRow`, `VoiceCards` … |
| A new chat's launchpad | `LaunchpadContracts` | `LaunchpadWelcome`, `LaunchpadSetups`, `LaunchpadStarterCard`; a phone lays out the same capsules itself |
| Beside a chat: the Workspace's overview, a strategy's page, the changes, an agent's run, a page's header | `WorkspaceOverviewViewModel` with its rows in `WorkspaceContracts`, `ChatWorkspacePage`, `GitChangesViewModel`, `IAgentRunBrief` | `WorkspaceOverview`, `FactoryView`, `GitChangeList`, `AgentRunBrief`, `Styles/WorkspaceHeader`, `WorkspaceMotion` |

To change how a piece looks, edit it there; to change what Lumi's work says, groups or folds, edit
`TranscriptBuilder`. Every app follows either. Where a card opens is the app's: a flyout on the desktop,
a sheet on a phone. A size a finger needs different is a token that `Density.Touch.axaml` restates:
Strata's `*.Work*` for its cards, `Styles/Sizes.axaml` for what Lumi draws itself
(`EverySharedSizeHasATouchValueThatFollowsThePhonesFontSize`). What a finger does differently is inside the piece
too, under the class `touch`.

Share the largest part that should behave the same, not its rows with a list of each app's own around them: what
is left outside is what the other app never gets. Moving in another piece takes three steps, each checked on its own:

1. Move the desktop's template behind a contract with the desktop's property names. Its pixels stay as
   they were, at 125% and 150% scale too, where a margin split in two rounds differently.
2. Name the sizes a finger needs different, with the desktop's values as defaults.
3. Have the phone's items implement the contract, then delete the phone's own drawing of it.

What compiles can still differ after a move. A `TemplatedControl` clips to its bounds, which cuts a shadow
or a ring that used to reach out; a style in a view reaches a shared control's template only when its
selector says so; `StaticResource` in `Lumi.UI` finds what the app itself declares, not what a view adds;
and markup in `src/Lumi` takes its words from `Loc`, while `Lumi.UI` takes them from `UIText`.

Three rules hold for every piece:

1. **On a phone it adapts to the phone:** touch sizes, one column, nothing that needs a pointer.
2. **In a desktop window showing another computer it is the desktop:** the desktop's sizes, and what the PC's
   own transcript opens by itself opens there too (`RemoteWorkCard.IsOpen`).
3. **What travels is what the user looks at,** since a phone pays for the rest in battery and data.

| What the user has | What the PC sends |
|---|---|
| A closed card, or a closed "Worked for" line | Its words and state, and what a card at work is doing. What it holds stays on the PC |
| One opened | What it holds, and again only when its `DetailVersion` changed. Of an open "Worked for" line, only what folded since |
| A jump from a quote to a folded update | If the phone hasn't read it, the row that now holds the update (`activityId` and `step` both name the message), then that fold alone |
| A thought or a console open while Lumi is at it | What it says by then, then its text as it grows (`RemoteEventSubscription.OpenWork`) |
| The same, closed | One refresh for its first line, then nothing until it ends |
| A card held open though it folded | How it ended, asked for once: work often folds in the very update that ends it |
| An agent at work | Its line, again when that says something else. Its steps, its model calls and what it writes meanwhile cost nothing (`RemoteEventHub.TellOfAgentWork`) |
| My Lumi, with the card of a chat it started | How that chat stands, again when it stands differently. Nothing of the rest of the list |
| A chat that waits for approval | What it asks, with the chat's status, at once. Its diff, arguments or whole command only when **Details** opens |
| A chat's Workspace, while it is open | Each of its lists, again only when that list changed, and 200 rows of a kind at most. What a row opens is read when it opens |

A phone is told of a change as it happens, so the save that follows is no news to it. Only a change it wasn't told of is
(`ChatContentChange.Revision`), such as the output a command leaves behind.

A phone reads such work once, when it opens. From then on its text comes from the stream alone until the work ends: the PC
sends a phone what it missed whenever it opens the work or comes back to it. Of a long console only the end travels. It
goes on from what the phone has and starts over once that is twice as long as a console shows (`RemoteWorkCards.EndOf`),
so a command costs about twice what it prints, however long it runs.

**Approvals** are how a chat stands, not something said in it, so they travel in its status (`RemoteChatStatus.Approvals`)
and no phone stores them. The PC lists what waits and what this turn got an answer to, so a card shown elsewhere folds to
how it went. If its row moves into Earlier work, the receipt stays beside the fold until the turn ends. An answer
(`answer_approval`) names one the card offers and gets the request back as it stands by then: the
first answer counts, wherever it was given.

`RemoteWorkCardsTests` reads the same exchange as both apps show it, closed and opened, and compares them.
Phones from before cards get the rows they always got, and a phone with cards shows an older PC's
rows as cards (`WorkWithoutCards`). Those phones (1.3 and earlier) know a row again by writing it out themselves, so
a field they don't know would have them read the whole window at every refresh. Whatever a row learns to say is
therefore cleared for them in `LumiRemoteServer.KeepToOlderRows`
(`AnOlderPhonesRowsSayOnlyWhatItKnows`). Newer phones take the PC's name for a row as it comes.

**Long replies.** A phone reads a chat's window again with every step of a reply, and a window holds whole exchanges.
So the PC works out a finished exchange of 100 messages or more once (`RemoteFinishedTurns`) and keeps it until one
of its messages is written. The phone lays out only the latest rows of a reply that goes on, because each costs it
about ten milliseconds, and puts the earlier ones behind a line (`TurnRows.WithEarlierFolded`); nothing folds away
while the user reads back. When the PC still takes longer than a second, the chat says that it is updating
(`IsChatBehind`), as an older state must not pass for how the chat stands now.

**Motion.** `NewChatMotion` says how a new chat gives way to the conversation, and both apps follow it. The
desktop's is style rules; the phone, busy with the message at that moment, plays it on the render thread
(`ChatDetailView.UpdateWelcome`). A shared piece moves unless `UIMotion.IsOff`, which is inherited: a desktop
window sets it from **Show animations**, for another computer's chats too, and the phone's shell from the
system's own setting (`MobilePlatformServices.IsMotionReduced`: Android's animations, the browser's
`prefers-reduced-motion`). `WorkspaceMotion` is how the panel beside a chat comes and goes in a desktop
window, and how one page there follows another; the desktop's Workspace and another computer's pane both play it.

**What a header's cards read.** The chat's status carries what the pills show (`RemoteChatStatus.Running`),
and a card reads the rest while it is open (`/lumi/chat-details`: `facts`, `context`, `running`, `checkout`).
An agent's run is read when it opens (`/lumi/activity`): its task, what it runs on and its answer. Its own
steps stay on its PC.

**The Workspace.** `WorkspaceOverviewViewModel` is all the overview knows: its lists, its search and the kind it is
narrowed to. The desktop fills it from the chat (`ChatViewModel.Workspace.cs`). For another device,
`RemoteWorkspaceProjector` reads the lists of that same overview, and `ChatWorkspaceViewModel` fills the device's own
with them, so both say the same (`AChatsWorkspaceReadsTheSameOnAnotherDevice`). The device asks while the Workspace is
open (`/lumi/chat-details`, `workspace`) and names the version it has, which holds one hash per list: a list that
didn't change stays out of the answer, and a row that didn't change stays the object it was. The full overview must
fit `MaxChatDetailsJsonBytes` before unchanged lists are left out. For large replies `RowLimit` drops below 200;
one extra row signals more, or `IsTruncated` for Git. Git rows come only from the chat's explicit checkout.
Before the first send, the checkout chip opens the draft project's changes without adding them to the
blank Workspace. Changing projects closes that review. A job opens by id, not by its display name. The plan comes along,
because a phone whose Workspace covers the chat gets no status that would tell it. The PC answers within a second with
what it has, and reads on for the next time. A row opens what the chat itself would open. To jump to a message the
device asks which row shows it (`RemoteProtocol.PlaceOfMessage`), as a step shows on its card and may lie in a fold,
and reads the chat's newest page before it looks further back. Activity links skip the internal steps of
inbox updates, even when the update produced a visible reply (`ChatRunVisibility.IsHidden`).
Embedded apps, the desktop's screenshots and the Agents
page with its filters stay on their PC; a device lists the agents in the overview instead.

### The phone's copy of the PC

The mobile app is local first on every platform. `PhoneCopy` (`src/Lumi.Mobile/Services`) holds what
the phone knows about its PC, and screens read it before they ask the PC anything:

```mermaid
flowchart LR
    Screens[Screens] -->|read first| Copy[PhoneCopy]
    Client[LumiRemoteClient] -->|confirms or corrects| Copy
    Copy --> Store[IPhoneCopyStore]
    Store --> Files[Files: Android, simulator]
    Store --> Web[IndexedDB: web app]
```

- **The PC stays the authority.** The copy only ever says what the PC said last. A chat shown from it is
  `IsConfirmingTranscript` until the PC answers for it, and until then nothing is sent, answered, edited or
  marked read. A read that overtakes its own event subscription doesn't count; the one after it does. Keep
  new actions behind the same check (`MobileChatViewModel.AwaitsPc`).
- **One copy, not a cache per feature.** It replaced the snapshot-section versions, the recent
  transcript windows and the client's row baseline. A reconnect names the versions it holds, so
  unchanged lists, catalogs and transcripts don't travel, and rows a changed transcript shares with the
  held window are left out. No protocol change was needed.
- **Exactly what the PC sent.** Lists and catalogs are kept as the PC's own JSON, because rows on screen
  change in place. A part a live update changed loses its version; work that was unfinished when it was
  stored is shown as finished, without a version, so the PC sends that window whole.
- **The platform only stores bytes.** `IPhoneCopyStore` has five methods over named entries, each
  written with a tag that says what it is a copy of. What exists, how long it stays and when it goes is
  decided in `PhoneCopy`, never in a host. A new platform implements that interface and returns it from
  `IMobileSettingsStore.PhoneCopyStore`; where it is null, the copy lasts as long as the app runs.
- **A scope per pairing.** Entries live under a hash of the pairing token, so another pairing never sees
  them. Unpairing or being revoked removes the scope; turning the setting off removes every scope. An
  Android phone can be paired with several computers, so removal always names the scopes that stay
  (`PhoneCopy.ScopesOf`), and the limits are per computer. The files made for showing pictures, outside the
  copy, are named by pairing (`PhoneCopy.PictureFilesOf`) and leave with it. Storage is used one operation
  at a time and in order. The web app of each computer has storage of its own, where the scope that may be
  written is also named in `localStorage`, so a tab that hasn't heard can't put chats back.
- **Changing what is stored.** Bump `PhoneCopy.Format` when stored entries stop meaning the same. The old
  scope is then dropped and read again from the PC; there is nothing to migrate. New protocol fields need
  nothing: an app that didn't know them stored less than the PC sent, so what another build stored is
  shown, then asked for whole instead of confirmed by its version.

Storage can be slow, full, refused or cleared by the browser. Every one of those leaves a working app
that reads from the PC, never one that waits for its own cache, and a removal it cuts short is finished
at the next start. The web app opens the copy before Avalonia starts, so both platforms have it for
their first frame. Both keep their splash until that frame is drawn, with the chat the app opens on in
it (`MobileShellView.WaitForFirstFrameAsync`).

So the screen is built over view models that are already filled, and used before the PC answers. A
control that picks a default for itself, as a composer does for its model, must not be bound two-way:
its pick would be sent as the user's. Whatever asks the user something by itself waits for the PC and
for a closed keyboard (`OfferPhoneSetupIfUseful`).

Read-ahead (`ReadRecentChatsAheadAsync`) reads recent chats one at a time while nothing else needs the
connection, and asks only about rows that changed. Chats are stored only once the user agrees
(`MobileConnectionSettings.KeepsChats`): don't store conversation text anywhere else on a phone.

The shared mobile UI and desktop simulator build with the ordinary desktop
solution. A simulator development run should use its own settings and pairing
directory as well as an isolated desktop profile.

Windows PowerShell:

```powershell
$env:LUMI_APPDATA_DIR = Join-Path ([System.IO.Path]::GetTempPath()) "Lumi-dev-$PID"
$env:LUMI_MOBILE_DATA_DIR = Join-Path ([System.IO.Path]::GetTempPath()) "Lumi-mobile-dev-$PID"
dotnet run --project src\Lumi.Mobile.Desktop\Lumi.Mobile.Desktop.csproj -- --design-preview
```

macOS/Linux:

```sh
export LUMI_APPDATA_DIR="$(mktemp -d "${TMPDIR:-/tmp}/lumi-dev.XXXXXX")"
export LUMI_MOBILE_DATA_DIR="$(mktemp -d "${TMPDIR:-/tmp}/lumi-mobile-dev.XXXXXX")"
dotnet run --project src/Lumi.Mobile.Desktop/Lumi.Mobile.Desktop.csproj -- --design-preview
```

The Debug-only `--design-preview` and `--popup-preview` fixtures use synthetic
data without pairing or model calls. See the
[mobile UI reference](user-guide.md#mobile-conversations) for device and popup
options. Add `--model-switch-preview` to `--design-preview` to see a queued model change
in the chat.

To try **Devices**, start two Debug desktops with `--devices-preview`, each with an isolated
`LUMI_APPDATA_DIR` and a listener port of its own (`remoteAccessPort` in its `data.json`). It opens
Settings → Devices without the debug overlay, onboarding or background jobs, and makes a temporary
profile when none is given. `LUMI_DEBUG_DEVICE_NAME` (such as `Studio`) names the computer, and
`--debug-needs-you` adds sample chats.

Set `LUMI_DEBUG_DEVICE_PORTS` to the ports of all the previews (such as `54751,54752`), and they and
the phones paired with them find each other over Tailscale, on this machine and on others running a
preview on those ports. The normal Lumi port is not accepted. For a private Dev Tunnel test instead,
set `LUMI_DEBUG_DEVICE_TUNNELS` to a comma-separated list of the test profiles' `remoteDevTunnelId`
values without the cluster suffix (`lumi-` and 32 hex digits). Only these profiles are probed.
Use throwaway profiles with distinct ports and their own tunnel IDs, never a working profile's route.
Release builds ignore these variables. Without an explicit list an isolated profile never searches
the network; enter the other preview's
loopback address and port under **Can’t find a computer?** instead.

On both, choose **Tailscale** and turn on **Make this computer available**. Choose the other computer in
the title bar, compare the four digits and allow it there. For the web app, bundle its assets as
described below, scan the **Web app** QR of one, tap the computer's name over the chats and
choose the other; allow the browser there once, then switch back without being asked again.

Mobile sends clear the composer and show the user bubble and Thinking before
waiting for pending configuration requests. A send measures the local bubble
instead of a placeholder and commits the compact toolbar and cleared native
editor height in that layout. The usual focus and typing transitions remain.
Sending closes the keyboard; on Android
the composer and conversation follow the keyboard's own slide frame by frame
(`InputPaneStateEventArgs` duration and easing) instead of jumping to where it ends.
An Android composer tap requests the IME as soon as its native editor has focus,
before queued composer layout, with a guarded posted fallback if Android has not
established the input connection yet. Focus versions still invalidate requests
after dismissal or navigation.
Pasting an image in the phone composer stages it like a picked file. Android handles
the native Paste action and keyboard `commitContent` (keeping the temporary read
grant through the read); the web app takes files from the composer's `paste` event,
without asking for clipboard access. Both capture `AttachHere()` before reading
the images so they stay with the original draft. Text paste stays native, including
when a spreadsheet supplies both editable text and a preview image on the web.
The Android composer's placeholder and draft use the same body font size as the
shared mobile UI, including the system and Lumi text-size settings. The native
editor converts that size to pixels using the host window's display scale so
the composer stays in proportion on external displays such as Samsung DeX.
Unwrapped, left-to-right code retains its complete measured text layout when
arranged, rather than laying out every line again. Wrapped, trimmed, bounded
or differently aligned text still uses the framework's arranged constraint;
selection, highlighting, viewport-only drawing and live text invalidation remain intact.
Transcript turns reuse one viewport-update callback per attachment/data-context
generation and inspect pending entrances without allocating an enumerator on each
scroll update. The update still runs at its original priority and stale callbacks
cannot affect a newly selected chat.
Cold turn presentation uses Strata's `StrataChatMessage.Hosted` theme for user
bubbles: Lumi already supplies their touch/context actions and edit surface, so
the bubble does not construct an invisible desktop toolbar and inline editor.
The bubble and metadata keep the same role styling; desktop messages keep their
default theme. Welcome, follow-up and answer-action helper styles are scoped to
their named surfaces rather than attaching inactive styling to every new card.
Mobile answers use Strata's virtualized Markdown path: text is measured on first
layout and syntax colours can follow. The old page hides its snapshots before
detachment, so an inherited theme change doesn't rebuild departing answers.
Only the visible turns gate the chat entrance. Offscreen prefetch starts after
the first viewport, prepares one display row per frame with one height reservation
for the turn, and finishes immediately when it comes near the viewport. Prefetch
waits for layout and the next frame even if the queue was empty during measure.
See the [mobile smoothness benchmark](testing.md#mobile-smoothness-benchmark).
Configuration and send commands still
share their transport gate; Stop cancels a send still waiting for that gate and
returns its draft without dispatching it. Status updates received while a composer
change is pending update unrelated state but do not replace that choice. \"No agent\"
clears both Lumi and Copilot-discovered agents through the same desktop path as
clearing the desktop composer. If the desktop is editing a message, the phone
shows the saved agent and asks the user to finish or cancel that edit before
changing it. Agent command replies and live agent status carry an ordering stamp,
so a queued status from before a confirmed change cannot bring back the old chip.
The desktop's `RequestId` confirms the optimistic
bubble in place, preserving its control and render-thread entrance; an older
in-flight transcript must not detach it. Turn numbers are page-relative, not
message identities. On confirmation and later rolls of the latest window the
phone aligns surviving turns by their first message IDs, takes their new page
numbers, and removes or inserts exchanges around the retained controls.
New visible rows are hidden before their
first paint and revealed after layout, rather than starting motion in a
background-priority callback. An idle status received during a transcript fetch
is held only until the reply arrives, without replacing a newer busy status.
Automatic transcript invalidations queue one catch-up read without superseding the
same surface's in-flight response, so ongoing desktop activity cannot hold the
phone's initial history or subsequent updates until activity stops. Explicit
history navigation and chat switches still supersede older reads.
Try again (`canRetryError`) names the terminal error (`retry_error`, `errorId`), never a user
message to edit. The PC checks it again after reconnecting and acknowledges the retry when
it takes the turn. A silent retry leaves its error in the transcript; `LastRetriedErrorId`
keeps a late tap from restarting that turn after Stop. Cancel task names just the current
pause (`cancel_paused_task`, `pauseId`), even when its turn is already idle. Restoring or
re-entering a pause issues a fresh id. `chat-header-v1` and `continuation` still provide
header details and Resume. Shared bars get `pauseId` instead of `isPaused`, so a preview
client that used Stop for Cancel shows only Resume; a client predating the shared cards
still gets the list flag. Neither recovery action falls back to Edit or Stop.
`MobileMotionTests` covers these send boundaries;
run `MobileMotionRenderTests` in its own test process for the Skia pixel checks.

The Android and browser hosts are intentionally outside `Lumi.slnx`:

| Host | Additional tooling |
|---|---|
| Android (`net11.0-android`) | .NET 11, the `android` workload, JDK 17 and Android SDK dependencies. Uses the SDK's default CoreCLR runtime and Release ReadyToRun compilation. |
| PWA (`net11.0-browser`) | .NET 11 and `wasm-tools`. Release publishes use WebAssembly AOT; that is not the desktop build mode. |

Install extra workloads only when working on those hosts. The
[PR workflow](../.github/workflows/pr-validation.yml) has the exact current
workload, Java and Android SDK dependency setup. After that setup, focused
Windows PowerShell commands are:

```powershell
dotnet build src\Lumi.Mobile.Android\Lumi.Mobile.Android.csproj -c Debug -f net11.0-android -r android-arm64

# The same two-renderer publish as PRs and releases. Use two fresh, separate directories.
python -m pip install -r tools\mobile-smoothness\requirements.txt
python tools\mobile-smoothness\publish_pwa.py --artifacts-path .mcp-run\pwa-obj --output .mcp-run\pwa-publish
```

`publish_pwa.py` needs Python 3.12 and Microsoft Edge on the Windows runner.
It trains **each** renderer with its own interpreter build, Mono AOT profile
and fresh headless browser on loopback. Only this fixture selects ANGLE's
SwiftShader backend so GPU-less runners can create Avalonia's WebGL 2 context.
The worker must still present its own WebGL 2 canvas; falling back fails the
publish. This does not change the shipped app or the headed benchmarks.
The phone fixture verifies real taps, gestures and typing on synthetic chats,
menus, Jobs, Customize, Settings and a simulated reply. Both training and replay
model a 200 ms PC transcript read so a slow software frame can show the streamed
text before the final read replaces it. The optimistic bubble, confirmation,
stream and final reply must still appear in order within the same deadline.
`BrowserSmoothness.FinishAotProfile` triggers the profile write.
The same interactions must pass again with the recorded methods compiled via
`WasmAotProfilePath` and other methods interpreted. `WasmDedup=false` avoids
duplicate native Avalonia array wrappers in .NET 11 profile-only builds.

The `worker` and `ordinary` artifact trees each contain `training`, `replay`
and clean build outputs. Only the two clean builds go into the published PWA.
`--version` applies to both runtimes. Never reuse native intermediates across
profiles or ship the fixture, profiler or `.aotprofile`. A direct Release
`dotnet publish` without a profile is still a full-AOT benchmark reference.
When a release explicitly targets a `target_ref` that predates `publish_pwa.py`,
it builds both renderers with full AOT as before. A failed training or replay
stops the release; it never switches to full AOT.

The single-threaded publish bundles the worker under a
content-versioned path and emits a single asset inventory. The installed
document stays at `/app/`. The desktop currently isolates that shell for Chromium
and Firefox. WebKit keeps the ordinary entry until paired-device qualification;
its explicit trial is the path in `render-worker-entry.json`, relative to `/app/`.
In either document `supportsRenderWorker` checks isolation, shared memory,
`Atomics.waitAsync`, canvas transfer and WebGL 2. Without async atomic waits
the runtime can stall with the worker pool loaded but no managed threads.
Use the combined `wwwroot` as `LUMI_REMOTE_WEB_ROOT` in an isolated
Debug desktop to exercise the shipped pairing, update and fallback paths. A
publish without `LumiPwaWorkerRoot` only has the copy-free renderer. The bundled
threaded renderer is pinned to .NET 11.0.0 and Avalonia 12.2.2: requalify worker
pool readiness and dispatcher ownership before changing either. Avalonia 12.2
owns the UI dispatcher and the separate canvas render worker. Lumi dispatches
document callbacks to the UI worker in the threaded build; in the ordinary build,
the final native editor update runs inline before Enter can send. The worker starts
with 12 pooled threads and replenishes its reserve of two. A worker launch is
confirmed only by WebGL 2 and a rendered composition batch. After WASM instantiation
a 30-second progress timeout covers the pool and first frame; hidden tabs get
time to resume. A short-lived local marker holds only the worker revision and time.
If the browser kills the page before confirmation, that revision is skipped for
up to ten minutes. A normal navigation or a confirmed frame clears the attempt.
The page removes an invitation from history before loading the runtime. Only the
pairing exchange after hello or a fallback to the ordinary renderer can take it
(`takeWebInvitation`), never both. Neither the marker nor the cache stores it.
The ordinary build uses Avalonia's default
WebGL 2, WebGL 1 and software choices. The worker bridge reports canvas readiness and graphics
failure so Lumi can fall back before startup, automatically recover from a
normal mobile WebGL context loss (deferring reload until the app is visible
again), and fall back to the copy-free renderer or a manual prompt only if
graphics fail repeatedly. The failure-only fallback starts a fresh copy-free document rather than
starting a second CLR in the same page. The older `workerframes=clock` fallback
on Android Chromium is still
single-threaded rendering; it changes frame scheduling and touch sampling,
not the thread that renders the app. Serve `workerFramePresenter.js` with the
shell's `Cross-Origin-Embedder-Policy: require-corp` even though it's outside
the versioned worker directory. Otherwise Chromium blocks the clock worker.

On the web, `MobileShellView.UpdateRetainedPage` keeps at most one device-scale
`BitmapCache` on the stationary page under a sheet, sliding drawer, message menu
or full-screen preview in motion. Changes to the page still redraw it. Never
cache the scroll extent, a resizing docked pane or the overlay itself. Avalonia
12.2.2 needs explicit invalidation both when adding and when removing the cache.
`WebChatReusesTheLayerOnlyWhileCoveredAndStillDrawsChanges` counts actual replays.

With a render worker, the docked chat list commits the selection slide before
opening the chat (`MobileDrawerView.OpenMarkedChat`). The worker plays it while
the UI thread builds the last chat picked before that commit. A full-screen
list, a share destination or reduced motion still opens the chat immediately.

Updates on desktop Chromium and Firefox cache both runtimes before activation,
so even a fallback can start offline after the old cache is retired. On Android
Chromium, updates still prioritize the worker and defer the unused fallback.
Once the app starts, `prepareAppCache` asks the service worker to fill gaps in
its entire versioned inventory. It repairs the active renderer and language
first, then saves the other renderer and remaining fonts at low priority.
A late controller claim, reconnect or resume can finish an interrupted fill.
`startup.js` can start a cached runtime during the private gateway check, which
then holds the app back only until a second after the launch: a slow link, or a
PC that just fell asleep, must not keep chats that are on the phone waiting. An
app that is already open is never navigated to sign in. It restores the tunnel on
its first challenged read, or offers **Sign in again**. Both renderers take the
splash down on `BrowserInterop.WaitForFirstFrame`, not on WebGL context creation.
An open conversation gets up to a second to lay out behind it, whether it comes from
the PC or from the phone's copy. A slow PC then gets the normal loading UI, and a
screen with nothing to lay out needn't wait. Only the Avalonia composer owns the
native text field.

Avalonia's browser modules ship under `_content/Avalonia.Browser/` in both
publishes, relative to each renderer's own entry page. Keep the .NET
[worker-pool readiness workaround](https://github.com/dotnet/runtime/issues/136492)
until a validated runtime no longer needs it: removing it on 11.0.0 leaves the
threaded build stalled at startup even with Avalonia 12.2. The service worker
answers the runtime's workers with `Cache.matchAll`, never `match`: Chromium 158
aborted about one in two thousand scripts that `match` handed to a worker, .NET
doesn't ask again, and one worker short the app stays behind its splash. Keep the SkiaSharp
handle-lock override in the threaded build as well: startup alone passes with
SkiaSharp's default lock, but the threaded scroll and popup fixture can stall
when the override is removed.

On macOS/Linux use `/` in those paths. Android Debug packages use development
signing. Production signing is release-maintainer work; contributors do not need
release keys or a production keystore for Debug development.

Keep the Android host on the default CoreCLR runtime rather than opting into Mono or its AOT
settings. Physical Fold7 profiles traced long UI and render-thread pauses to Mono's stop-the-world
.NET/Java GC bridge (`sgen_bridge_processing_stw_step`), not a 60 Hz render cap. Changing the runtime
does not change the glass, shadows, scroll gestures or keyboard animation.

The browser SDK still defaults to Mono/WebAssembly, without Android's .NET/Java bridge.
Keep its AOT, renderer and threading choices independent of the Android runtime configuration.
The browser head uses the matching SkiaSharp managed and native WebAssembly packages
from Avalonia's .NET 11 browser target. The linked .NET 11 module uses WebAssembly
exception references (`exnref`), unlike the previous .NET 10 build. See the
[mobile browser requirements](user-guide.md#mobile-conversations) before changing this deployment baseline.

Don't write an iterator that yields at the top of a loop when the method also has a `foreach` or `try`. The
browser's ahead-of-time compiler then forgets to remove the method's frame, and the next garbage collection inside
it never ends: the page hangs, in a published build only. `WebAssemblyReturnTests` looks for the shape in everything
the web app ships.

Add `-p:LumiPreview=true` to build **Lumi Preview** (`com.lumi.mobile.preview`):
the same app under its own package, label, data and pairing, so a build under
test installs beside the everyday Lumi app and pairs with a Debug desktop
without replacing or reconnecting it.

#### File previews

The Android and web heads need Node.js 22.13+ and npm at build time. `build/DocumentPreview.targets`
restores the locked packages in `tools/DocumentPreview` under the head's intermediate directory,
without running install scripts. Both heads use `viewer.mjs` and the same read-only OOXML modules;
only the web head ships PDF.js. The PWA's `documents/` assets are integrity-checked on first use,
not precached at install or during cache repair, and are shared by the two renderers. The Office
worker needs a real origin. Serve document modules with `Cross-Origin-Embedder-Policy: require-corp`
so the isolated shell can start their workers rather than parsing PDFs on the UI
thread. Don't put the viewer in the opaque HTML attachment sandbox or relax that
sandbox. Android serves only the viewer assets and the one file through a WebView request handler.
The PWA passes bytes to the packaged renderer; neither supplies a device credential or a file URL.
`FilePreviewViewModel` owns the copy, `PdfPreviewViewModel` the visible PDF pages, and the mobile
chat the drafts made from selections. An opened document is not sent to a model.

The simulator's `--design-preview --open-file Notes.zip` exercises the outline. Use the Android
fixture below with `Budget.xlsx`, `Trip.pptx`, `Lumi-1.0-release-notes.docx`, `Sketch.svg` or
`Recording.wav` for native hosts. On a paired PWA, check the actual file chips, Reader and Original,
switching sheets, quoting a cell without sending, returning through its draft comment, and a PDF
long enough that earlier pages leave the screen.

For the Android HTML preview's native lifetime check, build a standalone emulator
APK with `-r android-x64 -p:LumiPreview=true -p:EmbedAssembliesIntoApk=true` and open
the existing synthetic fixture:

```powershell
adb shell am start -n com.lumi.mobile.preview/crc6470d511f2159c9bd9.MainActivity --ez lumi.design_preview true --es lumi.open_file interactive-report.html
```

Check the interactive button and the final marker after the 120,000-character
payload. Close with Android Back, reopen several times, close with the preview's
own button, and switch between HTML and another file on a two-pane screen. The
app must stay in the same process, and each closed WebView must disappear from
Chrome's remote WebView targets, not merely become hidden with its timers running.
Also close while the file is loading. These checks require Android: the desktop
simulator does not create a WebView. `AndroidHtmlPreview` owns each native
container's loading and child WebView; disposal cancels loading, detaches and
destroys the child before releasing the container's JNI peer. Avalonia 12.1.4
disposes that peer before calling `DestroyNativeControlCore`, so cleanup there
is too late.

Both phone setup links are served by the desktop: the Android installer needs
`android.html` and `android-install.js`, and the web app needs the published
WebAssembly runtime. For a reusable Windows Debug build, stage the browser
publish next to the app **before** launching it. Use a fresh output folder.

```powershell
dotnet build src\Lumi\Lumi.csproj -c Debug
dotnet publish src\Lumi.Mobile.Browser\Lumi.Mobile.Browser.csproj -c Debug -o .mcp-run\pwa-publish
$desktop = dotnet msbuild src\Lumi\Lumi.csproj -nologo -p:Configuration=Debug -getProperty:TargetDir
Copy-Item .mcp-run\pwa-publish\wwwroot (Join-Path $desktop 'remote-web') -Recurse
```

For a single run instead, set `LUMI_REMOTE_WEB_ROOT` to the published `wwwroot`
in the terminal that launches the isolated desktop. This does not survive
reopening the executable from Explorer:

```powershell
$env:LUMI_REMOTE_WEB_ROOT = (Resolve-Path .mcp-run\pwa-publish\wwwroot).Path
```

The shipped desktop packages already include the PWA. Native Android and the PWA
both need the reachable, running desktop for live work. All three clients
support private Microsoft Dev Tunnels.

### Devices

Devices (`Hub` in code) shows another of the user's computers through the mobile companion: the shell,
view models and protocol a phone uses. A chat runs on the computer it belongs to, nothing is relayed,
and there is no second implementation of a chat.

**Choosing a computer.** `HubPickerViewModel` holds what every picker shares: the computers on the
network, the search and the address field. Choosing one depends on the client:

- `HubViewModel` (desktop and Android) switches in place. Each computer gets a session of its own, a
  `MobileShellViewModel` with its part in Devices in `MobileShellViewModel.Hub.cs`. Switching starts a fresh
  client while the old one closes. Unsent work stays with its pairing. On a return in the same run, the
  last known capabilities shape the stream request instead of a separate hello. The stream's first snapshot
  must still confirm the protocol and capabilities (including `devices-v1` on desktop) before commands work.
  A phone can store each computer's chats, last screen and drafts (`HubDeviceStore.PhoneStorage`); a desktop
  window keeps none of them on disk.
- `WebHubViewModel` (web app) saves the page's text drafts and opens the other computer's `/app/`, without
  a query, fragment or credential: a page only talks to the origin that served it
  (`BrowserSameOriginHandler`), and every origin keeps its own pairing.

`HubDeviceStore` is where a client keeps its pairings with other computers: `DesktopHubDeviceStore` has
their tokens in the system's credential store, `PhoneHubDeviceStore` in the phone's settings.

**Asking another Lumi.** With Devices enabled, `ask_lumi` lists outgoing desktop pairings on the selected
network (not discovery results), asks by exact name or listed ID and checks a question's status. The ID
is the host ID unless the same PC is paired at several addresses; then each pairing has its own ID,
so a follow-up can use the same connection without revealing addresses. It uses
the switcher's store but its own `LumiRemoteClient`, never switches the window, and checks the paired
host identity and `ask-lumi-v1` before sending. The tool belongs to the Paired computers permission group.
`RemoteCommandRouter.AskLumiAsync` accepts only authenticated computers. `ask_lumi` checks the default
model before it creates a background chat, then uses `StartExternalMessageAsync` for both the first
question and follow-ups, with the chat's current project and working directory.
`get_lumi_reply` waits briefly for the main assistant, returns early for input, approval or pause, and
returns only the final answer, not the transcript. The question ID is the send's request ID: it must
match both the pairing's last receipt in that chat and the most recent user message. A later user turn
therefore takes the conversation out of reach of the old ID. An incoming message is attributed to the
paired computer (`RemoteChatSender`), runs unattended, and cannot itself use `ask_lumi`. When the user
takes over, the chat resumes with their own tools. The unrelated Ask Lumi popup still uses `SideQuestion`
and a tool-free helper.

**In a desktop window.** `HubSwitcher` is the title bar's picker. While a session is open,
`MainWindow.Hub.cs` shows it in `RemoteChatHost` over the window's own chats, which stay as they were.
`RemoteChatHost` gives the shared shell desktop type and measurements instead of `Density.Touch`, and
`IsDesktopHub` leaves out what belongs to This PC, such as appearance. The shell rests on the window's own
material, as local chats do: `Brush.Canvas` is transparent there, and the chat's island is the local one's
glass (`Brush.ChatIsland`). In the shared views, paint the canvas only with `Brush.Canvas`, and fill what
slides over something else with `Brush.Surface0`.

There the shell has the desktop's shape, not a tablet's. `ShowsLikePc` gives a chat the desktop's header,
composer, pickers, menus and launchpad, all from `Lumi.UI`. Beside the chat stands one pane, sized as the
window's own Workspace is, for the chat's Workspace and its pages: a file, the changes, the browser, the plan,
an agent's run or a skill (`MobileShellView.FilePreview.cs`, `WorkspaceView`, `ChatPageView`). What opens is set
before what it replaces closes, so the pane never stands empty in between, and the Workspace stays beneath a
page, which leads back to it. Whether it stays open from chat to chat is the window's own choice, shared with
This PC (`MobileChatViewModel.KeepsWorkspace`, `UserSettings.WorkspacePanelOpen`). In a window too narrow for
both, it is a page over the chat as on a phone (`HasWorkspacePlace`). A hidden chat list leaves the window's own
slim rail (`MobileShellViewModel.ShowSidebarRail`), and hiding it on one computer hides it on the other. The
shell keeps following the list while it is hidden, for the count on the rail (`FollowsChatList`); a phone
doesn't. What has no counterpart yet: the Library, the Workspace's apps, screenshots and Agents page, the
transcript rail, and actions that need a new remote command, such as Fork, Share and Archive.
`AnotherComputersChatLiesWhereTheWindowsOwnDoes` holds the two layouts to the same places.

For the [live browser](#live-browser-on-paired-devices), `RemoteChatHost` supplies the window’s
`BrowserView` as `DesktopBrowserChromeFactory` without attaching a local `BrowserService`.
`LiveBrowserView` keeps the phone’s stream, page coordinates, pickers and file transfers. A desktop
window uses the Workspace header, the desktop tab strip and address bar, and sends mouse and
keyboard input from the focused page rather than showing the phone’s keyboard bar.
When the Workspace covers a cached chat, its own live response can offer Browser without
confirming the transcript underneath. The chat header still waits for transcript confirmation.

`RemoteChatHost` supplies the desktop file presenter to this pane. Once the file downloads,
`FilePreviewView.PresentAsync` makes the same choice as in `WorkspacePanelController`, and the same
`FilePreviewView` loads the content. Don't add desktop format cases to the phone. An HTML file gets
an isolated browser and a sandboxed document; the live browser is not involved. `file-preview-v1`
allows paired computers to request the desktop transfer budget and, on demand, up to 16 relative
resources (4 MiB total) through `/lumi/file?…&assets=1`. The server matches references in the
first 100,000 characters against files already shared in the chat, not a directory listing.
For a mobile upload, only uniquely named uploads from the same message can supply resources.
`RemoteFileAssets.IsIncomplete` tells the viewer when some are unavailable. HTML after that
prefix still streams into the sandboxed document. The ephemeral `file-preview`
event carries a file identity on completion of a live `announce_file` with `preview: true`, only to
desktop windows showing that chat's latest exchange. It never rides along on replay or reconnect.

The last three computers left in a window keep their snapshot sections and the open chat's latest window in
memory (`PhoneCopy.ForComputerSwitch`), not their sessions or views. Returning to the same address, host and
pairing shows that copy while the PC confirms or updates it by version. If the reader had scrolled up,
confirmation asks for the page they were reading, not a newer one. As on a phone, writing a draft
doesn't need the connection, but sending or answering waits for confirmation. A started worktree chat
keeps its project even in the preview.

The picker closes and the title names the computer at once, with a dot while it connects; its
view is built behind what the window shows, which stays until that computer's chats have come in, for 700 ms
at most (`MainWindow.ShowComputer`, `MobileShellView.WaitForChatsAsync`), and then the two cross-fade. The chat
and its composer rest where the window's own do, so only what they say changes
(`AnotherComputerShowsOnceItsChatsAreThereAndTheTwoCrossFade`).
After the fade, `RemoveRemoteExperience` releases the discarded composer's template and detaches
the Search field's panel from both the control and composition trees when the editors have automation
peers. It then refreshes the container's existing peer. On Windows, an accessibility client can
otherwise keep the whole remote view and session through either editor
([AvaloniaUI/Avalonia#23244](https://github.com/AvaloniaUI/Avalonia/pull/23244)). The local view stays intact.
Minimizing or hiding a desktop window pauses its Strata activity clocks and the presence follow
timer, not its chats. The local view also pauses once it has faded out behind another computer.
Switching focus between visible windows pauses neither.

**On the computer being used.** `UserSettings.DeviceDisplayName` uses the name set in Devices or
the system's host name. It travels as `HostName` in discovery, pairing and snapshots, not as an
address or identifier. An open session receives a rename with the settings frame.
`UserSettings.DeviceNetwork` is the one network Devices uses, for
finding computers and for incoming connections. Choosing one sets `HubEnabled`; making the computer
available sets `HubDiscoverable` and `RemoteAccessEnabled`. Only an available computer answers
discovery (`HubDiscovery`, which phones reach through `/lumi/computers`) and requests to connect, and being
found grants nothing. `LumiRemoteServer.Pairing.cs` hands out a token in one of three ways, each once:

- a code typed on the device, or the invitation in a phone's QR, which expire together after five
  minutes. The invitation is in the link's fragment, so it never reaches a server, and the link to
  copy doesn't have it.
- a request the owner allows in `DeviceRequestDialog` after comparing four digits, within two minutes.

A `RemotePairedDevice` with `IsComputer` reaches chats, jobs, the library and chat defaults, and the live
browser with separate permission, but not phone notifications, phone discovery or phone tunnel grants. Its commands never change the
chat this computer's owner has open. Phones paired before Devices keep working, unlisted, until the
owner shares the computer (`HasLegacyPhoneAccess`).

**Dev Tunnel.** `HubDevTunnel` checks the user's Lumi tunnels in bounded parallel batches, online ones
first. Microsoft's host count can lag behind a working relay, so a single published port is also a
candidate. Only a compatible, discoverable Lumi answering on the chosen network is listed. The CLI's
Microsoft sign-in and owner-only access checks are separate from the pairing token. Each refresh reads
the current list. A desktop window can reuse a recent connect grant from discovery or another visit to the
exact same origin (`HubDevTunnel.RecentGrants`, up to eight for ten minutes, never in the last minute of
validity). A new client checks the Microsoft owner again before using it, even for a page read. A gateway
refusal drops the grant, not the Lumi pairing.

The server and its windows share `HubDiscovery`. Overlapping Dev Tunnel searches join one scan for that
server instance and tunnel. Closing one picker doesn't cancel another's search. Android and the web app
request `/lumi/computers?full=true` over Dev Tunnel and allow for the desktop's whole search plus relay time.
Older phones have a 20-second request limit and get the answers so far after 16 seconds. The PC also
checks its paired tunnel addresses. When the account list misses one, the CLI first confirms the
profile by ID. It must pass the same owner, port and live discovery checks as a listed tunnel. Only
live discovery results travel, never the desktop's pairings or grants. The web app and Android use
the advertised `WebAppOrigin` rather than the desktop's management-ID alias. The desktop needs no web
assets for this; only phones do. If every tunnel check fails with a temporary CLI error, the refresh
fails rather than reporting no computers. The browser keeps its last list in that Dev Tunnel page
through a failed refresh, not through an empty successful answer, a change of page or the end of the pairing.

On desktop, the browser ticket request and WSS upgrade use the same `HubDevTunnel` handler and
connect grant. Both are native requests without a web Origin: the desktop's management alias can
differ from the published web origin. The upgrade carries no Lumi pairing token.

On Android, `PhoneDevTunnel` adds the connect grant to `LumiRemoteClient` requests
for the exact HTTPS origin printed by the CLI (sometimes a short alias, not the
management ID). The live browser uses the same grant and Origin on its WSS upgrade.
The first sign-in needs the computer's single-use Android invitation; later ones
use the existing phone pairing. `RemoteTunnelSignIn` binds a short-lived proof to
that secret, a fresh challenge and the origin. The external browser authenticates
with Microsoft, posts the proof to `/lumi/tunnel-sign-in` and returns an encrypted
reply to the requesting app. It neither reads the native pairing nor hands over
cookies. The app still pairs through `/lumi/pair` like any phone. A copied URL
or a six-digit code isn't the shared random secret this handoff requires.

`PhoneTunnelStore` shares the grant between the app, notification service and replies.
`AndroidTunnelPlatform` stores it under Android Keystore protection per origin and
pairing. HTTP activity and SSE pings renew it at `/lumi/tunnel-access` in the last
eight hours of validity. A gateway challenge asks for sign-in without deleting
the phone's copy or resending the action. A Lumi revocation ends the pairing.
`AndroidTunnelPairsStreamsSignsInAgainAndHonorsRevocation` uses the real listener
and a local gateway fixture. `AndroidPhoneOverRealPrivateDevTunnel` also exercises
Microsoft's relay with the signed-in CLI on `PATH` and its full path in
`LUMI_DEVTUNNEL_TEST_CLI`; it creates and removes its own tunnel and never starts login.

## Architecture

```
src/Lumi/
├── Models/          — Domain entities (Chat, Project, Skill, Agent, Memory)
├── Services/        — CopilotService, DataStore (JSON + SQLite chats), SystemPromptBuilder
├── ViewModels/      — MVVM ViewModels with CommunityToolkit.Mvvm generators
└── Views/           — Avalonia XAML views + code-behind
src/Lumi.UI/         — UI pieces drawn once for the desktop and the phone, web and Devices app
```

Settings, projects, skills, agents and memories are saved in `%AppData%/Lumi/data.json`. Chats and their
transcripts live in a local SQLite database next to it, `lumi.db`, so a chat opens with only its newest
exchange in memory and older history is read as you scroll to it (a delegated agent's own steps only when
you open its page); exchanges you scroll away from, and the
older part of a long session once Lumi is idle, are let go again — memory follows what is on screen, not
how long a chat is. Search reads the same database through a text index, so Ctrl+K finds words anywhere
in your messages and Lumi's answers (three letters or more, ignoring case and Latin accents; shorter words
match titles) and Find in chat searches a chat's whole history, without loading either. Deleting chats gives
their space back to the disk. If the database is ever damaged, Lumi moves it aside as
`lumi.damaged-<time>.db`, starts a new one and copies back every chat that still reads; an update that
changes the database's layout applies it once at startup, while the startup window says so. The first start
after updating moves existing chats into the database in the
background (a chat you open first moves right away); the previous files stay as `chats.pre-sqlite-backup`
and `data.pre-sqlite.json`, and are deleted only with the chats they hold (or by Clear All Chats).

The transcript keeps reasoning before the answer it explains, including GPT reasoning summaries that
arrive after the answer. `TranscriptBuilder` normalizes trailing reasoning when a reply settles and when
saved history is rebuilt; reasoning followed by more work stays in order. This changes presentation only,
not the saved messages, their timestamps or the Copilot session.

Chat session ownership stays on the UI thread so a resume can wait for a pending release of the same
session. Create, resume, and read-only resume await BYOK catalog preparation without blocking that
thread. The catalog copies the account and model settings before reading credentials. Windows
Credential Manager reads run on a worker because its native API is synchronous.

### Chat strategies

A strategy is a client of the chat system, not a new runtime. Put its policy, tools, state and
desktop-specific code in `src\Lumi\Features\<name>` and register its definition in `Features\BuiltInStrategies.cs`.
Templates that also travel to another device belong in `src\Lumi.UI\<name>`.
The definition supplies a stable ID (also the slash command), a unique activation bit for drafts
and queued messages, a composer option, a capability check and a cheap way to recognize its chats.
Activation is exclusive and consumed before submission; it is not a provider run mode.

`ChatSessionStore` owns one instance per strategy across windows. `ChatConfiguration` contributes
role instructions, scoped tools, prompt formatting and context to the existing turn builders.
Tool labels, icons and approval classification come from the trusted built-in definition, not
model arguments. `ChatUsage` controls whether a chat counts as personal activity and whether its
first message references its parent. An optional `ChatWorkspacePage` supplies templates, never
shared controls: the window owns its page, scroll position and dismissal.

Keep policy at the caller and enforcement at the point of use:

- A user command can target an `IChatPauseTarget`. The strategy applies the existing single-chat
  controls to each participant. Each chat owns its own pause; resuming one doesn't release
  another. A model switch still controls just one session.
- `ChatOrchestrationService.QueueMessageAsync` starts a ready chat or queues behind the assistant.
  The receiver chooses how a message arrives. `ChatRuntimeState` tracks the reply's audience
  from its opening input and confirmed steers: another chat cannot take a reply away from the user.
- `ChatStateKey<TIndex, TValue>` names a document in `chat_state` (schema 4). Supply source-generated
  JSON types and immutable snapshots. Only the small header is loaded at startup. Changed documents
  follow Auto-Save, share the owning chat's SQLite transaction and are deleted with it.

The isolation check for a new strategy is to build the app without its directory and registration
line and run the normal chat tests. Don't introduce switches on strategy IDs, tool names or
individual roles in the chat engine, database, remote projections or shared views.

#### Background inbox

My Lumi and chats with `ChatUsage.BackgroundInbox` receive other chats' `send`, `steer` and
`queue` messages without interrupting the current reply. An idle chat uses its usual session.
Otherwise `Chat.WaitingSends` holds the inputs, including their senders, until the chat can take
them. This includes updates received while an edit reserves the chat to replace an older message.
`ChatQueue` serves queued human messages first, then batches waiting updates with the
same kind and non-null group key. A batch uses the recipient's model at dispatch and keeps
all its inputs and senders on Retry. An unavailable kind stays saved without occupying the session.
There is no inbox scheduler, separate model session or user setting.

An inbox input is a `ChatActivity`, not a job. My Lumi still follows a delegated chat with one
temporary `idle`/`error` job. `BackgroundJobService` keeps the event waiting while the chat is
paused, busy or changing accounts, so cancelling a paused task can't discard the result and
changing the subscription can still withdraw it. Waiting doesn't reserve the chat against a due
reminder. A default-delivery event gets its own validated send with the source chat ID and groups
with the surrounding inbox updates in the transcript. Run now, scheduled reminders and jobs with
an explicit quiet policy keep their normal delivery.

`ChatRunVisibility` groups consecutive updates independently of how many turns processed them,
including across stored history and the live tail. The desktop and phone read attributed details on
demand. Inbox turns share the quiet-job lifecycle, but settle on what reached the user rather than
`report_outcome`. A `send_message` bubble shows immediately. A real answer, question, approval
or error surfaces; background work ending in just `NO_REPLY` doesn't mark the conversation unread.
Only My Lumi and activity turns interpret that marker as silence in reply previews. A quiet update
leaves the last reply's unanswered form or choice marked as needing input. An internal
update waits behind a reply's pending notification until session idle; a queued user follow-up
still takes precedence and suppresses the intermediate notification. A failed send restores only
its own unsubmitted batch for Resume. Updates still waiting outside the transcript don't change
which user message Retry can send.

#### Factory

A Factory belongs to one ordinary manager chat. `FactoryStateStore` uses the worker IDs as the
index and the plan as the body of the manager's document. A worker must be both on the team and
a sub-chat of the manager. Messages keep the sending chat's ID, so a rename or another chat
taking its name cannot reassign a report.

Any chat created by `manage_chats` can have `instructions` (`Chat.Instructions`), included via the
normal session system message at create and resume. The SDK's `Instructions.OrganizationText` is
for organization guidance, not chat-specific instructions.
`FactoryService` keeps the plan and runs the team on top of `ChatOrchestrationService`, which knows
nothing about Factories. How to reach the goal, and when it is met, is up to the models:
`FactoryService.Configure` supplies the appropriate `FactorySkills` role in place of the general
`manage_chats` instructions (`SystemPromptBuilder`'s `chatOrchestration`).
`FactoryTools.ForWorker` and `ForManager` register the operations each role can perform. Both read
the plan (`read_factory`), save work (`save_factory_work_item`) and record decisions
(`record_factory_decision`). Only a manager gets `set_factory_goal` and `save_factory_delivery`.
The worker's work tool has no owner argument and its `manage_chats` only lists, checks and messages
teammates. `FactoryService` checks membership and ownership at invocation, including after a chat
leaves the team.
When changing the tool schemas, also run `FactoryTests` with
`-p:JsonSerializerIsReflectionEnabledByDefault=false` to exercise the app's JSON settings. The
regular test host allows reflection, including in its simulated Copilot RPC.

A manager can create a chat without a message, assign it work by owner, then queue its first
message. Team pause requires `AgentCapabilities.CanPause`: `RuntimeBlockReason` checks the
manager's strategy and a worker's model, including a first pick made in the worker's own chat.
An unsupported `/factory` stays in the composer rather than sending the goal as ordinary chat.
A registered worker survives a restart even before that message. A replacement can take
over a work item without deleting the previous worker's chat.
`FactoryState.PausedWorkers` records just the workers caught by a team pause, including
assignments still opening a chat. Resuming one releases it from that group. Cancel checks each
worker's current `PauseId` after opening it, so a later pause is not cancelled by an older request.
`BuildSendPromptAdditions` appends a bounded view of the plan to each send. `DescribeForPrompt` shows
up to eight open items (the worker's own, or everyone's for the manager), blockers and work in
progress first, and up to five current entries, constraints before decisions before other notes.
The counts point to `read_factory` for the rest. During a worker's turn, a manager's changes to
the requirements, links or ownership of its in-progress work, or a cancellation, reach its next
successful root tool result through `NextToolContext`. Changes to the same item coalesce;
this is information, not a stop or rollback. Only the manager can reopen cancelled work, so a late
worker completion can't undo a cancellation. Other changes wait for another message or an explicit
read. The manager can still steer an affected worker when a decision needs its attention now.
Workers' reports wake an idle manager immediately. While it replies they queue, never steer. It can
inspect them with `read_factory` section `updates` without consuming them. After queued human messages,
`ChatQueue.Take` takes the pending reports as one turn: the oldest starts it, with the others on
`ChatActivity.AdditionalInputs`. For both reports and assignments, `Chat.PendingInputId` identifies
the message being submitted. It is saved with the transcript and queue, so the manager can offer
Resume before opening a worker. A failed send or a restart during preparation returns the input
to the queue for Resume, in order. This also applies to a batch sent again with Retry or dispatched
after Stop. Confirmed submission or explicit cancellation clears the marker; only a turn started for
that input resumes in the session instead of resending the message. The prompt,
history and expandable row preserve individual attribution, even after a worker leaves. `ChatRunVisibility`
counts reports, not turns, on desktop and phone. The Workspace's Factory page is shared across the team.
If a worker changes its work or records a decision after its last report was taken, the manager gets
the usual end-of-turn notice unless the worker reports again. A report still waiting already covers
that change. A wake never decides that the work is done or that a delivery is ready.

`FactoryPage` and its templates in `Lumi.UI` draw the same page everywhere. Each window supplies
`WorkspaceNavigation` commands to open its own chats, files and pages. The PC's `FactoryViewModel`
also implements `IRemoteWorkspacePage`: a participant's status carries the header, the overview adds
the goal, and only an open page asks for `part=strategy` on the Workspace route. The team's activity
and the displayed plan have separate versions. A device never needs to read a worker's transcript to
show its current step. A delivery file opens through the existing preview by `workspaceFileId`,
resolved against that chat's current page, not a path or a message. A pause from the page names its
key as well as the chat, so it can hold the whole team from a worker's chat. The worker's own pause
button still controls just that worker.

The phone and a desktop window showing another PC send the exclusive strategy ID with the draft
and message. Only a user send can activate it, after the receipt can no longer be withdrawn, never
`manage_chats`. The PC checks the chat and model and consumes the activation before opening the session.

### Local MCP proxy

The local MCP proxy is organized by responsibility:

- `McpProxyRuntime` owns HTTP routing and registration; its `.Registration` partial contains leases.
- `McpStdioServerConnection` owns backend lifecycle; `.Discovery`, `.Process`, and `.Transport` keep catalog validation, process management, and message forwarding separate.
- `McpDiscoveryCache` stores snapshots, while `McpDiscoverySession` holds each client's advertised contract.
- `JsonRpc` contains the shared message-format helpers.

### Discover plugin versions

SDK 2.0.1 exposes typed marketplace list, add, remove, browse and refresh APIs. Marketplace
browse returns plugin names, descriptions and managed assignment, but not available-version or
update status; its catalog search/install-plan APIs target Agent Finder rather than registered
marketplaces. Lumi does not duplicate native cache layouts or Git authentication. A future
version/update view should use a typed runtime API that preserves the effective marketplace
source/ref and distinguishes unknown or failed checks; do not infer versions from cache paths.

Existing GitHub catalog metadata remains optional. `GitHubRepoRef` accepts HTTPS userinfo and runtime
`GitHub:`, `URL:` and `Git:` descriptions while retaining only the repository coordinates, never URL
credentials. When metadata is missing, inaccessible or uncomparable, Discover explicitly shows
unknown and allows **Update from source** through the existing SDK update call. It does not claim
that a newer version exists. A private Git source can therefore be updated without its GitHub HTTP
metadata being readable by the Copilot account. Precise version badges for those sources await the
SDK metadata API. Refresh failures surface and suppress stale hints for the failed marketplaces.
The plugin error banner is shared by every gallery filter. Its **Retry** repeats a failed native
marketplace refresh before loading the catalogs; ordinary load retries still only reload them.
Reloading for a connector error does not dismiss an outstanding marketplace-refresh failure.

Runtime experiments must isolate both `COPILOT_HOME` and `COPILOT_CACHE_HOME`; the latter is
independent of the configuration home. Never infer the cause of an access-denied error from an
unrelated directory-in-use reproduction.

### Discover marketplace downloads

`plugins.marketplaces.add` clones a Git marketplace's whole repository (`git clone --depth 1`, then a
full checkout) into a `.copilot-clone-*` staging folder of `<COPILOT_CACHE_HOME>/marketplaces` (of
`marketplaces/_pinned` for an add at a ref) before moving it into place. A catalog of thousands of
plugins means hundreds of MB downloaded and over a GB checked out to read one `marketplace.json`.
Runtime 1.0.111 reports no progress, ignores JSON-RPC
cancellation for this request (the SDK sends `$/cancelRequest`, but git keeps running and a retry
waits on the marketplace's lock), leaves git running when the runtime exits, and never removes a
staging folder an interrupted clone left. At the SDK v2 migration, runtime 1.0.114 still
clones the whole repository, ignores cancellation and leaves git running when it exits. The upstream
fix should fetch only the manifest (a sparse or partial clone, or the GitHub contents API, with plugin
folders fetched on install), honor cancellation, report progress, stop its git children on exit and
sweep stale staging folders.

Until then `MarketplaceDownloads` works from the git command line, which names the staging folder, the
repository and the ref. An add counts only clones of its own source by git processes descended from
Lumi's runtime: the repository argument and the ref must match. The runtime passes a source's address
to git as written, so addresses compare in full (`github.com/owner/repo` for GitHub, without case): the
scheme, user, path case, a `.git` suffix and a trailing slash all count, since a Git host may serve such
paths as different repositories and another scheme can reach another server, and only a URL's scheme
and host case and a default port are ignored. The runtime clones a ref with `--branch` (without
`refs/heads/` or `refs/tags/`), except a 40-character commit, which it clones without one and fetches
afterwards. So another add, a refresh or a Copilot CLI add in a terminal is never stopped, and is
measured only when it is an add of the same repository at a pin that clones alike. Progress is the size
of `.git/objects/pack` (`tmp_pack_*` while receiving, then `pack-*.pack` while the files are written),
read with a fresh `FileInfo` because a Windows directory listing reports the size a file had when git
opened it. Cancelling, or five minutes without a change while a visible download receives data
(writing files, or a clone Lumi can't see, never counts as stalled), stops that git process tree; the
runtime then fails the add and removes the staging folder. An add at a ref is never stopped this way:
every commit clones without `--branch`, and `name`, `refs/heads/name` and `refs/tags/name` all as
`--branch name`, so its clone can be another add's at a different pin of the same repository (two
windows share the runtime). Cancel and a stall then only stop waiting for it, as for a clone Lumi can't
see; the stopped exception's `Completion` is the add as the runtime goes on with it, and Sources
reloads once it is added, or shows its failure in place of its warning (a newer status stays, even when
the reload then fails). Lumi never removes a lock file: the runtime locks it natively, so deleting one
lets another add take a lock a running add still holds.
Shutdown stops the clone before stopping the runtime. Discover's first load removes staging folders
that no git process names and nothing has written to for ten minutes (between git commands, and while
the runtime moves a finished clone into place, no git process names it). Isolated Debug runtimes get
their own `COPILOT_CACHE_HOME` (`copilot-cache` beside `copilot-home`) with `COPILOT_PKG_CACHE_HOME`
left on the shared cache, so test profiles keep their marketplace clones without unpacking the CLI
again. A relative `COPILOT_CACHE_HOME` is resolved against Lumi's working directory and passed to the
runtime as that full path, so both use the same cache.

Updates remain runtime-owned. Lumi publishes `PluginsChanged` only after a successful update RPC;
`ChatSessionStore` then reconfigures idle sessions and defers live-session changes. Do not preemptively
stop connectors or active/background work to make an update succeed. Discover uses the SDK's
update outcome, never a catalog candidate, as the new installed version. A missing version in
that outcome remains unknown until a subsequent runtime listing reports it.

## Publishing Releases

Lumi publishes both **stable** releases and opt-in **pre-releases** (beta / daily builds) through the
single manual GitHub Actions workflow `.github/workflows/release.yml` (`Actions → Release → Run workflow`
or `gh workflow run release.yml`). Production releases and pre-releases must be dispatched from `main`.

Users opt into pre-releases from **Settings → About → Updates → Pre-release updates**
(`UserSettings.IncludePrereleases`). The setting takes effect on the next update check, whether
manual or scheduled. Turning it off removes a pre-release offer you haven't accepted, but
does not cancel a download you started or downgrade an installed pre-release. As with Stable,
a downloaded update installs the next time Lumi starts, even offline.

### Choosing a version

- **Stable release:** numeric `major.minor.patch` (for example `1.1.1` or `1.2.0`). Must be higher
  than the previous release. Update `<Version>` in `src/Lumi/Lumi.csproj` and add the matching entry
  to `WhatsNewCatalog` before dispatching (see `.github/skills/Publish New Version/SKILL.md`).
- **Pre-release:** valid SemVer 2.0 with a pre-release suffix targeting a version **higher** than the
  current stable release and **lower** than the next stable release (for example, after `1.1.0` ships:
  `1.1.1-beta.1`, `1.1.1-beta.2`, or `1.1.1-daily.20261202.1`; avoid leading zeroes in numeric
  identifiers like `-beta.01`). You do **not** need to bump `src/Lumi/Lumi.csproj` or update
  `WhatsNewCatalog` for a pre-release — the workflow stamps the version at build time, and pre-release
  builds do not advance `LastSeenWhatsNewVersion`.

### Manual pre-release (beta / daily)

1. Confirm `main` is green (`gh run list --workflow=pr-validation.yml --branch main -L 3`).
2. Dispatch the workflow from `main` with `prerelease=true`:
   ```powershell
   gh workflow run release.yml --ref main -f version=1.1.1-beta.1 -f prerelease=true
   ```
   *(Or in GitHub: **Actions → Release → Run workflow**, branch `main`, enter `1.1.1-beta.1`, check
   **Publish as a GitHub pre-release**, and run.)*
3. Once `create-release` creates the draft release (`v1.1.1-beta.1`), optionally attach release notes
   before `publish-release` runs:
   ```powershell
   gh release edit v1.1.1-beta.1 --notes-file <notes.md>
   ```
4. The workflow runs Extended UI QA, builds the PWA and all six desktop targets (Windows x64/ARM64,
   Linux x64/ARM64, macOS arm64/x64), skips Android, publishes the GitHub release as a **Pre-release**
   (`--latest=false`). If five of the ten most recent public releases are already pre-releases,
   the workflow leaves the new release as a draft so older clients can still find Stable.
   Review the existing entries, return an older pre-release you own to draft with
   `gh release edit <old-tag> --draft=true`, then re-run the failed publication job. This hides
   the older downloads without deleting the tag. The workflow never deletes releases or tags.

### Manual stable release

1. Bump `<Version>` in `src/Lumi/Lumi.csproj`, update `WhatsNewCatalog`, commit, and push to `main`.
2. Dispatch the workflow from `main` with `prerelease=false` (the default):
   ```powershell
   gh workflow run release.yml --ref main -f version=1.1.1
   ```
3. Approve the `android-production` deployment environment when `build-android` pauses for approval,
   and attach release notes to the draft release (`gh release edit v1.1.1 --notes-file <notes.md>`)
   before `publish-release` marks it public and Latest.
4. For the full release checklist (release notes, contributor credits, risk assessment, and
   post-publish verification), see `.github/skills/Publish New Version/SKILL.md`.

### Dry run (any branch, unsigned, unpublished)

To verify packaging without signing or creating a GitHub release:

```powershell
# Stable dry run (includes Android with a disposable key)
gh workflow run release.yml --ref <branch> -f version=1.1.1 -f dry_run=true

# Pre-release dry run (desktop + PWA only)
gh workflow run release.yml --ref <branch> -f version=1.1.1-beta.1 -f prerelease=true -f dry_run=true
```
