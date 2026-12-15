# Design: Folder-based skills

**Status:** Draft for review
**Author:** Liad (with Lumi)
**Date:** December 15, 2026

## 1. Summary

Lumi's skill library (`%APPDATA%\Lumi\skills`) becomes a plain folder of skills, handled the same way as every other skill source:

- **Every skill is a folder:** `skills\<name>\SKILL.md`, plus whatever scripts, references and assets it ships with. That is the
  [Agent Skills](https://agentskills.io) layout used by Copilot CLI, Claude Code, Codex and OpenClaw.
- **The files are the source of truth.** No skill data lives in a database. Editing `SKILL.md` in any editor works.
- **The Copilot runtime loads the library** like `~/.copilot/skills`: Lumi adds the folder to the session's skill directories.
  Lumi's own skill provider (`LumiSkillProvider`) is removed.
- **Skills are identified by name**, the way external skills already are. Lumis and chats link skills by name, so a Lumi can link any
  skill, including one from `~/.copilot/skills`.
- **Lumi-only details** (display name, icon, built-in flag) move into the skill's own frontmatter.

On first start, a one-time migration turns each existing skill into a folder and moves links from ids to names. It keeps the old data in
place, so an older Lumi version keeps working.

## 2. Problem

| Today | Effect |
|---|---|
| A skill's text lives in `data.json` (`AppData.Skills`). `skills\*.md` is a write-only mirror that `SyncSkillFiles` rewrites for **every** skill on **any** skill save. | Editing a skill file by hand is silently lost the next time any skill is saved. |
| **Import** of a skill folder reads only `SKILL.md`, and warns that the companion files "can't be carried". The drop area says "Drop a file here" and the picker is file-only. | Imported skills that rely on scripts or references are broken, and folder import is undiscoverable. |
| **Make a copy** of a plugin or Copilot-folder skill copies its files into `skills\.files\<id>\` and appends a "Supporting files are in `<absolute path>`" footer. | Import and Make a copy store skills differently. The footer bakes in an absolute path. |
| **Share**, **Send to** and **Save to folder** write only `SKILL.md`. | Exported skills lose their files. |
| Library skills reach the runtime through `LumiSkillProvider`, which serves Markdown "without a filesystem identity" and rebuilds the frontmatter from `name` and `description` only. | The runtime never gets a folder for a library skill. Frontmatter keys such as `allowed-tools` are dropped. |
| Library skills are linked by id (`LumiAgent.SkillIds`, `Chat.ActiveSkillIds`); external skills by name (`Chat.ActiveExternalSkillNames`). | Two parallel systems. A Lumi can't link an external skill. |

## 3. Goals and non-goals

**Goals**
- One storage format for every way a skill enters Lumi: create, import, make a copy, `manage_skills`, and built-in seeding.
- Skills ship and use supporting files exactly as they do in other tools.
- Hand edits to `SKILL.md` take effect, with no import step.
- One mechanism for all skill sources: the runtime loads them, and Lumi refers to them by name.
- Existing skills, chats and Lumis keep working after the upgrade, and an older Lumi still works after a downgrade.

**Non-goals**
- Moving the files in old "Make a copy" bundles (`skills\.files\<id>\`). Their footers keep working (§5.9).
- Installing from Git or ClawHub, auto-update, version pinning. Possible follow-ups (§10).
- Changing how preloaded skills are presented to the model (§5.6, §9).

## 4. Background: how the runtime loads folder skills

From the Copilot SDK docs (`docs/features/skills.md`):

- **Discovery.** `SessionSkillOptions.Directories` lists parent folders. The runtime searches each one recursively for the topmost `SKILL.md`
  on each path. Folders whose names start with `.` are skipped, so `.files`, `.backups` and `.legacy` are ignored. Loose `Name.md` files are
  **not** skills.
- **Identity.** The frontmatter `name` is the skill's identifier; if it's missing, the folder name is used. A `SKILL.md` without a
  `---` frontmatter block is skipped.
- **Catalog vs body.** The model always sees each skill's name and description. The body is read only when the skill is activated.
- **Supporting files.** On activation the model sees `Base directory for this skill: <absolute path>`, then a list of the folder's other
  files, then the instructions (exact format in §5.6). Sandboxed processes get read-only access to skill folders.
- **No automatic refresh.** Directories are scanned when skills first load. After adding, editing or removing skills, the session must call
  `session.Rpc.Skills.ReloadAsync()`.
- **Sub-agent preloading.** A custom agent's `Skills` list is resolved by name from the session's `skills.directories`, and those skills
  are injected into the agent's context at startup.

The activation format was captured by loading a real folder skill (`excalidraw`) with the bundled CLI 1.0.124; §5.6 copies it.

### Skill sources

| Source | Where | How it reaches a session | After this change |
|---|---|---|---|
| **Lumi library** | `%APPDATA%\Lumi\skills` | `LumiSkillProvider` (content from `data.json`) | **`SessionSkillOptions.Directories`**, like the rows below |
| Copilot personal skills | `~/.copilot/skills`, `~/.agents/skills` | Runtime discovery paths, passed in `SessionSkillOptions.Directories` | Unchanged |
| Personal skill folders (Settings → Skill folders) | `~/.claude/skills`, `~/.codex/skills`, `~/.cursor/skills`, opencode; user-editable | `SessionSkillOptions.Directories` | Unchanged |
| Project skills | The working directory and a project's additional context folders | Runtime discovery paths for the `project` scope | Unchanged |
| Plugin skills | Installed Copilot plugins | `SessionPluginOptions.Directories` | Unchanged |
| Runtime built-in skills | Inside the runtime | The runtime itself | Unchanged |

What still sets the library apart is only what Lumi offers on top: editing in Lumi, icons, display names, built-ins, and deletion.
External sources stay read-only in Lumi (Open, Open folder, Make a copy).

### Who reads a skill, and when

| Path | Trigger | Who reads it | Today (library) | After |
|---|---|---|---|---|
| **Catalog** | Session setup, `ReloadAsync` | Runtime | `LumiSkillProvider.ListSkillsAsync` from `data.json` | Runtime scans the folder (frontmatter only) |
| **On demand** | Model invokes the `skill` tool | Runtime | `LumiSkillProvider.ReadSkillAsync` from `data.json` | Runtime reads `SKILL.md` |
| **Sub-agent Lumis** | Session setup | Runtime | Provider, by runtime name | Runtime, by name from the directories |
| **Preloaded** | Skills linked to the active Lumi, and library chips in the chat | Lumi, in `SystemPromptBuilder` | `Skill.Content` from `data.json` | `SKILL.md`, read when the system prompt is built |

## 5. Design

### 5.1 Storage layout

```
%APPDATA%\Lumi\skills\
  build-and-release\            ← a skill (folder name = frontmatter name)
    SKILL.md
    scripts\deploy.ps1
    references\ev2.md
  code-helper\
    SKILL.md
  .migration.json               ← written by the migration (§5.9)
  .legacy\                      ← old single-file mirrors, moved aside by the migration
  .files\<id>\                  ← old "Make a copy" bundles, unchanged
  .backups\                     ← unchanged: rolling content backups
```

### 5.2 Frontmatter

```markdown
---
name: build-and-release
description: Run and track end-to-end build and release via Azure DevOps and EV2.
metadata:
  lumi-name: "Build and Release"
  lumi-icon: "🚀"
  lumi-builtin: "true"
  lumi-id: "3f2a6c1e-…"
---
<instructions>
```

| Key | Meaning | Required |
|---|---|---|
| `name` | Identity. Lowercase letters, digits and `-`, at most 64 characters, and the same as the folder name (Agent Skills rules). | Yes |
| `description` | Shown to the model in the catalog. | Yes |
| `metadata.lumi-name` | Display name in Lumi. Defaults to `name`. `CapabilityPackWriter` already writes this key when sharing. | No |
| `metadata.lumi-icon` | Icon in Lumi. Defaults to ⚡. | No |
| `metadata.lumi-builtin` | Marks a Lumi built-in (localized description, built-in migrations). | No |
| `metadata.lumi-id` | The skill's old id, written by the migration. **A record only: Lumi never reads it.** | No |

Other frontmatter keys (`allowed-tools`, `license`, …) are kept untouched by every Lumi write.

### 5.3 Identity and links

- A skill is identified by its `name`, across all sources, exactly as the runtime identifies it.
- The name is fixed when the skill is created. Renaming a skill in Lumi changes only `metadata.lumi-name`, so links never need updating
  (§9, decision 4).
- New link fields, holding names:
  - `LumiAgent.SkillNames` replaces `SkillIds`.
  - `Chat.ActiveSkillNames` replaces both `ActiveSkillIds` and `ActiveExternalSkillNames`.
- "Not migrated yet" (§5.9) is detected without nullable fields:
  - A Lumi saved by an older version has no `skillNames` property in `data.json` (detected while deserializing).
  - A chat saved by an older version has a non-empty `activeSkillIds` or `activeExternalSkillNames` list.
- The old fields stay in the model under `Legacy*` names and keep their JSON names. A Lumi's old `skillIds` are kept, so a downgrade still
  works. A chat's old lists are cleared once migrated, so after a downgrade a chat's active chips start empty (messages are unaffected).
- A Lumi's link whose name no longer resolves (for example, the folder was renamed in Explorer) is shown as **missing** and skipped. It is
  not deleted, so restoring the folder restores the link. A chat chip that resolves nowhere once discovery finishes is dropped, as today.
- **Lumis can link any skill.** The Lumi editor's skill picker lists library and external skills.
- Messages are unchanged: each message already stores the skills it used by name (`ChatMessage.ActiveSkills`, `SkillReference`).

### 5.4 `SkillLibrary`: the one component that writes library files

A new service that owns all library file I/O. It holds no persistent state; everything comes from disk.

| Member | Purpose |
|---|---|
| `List()` | Scans `skills\*\SKILL.md` and returns one entry per skill: name, display name, description, icon, built-in flag, folder, state (`Ok` or `Invalid`). Reads only the frontmatter. Cached per file, keyed by last-write time and size, so a rescan costs one metadata lookup per skill. |
| `Find(name)` | One entry from the cache. |
| `ReadInstructions(name)` | The body, read from disk on every call. Not cached. |
| `ReadSkillFile(name)` | The full `SKILL.md`, for the editor and export. |
| `Create(draft, reservedNames?, sourceFolder?, sourceSkillFile?)` | Picks a unique name (§5.3), builds the folder in a `.staging-*` folder (copying `sourceFolder` when given), then moves it into place. The single entry point for create, import, make a copy, `manage_skills`, built-in seeding and migration. |
| `Save(name, draft)`, `SaveInstructions(name, body)`, `SaveSkillFile(skill, text)` | Back up the prior text to `skills\.backups` (10 per skill), then write atomically. `Save` patches only the keys Lumi owns, so other frontmatter keys survive. |
| `AddFiles(name, paths)` | Copies files into the skill's folder. |
| `Delete(name)` | Moves the folder to `skills\.deleted` (kept 30 days). |
| `TryCollectFolder(folder)` | Validates a folder for import: at most 200 files and 10 MB, no symlinks or junctions, hidden entries skipped. |
| `event Changed` | Raised after every write; open sessions reload their catalog (§5.5). |

All of Lumi's bookkeeping folders (`.staging-*`, `.deleted`, `.legacy`, `.backups`) and `.migration.json` live under `skills\`. The runtime
skips dot folders, and `.migration.json` has no `SKILL.md`.

**Unique names.** `Create` slugifies the display name (lowercase letters, digits and hyphens, at most 64 characters). If the name is
already used by a library skill or by a reserved name the caller passes (for example the external skills it knows about), it appends `-2`,
`-3` and so on. External skills aren't known at startup, so migration and seeding check library names only; the Skills page flags any
collision that results.

### 5.5 Session wiring

- **Add the library root to the session's skill directories** in `ChatViewModel`, where the session's skill roots are assembled (and in
  `ChatViewModel.Sandbox.cs`). It is not added to the capability provider's discovery roots, so the library is never listed as an
  external source. `SessionConfigBuilder.ApplySessionSkillRoots` passes the folders on.
- **Remove `LumiSkillProvider`** and `ChatViewModel.BuildLumiSkillProvider`. A chat session is also built with discovery off when the
  capability catalog is unresolved; the provider kept library skills available then, so `SessionConfigBuilder.Populate` now enables skills
  and passes the skill folders whenever there are any (folders start nothing, unlike MCP servers). The read-only resume passes none.
- **Sub-agent Lumis.** `BuildCustomAgents` sets `CustomAgentConfig.Skills` from `LumiAgent.SkillNames` directly. The runtime resolves them
  from the directories; today Lumi maps ids to provider names first.
- **Lumis with tool restrictions.** Today, when the active Lumi's tool list excludes `skill`, Lumi registers no provider and gives
  sub-agents no library skills (`LumiSkillProvider.IsAllowedForAgent`). The same check moves to the call that adds the library root, so that
  behavior is unchanged.
- **Reload after edits.** `SkillLibrary.Changed` makes every open chat call `Rpc.Skills.ReloadAsync()` on its live session and rebuild
  preloaded text on the next send. Hand edits made outside Lumi are picked up by the next session or the next Skills-page refresh; a
  `FileSystemWatcher` is a follow-up (§10).
- **Collisions.** If a library skill and an external skill share a name, the runtime decides which one wins; the SDK docs don't say for two
  file-based skills (§8). New skills avoid collisions (§5.4), and the Skills page flags existing ones.

### 5.6 Preloaded skills: `SystemPromptBuilder`

Preloaded skills stay in the system prompt, as today (§9, decision 2). What changes is where the text comes from and which skills qualify.

- **Source:** `SKILL.md` on disk, looked up by name. Library skills through `SkillLibrary`; external skills through the capability snapshot
  (`CapabilityContent.TryReadBody` already reads them for the preview).
- **Which skills:** the active Lumi's `SkillNames` (now including external skills) and library skills among the chat's chips.
  External chips keep today's behavior: they're activated each turn through the slash command, not preloaded (§9, decision 5).
- **Format:** the runtime's activation format, so the model sees a preloaded skill the same way it sees an activated one:

```
### Build and Release
Base directory for this skill: C:\Users\…\AppData\Roaming\Lumi\skills\build-and-release

Additional skill files available if needed (use as directed by SKILL.md):
  - C:\Users\…\AppData\Roaming\Lumi\skills\build-and-release\scripts\deploy.ps1

<instructions, unchanged>
```

- This was captured from the runtime (CLI 1.0.124) activating a folder skill. The file list uses absolute paths, is omitted when the
  folder holds only `SKILL.md`, and Lumi caps it at 100 entries.
- Because the path lives in the system prompt, it survives compaction. A skill the model loads on demand loses it.

### 5.7 Sandbox

Skill folders passed in `Directories` already get read-only sandbox access from the runtime, and `SandboxReadOnlyRoots`
(`ChatViewModel.Sandbox.cs`) already covers the session's skill roots. One addition: when a Lumi with tool restrictions preloads a skill but
the library root isn't added (§5.5), `SandboxReadOnlyRoots` adds that skill's own folder, never the whole library.

### 5.8 Built-in skills

- Built-ins are ordinary library folders with `metadata.lumi-builtin: "true"`. Seeding writes them through `SkillLibrary.Create`.
  Today's rules for when a built-in is seeded are kept.
- The localized description still comes from `Loc.GetBuiltInDescription`, keyed by the skill's name.
- Built-in text migrations (`MigratePlatformSpecificBuiltInSkills`, `MigrateCodeReviewerIndependence`, `RemoveRetiredCodingHelpers`, and
  future ones) keep their rule of patching only when the expected original text is present, so user edits are respected. They read and
  write `SKILL.md` through `SkillLibrary` instead of `Skill.Content`.

### 5.9 Migration

**When:** at startup, in the `DataStore` constructor, like the existing one-time migrations. It runs after chat metadata is loaded and
before built-in seeding.

**It is driven by a record, not a flag.** `skills\.migration.json` maps each old skill id to its new name. It lives in the skills folder, so
an older Lumi can't drop it the way it would drop an unknown setting from `data.json`. Lumi reads the map only during migration.

```mermaid
flowchart TD
    A[Startup] --> B{Skill in data.json<br/>not in .migration.json?}
    B -->|yes| C[Create its folder,<br/>add id → name to the map]
    B -->|no| D{Lumi or chat still<br/>using old ids?}
    C --> D
    D -->|yes| E[Fill names from old ids<br/>using the map]
    D -->|no| F[Done]
    E --> F
```

**Step 0: legacy text migrations.** The built-in text migrations that already existed (platform-specific text, retired helpers, Code Reviewer
independence) run first, on the `data.json` skills not yet in the map, so every skill reaches its folder with today's text.

**Step 1: skills** (each `data.json` skill whose id isn't in the map yet):
1. Before the first change, copy `data.json` to `data.json.pre-skill-folders.bak`, once.
2. Pick a unique name (§5.4).
3. **Body:** if the old mirror `skills\<SanitizeFileName(Name)>.md` maps to exactly one skill and its text differs from `data.json`, the
   file wins and the `data.json` text is saved to `.backups`. Otherwise the text comes from `data.json`.
4. Write `skills\<name>\SKILL.md` with `name`, `description`, `lumi-name`, `lumi-icon`, `lumi-builtin` and `lumi-id`.
5. Set the folder's creation time to the skill's `CreatedAt`, so sorting by date is unchanged.
6. Add `id → name` to `.migration.json`, written after each skill so an interrupted run resumes.

Then move the old mirror files (`skills\*.md`) into `skills\.legacy\`. `SyncSkillFiles` is removed.

**Step 2: links:**
- Each Lumi saved without `skillNames`: `SkillNames` = the old `SkillIds`, mapped to names. `data.json` is saved.
- Each chat with a non-empty old list: `ActiveSkillNames` = the old `ActiveSkillIds` mapped to names, plus `ActiveExternalSkillNames`,
  without duplicates. The old lists are then cleared, and the chat is saved without changing its `UpdatedAt`, so the chat list order doesn't
  change. Messages are never touched.
- Ids missing from the map are dropped, as Lumi already does today for deleted skills.

**Not touched:** the `Skills` list in `data.json`, the old id fields, and `.files\<id>\` bundles. Old "Make a copy" skills keep their
absolute-path footer, which still points at `.files\<id>\`, so they keep working.

**Running again is safe:**
- A skill already in the map is skipped, so deleting a skill in the new version doesn't bring it back.
- A Lumi or chat whose name list is set is skipped.

**Downgrade and return:**
- An older Lumi reads its skills from `data.json`, which still holds every skill as it was at migration time. Its `SyncSkillFiles`
  rewrites loose `*.md` files and deletes only loose `*.md` files, so the skill folders survive.
- Back on the new version:
  - Skills created in the older version aren't in the map, so step 1 migrates them.
  - If the older version saved Lumis without `skillNames`, or gave a chat old-style ids again, step 2 fills the names from the old ids.
  - Edits made in the older version to skills that were already migrated are not carried over (§7).

## 6. Changes by area

### 6.1 Phase 1: core

| Area | Files | Change |
|---|---|---|
| Model | `Models\Models.cs` | `Skill` is now the runtime-only library record returned by `SkillLibrary.List()`. The old database type becomes `LegacySkill`, kept in `AppData.LegacySkills` (JSON name `skills`) for migration and downgrade. Add `LumiAgent.SkillNames` and `Chat.ActiveSkillNames`; the old id fields become `Legacy*` with their old JSON names. |
| Library | **new** `Services\SkillLibrary.cs` | §5.4. |
| Migration | `Services\DataStore.cs` | §5.9. Remove `SyncSkillFiles`, `GetSkillFilePath`, `SkillFileNameConflicts` and `SyncSkillFilesForIds(Async)`. Built-in seeding and text migrations go through `SkillLibrary`. |
| Session | `ChatViewModel.cs`, `ChatViewModel.Tools.cs` (`BuildCustomAgents`), `Services\SessionConfigBuilder.cs` | Add the library root to the session skill directories (§5.5). Sub-agent `Skills` from names. Reload live sessions on `SkillLibrary.Changed`. `SessionConfigBuilder` loses its skill-provider parameter, and passes skill directories even when external discovery is off. |
| Provider | `Services\LumiSkillProvider.cs`, `ChatViewModel.Tools.cs` (`BuildLumiSkillProvider`) | Delete. Move `IsAllowedForAgent` to where the library root is added. |
| Preload | `Services\SystemPromptBuilder.cs` (L626–668) | §5.6. |
| Sandbox | `ViewModels\ChatViewModel.Sandbox.cs` | §5.7. |
| Chips and links | `ChatViewModel.Context.cs`, `ChatViewModel.Tools.cs` (`RefreshActiveSkillChipsFromState`, external chip filtering), `ChatViewModel.cs` (`BuildSkillReferences`, `ResolveSkillMarkdown`, chat load/save), `ChatViewModel.Steering.cs`, `ChatViewModel.ChatStateCleanup.cs`, `ChatViewModel.Debug.cs` | One list of names instead of ids plus external names. Library skills resolve through `SkillLibrary`, external ones through the capability snapshot. |
| Other id users | `ChatHistoryService` (`DescribeActiveSkills`), `ChatForkFactory`, `AppDataSnapshotFactory`, `ChatOrchestrationService`, `Remote\RemoteProjector`, `LumiDebugBridge`, `LumiFeatureManager` (skill delete), `SkillsViewModel` (usage count) | Ids become names. |
| Remote protocol | `Lumi.Remote.Protocol\RemoteLibraryDtos.cs`, `LumiRemoteServer`, mobile app | A skill's identity on the wire is its `name` (`id` removed, optional `displayName` added). The protocol version is unchanged; an older mobile app still lists skills but can't open one. |
| Content readers | `SkillsViewModel` (editor), `TranscriptBuilder`, `GlobalSearchService`, `LumiCapabilityProvider`, `LumiDebugBridge`, `LumiRemoteServer`, `CapabilityPackWriter`, `CapabilityImporter`, `MainViewModel` | Replace `skill.Content` with `SkillLibrary.ReadInstructions`. |
| Make a copy | `Services\Capabilities\ExternalCapabilityCopier.cs` | Copy the source folder as-is into `skills\<name>\`, keeping its `SKILL.md`; add only `lumi-*` metadata. No `.files\<id>`, no footer. |
| Import | `ViewModels\ImportSheetViewModel.cs`, `Services\Sharing\SkillArchive.cs` (new), `CapabilityPackReader.cs`, `CapabilityImporter.cs` | A folder, a `.zip` or a `lumi2.` code is validated (limits in §5.4 and §6.2; no symlinks, junctions or escaping paths; `.git`, `__MACOSX` and hidden entries skipped), previewed, then created through `SkillLibrary.Create`. Executable or script files raise the existing `ImportRisk.RunsOnThisComputer`, and the preview lists the files. The "Only the instructions are imported" warning is removed. A single `.md`, a `lumi1.` code or a text pack creates a folder holding only `SKILL.md`. |
| Import UI | `Views\ImportSheetView.axaml(.cs)`, `Resources\Strings\*.json` (11 languages) | "Drop a file or skill folder here", and add "skill folder or .zip" to the accepted formats. Add **Choose folder…**. Replace the companion-files warning with an "Includes N files" fact. |
| `manage_skills` | `Services\LumiFeatureManager.cs` | Create, update and delete go through `SkillLibrary`. Results include the skill's folder, so the agent can add scripts with its file tools. The `import` action becomes a no-op that reports "skills are read from disk", kept for compatibility. |
| Skills page | `SkillsViewModel`, `SkillsView` | Lists `SkillLibrary.List()`. Flags `Invalid` skills (with the parse error) and name collisions with external skills. |
| Lumi editor | Lumi editor view model and view | The skill picker lists library and external skills; selections are stored by name. |
| Docs | `docs\user-guide.md` (~L697–713) | Skill folders, folder import, editing `SKILL.md` directly, and linking any skill to a Lumi. |

### 6.2 Phase 2: experience

| Area | Change |
|---|---|
| Editor | A **Files** section: list, **Open folder**, **Add files** (`SkillLibrary.AddFiles`). If `SKILL.md` changed on disk since the editor loaded it (last-write time or size), offer **Reload** or **Overwrite** on save. |
| Share / export (D7) | A skill with only `SKILL.md` keeps today's formats (`.md`, `lumi1.` code, text pack). A skill with files is shared whole: **Save as file** writes `<name>.zip`; **Save to folder** and **Send to** (Claude Code, Codex, Gemini, Cursor) copy the folder; **Share code** produces a `lumi2.` code; a pack that includes such a skill is saved as `.zip`. *Copy for chat* stays text-only. |
| `lumi2.` code | base64url of a 4-byte SHA-256 prefix followed by the Brotli-compressed bundle. The bundle is a version byte, a file count, then each file's relative path and bytes; the first file is the document. Decoding is capped at 16 MB and rejects non-canonical paths. An older Lumi reports the code as coming from a newer version. |
| Zip import | Accept `.zip`: at most 800 entries and 40 MB, each skill within the folder limits; zip-slip paths and symlinks are rejected. |

### 6.3 Unchanged

- External skill sources and how they're discovered.
- Messages and transcripts (they already store skills by name).
- How preloaded skills appear to the model, apart from the runtime-format header for skills with a folder.
- The external-chip slash-command activation.

## 7. Risks

| Risk | Mitigation |
|---|---|
| **Downgrade.** Edits made in an older version to skills that were already migrated aren't carried back. | `data.json` and the old fields are left intact, so the older version works. Edits made there are the only loss; document it. |
| **Name collisions** between a library skill and an external one; the runtime's precedence isn't documented. | New names avoid collisions (§5.4). The Skills page flags existing ones. Verify precedence (§8). |
| **Catalog text changes slightly.** The provider described a skill as "Display Name: description"; the runtime shows the frontmatter `description` only. | The model still sees the same name and description. Low risk; check during evaluation. |
| A hand edit breaks the frontmatter. | The runtime skips that skill. The Skills page shows it as `Invalid` with the parse error. |
| Hand edits during a session aren't seen until a reload. | Edits made in Lumi trigger `ReloadAsync`. A `FileSystemWatcher` for hand edits is a follow-up (§10). |
| Imported scripts are untrusted code. | Nothing runs on import. The preview shows the risk level and file list. Skill folders are read-only to the sandbox. Content scanning is a follow-up (§10). |
| Synchronous file reads on the UI thread (Skills page, search). | Frontmatter is cached and refreshed with metadata-only checks. Body reads happen off the UI thread where practical. |
| The runtime's related-files format changes in a later runtime. | The preload copy (§5.6) is pinned by a test against a captured activation. A runtime bump that changes it fails that test. |

## 8. Testing

Add tests to the existing test project, focused on new behavior.

**Migration**
- A `data.json` skill becomes `skills\<name>\SKILL.md` with the expected frontmatter, and the map records it.
- A hand-edited mirror wins, and the `data.json` text is backed up.
- Name clashes get `-2`.
- Lumi and chat links are mapped from ids to names. A chat's `UpdatedAt` is unchanged.
- Running again is a no-op. A skill deleted after migration isn't recreated.
- Downgrade and return: a new skill in `data.json` is migrated, and dropped name lists are refilled.

**SkillLibrary**
- Create makes a unique name.
- Save keeps unknown frontmatter keys and makes a backup.
- The frontmatter cache refreshes when last-write time or size changes.
- Bad frontmatter yields `Invalid`.

**Session**
- The library root is in `Directories`, except for a Lumi whose tools exclude `skill`.
- Sub-agent `Skills` holds names.
- A library write triggers `ReloadAsync`.

**SystemPromptBuilder**
- A preloaded skill gets the base-directory line and the file list, in the format captured from the runtime (§5.6).
- An external skill linked to a Lumi is preloaded.

**Import and Make a copy**
- A folder with scripts is copied whole and raises `RunsOnThisComputer`.
- Symlinks and escaping paths are rejected; limits are enforced.
- Make a copy copies the source folder as-is, with no footer.

**Manual**
- Import a skill folder that ships a script, and have a chat run the script with the sandbox on.
- Edit `SKILL.md` in Notepad, start a new chat, and confirm the edit is used.
- Rename a skill folder in Explorer and confirm its links show as missing.
- Upgrade a copy of a real profile, then open an old chat: its message chips render and its active chips are kept.
- Downgrade to the previous version and confirm skills still work.
- Create a library skill with the same name as a `~/.copilot/skills` skill and record which one the runtime uses.

## 9. Decisions

| # | Decision | Recommendation | Status |
|---|---|---|---|
| 1 | Source of truth: database or disk? | Disk. No skill data in a database; Lumi-only details go in frontmatter. | **Decided** |
| 2 | Preloaded skills: keep them in the system prompt, or have the model load them with the `skill` tool? | Keep them in the system prompt. On-demand loading risks the model not loading the skill, gives the instructions the lower authority of a tool result, loses the folder path after compaction, and adds a tool call. Worth an A/B eval, not a default change. | **Decided** |
| 3 | Identity: ids or names? | Names, as the runtime and external chips already use. The old id is written to `metadata.lumi-id` as a record only. | **Decided** |
| 4 | Does renaming a skill in Lumi change its name (folder and links) or only its display name? | Only the display name (`metadata.lumi-name`). Links never break, and nothing needs rewriting. | **Decided** |
| 5 | Should external skill chips be preloaded like library chips? | Not now. Keep the slash command for external chips, so their behavior doesn't change. Revisit after the switch. | **Decided** |
| 6 | Built-ins: seeded into the user's library (editable), or shipped read-only with the app? | Seed them into the library as ordinary folders marked `lumi-builtin: "true"`, so users can edit them and the built-in migrations still apply. | **Decided** |
| 7 | Lumi packs and codes for skills with files: text-only, or carry the files? | Carry the whole folder: `.zip` for files and packs, a folder copy for Save to folder and Send to, and a new `lumi2.` code (§6.2). Skills without files keep today's formats. | **Decided** |
| 8 | Move old `.files\<id>\` bundles into the skill folder and drop the footer? | Not in the migration. They keep working. Possibly a later, user-initiated cleanup. | **Decided** |

## 10. Follow-ups (out of scope)

- Install a skill from a Git URL (`owner/repo@ref`) with update checks, as OpenClaw does.
- A `FileSystemWatcher` on the library root, so hand edits refresh the Skills page and live sessions immediately.
- Static content scan on import (secrets, suspicious commands), shown in the preview.
- Optional cleanup that moves old `.files\<id>\` bundles into their skill folders.
- After a few releases, remove the old fields (`Skills`, `SkillIds`, `ActiveSkillIds`, `ActiveExternalSkillNames`) and the migration code.

## 11. References

- Copilot SDK: `docs/features/skills.md`, sections *Skill directories*, *Supporting files (experimental)*, reloading skills, and custom
  agents' `skills`.
- Agent Skills specification: <https://agentskills.io>.
- OpenClaw skills docs (folder as source of truth, file watcher, `name` as identity).
