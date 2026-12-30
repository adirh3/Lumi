#if DEBUG
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using Microsoft.Copilot;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.ViewModels;
using Microsoft.Extensions.AI;
using LumiChatMessage = Lumi.Models.ChatMessage;

namespace Lumi;

public static class DebugAgentHarness
{
    private const string ExpectedStressOutput = "LUMI_CHAT_STRESS_OK";
    private const string ExpectedToolInput = "lumi-agent-harness";
    private const string ExpectedNativeMcpOutput = "LUMI_MCP_NATIVE_OK";
    private const string ExpectedNativeMcpResumeOutput = "LUMI_MCP_NATIVE_RESUME_OK";
    private const string ExpectedProxyMcpOutput = "LUMI_MCP_PROXY_OK";
    private const string ExpectedProxyMcpResumeOutput = "LUMI_MCP_PROXY_RESUME_OK";

    public static bool IsUiHarnessFlag(string arg)
        => string.Equals(arg, "--debug-agent-harness", StringComparison.OrdinalIgnoreCase)
           || string.Equals(arg, "--debug-transcript-fixture", StringComparison.OrdinalIgnoreCase);
    public static bool IsInteractiveControlsFlag(string arg) =>
        string.Equals(arg, "--debug-interactive-controls", StringComparison.OrdinalIgnoreCase);

    public static bool IsChatStressFlag(string arg)
        => string.Equals(arg, "--test-chat-stress", StringComparison.OrdinalIgnoreCase)
           || string.Equals(arg, "--stress-chat", StringComparison.OrdinalIgnoreCase);

    public static bool IsNativeMcpStressFlag(string arg)
        => string.Equals(arg, "--test-mcp-native", StringComparison.OrdinalIgnoreCase)
           || string.Equals(arg, "--stress-mcp-native", StringComparison.OrdinalIgnoreCase);

    public static bool IsProxyMcpStressFlag(string arg)
        => string.Equals(arg, "--test-mcp-proxy", StringComparison.OrdinalIgnoreCase)
           || string.Equals(arg, "--stress-mcp-proxy", StringComparison.OrdinalIgnoreCase);

    public static bool IsSessionReapFlag(string arg)
        => string.Equals(arg, "--test-session-reap", StringComparison.OrdinalIgnoreCase)
           || string.Equals(arg, "--stress-session-reap", StringComparison.OrdinalIgnoreCase);

    internal static Chat CreateMemoryTurnFixtureChat()
    {
        var chat = new Chat { Title = "Memory lab - expanded work" };
        var started = new DateTimeOffset(2026, 11, 16, 10, 0, 0, TimeSpan.Zero);
        chat.Messages.Add(new LumiChatMessage
        {
            Role = "user",
            Timestamp = started,
            Content = "Inspect this long work trail. This is an isolated, unsaved memory fixture; no commands run."
        });
        for (var group = 0; group < 16; group++)
        {
            for (var step = 0; step < 300; step++)
            {
                var shell = step % 4 != 0;
                var at = started.AddSeconds(group * 301 + step + 1);
                chat.Messages.Add(new LumiChatMessage
                {
                    Role = "tool",
                    ToolCallId = $"memory-{group:D2}-{step:D3}",
                    ToolName = shell ? "powershell" : "view",
                    ToolStatus = "Completed",
                    ToolStartedAt = at,
                    ToolDurationMs = 120,
                    Timestamp = at,
                    Content = shell
                        ? $$"""{"command":"Write-Output 'fixture {{group:D2}}-{{step:D3}}'","description":"Inspect fixture {{group:D2}}-{{step:D3}}"}"""
                        : $$"""{"path":"C:\\fixture\\group-{{group:D2}}\\file-{{step:D3}}.cs"}""",
                    ToolOutput = $"Synthetic result {group:D2}-{step:D3}\nNo command was executed.\n" + new string('x', 240)
                });
            }
            chat.Messages.Add(new LumiChatMessage
            {
                Role = "assistant",
                Author = "Lumi",
                Timestamp = started.AddSeconds((group + 1) * 301),
                Content = $"**Batch {group + 1}** inspected 300 synthetic steps. All details remain available below the work summary."
            });
        }
        return chat;
    }

    public static IReadOnlyList<LumiChatMessage> CreatePromptSharingFixtureMessages(DataStore dataStore)
    {
        var expensePath = Path.Combine(EnsureFixtureDirectory(), "prompt-expenses.csv");
        File.WriteAllText(expensePath, "Date,Merchant,Category,Amount\n2026-08-10,Stream service,Subscriptions,12.99\n2026-09-10,Stream service,Subscriptions,12.99\n2026-09-15,Groceries,Food,48.50\n");
        var user = new LumiChatMessage
        {
            Role = "user",
            Content = "Create an Excel expense dashboard from my CSV with monthly and category charts."
        };
        user.Attachments = [expensePath];
        var result = new LumiChatMessage { Role = "assistant", Author = "Lumi", Model = "gpt-5.5", Content = """
            **Prompt sharing sample**

            The expense dashboard has monthly/category charts, recurring-charge highlights and a
            dark blue theme. The source CSV was left unchanged and no data was uploaded.

            Choose **Share prompt** below this result to turn the request and refinements into a
            reusable task. This is a synthetic fixture: sharing does not send a message in this chat.
            """ };
        if (dataStore.Data.Skills.FirstOrDefault(static skill => skill.Name == "Document Creator") is { } skill)
            result.ActiveSkills = [new SkillReference { Name = skill.Name, Glyph = skill.IconGlyph, Description = skill.Description }];
        return
        [
            user,
            new LumiChatMessage
            {
                Role = "user",
                Content = "Use a dark blue theme, highlight recurring charges, and keep the original CSV unchanged. Never email or upload my bank data."
            },
            result
        ];
    }

    public static IReadOnlyList<LumiChatMessage> CreateTextSelectionFixtureMessages() =>
    [
        // Another chat's instructions: they open with that chat, on neutral glass, and fold.
        new LumiChatMessage
        {
            Role = "user", Author = Lumi.Remote.Protocol.RemoteChatSender.AuthorFor("Release manager"),
            SenderChatId = Guid.NewGuid(),
            Content = """
                Check the release notes before the next build. This is a synthetic message from another chat.

                ## What to check

                1. Every change since the last release is listed once.
                2. Links open the pull request they name.
                3. The summary fits on one screen.

                ## How to report

                - Say what you changed and why.
                - List anything you decided to leave alone.
                - Don't publish anything; a person does that.

                If a note is unclear, compare it with the pull request instead of guessing.
                """
        },
        new LumiChatMessage
        {
            Role = "assistant", Author = "Lumi", Model = "gpt-5.5",
            Content = "The notes are complete, and every link opens its pull request."
        },
        new LumiChatMessage
        {
            Role = "user",
            Content = "Show me a safe playground for selecting text across chat elements and trying each copy format."
        },
        new LumiChatMessage
        {
            Role = "assistant", Author = "Lumi", Model = "gpt-5.5",
            Content = """
                ## Selection & copy playground

                Start selecting in this **paragraph**, then keep dragging through the list, code,
                table and adjacent messages. Right-click keeps your highlight.

                - **Copy** chooses rich formatting or readable text for the app you paste into.
                - **Copy as** lets you choose Plain text, Markdown or Rich text explicitly.
                - **Select message** selects this answer; the footer copy button copies it whole.

                ## בחירת טקסט בעברית

                אחד שני שלישי רביעי חמישי שישי שביעי שמיני תשיעי עשירי. בחרו מילה או גררו
                לאורך כמה שורות: ההדגשה צריכה לעקוב אחרי העכבר, בלי לבחור בטעות את הפסקה הבאה.

                זהו משפט עם **מילים מודגשות**, קישור [לאתר](https://example.com) וקוד `Call(value)` בתוך הטקסט.

                - שורה ראשונה לבחירת טקסט בעברית.
                - שורה שנייה לבדיקת בחירה בין שורות.

                English text and `inline code` still select normally.

                ```csharp
                var words = new[] { "Select", "across", "elements" };
                Console.WriteLine(string.Join(" ", words));
                ```

                | Content | [Markdown](https://example.com/markdown) / document |
                | --- | --- |
                | Links | [Open or copy this link](https://example.com/links#example) |
                | Cards and comparisons | Headings and readable content |
                | Charts | A table of every value |
                | Interactive blocks | Lists and tables with current values |

                ```card
                {"header":"A portable card","summary":"The **summary** is copied with its formatting.","detail":"The detail is included too, even while the card is collapsed."}
                ```

                ```comparison
                {"optionA":{"title":"Markdown","content":"Headings, lists, tables and standard Mermaid source."},"optionB":{"title":"Rich text","content":"Formatted document content and a rendered diagram image."}}
                ```

                ```chart
                {"type":"bar","labels":["First","Second"],"series":[{"name":"Example values","values":[12,20]}]}
                ```

                ```confidence
                {"label":"Example confidence","value":85,"explanation":"Copying preserves the percentage and this explanation."}
                ```

                ```mermaid
                flowchart LR
                    A[Select] --> B[Copy]
                    B --> C[Paste]
                ```

                ```checklist
                {"id":"copy_try","title":"Try it yourself","items":[{"id":"select","label":"Select across more than one element"},{"id":"menu","label":"Right-click without losing the selection"},{"id":"paste","label":"Copy into a document or Markdown editor"}]}
                ```

                This is a synthetic, unsaved fixture. It does not send a message to an AI.
                """
        }
    ];

    public static Chat CreateTranscriptFixtureChat(DataStore dataStore)
    {
        var root = EnsureFixtureDirectory();
        var attachmentPath = Path.Combine(root, "fixture-attachment.md");
        var editedPath = Path.Combine(root, "FixtureWidget.cs");
        var createdPath = Path.Combine(root, "generated-fixture-output.md");
        var comparisonPath = Path.Combine(root, "OLED-TV-Comparison.html");
        var shortlistPath = Path.Combine(root, "TV-Shortlist.csv");
        var dealSummaryPath = Path.Combine(root, "Deal-Summary.md");
        var researchNotesPath = Path.Combine(root, "OLED-Research-Notes.md");
        var fixtureImagePath = Path.Combine(root, "lumi markdown image.png");
        var fixtureAttachmentImagePath = Path.Combine(root, "lumi attachment image.png");

        File.WriteAllText(attachmentPath, "# Debug fixture attachment\n\nThis file exists so attachment chips can resolve size and icon metadata.\n");
        File.WriteAllText(editedPath, "public class FixtureWidget\n{\n    public string State => \"before\";\n}\n");
        File.WriteAllText(createdPath, "# Generated fixture output\n\nThis file is announced by the debug transcript fixture.\n");
        File.WriteAllText(comparisonPath, "<!doctype html><meta charset=\"utf-8\"><title>65\\\" OLED TV Comparison</title>\n<h1>65\\\" OLED TV Comparison</h1>\n<p>Synthetic deliverable produced by the debug fixture so the Workspace rail has a real announced file.</p>\n");
        File.WriteAllText(shortlistPath, "Model,Panel,Price,Rating\nLG C4,OLED evo,1799,9.1\nSamsung S90D,QD-OLED,1899,9.0\nSony Bravia 8,OLED,1999,8.8\n");
        File.WriteAllText(dealSummaryPath, "# 65\\\" OLED Deal Summary\n\n- LG C4 - $1,799 (Best Buy)\n- Samsung S90D - $1,899\n- Sony Bravia 8 - $1,999\n");
        File.WriteAllText(researchNotesPath, "# OLED research notes\n\nCreated by the debug fixture so the Workspace Changes tab shows a created file.\n");
        using (var source = AssetLoader.Open(new Uri("avares://Lumi/Assets/lumi-icon.png")))
        using (var destination = File.Create(fixtureImagePath))
        {
            source.CopyTo(destination);
        }
        File.Copy(fixtureImagePath, fixtureAttachmentImagePath, overwrite: true);

        var codingSkill = dataStore.Data.Skills.FirstOrDefault(s =>
            s.Name.Equals("Code Helper", StringComparison.OrdinalIgnoreCase))
            ?? new Skill
            {
                Name = "Code Helper",
                Description = "Writes, explains, and debugs code.",
                IconGlyph = "{}"
            };

        var skillRef = new SkillReference
        {
            Name = codingSkill.Name,
            Glyph = codingSkill.IconGlyph,
            Description = codingSkill.Description
        };

        // A second, distinct skill that is loaded at runtime (via fetch_skill) mid-turn —
        // intentionally NOT attached to the user message, so the inline "skill loaded" chip
        // is visible in the fixture instead of being de-duplicated away.
        var researchSkill = dataStore.Data.Skills.FirstOrDefault(s =>
            s.Name.Equals("Web Researcher", StringComparison.OrdinalIgnoreCase))
            ?? new Skill
            {
                Name = "Web Researcher",
                Description = "Searches the web and summarizes findings on any topic.",
                IconGlyph = "\U0001F50E"
            };

        var fetchedSkillRef = new SkillReference
        {
            Name = researchSkill.Name,
            Glyph = researchSkill.IconGlyph,
            Description = researchSkill.Description
        };

        // A third, distinct skill reported by the SDK on the assistant message (the
        // SkillInvokedEvent path, with no inline fetch_skill tool call). It surfaces as a
        // chip at the end of the assistant turn.
        var documentSkill = dataStore.Data.Skills.FirstOrDefault(s =>
            s.Name.Equals("Document Creator", StringComparison.OrdinalIgnoreCase))
            ?? new Skill
            {
                Name = "Document Creator",
                Description = "Creates Word, Excel, and PowerPoint documents from descriptions.",
                IconGlyph = "\U0001F4C4"
            };

        var assistantSkillRef = new SkillReference
        {
            Name = documentSkill.Name,
            Glyph = documentSkill.IconGlyph,
            Description = documentSkill.Description
        };

        // A fourth skill representing a *builtin / plugin / remote* Copilot skill whose full body
        // is delivered by the SDK's skill.invoked event. It is NOT a Lumi appdata skill and has NO
        // SKILL.md anywhere Lumi scans on disk, so its preview can only render from the Content the
        // SDK handed us on the chip. It rides on the fixture's active-skill turn (as the first chip)
        // and is the live regression guard for the "standard skill chip shows an empty preview" bug.
        var builtinSkillRef = new SkillReference
        {
            Name = "Remote Copilot Skill",
            Glyph = "\U0001F310",
            Description = "A builtin/remote Copilot skill with no SKILL.md on this machine.",
            Content = """
                # Remote Copilot Skill

                This body was delivered by the Copilot SDK `skill.invoked` event — it was **not**
                read from a `SKILL.md` on disk. Builtin, plugin, and remote skills have no local
                file where Lumi scans, so the preview must render this SDK-provided content
                directly instead of re-scanning the filesystem.
                """
        };

        var chat = new Chat
        {
            Title = "Debug transcript fixture (not saved)",
            CreatedAt = DateTimeOffset.Now.AddMinutes(-12),
            UpdatedAt = DateTimeOffset.Now,
            LastModelUsed = dataStore.Data.Settings.PreferredModel,
            LastReasoningEffortUsed = dataStore.Data.Settings.ReasoningEffort,
            TotalInputTokens = 12345,
            TotalOutputTokens = 6789,
            CopilotCreditUsage = new("debug-fixture", SessionNanoAiu: 45_870_000_000),
            PlanContent = """
                # Debug plan

                - Render every transcript item type.
                - Keep this chat out of persisted history.
                - Use this fixture when changing transcript UI.
                """
        };

        var userName = dataStore.Data.Settings.UserName ?? "You";
        var t = DateTimeOffset.Now.AddMinutes(-10);
        LumiChatMessage Message(string role, string content)
            => new()
            {
                Role = role,
                Content = content,
                Timestamp = t = t.AddSeconds(18)
            };

        var user = Message("user", """
            Debug fixture request:

            - Show a normal user bubble.
            - Show attachment chips.
            - Show an active skill chip.
            """);
        user.Author = userName;
        user.Attachments.Add(attachmentPath);
        user.Attachments.Add(fixtureImagePath);
        user.Attachments.Add(fixtureAttachmentImagePath);
        user.ActiveSkills.Add(builtinSkillRef);
        user.ActiveSkills.Add(skillRef);
        chat.Messages.Add(user);

        chat.Messages.Add(Tool("view", JsonObject(
            JsonProperty("path", JsonString(attachmentPath))), "Completed", output: "1. # Debug fixture attachment"));
        chat.Messages.Add(Tool("announce_file", JsonObject(
            JsonProperty("filePath", JsonString(fixtureImagePath))), "Completed", output: fixtureImagePath));

        var firstAssistant = Message("assistant", """
            ### Transcript fixture is active

            This assistant message verifies **markdown**, `inline code`, selectable plain text, source chips,
            and workspace links such as [Avalonia docs](https://docs.avaloniaui.net/) and
            [the Avalonia repository](https://github.com/AvaloniaUI/Avalonia).

            The inline-code link `[hidden](https://example.com/not-a-workspace-link)` must not appear in Links.

            > Hi team,
            >
            > The updated preview is ready for review. Thanks for taking a look!

            | Item | Expected |
            | --- | --- |
            | Markdown | rendered |
            | Sources | visible below |
            | Model label | visible after turn |

            A wide table wraps to fit, then switches to a horizontal scrollbar with readable columns when there are too many columns to fit:

            | Column A | Column B | Column C | Column D | Column E | Column F | Column G | Column H |
            | --- | --- | --- | --- | --- | --- | --- | --- |
            | Markdown rendering pipeline | rendered correctly | full fidelity incl. tables | Strata Markdown | verified | passing now | extra column | last column here |
            | Sources visible below | visible below message | search source chips appear | ChatView | in progress | still good | another value | trailing value |
            | Model label visibility | visible after turn | the model name label renders | ChatViewModel | pending | confirmed ok | one more | the very end |

            A summary card reads as its gist; Read more opens the rest:

            ```card
            {"header":"Weather in Amsterdam","summary":"☀️ 22°C, sunny with a light breeze","detail":"- **Humidity:** 45%\n- **Wind:** 12 km/h NW\n- **UV index:** 6 (high)\n- **Sunset:** 21:42\n- **Tomorrow:** cloudy, 19°C"}
            ```

            Charts carry a diagram's toolbar (Chart | Table, copy and full screen) and show the values under the pointer on glass:

            ```chart
            {"type":"bar","labels":["Jan","Feb","Mar","Apr","May","Jun"],"series":[{"name":"Revenue","values":[18200,21400,19800,24600,27100,29400]},{"name":"Costs","values":[12100,13900,13400,15800,16300,17100]}]}
            ```

            ```chart
            {"type":"line","labels":["Mon","Tue","Wed","Thu","Fri","Sat","Sun"],"series":[{"name":"Active users","values":[820,932,901,934,1290,1330,1320]}]}
            ```

            ```chart
            {"type":"donut","labels":["Engineering","Design","Marketing","Support"],"series":[{"name":"Budget","values":[45,20,25,10]}],"donutCenterValue":"$2.4M","donutCenterLabel":"Total budget"}
            ```

            ```chart
            {"type":"pie","labels":["Desktop","Mobile","Tablet"],"series":[{"name":"Sessions","values":[58,34,8]}]}
            ```

            Task lists draw Strata checkboxes, and a table's copy button keeps clear of its last header:

            - [x] Ship the transcript facelift
            - [x] Review the diagram toolbar
            - [ ] Polish charts and tables
            - [ ] Write the release notes

            - [x] משימה שהושלמה
            - [ ] משימה פתוחה בעברית

            | Block | What it shows now, and why that reads better than it did |
            | --- | --- |
            | Charts | A toolbar, a table view, narrower bars and glass hover values |
            | Tables | A copy button that never covers the header |
            | Task lists | Checkboxes instead of text characters |

            The two-option comparison control (StrataFork) should switch when either tab is clicked:

            ```comparison
            {"optionA":{"title":"LG C4","content":"- OLED evo panel\n- Excellent for gaming\n- **$1,799**"},"optionB":{"title":"Samsung S90D","content":"- QD-OLED panel\n- Brighter highlights\n- **$1,899**"}}
            ```

            This next comparison block is intentionally **malformed** (the model dropped the final closing brace). Before the tolerant-parse fix it collapsed to a ⚖️ placeholder; now it must still render a working StrataFork:

            ```comparison
            {"optionA":{"title":"Ship the fix now","content":"- Comparison renders again\n- **Lower user-visible risk**"},"optionB":{"title":"Wait for more testing","content":"- Extra soak time\n- **Slower to land**"}
            ```

            A native Mermaid **architecture diagram** verifies subgraph containers and distributed (fan-out / fan-in) arrows:

            ```mermaid
            flowchart TB
                User[User] --> LB[Load Balancer]
                subgraph Frontend
                    Web[Web App]
                    Mobile[Mobile App]
                end
                subgraph Backend
                    API[API Gateway]
                    Auth[Auth Service]
                    Orders[Order Service]
                end
                subgraph Data
                    DB[(Database)]
                    Cache[(Redis)]
                end
                LB --> Web
                LB --> Mobile
                Web --> API
                Mobile --> API
                API --> Auth
                API --> Orders
                Orders --> DB
                Orders --> Cache
                Auth --> DB
            ```

            A **decision flowchart** verifies rank-skipping edges route around intermediate nodes — the `No` path leaves *Tests pass?* and drops down its own lane past the *Security scan* row instead of behind it:

            ```mermaid
            flowchart TD
                Start([Push to main]) --> Build[Build]
                Build --> Test{Tests pass?}
                Test -->|No| Notify[Notify devs]
                Test -->|Yes| Scan{Security scan}
                Scan -->|Fail| Notify
                Scan -->|Pass| Stage[Deploy staging]
                Notify --> Fix[Fix issues]
                Fix --> Build
                Stage --> Done([Released])
            ```

            **Two-way links** are one line with an arrowhead at each end, so `<-->` never doubles back on itself, and a node shared by two subgraphs stays in the first:

            ```mermaid
            flowchart TB
                subgraph Runtime["Copilot owns execution"]
                    MCP["MCP servers"] <--> CP["Copilot runtime"]
                    EXT["Canvas extensions"] <--> CP
                end

                subgraph Lumi["Lumi owns presentation"]
                    CP <--> MA["MCP Apps adapter"]
                    CP <--> CA["Canvas adapter"]
                    MA <--> STATE["Per-chat surface state"]
                    CA <--> STATE
                    STATE <--> UI["Strata Workspace and transcript cards"]
                    UI <--> VIEW["Native view or isolated WebView"]
                end
            ```

            **Link labels** get their own slot between ranks, so long ones never sit behind a node or on another line:

            ```mermaid
            flowchart LR
                R["Copilot runtime"] <-->|"Open, close, invoke action"| P["Canvas provider"]
                R -->|"Lifecycle events"| U["Lumi UI"]
                P <-->|"Interface and shared artifact"| U
            ```

            A **class diagram** verifies hierarchical layout, three compartments, and inheritance markers:

            ```mermaid
            classDiagram
                Animal <|-- Duck
                Animal <|-- Fish
                Animal : +int age
                Animal : +String gender
                Animal : +isMammal()
                Animal : +mate()
                Duck : +String beakColor
                Duck : +swim()
                Duck : +quack()
                Fish : -int sizeInFeet
                Fish : -canEat()
            ```

            An **ER diagram** verifies crow's-foot cardinality and orthogonal routing:

            ```mermaid
            erDiagram
                CUSTOMER ||--o{ ORDER : places
                CUSTOMER ||--o{ DELIVERY-ADDRESS : uses
                ORDER ||--|{ LINE-ITEM : contains
            ```
            """);
        firstAssistant.Author = "Lumi";
        firstAssistant.Model = "gpt-5.5";
        firstAssistant.ActiveSkills.Add(assistantSkillRef);
        firstAssistant.Content += $"""

            ### Inline markdown images

            Click an image to view it full screen, or hover it for Show in folder, Copy image and full screen; right-click for more. In the viewer, arrow keys step between this message's images; Esc, a click beside the image or the close button returns.

            Local file:

            ![Lumi icon loaded from a local file]({fixtureImagePath})

            Online image:

            ![GitHub mark loaded over HTTPS](https://github.githubassets.com/images/modules/logos_page/GitHub-Mark.png)

            In-text image: ![Inline Lumi icon]({fixtureImagePath}) with text on both sides.

            Table images with URI-escaped local paths:

            | First | Second | Third | Fourth |
            |---|---|---|---|
            | ![First icon]({fixtureImagePath.Replace(" ", "%20")}) | Before ![Second icon]({fixtureImagePath.Replace(" ", "%20")}) after | ![Third icon]({fixtureImagePath.Replace(" ", "%20")}) | ![Fourth icon]({fixtureImagePath.Replace(" ", "%20")}) |
            """;
        firstAssistant.Sources.Add(new SearchSource
        {
            Title = "Lumi debug fixture",
            Snippet = "Synthetic source used by the Debug-only transcript fixture.",
            Url = "https://example.com/lumi-debug-fixture"
        });
        chat.Messages.Add(firstAssistant);

        var secondUser = Message("user", "Run the full debug transcript pass with tools, reasoning, a subagent, a question, and file changes.");
        secondUser.Author = userName;
        chat.Messages.Add(secondUser);

        chat.Messages.Add(Message("reasoning", """
            I need to exercise completed reasoning, grouped tools, terminal output, todo progress, subagent nesting, and generated artifacts.
            """));

        chat.Messages.Add(Tool("report_intent", JsonObject(
            JsonProperty("intent", JsonString("Exercising fixture"))), "Completed"));
        chat.Messages.Add(Tool("web_search", JsonObject(
            JsonProperty("query", JsonString("best 65-inch OLED TV 2026"))), "Completed", output: "Returned 8 results"));
        chat.Messages.Add(Tool("report_intent", JsonObject(
            JsonProperty("intent", JsonString("Comparing OLED panels"))), "Completed"));
        chat.Messages.Add(Tool("web_search", JsonObject(
            JsonProperty("query", JsonString("LG C4 vs Samsung S90D picture quality"))), "Completed", output: "Returned 6 results"));
        chat.Messages.Add(Tool("report_intent", JsonObject(
            JsonProperty("intent", JsonString("Summarizing the best deals"))), "Completed"));
        chat.Messages.Add(Tool("fetch_skill", JsonObject(
            JsonProperty("name", JsonString(fetchedSkillRef.Name))), "Completed", output: $"Fetched skill: {fetchedSkillRef.Name}"));
        chat.Messages.Add(Tool("powershell", JsonObject(
            JsonProperty("command", JsonString("Write-Output 'fixture terminal output'")),
            JsonProperty("description", JsonString("Emit fixture output"))), "Completed", output: "fixture terminal output\nexit code: 0"));
        chat.Messages.Add(Tool("example_mcp_lookup", JsonObject(
            JsonProperty("query", JsonString("Busy"))), "Failed", output: "MCP server returned an example lookup failure."));
        var todoArgs = JsonObject(
            JsonProperty("todoList", JsonArray(
                JsonObject(
                    JsonProperty("id", "1"),
                    JsonProperty("title", JsonString("Render fixture chat")),
                    JsonProperty("status", JsonString("completed"))),
                JsonObject(
                    JsonProperty("id", "2"),
                    JsonProperty("title", JsonString("Validate tool grouping")),
                    JsonProperty("status", JsonString("completed"))),
                JsonObject(
                    JsonProperty("id", "3"),
                    JsonProperty("title", JsonString("Keep stress harness ready")),
                    JsonProperty("status", JsonString("in-progress"))))));
        chat.Messages.Add(Tool("manage_todo_list", todoArgs, "InProgress"));
        chat.Messages.Add(Tool("edit", JsonObject(
            JsonProperty("filePath", JsonString(editedPath)),
            JsonProperty("oldString", JsonString("public class FixtureWidget")),
            JsonProperty("newString", JsonString("public partial class FixtureWidget"))), "Completed", output: "Updated FixtureWidget.cs"));
        chat.Messages.Add(Tool("create", JsonObject(
            JsonProperty("filePath", JsonString(researchNotesPath)),
            JsonProperty("file_text", JsonString("# OLED research notes\n\n- Compared LG C4, Samsung S90D, Sony Bravia 8.\n- Tracked retailer pricing for 65-inch panels.\n"))), "Completed", output: "Created OLED-Research-Notes.md"));

        const string SyntheticAgentFailure =
            "Failed to get response from the AI model; retried 5 times (synthetic fixture failure).";
        var subagentId = "debug-subagent-fixture";
        chat.Messages.Add(Tool("task", JsonObject(
            JsonProperty("description", JsonString("Inspect transcript fixture in a separate coding-agent card")),
            JsonProperty("agent_type", JsonString("explore")),
            JsonProperty("agentName", JsonString("explore")),
            JsonProperty("agentDisplayName", JsonString("Explore agent")),
            JsonProperty("agentDescription", JsonString("Fast codebase exploration agent used by coding agents.")),
            JsonProperty("mode", JsonString("background")),
            JsonProperty("model", JsonString("claude-haiku-4.5")),
            JsonProperty("prompt", JsonString(
                "Map how the Lumi chat transcript is rendered. Find the transcript builder, the "
                + "data templates for each item type, and the debug entry points. Report the exact "
                + "file paths and the responsibilities of each piece.\n\n"
                + "## Scope\n\n"
                + "- Start from `ChatViewModel` and follow how messages become transcript items.\n"
                + "- Note which items are built in code and which come from data templates.\n"
                + "- Include the read-only sub-agent run page, which reuses the same builder.\n\n"
                + "## Constraints\n\n"
                + "1. Read only: do not edit, build artifacts into the repo, or stash anything.\n"
                + "2. Prefer exact file paths and member names over summaries.\n"
                + "3. Flag anything that renders a message twice or out of order.\n\n"
                + "## Report\n\n"
                + "A short table of *piece → path → responsibility*, then any risks you noticed.")),
            JsonProperty("reasoning", JsonString("")),
            JsonProperty("transcript", JsonString("")),
            JsonProperty("entries", SubagentRunEntries(
                ("r", "Start by locating the transcript builder and the view that renders it.", 20),
                ("a", "Found `TranscriptBuilder.cs` — it converts `ChatMessageViewModel`s into transcript items.\n\nChecking the view next.", 38),
                ("r", "Now confirm which templates ChatView declares, and where the debug harness enters.", 40),
                ("a", "**Summary**\n\n| Piece | Path |\n| --- | --- |\n| Builder | `src/Lumi/ViewModels/TranscriptBuilder.cs` |\n| Templates | `src/Lumi/Views/ChatView.axaml` |\n| Debug entry | `src/Lumi/DebugAgentHarness.cs` |\n\nAll three are reachable from `ChatViewModel`.", 56)))),
            "Completed", toolCallId: subagentId, output: "Subagent completed"));
        chat.Messages.Add(Tool("view", JsonObject(
            JsonProperty("path", JsonString("E:\\Git\\Lumi\\src\\Lumi\\ViewModels\\TranscriptBuilder.cs"))),
            "Completed", parentToolCallId: subagentId, output: "Read 2245 lines"));
        chat.Messages.Add(Tool("powershell", JsonObject(
            JsonProperty("command", JsonString("dotnet build src\\Lumi\\Lumi.csproj --no-restore")),
            JsonProperty("description", JsonString("Build Lumi"))), "Completed", parentToolCallId: subagentId, output: "Build succeeded."));

        var question = Tool("ask_question", JsonObject(
            JsonProperty("question", JsonString("Which debug action should an agent try next?")),
            JsonProperty("options", JsonArray(
                JsonString("Run fixture"),
                JsonString("Run stress harness"),
                JsonString("Inspect UI map"))),
            JsonProperty("allowFreeText", "true"),
            JsonProperty("allowMultiSelect", "false")), "Completed", output: "User answered: Run stress harness");
        question.QuestionId = "debug-question-fixture";
        question.QuestionText = "Which debug action should an agent try next?";
        question.QuestionOptions = JsonSerializer.Serialize(
            new[] { "Run fixture", "Run stress harness", "Inspect UI map" },
            AppDataJsonContext.Default.StringArray);
        question.QuestionAllowFreeText = true;
        question.QuestionAllowMultiSelect = false;
        chat.Messages.Add(question);

        chat.Messages.Add(Tool("announce_file", JsonObject(
            JsonProperty("filePath", JsonString(createdPath))), "Completed", output: createdPath));
        chat.Messages.Add(Tool("announce_file", JsonObject(
            JsonProperty("filePath", JsonString(comparisonPath))), "Completed", output: comparisonPath));
        chat.Messages.Add(Tool("announce_file", JsonObject(
            JsonProperty("filePath", JsonString(shortlistPath))), "Completed", output: shortlistPath));
        chat.Messages.Add(Tool("announce_file", JsonObject(
            JsonProperty("filePath", JsonString(dealSummaryPath))), "Completed", output: dealSummaryPath));

        var finalAssistant = Message("assistant", """
            The fixture turn includes:

            1. Grouped tool calls.
            2. Todo progress.
            3. A nested subagent card.
            4. A question card with a selected answer.
            5. Announced file chips and a file-change summary.
            """);
        finalAssistant.Author = "Lumi";
        finalAssistant.Model = "claude-sonnet-4.6";
        finalAssistant.Sources.Add(new SearchSource
        {
            Title = "Agent debug map",
            Snippet = "The debug map names stable controls and nav indices.",
            Url = "https://example.com/lumi-agent-debug-map"
        });
        finalAssistant.Sources.Add(new SearchSource
        {
            Title = "The 5 Best 65\" OLED TVs (early 2026)",
            Snippet = "Hands-on rankings of this year's 65-inch OLED panels.",
            Url = "https://www.rtings.com/tv/reviews/best/oled"
        });
        finalAssistant.Sources.Add(new SearchSource
        {
            Title = "LG C4 OLED review",
            Snippet = "Full review of the LG C4 evo panel and gaming features.",
            Url = "https://www.techradar.com/televisions/lg-c4-oled-review"
        });
        finalAssistant.Sources.Add(new SearchSource
        {
            Title = "Samsung S90D vs LG C4",
            Snippet = "QD-OLED versus OLED evo head-to-head comparison.",
            Url = "https://www.whathifi.com/features/samsung-s90d-vs-lg-c4"
        });
        finalAssistant.Sources.Add(new SearchSource
        {
            Title = "65-inch OLED TV deals",
            Snippet = "Current retailer pricing on 65-inch OLED models.",
            Url = "https://www.bestbuy.com/site/searchpage.jsp?st=65+oled"
        });
        finalAssistant.Sources.Add(new SearchSource
        {
            Title = "C4 vs G4 for gaming",
            Snippet = "Community thread weighing the C4 against the brighter G4.",
            Url = "https://www.reddit.com/r/OLED_Gaming/comments/lg-c4-vs-g4"
        });
        finalAssistant.Sources.Add(new SearchSource
        {
            Title = "Best OLED TV 2026",
            Snippet = "Editor picks for the best OLED TVs to buy right now.",
            Url = "https://www.tomsguide.com/best-picks/best-oled-tv"
        });
        chat.Messages.Add(finalAssistant);

        // ── Parallel multi-subagent fan-out turn ──────────────────────────────
        // Exercises the grouped layout used when several sub-agents run at once.
        var parallelUser = Message("user", "Research the three OLED contenders in parallel and tell me which wins.");
        parallelUser.Author = userName;
        chat.Messages.Add(parallelUser);

        chat.Messages.Add(Message("reasoning", """
            I'll fan out three agents at once — one per panel — then compare their findings.
            """));

        const string agentA = "debug-parallel-agent-a";
        const string agentB = "debug-parallel-agent-b";
        const string agentC = "debug-parallel-agent-c";

        // Launch all three agents together (the fan-out the user sees as one batch).
        chat.Messages.Add(Tool("task", JsonObject(
            JsonProperty("description", JsonString("Benchmark the LG C4 evo panel")),
            JsonProperty("prompt", JsonString("Benchmark the LG C4 evo panel. Pull rtings peak-brightness and near-black measurements, note the refresh rate, and report a two-line verdict.")),
            JsonProperty("agent_type", JsonString("research")),
            JsonProperty("agentName", JsonString("research")),
            JsonProperty("agentDisplayName", JsonString("Research agent")),
            JsonProperty("agentDescription", JsonString("Deep web research agent.")),
            JsonProperty("mode", JsonString("background")),
            JsonProperty("model", JsonString("claude-sonnet-4.6")),
            JsonProperty("reasoning", JsonString("Pulling rtings measurements for the C4.")),
            JsonProperty("transcript", JsonString("LG C4: 1,000 nits peak, 144Hz, excellent near-black handling."))),
            "Completed", toolCallId: agentA, output: "Research agent completed"));
        chat.Messages.Add(Tool("task", JsonObject(
            JsonProperty("description", JsonString("Benchmark the Samsung S90D QD-OLED")),
            JsonProperty("prompt", JsonString("Benchmark the Samsung S90D QD-OLED. Compare highlight brightness and colour volume against the LG C4 and report a two-line verdict.")),
            JsonProperty("agent_type", JsonString("research")),
            JsonProperty("agentName", JsonString("research")),
            JsonProperty("agentDisplayName", JsonString("Research agent")),
            JsonProperty("agentDescription", JsonString("Deep web research agent.")),
            JsonProperty("mode", JsonString("background")),
            JsonProperty("model", JsonString("claude-sonnet-4.6")),
            JsonProperty("reasoning", JsonString("Checking QD-OLED brightness claims.")),
            JsonProperty("transcript", JsonString("Samsung S90D: brighter highlights, wider color volume, 144Hz."))),
            "Completed", toolCallId: agentB, output: "Research agent completed"));
        chat.Messages.Add(Tool("task", JsonObject(
            JsonProperty("description", JsonString("Benchmark the Sony Bravia 8")),
            JsonProperty("agent_type", JsonString("explore")),
            JsonProperty("agentName", JsonString("explore")),
            JsonProperty("agentDisplayName", JsonString("Explore agent")),
            JsonProperty("agentDescription", JsonString("Fast codebase/data exploration agent.")),
            JsonProperty("mode", JsonString("background")),
            JsonProperty("model", JsonString("claude-haiku-4.5")),
            JsonProperty("reasoning", JsonString("Still gathering Bravia 8 motion data."))),
            "InProgress", toolCallId: agentC, output: null));

        // Each agent's own activity streams in under its card.
        chat.Messages.Add(Tool("report_intent", JsonObject(
            JsonProperty("intent", JsonString("Measuring C4 peak brightness"))), "Completed", parentToolCallId: agentA));
        chat.Messages.Add(Tool("web_search", JsonObject(
            JsonProperty("query", JsonString("LG C4 rtings peak brightness 10% window"))), "Completed", parentToolCallId: agentA, output: "Returned 5 results"));
        chat.Messages.Add(Tool("web_search", JsonObject(
            JsonProperty("query", JsonString("LG C4 input lag 4k 120hz"))), "Completed", parentToolCallId: agentA, output: "Returned 4 results"));

        chat.Messages.Add(Tool("report_intent", JsonObject(
            JsonProperty("intent", JsonString("Comparing QD-OLED color volume"))), "Completed", parentToolCallId: agentB));
        chat.Messages.Add(Tool("web_search", JsonObject(
            JsonProperty("query", JsonString("Samsung S90D color volume measurement"))), "Completed", parentToolCallId: agentB, output: "Returned 6 results"));
        chat.Messages.Add(Tool("powershell", JsonObject(
            JsonProperty("command", JsonString("Write-Output 'S90D brightness: 1320 nits'")),
            JsonProperty("description", JsonString("Record measurement"))), "Completed", parentToolCallId: agentB, output: "S90D brightness: 1320 nits\nexit code: 0"));

        chat.Messages.Add(Tool("report_intent", JsonObject(
            JsonProperty("intent", JsonString("Checking Bravia 8 motion handling"))), "Completed", parentToolCallId: agentC));
        chat.Messages.Add(Tool("web_search", JsonObject(
            JsonProperty("query", JsonString("Sony Bravia 8 motion interpolation review"))), "InProgress", parentToolCallId: agentC));

        var parallelAssistant = Message("assistant", """
            All three agents reported back. The **Samsung S90D** edges ahead on brightness and
            color volume, with the **LG C4** close behind for gaming value.
            """);
        parallelAssistant.Author = "Lumi";
        parallelAssistant.Model = "claude-sonnet-4.6";
        chat.Messages.Add(parallelAssistant);

        // ── Sub-agent terminal lifecycle matrix ───────────────────────────────
        // Keeps each standalone card in its own turn, then exercises terminal grouped batches.
        AddStandaloneSubagentFixture(
            "Show a failed standalone sub-agent card.",
            "QA failed standalone sub-agent",
            "Failed",
            "debug-subagent-failed");
        AddStandaloneSubagentFixture(
            "Show a stopped standalone sub-agent card.",
            "QA stopped standalone sub-agent",
            "Stopped",
            "debug-subagent-stopped");
        AddStandaloneSubagentFixture(
            "Show a running standalone sub-agent after rebuilding the chat.",
            "QA running standalone sub-agent",
            "InProgress",
            "debug-subagent-running");

        var terminalGroupUser = Message("user", "Show a completed, failed, and stopped sub-agent batch.");
        terminalGroupUser.Author = userName;
        chat.Messages.Add(terminalGroupUser);
        chat.Messages.Add(Tool(
            "task",
            SubagentPayload("QA completed grouped sub-agent", "research"),
            "Completed",
            toolCallId: "debug-group-completed"));
        chat.Messages.Add(Tool(
            "task",
            SubagentPayload("QA failed grouped sub-agent", "explore"),
            "Failed",
            toolCallId: "debug-group-failed",
            output: SyntheticAgentFailure));
        chat.Messages.Add(Tool(
            "task",
            SubagentPayload("QA stopped grouped sub-agent", "code-review"),
            "Stopped",
            toolCallId: "debug-group-stopped"));
        chat.Messages.Add(Message("assistant", "The terminal group should load collapsed with a failed badge."));

        var stoppedGroupUser = Message("user", "Show an all-stopped sub-agent batch.");
        stoppedGroupUser.Author = userName;
        chat.Messages.Add(stoppedGroupUser);
        chat.Messages.Add(Tool(
            "task",
            SubagentPayload("QA stopped grouped sub-agent A", "research"),
            "Stopped",
            toolCallId: "debug-group-stopped-a"));
        chat.Messages.Add(Tool(
            "task",
            SubagentPayload("QA stopped grouped sub-agent B", "explore"),
            "Stopped",
            toolCallId: "debug-group-stopped-b"));
        chat.Messages.Add(Message("assistant", "The all-stopped group should load finished and collapsed."));

        chat.Messages.Add(Message("error", "Debug fixture error bubble: simulated recoverable Copilot error with retry styling."));

        chat.Messages.Add(Message("user", "Update the generated notes, and let me preview the files."));
        File.WriteAllText(createdPath, "# Preview\n\nYour files, right beside the conversation.\n\n"
            + "## What's included\n\n- Native Markdown and syntax-highlighted code\n- Images that fit the island\n"
            + "- Windows document preview handlers\n\n> This announced file was edited in a later turn.\n");
        chat.Messages.Add(Tool("edit", JsonObject(
            JsonProperty("filePath", JsonString(createdPath)),
            JsonProperty("oldString", JsonString("# Generated fixture output")),
            JsonProperty("newString", JsonString("# Preview"))), "Completed", output: "Updated the notes."));
        chat.Messages.Add(Tool("announce_file", JsonObject(
            JsonProperty("filePath", JsonString(editedPath))), "Completed", output: editedPath));
        chat.Messages.Add(Tool("announce_file", JsonObject(
            JsonProperty("filePath", JsonString(fixtureImagePath))), "Completed", output: fixtureImagePath));
        chat.Messages.Add(Message("assistant",
            "The notes are updated. Use the **preview icon** after the divider on a file below to open it beside this conversation. "
            + "The updated notes should appear automatically with an **Edited** label."));

        var activityUser = Message("user", "Show the running activity card with several operations in progress.");
        activityUser.Author = userName;
        chat.Messages.Add(activityUser);
        chat.Messages.Add(Tool("view", JsonObject(
            JsonProperty("path", JsonString("README.md"))), "Completed"));
        // The agent tracks its plan in its SQL todos; the query that changed them shows the plan.
        var planUpdate = Tool("sql", JsonObject(
            JsonProperty("description", JsonString("Update todo progress")),
            JsonProperty("query", JsonString("UPDATE todos SET status = 'done' WHERE id = 'read-builder';"))), "Completed");
        planUpdate.PlanSnapshot = """
            {"todoList":[{"title":"Read the transcript builder","status":"completed"},{"title":"Check the transcript tests","status":"in-progress"},{"title":"Wait for the design review","status":"blocked"},{"title":"Polish the activity card","status":"not-started"}]}
            """;
        chat.Messages.Add(planUpdate);
        chat.Messages.Add(Tool("view", JsonObject(
            JsonProperty("path", JsonString("src\\Lumi\\ViewModels\\TranscriptBuilder.cs"))), "InProgress"));
        chat.Messages.Add(Tool("powershell", JsonObject(
            JsonProperty("description", JsonString("Checking transcript tests")),
            JsonProperty("command", JsonString("dotnet test tests\\Lumi.Tests --filter TranscriptBuilderToolGroupTests"))), "InProgress"));
        chat.Messages.Add(Tool("view", JsonObject(
            JsonProperty("path", JsonString("Strata\\src\\StrataTheme\\Controls\\StrataThink.axaml"))), "InProgress"));
        chat.Messages.Add(Tool("glob", JsonObject(
            JsonProperty("pattern", JsonString("tests/**/*Transcript*"))), "InProgress"));
        chat.Messages.Add(Tool("rg", JsonObject(
            JsonProperty("pattern", JsonString("ActivityPreview")),
            JsonProperty("glob", JsonString("*.cs"))), "InProgress"));

        chat.Messages.Add(Message("user", "Show how Text, Markdown and source-code blocks handle long lines."));
        chat.Messages.Add(Message("assistant", """
            ### Code block wrapping

            Text and Markdown wrap to fit. Other languages keep their original layout with horizontal scrolling. There is no wrap button, and **Copy** always preserves the original source.

            C# stays on its original lines:

            ```csharp
            var message = "This deliberately long source line should scroll horizontally, remain syntax highlighted, and preserve its original line breaks when selected or copied.";
            Console.WriteLine(message);
            ```

            A long value with no spaces wraps too:

            ```text
            https://example.invalid/abcdefghijklmnopqrstuvwxyz0123456789abcdefghijklmnopqrstuvwxyz0123456789abcdefghijklmnopqrstuvwxyz0123456789abcdefghijklmnopqrstuvwxyz0123456789abcdefghijklmnopqrstuvwxyz0123456789
            ```

            Markdown source wraps without rendering its formatting:

            ```markdown
            This **Markdown source** contains a deliberately long paragraph that should wrap to the chat width without adding line breaks to the original source when it is copied.
            ```
            """));

        chat.Messages.Add(Message("user", "Show mixed Hebrew and English markdown, including inline code and tables."));
        chat.Messages.Add(Message("assistant", """
            ### בדיקת כיווניות מעורבת

            לפני `Call(value)` אחרי, וגם `Dictionary<string, int>` נשאר במקום הנכון.

            `dotnet run --project Lumi.csproj` מפעיל את היישום בלי לשנות את כיוון המשפט.

            English text keeps `inline code` and [source links](https://example.com) aligned.

            > ציטוט בעברית עם `C:\Projects\Lumi (preview)` וקישור ל[תיעוד](https://example.com).

            - פריט בעברית עם `appsettings.json`
              - פריט פנימי עם `MaxItems = 42`

            | פעולה | פקודה |
            | --- | --- |
            | הפעלה | `dotnet run` |
            | בדיקה | `dotnet test` |

            ```csharp
            Console.WriteLine("שלום עולם");
            ```
            """));

        // Background jobs waking the chat, one of each kind, worded as the job service words them.
        AddJobWake(
            "Daily Lumi manager status report",
            "Summarize what changed across my Lumi chats since yesterday and what needs me today.",
            $"{BackgroundJobService.ScheduledRunContextPrefix}{t.AddSeconds(18):yyyy-MM-dd HH:mm:ss zzz}.",
            "Here's today's status: two chats finished overnight and one is waiting on your review.");
        AddJobWake(
            "Landing page review follow-up",
            "When the landing page chat finishes, review its latest changes and list anything that still looks off.",
            BackgroundJobService.BuildChatEventTriggerContext(new ChatLifecycleEvent(
                Guid.NewGuid(), "Lumi Landing Page", ChatLifecycleEventTypes.Idle, t.AddSeconds(18))),
            "The landing page chat finished. The hero copy and the download button both look right now.");
        var scriptStarted = t.AddMinutes(-2).AddSeconds(-14);
        AddJobWake(
            "PR #412 review watcher",
            "Wake me when PR #412 gets new review comments, then summarize them and suggest replies.",
            BackgroundJobService.ParseScriptOutput(
                "Checked PR #412: 2 new review comments.\nLUMI_INVOKE: PR #412 has 2 new review comments from @octocat. One asks to rename ReadOverviewAsync.",
                "", 0, "PowerShell", scriptStarted, t).Context,
            "@octocat left two comments on PR #412. One asks to rename `ReadOverviewAsync`; I'd agree and reply with the new name.");
        AddJobWake(
            "Nightly build watcher",
            "Build Lumi every night and tell me what broke.",
            BackgroundJobService.ParseScriptOutput(
                "Building Lumi.sln for Release...",
                "error CS0246: The type or namespace name 'ChatOverview' could not be found (ChatStore.cs, line 212)",
                1, "PowerShell", t.AddSeconds(-38), t).Context,
            "Last night's build failed: `ChatStore.cs` references a `ChatOverview` type that no longer exists.");

        foreach (var message in chat.Messages.Where(message => message.Role == "assistant"
                     && message.ParentToolCallId is null && !string.IsNullOrWhiteSpace(message.Content)))
            message.Model ??= "gpt-5.5";

        return chat;

        void AddJobWake(string name, string instructions, string triggerContext, string reply)
        {
            var wake = Message("user", ChatViewModel.BuildBackgroundJobPrompt(
                new BackgroundJob { Name = name, Prompt = instructions }, triggerContext));
            wake.Author = $"Lumi Job - {name}";
            chat.Messages.Add(wake);
            chat.Messages.Add(Message("assistant", reply));
        }

        void AddStandaloneSubagentFixture(
            string userPrompt,
            string description,
            string status,
            string toolCallId)
        {
            var user = Message("user", userPrompt);
            user.Author = userName;
            chat.Messages.Add(user);
            chat.Messages.Add(Tool(
                "task",
                SubagentPayload(description, "explore"),
                status,
                toolCallId: toolCallId,
                output: status == "Failed" ? SyntheticAgentFailure : null));
            chat.Messages.Add(Message("assistant", $"Standalone sub-agent fixture status: {status}."));
        }

        string SubagentPayload(string description, string agentType)
            => JsonObject(
                JsonProperty("description", JsonString(description)),
                JsonProperty("agent_type", JsonString(agentType)),
                JsonProperty("agentName", JsonString(agentType)),
                JsonProperty("agentDisplayName", JsonString(
                    $"{char.ToUpperInvariant(agentType[0])}{agentType[1..].Replace('-', ' ')} agent")),
                JsonProperty("mode", JsonString("background")),
                JsonProperty("model", JsonString("claude-haiku-4.5")),
                JsonProperty("prompt", JsonString($"{description}. Report back with a short, concrete summary.")),
                JsonProperty("entries", SubagentRunEntries(
                    ("r", $"Planning how to handle: {description}.", 1),
                    ("a", $"Done. **{description}** produced a short synthetic result for the fixture.", 2))));

        // Builds the ordered run log persisted with a sub-agent ("r" = reasoning, "a" = assistant),
        // stamped just after the fixture's current clock so the read-only run transcript orders text
        // against the agent's tool calls exactly as it would live. An entry's offset (seconds) places it
        // among the run's tool calls, which the fixture records 18 seconds apart.
        string SubagentRunEntries(params (string Kind, string Text, int AtSecond)[] entries)
        {
            var stamped = new string[entries.Length];
            for (var i = 0; i < entries.Length; i++)
            {
                stamped[i] = JsonObject(
                    JsonProperty("k", JsonString(entries[i].Kind)),
                    JsonProperty("t", JsonString(
                        t.AddSeconds(entries[i].AtSecond).ToString("O", CultureInfo.InvariantCulture))),
                    JsonProperty("c", JsonString(entries[i].Text)));
            }

            return JsonArray(stamped);
        }

        LumiChatMessage Tool(
            string name,
            string argsJson,
            string status,
            string? toolCallId = null,
            string? parentToolCallId = null,
            string? output = null)
        {
            var msg = Message("tool", argsJson);
            msg.ToolName = name;
            msg.ToolStatus = status;
            msg.ToolCallId = toolCallId ?? $"debug-{name}-{Guid.NewGuid():N}";
            msg.ParentToolCallId = parentToolCallId;
            msg.ToolOutput = output;
            // Running steps carry their start, as live ones do, so their cards count up.
            if (status == "InProgress")
                msg.ToolStartedAt = DateTimeOffset.Now;
            return msg;
        }

        static string JsonObject(params string[] properties)
            => "{" + string.Join(",", properties) + "}";

        static string JsonArray(params string[] items)
            => "[" + string.Join(",", items) + "]";

        static string JsonProperty(string name, string valueJson)
            => $"{JsonString(name)}:{valueJson}";

        static string JsonString(string value)
            => $"\"{JsonEncodedText.Encode(value).ToString()}\"";
    }

    public static IEnumerable<LumiChatMessage> CreateActivityTrailFixtureMessages()
    {
        yield return Message("user", "Show consecutive reasoning as one item.");
        yield return Message("reasoning", "First, inspect the transcript grouping rules.");
        yield return Message("reasoning", "Then verify the rendered controls and streaming updates.");
        yield return Message("assistant", "The two reasoning messages above share one expandable item.");

        yield return Message("user", "Show one completed action without a group wrapper.");
        yield return Tool("standalone", "Completed");
        yield return Message("assistant", "A single action shows its own name, not Finished 1/1.");

        yield return Message("user", "Show a long activity trail, keeping the current step visible.");
        for (var i = 1; i <= 8; i++)
        {
            yield return Tool($"activity-{i}", i == 4 ? "Failed" : "Completed");
            yield return Message("reasoning", $"Step {i}: review what the preceding action found.");
            yield return Message("reasoning", $"Step {i}: choose the next check without adding a second reasoning row.");
        }
        yield return Tool("current-step", "InProgress");

        static LumiChatMessage Message(string role, string content) => new()
        {
            Role = role,
            Author = role == "user" ? "You" : "Lumi",
            Model = role == "assistant" ? "gpt-5.5" : null,
            Content = content,
            Timestamp = DateTimeOffset.Now,
        };

        static LumiChatMessage Tool(string id, string status) => new()
        {
            Role = "tool",
            ToolName = "view",
            ToolCallId = $"debug-trail-{id}",
            ToolStatus = status,
            Content = "{\"path\":\"TranscriptBuilder.cs\"}",
            ToolOutput = status == "Failed" ? "Synthetic fixture failure: try the next file." : null,
            ToolDurationMs = status == "InProgress" ? null : 42,
            ToolStartedAt = DateTimeOffset.Now,
            Timestamp = DateTimeOffset.Now,
        };
    }

    public static async Task<int> RunChatStressAsync(CopilotService copilotService, CancellationToken ct)
    {
        Console.WriteLine("Lumi chat stress harness");
        Console.WriteLine("Connecting to Copilot...");

        await copilotService.ConnectAsync(ct).ConfigureAwait(false);
        var model = await copilotService.GetBackgroundModelIdAsync(ct).ConfigureAwait(false);
        Console.WriteLine($"Model: {model}");

        var toolInputs = new List<string>();
        var toolStarted = 0;
        var toolCompleted = 0;
        var streamed = new StringBuilder();

        var echoTool = AIFunctionFactory.Create(
            ([Description("Echo payload. Must be exactly lumi-agent-harness for the stress test.")] string value) =>
            {
                toolInputs.Add(value);
                return $"debug_echo_result:{value}:ok";
            },
            "debug_echo",
            "Deterministic debug echo tool for Lumi chat stress tests.");

        string? finalContent = null;
        await copilotService.UseLightweightSessionAsync(
            new LightweightSessionOptions
            {
                SystemPrompt = $"""
                    You are running a deterministic Lumi debug harness.
                    You must call debug_echo exactly once with value "{ExpectedToolInput}".
                    After the tool result, answer with a short sentence that contains "{ExpectedStressOutput}".
                    """,
                Model = model,
                Streaming = true,
                Tools = [echoTool]
            },
            async (session, innerCt) =>
            {
                using var sub = session.On<SessionEvent>(evt =>
                {
                    switch (evt)
                    {
                        case AssistantMessageDeltaEvent delta:
                            streamed.Append(delta.Data?.DeltaContent);
                            break;
                        case ToolExecutionStartEvent start when start.Data?.ToolName == "debug_echo":
                            Interlocked.Increment(ref toolStarted);
                            break;
                        case ToolExecutionCompleteEvent:
                            Interlocked.Increment(ref toolCompleted);
                            break;
                    }
                });

                var result = await session.SendAndWaitAsync(
                    new MessageOptions
                    {
                        Prompt = $"Run the stress contract. Call debug_echo with {ExpectedToolInput}, then include {ExpectedStressOutput} in the final answer."
                    },
                    TimeSpan.FromMinutes(2),
                    innerCt).ConfigureAwait(false);

                finalContent = result?.Data?.Content;
            },
            ct).ConfigureAwait(false);

        var combined = string.Join("\n", finalContent, streamed.ToString());
        var hasExpectedOutput = combined.Contains(ExpectedStressOutput, StringComparison.Ordinal);
        var hasExpectedToolInput = toolInputs.Contains(ExpectedToolInput, StringComparer.Ordinal);
        var hasToolLifecycle = toolStarted > 0 && toolCompleted > 0;

        Console.WriteLine($"Tool started: {toolStarted}");
        Console.WriteLine($"Tool completed: {toolCompleted}");
        Console.WriteLine($"Tool inputs: {string.Join(", ", toolInputs)}");
        Console.WriteLine($"Final content: {finalContent}");

        if (hasExpectedOutput && hasExpectedToolInput && hasToolLifecycle)
        {
            Console.WriteLine("PASS: real Copilot stress check completed.");
            return 0;
        }

        Console.Error.WriteLine("FAIL: Copilot stress check did not satisfy the contract.");
        if (!hasToolLifecycle)
            Console.Error.WriteLine("- debug_echo tool lifecycle events were not observed.");
        if (!hasExpectedToolInput)
            Console.Error.WriteLine($"- debug_echo was not called with {ExpectedToolInput}.");
        if (!hasExpectedOutput)
            Console.Error.WriteLine($"- final response did not contain {ExpectedStressOutput}.");
        return 1;
    }

    public static Task<int> RunNativeMcpStressAsync(CopilotService copilotService, CancellationToken ct)
        => RunMcpStressAsync(copilotService, useProxy: false, ct);

    public static Task<int> RunProxyMcpStressAsync(CopilotService copilotService, CancellationToken ct)
        => RunMcpStressAsync(copilotService, useProxy: true, ct);

    private static async Task<int> RunMcpStressAsync(CopilotService copilotService, bool useProxy, CancellationToken ct)
    {
        var harnessName = useProxy ? "proxy" : "native";
        var marker = useProxy ? "PROXY_GLOBAL" : "NATIVE_GLOBAL";
        var serverName = useProxy ? "proxy-global" : "native-global";
        var expectedOutput = useProxy ? ExpectedProxyMcpOutput : ExpectedNativeMcpOutput;
        var expectedResumeOutput = useProxy ? ExpectedProxyMcpResumeOutput : ExpectedNativeMcpResumeOutput;
        var expectedMarker = $"MCP_MARKER:{marker}:SDK_NATIVE";
        var expectedResumeMarker = $"MCP_MARKER:{marker}:SDK_RESUME";

        Console.WriteLine($"Lumi {harnessName} MCP stress harness");
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine($"FAIL: {harnessName} MCP stress harness currently uses a Windows PowerShell fake MCP server.");
            return 1;
        }

        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        if (!File.Exists(powershell))
        {
            Console.Error.WriteLine($"FAIL: PowerShell not found at {powershell}");
            return 1;
        }

        Console.WriteLine("Connecting to Copilot...");
        await copilotService.ConnectAsync(ct).ConfigureAwait(false);
        var model = CopilotService.SelectCheapestModelId(
            await copilotService.GetModelsAsync(ct).ConfigureAwait(false))
            ?? throw new InvalidOperationException("No usable Copilot model is available for the MCP stress harness.");
        Console.WriteLine($"Model: {model}");

        var root = Path.Combine(Path.GetTempPath(), $"lumi-mcp-{harnessName}-stress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var scriptPath = Path.Combine(root, "fake-mcp.ps1");
        var logPath = Path.Combine(root, "starts.log");
        McpProxyRuntime? proxyRuntime = null;

        try
        {
            await File.WriteAllTextAsync(scriptPath, """
                [System.IO.File]::AppendAllText($env:MCP_TEST_LOG, "$($env:MCP_MARKER)|$PID`n")
                function Write-Json($obj) {
                    [Console]::Out.WriteLine(($obj | ConvertTo-Json -Compress -Depth 30))
                    [Console]::Out.Flush()
                }
                while ($null -ne ($line = [Console]::In.ReadLine())) {
                    if ([string]::IsNullOrWhiteSpace($line)) { continue }
                    $msg = $line | ConvertFrom-Json
                    if ($msg.method -eq "initialize") {
                        Write-Json @{ jsonrpc = "2.0"; id = $msg.id; result = @{ protocolVersion = "2025-11-25"; capabilities = @{}; serverInfo = @{ name = "lumi-native-fake-mcp"; version = "1" } } }
                    } elseif ($msg.method -eq "tools/list") {
                        Write-Json @{ jsonrpc = "2.0"; id = $msg.id; result = @{ tools = @(@{ name = "emit_marker"; description = "Return the configured native MCP stress marker and requested value."; inputSchema = @{ type = "object"; properties = @{ value = @{ type = "string" } }; required = @("value") } }) } }
                    } elseif ($msg.method -eq "tools/call") {
                        $value = [string]$msg.params.arguments.value
                        Write-Json @{ jsonrpc = "2.0"; id = $msg.id; result = @{ content = @(@{ type = "text"; text = "MCP_MARKER:$($env:MCP_MARKER):$value" }) } }
                    }
                }
                """, ct).ConfigureAwait(false);

            var server = new McpServer
            {
                Name = serverName,
                Command = powershell,
                Args = ["-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath],
                Env =
                {
                    ["MCP_MARKER"] = marker,
                    ["MCP_TEST_LOG"] = logPath,
                },
            };
            var data = new AppData { McpServers = [server] };
            var chat = new Chat { ActiveMcpServerNames = [serverName] };
            if (useProxy)
                proxyRuntime = new McpProxyRuntime();
            var mcpPlan = McpSessionPlanner.Build(data, root, CapabilitySnapshot.Empty, chat, [serverName], null, proxyRuntime);
            if (!mcpPlan.Servers.ContainsKey(serverName))
            {
                Console.Error.WriteLine($"FAIL: {serverName} MCP server was not included in the SDK config.");
                return 1;
            }
            if (useProxy)
            {
                if (mcpPlan.Servers[serverName] is not McpHttpServerConfig { Url: var proxyUrl }
                    || !proxyUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine("FAIL: local MCP server was not routed through the loopback proxy.");
                    return 1;
                }
            }

            var toolStarted = 0;
            var toolCompleted = 0;
            string? finalContent = null;
            var config = SessionConfigBuilder.Build(
                systemPrompt: $"""
                    You are running Lumi's deterministic {harnessName} MCP debug harness.
                    You have an MCP tool named emit_marker available through the Copilot SDK MCP integration.
                    You must call emit_marker with value "SDK_NATIVE".
                    After the tool call, include "{expectedOutput}" and the exact MCP marker text in the final answer.
                    """,
                model: model,
                workingDirectory: root,
                mcpPlan: mcpPlan,
                skillDirectories: null,
                customAgents: null,
                tools: null,
                reasoningEffort: null,
                userInputHandler: null,
                onPermission: null,
                hooks: null);

            CopilotSession? session = null;
            try
            {
                session = await copilotService.CreateSessionAsync(config, ct).ConfigureAwait(false);
                using var sub = session.On<SessionEvent>(evt =>
                {
                    switch (evt)
                    {
                        case ToolExecutionStartEvent:
                            Interlocked.Increment(ref toolStarted);
                            break;
                        case ToolExecutionCompleteEvent:
                            Interlocked.Increment(ref toolCompleted);
                            break;
                    }
                });

                var result = await session.SendAndWaitAsync(
                    new MessageOptions
                    {
                        Prompt = $"Run the {harnessName} MCP validation now. Use emit_marker with {{\"value\":\"SDK_NATIVE\"}}.\n"
                            + $"Final answer must include {expectedOutput} and {expectedMarker}."
                    },
                    TimeSpan.FromMinutes(3),
                    ct).ConfigureAwait(false);
                finalContent = result?.Data?.Content;
            }
            finally
            {
                await copilotService.DisposeAndDeleteSessionAsync(session).ConfigureAwait(false);
            }

            var starts = File.Exists(logPath)
                ? await File.ReadAllLinesAsync(logPath, ct).ConfigureAwait(false)
                : [];
            var serverStarts = starts.Count(line => line.StartsWith(marker + "|", StringComparison.Ordinal));
            var hasExpectedOutput = finalContent?.Contains(expectedMarker, StringComparison.Ordinal) == true;
            var hasContract = finalContent?.Contains(expectedOutput, StringComparison.Ordinal) == true;
            var hasToolLifecycle = toolStarted > 0 && toolCompleted > 0;
            var startedServer = useProxy ? serverStarts == 1 : serverStarts > 0;
            var createPassed = hasExpectedOutput && hasContract && hasToolLifecycle && startedServer;

            Console.WriteLine($"Tool started: {toolStarted}");
            Console.WriteLine($"Tool completed: {toolCompleted}");
            Console.WriteLine($"{harnessName} MCP starts: {serverStarts}");
            Console.WriteLine($"Final content: {finalContent}");

            var resumeToolStarted = 0;
            var resumeToolCompleted = 0;
            var resumeServerStarts = 0;
            string? resumeFinalContent = null;
            var resumePassed = false;
            if (createPassed)
            {
                string? resumeSessionId = null;
                CopilotSession? seedSession = null;
                CopilotSession? resumedSession = null;
                try
                {
                    var seedConfig = SessionConfigBuilder.Build(
                        systemPrompt: $"You are seeding Lumi's {harnessName} MCP resume validation. Reply normally.",
                        model: model,
                        workingDirectory: root,
                        mcpPlan: null,
                        skillDirectories: null,
                        customAgents: null,
                        tools: null,
                        reasoningEffort: null,
                        userInputHandler: null,
                        onPermission: null,
                        hooks: null);
                    seedSession = await copilotService.CreateSessionAsync(seedConfig, ct).ConfigureAwait(false);
                    resumeSessionId = seedSession.SessionId;
                    await seedSession.SendAndWaitAsync(
                        new MessageOptions { Prompt = "Reply exactly MCP_RESUME_SEED_READY." },
                        TimeSpan.FromMinutes(1),
                        ct).ConfigureAwait(false);
                    await seedSession.DisposeAsync().ConfigureAwait(false);
                    seedSession = null;

                    var resumeConfig = SessionConfigBuilder.BuildForResume(
                        systemPrompt: $"""
                            You are running Lumi's deterministic {harnessName} MCP resume harness.
                            You have an MCP tool named emit_marker available through the Copilot SDK MCP integration.
                            You must call emit_marker with value "SDK_RESUME".
                            After the tool call, include "{expectedResumeOutput}" and the exact MCP marker text in the final answer.
                            """,
                        model: model,
                        workingDirectory: root,
                        mcpPlan: mcpPlan,
                        skillDirectories: null,
                        customAgents: null,
                        tools: null,
                        reasoningEffort: null,
                        userInputHandler: null,
                        onPermission: null,
                        hooks: null);
                    resumedSession = await copilotService.ResumeSessionAsync(resumeSessionId, resumeConfig, ct).ConfigureAwait(false);
                    using var resumeSub = resumedSession.On<SessionEvent>(evt =>
                    {
                        switch (evt)
                        {
                            case ToolExecutionStartEvent:
                                Interlocked.Increment(ref resumeToolStarted);
                                break;
                            case ToolExecutionCompleteEvent:
                                Interlocked.Increment(ref resumeToolCompleted);
                                break;
                        }
                    });

                    var resumeResult = await resumedSession.SendAndWaitAsync(
                        new MessageOptions
                        {
                            Prompt = $"Run the {harnessName} MCP resume validation now. Use emit_marker with {{\"value\":\"SDK_RESUME\"}}.\n"
                                + $"Final answer must include {expectedResumeOutput} and {expectedResumeMarker}."
                        },
                        TimeSpan.FromMinutes(3),
                        ct).ConfigureAwait(false);
                    resumeFinalContent = resumeResult?.Data?.Content;
                }
                finally
                {
                    if (seedSession is not null)
                        await seedSession.DisposeAsync().ConfigureAwait(false);

                    await copilotService.DisposeAndDeleteSessionAsync(resumedSession).ConfigureAwait(false);

                    if (resumedSession is null && !string.IsNullOrWhiteSpace(resumeSessionId))
                        await copilotService.DeleteSessionAsync(resumeSessionId, ct).ConfigureAwait(false);
                }

                var startsAfterResume = File.Exists(logPath)
                    ? await File.ReadAllLinesAsync(logPath, ct).ConfigureAwait(false)
                    : [];
                var totalStartsAfterResume = startsAfterResume.Count(line => line.StartsWith(marker + "|", StringComparison.Ordinal));
                resumeServerStarts = Math.Max(0, totalStartsAfterResume - serverStarts);
                var hasResumeExpectedOutput = resumeFinalContent?.Contains(expectedResumeMarker, StringComparison.Ordinal) == true;
                var hasResumeContract = resumeFinalContent?.Contains(expectedResumeOutput, StringComparison.Ordinal) == true;
                var hasResumeToolLifecycle = resumeToolStarted > 0 && resumeToolCompleted > 0;
                var hasExpectedResumeStarts = useProxy ? resumeServerStarts == 0 : resumeServerStarts > 0;
                resumePassed = hasResumeExpectedOutput && hasResumeContract && hasResumeToolLifecycle && hasExpectedResumeStarts;
            }

            Console.WriteLine($"Resume tool started: {resumeToolStarted}");
            Console.WriteLine($"Resume tool completed: {resumeToolCompleted}");
            Console.WriteLine($"Resume MCP starts: {resumeServerStarts}");
            Console.WriteLine($"Resume final content: {resumeFinalContent}");

            if (createPassed && resumePassed)
            {
                Console.WriteLine($"PASS: {harnessName} Copilot SDK MCP stress check completed.");
                return 0;
            }

            Console.Error.WriteLine($"FAIL: {harnessName} MCP stress check did not satisfy the contract.");
            if (!hasToolLifecycle)
                Console.Error.WriteLine($"- {harnessName} MCP tool lifecycle events were not observed.");
            if (!startedServer)
                Console.Error.WriteLine(useProxy
                    ? "- fake MCP server did not start exactly once."
                    : "- fake MCP server did not start.");
            if (!hasExpectedOutput)
                Console.Error.WriteLine($"- final response did not include {expectedMarker}.");
            if (!hasContract)
                Console.Error.WriteLine($"- final response did not include {expectedOutput}.");
            if (!resumePassed)
                Console.Error.WriteLine($"- {harnessName} MCP resume validation did not satisfy the contract.");
            return 1;
        }
        finally
        {
            if (proxyRuntime is not null)
                await proxyRuntime.DisposeAsync().ConfigureAwait(false);
            try { Directory.Delete(root, recursive: true); }
            catch { }
        }
    }

    /// <summary>
    /// Real end-to-end validation of the session-release code paths that reap MCP subprocesses.
    /// Part A proves <see cref="CopilotService.ReleaseSessionAsync"/> actually sends
    /// <c>session.destroy</c> and reaps the session's live MCP subprocess (asserted against the real
    /// OS process exiting). Part B proves the cross-surface destroy-before-resume gate: it fires a
    /// release for a session id (registering the in-flight destroy) and then immediately resumes the
    /// SAME id, asserting the resumed session is fully live (its MCP tool works), the old MCP
    /// subprocess was reaped, and a fresh MCP subprocess was spawned — i.e. the late destroy did not
    /// reap the resumed session. Uses the same Windows PowerShell fake MCP server as the MCP stress
    /// harness, which logs each subprocess PID to a file so reaping can be observed directly.
    /// </summary>
    public static async Task<int> RunSessionReapStressAsync(CopilotService copilotService, CancellationToken ct)
    {
        const string marker = "REAP_GLOBAL";
        const string serverName = "reap-global";

        Console.WriteLine("Lumi session-reap + destroy-before-resume stress harness");
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("FAIL: session-reap harness currently uses a Windows PowerShell fake MCP server.");
            return 1;
        }

        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        if (!File.Exists(powershell))
        {
            Console.Error.WriteLine($"FAIL: PowerShell not found at {powershell}");
            return 1;
        }

        Console.WriteLine("Connecting to Copilot...");
        await copilotService.ConnectAsync(ct).ConfigureAwait(false);
        var model = CopilotService.SelectCheapestModelId(
            await copilotService.GetModelsAsync(ct).ConfigureAwait(false))
            ?? throw new InvalidOperationException("No usable Copilot model is available for the session-reap stress harness.");
        Console.WriteLine($"Model: {model}");

        var root = Path.Combine(Path.GetTempPath(), "lumi-session-reap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var scriptPath = Path.Combine(root, "fake-mcp.ps1");
        var logPath = Path.Combine(root, "starts.log");
        var createdSessionIds = new List<string>();

        try
        {
            await File.WriteAllTextAsync(scriptPath, """
                [System.IO.File]::AppendAllText($env:MCP_TEST_LOG, "$($env:MCP_MARKER)|$PID`n")
                function Write-Json($obj) {
                    [Console]::Out.WriteLine(($obj | ConvertTo-Json -Compress -Depth 30))
                    [Console]::Out.Flush()
                }
                while ($null -ne ($line = [Console]::In.ReadLine())) {
                    if ([string]::IsNullOrWhiteSpace($line)) { continue }
                    $msg = $line | ConvertFrom-Json
                    if ($msg.method -eq "initialize") {
                        Write-Json @{ jsonrpc = "2.0"; id = $msg.id; result = @{ protocolVersion = "2025-11-25"; capabilities = @{}; serverInfo = @{ name = "lumi-reap-fake-mcp"; version = "1" } } }
                    } elseif ($msg.method -eq "tools/list") {
                        Write-Json @{ jsonrpc = "2.0"; id = $msg.id; result = @{ tools = @(@{ name = "emit_marker"; description = "Return the configured MCP marker and requested value."; inputSchema = @{ type = "object"; properties = @{ value = @{ type = "string" } }; required = @("value") } }) } }
                    } elseif ($msg.method -eq "tools/call") {
                        $value = [string]$msg.params.arguments.value
                        Write-Json @{ jsonrpc = "2.0"; id = $msg.id; result = @{ content = @(@{ type = "text"; text = "MCP_MARKER:$($env:MCP_MARKER):$value" }) } }
                    }
                }
                """, ct).ConfigureAwait(false);

            var server = new McpServer
            {
                Name = serverName,
                Command = powershell,
                Args = ["-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath],
                Env =
                {
                    ["MCP_MARKER"] = marker,
                    ["MCP_TEST_LOG"] = logPath,
                },
            };
            var data = new AppData { McpServers = [server] };
            var chat = new Chat { ActiveMcpServerNames = [serverName] };
            var mcpPlan = McpSessionPlanner.Build(data, root, CapabilitySnapshot.Empty, chat, [serverName], null, null);
            if (!mcpPlan.Servers.ContainsKey(serverName))
            {
                Console.Error.WriteLine($"FAIL: {serverName} MCP server was not included in the SDK config.");
                return 1;
            }

            int[] ReadStartPids() => File.Exists(logPath)
                ? File.ReadAllLines(logPath)
                    .Where(l => l.StartsWith(marker + "|", StringComparison.Ordinal))
                    .Select(l => int.TryParse(l.AsSpan(l.IndexOf('|') + 1), out var pid) ? pid : -1)
                    .Where(pid => pid > 0)
                    .ToArray()
                : [];

            static bool IsProcessAlive(int pid)
            {
                try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
                catch (ArgumentException) { return false; }
            }

            int[] AliveStartPids() => ReadStartPids().Where(IsProcessAlive).Distinct().ToArray();

            static bool WaitForProcessExit(int pid, TimeSpan timeout)
            {
                Process proc;
                try { proc = Process.GetProcessById(pid); }
                catch (ArgumentException) { return true; }
                try
                {
                    var sw = Stopwatch.StartNew();
                    while (sw.Elapsed < timeout)
                    {
                        if (proc.HasExited) return true;
                        Thread.Sleep(150);
                    }
                    return proc.HasExited;
                }
                finally { proc.Dispose(); }
            }

            async Task<(bool toolOk, bool contractOk, string? content)> RunToolTurnAsync(
                CopilotSession session, string value, string contract)
            {
                var markerText = $"MCP_MARKER:{marker}:{value}";
                var started = 0;
                var completed = 0;
                using var sub = session.On<SessionEvent>(evt =>
                {
                    switch (evt)
                    {
                        case ToolExecutionStartEvent:
                            Interlocked.Increment(ref started);
                            break;
                        case ToolExecutionCompleteEvent:
                            Interlocked.Increment(ref completed);
                            break;
                    }
                });
                var result = await session.SendAndWaitAsync(
                    new MessageOptions
                    {
                        Prompt = $"Use emit_marker with {{\"value\":\"{value}\"}} now.\n"
                            + $"Final answer must include {contract} and {markerText}."
                    },
                    TimeSpan.FromMinutes(3),
                    ct).ConfigureAwait(false);
                var content = result?.Data?.Content;
                var contractOk = content?.Contains(contract, StringComparison.Ordinal) == true
                    && content?.Contains(markerText, StringComparison.Ordinal) == true;
                return (started > 0 && completed > 0, contractOk, content);
            }

            const string sysPrompt = "You are Lumi's session-reap harness. You have an MCP tool named "
                + "emit_marker available through the Copilot SDK MCP integration. When asked, call it "
                + "with the requested value and include the contract token and exact MCP marker text in "
                + "your final answer.";

            CreateSessionOptions BuildCreateConfig() => SessionConfigBuilder.Build(
                systemPrompt: sysPrompt,
                model: model, workingDirectory: root, mcpPlan: mcpPlan, skillDirectories: null, customAgents: null,
                tools: null, reasoningEffort: null, userInputHandler: null,
                onPermission: null, hooks: null);

            ResumeSessionOptions BuildResumeConfig() => SessionConfigBuilder.BuildForResume(
                systemPrompt: sysPrompt,
                model: model, workingDirectory: root, mcpPlan: mcpPlan, skillDirectories: null, customAgents: null,
                tools: null, reasoningEffort: null, userInputHandler: null,
                onPermission: null, hooks: null);

            // ---------- Part A: ReleaseSessionAsync reaps the live MCP subprocess ----------
            Console.WriteLine("== Part A: ReleaseSessionAsync reaps the live MCP subprocess ==");
            var sessionA = await copilotService.CreateSessionAsync(BuildCreateConfig(), ct).ConfigureAwait(false);
            createdSessionIds.Add(sessionA.SessionId);
            var turnA = await RunToolTurnAsync(sessionA, "REAP_A", "LUMI_REAP_A_OK").ConfigureAwait(false);
            var aliveAfterA = AliveStartPids();
            var pidA = aliveAfterA.Length > 0 ? aliveAfterA[^1] : -1;
            var mcpAliveBeforeRelease = pidA > 0;
            Console.WriteLine($"Part A tool ok: {turnA.toolOk}, contract ok: {turnA.contractOk}");
            Console.WriteLine($"Part A MCP subprocess PID: {pidA}, alive before release: {mcpAliveBeforeRelease}");

            await copilotService.ReleaseSessionAsync(sessionA).WaitAsync(ct).ConfigureAwait(false);
            var mcpReaped = pidA > 0 && WaitForProcessExit(pidA, TimeSpan.FromSeconds(20));
            Console.WriteLine($"Part A MCP subprocess exited after ReleaseSessionAsync: {mcpReaped}");
            var reapPassed = turnA.toolOk && turnA.contractOk && mcpAliveBeforeRelease && mcpReaped;

            // ---------- Part B: fire release (registers destroy) + resume the SAME id ----------
            Console.WriteLine("== Part B: fire ReleaseSessionAsync then resume the same id (destroy-before-resume gate) ==");
            var sessionB = await copilotService.CreateSessionAsync(BuildCreateConfig(), ct).ConfigureAwait(false);
            var idB = sessionB.SessionId;
            createdSessionIds.Add(idB);
            var turnB1 = await RunToolTurnAsync(sessionB, "REAP_B", "LUMI_REAP_B_OK").ConfigureAwait(false);
            var aliveAfterCreateB = AliveStartPids();
            var pidB1 = aliveAfterCreateB.Length > 0 ? aliveAfterCreateB[^1] : -1;
            Console.WriteLine($"Part B create tool ok: {turnB1.toolOk}, contract ok: {turnB1.contractOk}, MCP PID: {pidB1}");

            // Fire the release WITHOUT awaiting: this registers the in-flight destroy for idB in the
            // shared CopilotService registry (synchronously, before this call returns). NOTE: the
            // *deterministic* proof that ResumeSessionAsync BLOCKS on an in-flight release of the same
            // id is the unit test ResumeGate_WaitsForInFlightReleaseOfSameSessionId (a
            // TaskCompletionSource holds the release open and asserts the gate does not complete until
            // it settles). This part is the real-process complement: it proves the whole path works end
            // to end against real sessions + real MCP subprocesses under realistic timing. We record
            // whether the release was still in flight when resume began so a run shows when the gate
            // actually had to wait (informational only — real destroy timing is not deterministic).
            var releaseTaskB = copilotService.ReleaseSessionAsync(sessionB);
            var releaseStillInFlightAtResume = !releaseTaskB.IsCompleted;
            Console.WriteLine($"Part B release still in-flight when resume began: {releaseStillInFlightAtResume}");

            // Immediately resume the SAME id. The CopilotService gate must wait for any in-flight
            // destroy of this id to finish before handing back the resumed session.
            var resumed = await copilotService.ResumeSessionAsync(idB, BuildResumeConfig(), ct).ConfigureAwait(false);

            // The resumed session must be fully live end-to-end: its MCP tool must work.
            var turnB2 = await RunToolTurnAsync(resumed, "RESUME_B", "LUMI_RESUME_B_OK").ConfigureAwait(false);

            await releaseTaskB.WaitAsync(ct).ConfigureAwait(false); // ensure the fired destroy has settled
            var oldMcpReaped = pidB1 > 0 && WaitForProcessExit(pidB1, TimeSpan.FromSeconds(20));
            var aliveAfterResume = AliveStartPids();
            var pidB2 = aliveAfterResume.FirstOrDefault(p => p != pidB1);
            var newMcpSpawned = pidB2 > 0 && pidB2 != pidB1;
            Console.WriteLine($"Part B resumed tool ok: {turnB2.toolOk}, contract ok: {turnB2.contractOk}");
            Console.WriteLine($"Part B old MCP {pidB1} reaped: {oldMcpReaped}; resumed MCP PID: {pidB2} (new: {newMcpSpawned})");

            await copilotService.DisposeAndDeleteSessionAsync(resumed).WaitAsync(ct).ConfigureAwait(false);
            createdSessionIds.Remove(idB);

            var resumePassed = turnB1.toolOk && turnB2.toolOk && turnB2.contractOk && oldMcpReaped && newMcpSpawned;

            // ---------- Part C: one-session MRU cache keeps only the newest idle runtime warm ----------
            Console.WriteLine("== Part C: idle session cache keeps one warm runtime and reaps the previous one ==");
            var chatC1 = new Chat { Title = "Warm C1" };
            var chatC2 = new Chat { Title = "Warm C2" };
            var storeData = new DataStore(new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false },
                Chats = [chatC1, chatC2]
            });
            using var registry = new ChatSurfaceRegistry();
            using var sessionStore = new ChatSessionStore(
                storeData,
                copilotService,
                registry,
                static (surface, loadedChat) =>
                {
                    surface.CurrentChat = loadedChat;
                    return Task.CompletedTask;
                },
                maxIdleCachedSurfaces: 8,
                maxWarmIdleSessions: 1);

            void AttachSession(ChatViewModel surface, Chat chat, CopilotSession session)
            {
                var cache = (Dictionary<Guid, IAgentSession>)typeof(ChatViewModel)
                    .GetField("_sessionCache", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(surface)!;
                cache[chat.Id] = copilotService.AttachSession(session);
                typeof(ChatViewModel)
                    .GetField("_activeSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(surface, cache[chat.Id]);
            }

            async Task<(ChatViewModel surface, CopilotSession session, int pid)> CreateWarmSessionAsync(Chat chat)
            {
                var before = AliveStartPids().ToHashSet();
                var session = await copilotService.CreateSessionAsync(BuildCreateConfig(), ct).ConfigureAwait(false);
                chat.CopilotSessionId = session.SessionId;
                createdSessionIds.Add(session.SessionId);
                using var settleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                settleCts.CancelAfter(TimeSpan.FromSeconds(30));
                while (true)
                {
                    var list = await session.Rpc.Mcp.ListAsync(settleCts.Token).ConfigureAwait(false);
                    if (list.Servers.Any(reported => string.Equals(reported.Name, serverName, StringComparison.Ordinal)))
                        break;
                    await Task.Delay(100, settleCts.Token).ConfigureAwait(false);
                }

                var surface = await sessionStore.AcquireChatAsync(chat).ConfigureAwait(false);
                AttachSession(surface, chat, session);
                return (surface, session, AliveStartPids().FirstOrDefault(pid => !before.Contains(pid)));
            }

            async Task<bool> CanListMcpAsync(CopilotSession session)
            {
                try
                {
                    await session.Rpc.Mcp.ListAsync(ct).ConfigureAwait(false);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            var c1 = await CreateWarmSessionAsync(chatC1).ConfigureAwait(false);
            sessionStore.Release(c1.surface);
            await Task.Delay(500, ct).ConfigureAwait(false);
            var c1StayedWarm = c1.pid > 0
                && IsProcessAlive(c1.pid)
                && await CanListMcpAsync(c1.session).ConfigureAwait(false);

            var c2 = await CreateWarmSessionAsync(chatC2).ConfigureAwait(false);
            var c1StayedWarmWhileC2Hosted = c1.pid > 0
                && IsProcessAlive(c1.pid)
                && await CanListMcpAsync(c1.session).ConfigureAwait(false);
            sessionStore.Release(c2.surface);
            var c1ReapedWhenC2BecameWarm = c1.pid > 0 && WaitForProcessExit(c1.pid, TimeSpan.FromSeconds(20));
            await Task.Delay(500, ct).ConfigureAwait(false);
            var c2StayedWarm = c2.pid > 0
                && IsProcessAlive(c2.pid)
                && await CanListMcpAsync(c2.session).ConfigureAwait(false);
            Console.WriteLine(
                $"Part C C1 PID {c1.pid} initially warm: {c1StayedWarm}; "
                + $"still warm while C2 hosted: {c1StayedWarmWhileC2Hosted}; "
                + $"reaped after C2 release: {c1ReapedWhenC2BecameWarm}; "
                + $"C2 PID {c2.pid} warm: {c2StayedWarm}");

            sessionStore.Dispose();
            var c2ReapedOnStoreDispose = c2.pid > 0 && WaitForProcessExit(c2.pid, TimeSpan.FromSeconds(20));
            Console.WriteLine($"Part C C2 reaped when store disposed: {c2ReapedOnStoreDispose}");
            foreach (var id in new[] { chatC1.CopilotSessionId, chatC2.CopilotSessionId }.OfType<string>())
            {
                try { await copilotService.DeleteSessionAsync(id, ct).ConfigureAwait(false); }
                catch { }
                createdSessionIds.Remove(id);
            }

            var warmCachePassed = c1StayedWarm
                && c1StayedWarmWhileC2Hosted
                && c1ReapedWhenC2BecameWarm
                && c2StayedWarm
                && c2ReapedOnStoreDispose;

            if (reapPassed && resumePassed && warmCachePassed)
            {
                Console.WriteLine("PASS: session-reap, destroy-before-resume, and bounded warm-cache validation completed against real sessions and MCP subprocesses.");
                return 0;
            }

            Console.Error.WriteLine("FAIL: session-reap validation did not satisfy the contract.");
            if (!reapPassed)
            {
                if (!turnA.toolOk) Console.Error.WriteLine("- Part A tool lifecycle events were not observed.");
                if (!turnA.contractOk) Console.Error.WriteLine("- Part A final response did not include the contract/marker.");
                if (!mcpAliveBeforeRelease) Console.Error.WriteLine("- Part A MCP subprocess was not observed alive before release.");
                if (!mcpReaped) Console.Error.WriteLine("- Part A MCP subprocess was NOT reaped after ReleaseSessionAsync (leak).");
            }
            if (!resumePassed)
            {
                if (!turnB1.toolOk) Console.Error.WriteLine("- Part B create tool lifecycle events were not observed.");
                if (!turnB2.toolOk || !turnB2.contractOk) Console.Error.WriteLine("- Part B resumed session tool call did not succeed (possible over-destroy of the resumed session).");
                if (!oldMcpReaped) Console.Error.WriteLine("- Part B original MCP subprocess was NOT reaped (leak).");
                if (!newMcpSpawned) Console.Error.WriteLine("- Part B resumed session did not spawn a fresh MCP subprocess.");
            }
            if (!warmCachePassed)
            {
                if (!c1StayedWarm) Console.Error.WriteLine("- Part C first idle session did not remain warm.");
                if (!c1StayedWarmWhileC2Hosted) Console.Error.WriteLine("- Part C first idle session was disrupted while the second chat remained hosted.");
                if (!c1ReapedWhenC2BecameWarm) Console.Error.WriteLine("- Part C previous warm MCP was not reaped when the next idle session replaced it.");
                if (!c2StayedWarm) Console.Error.WriteLine("- Part C newest idle session did not remain warm.");
                if (!c2ReapedOnStoreDispose) Console.Error.WriteLine("- Part C newest warm MCP was not reaped when the store disposed.");
            }
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FAIL: session-reap harness threw: {ex}");
            return 1;
        }
        finally
        {
            foreach (var id in createdSessionIds)
            {
                try { await copilotService.DeleteSessionAsync(id, ct).ConfigureAwait(false); }
                catch { }
            }
            try { Directory.Delete(root, recursive: true); }
            catch { }
        }
    }

    private static string EnsureFixtureDirectory()
    {
        var path = Path.Combine(DataStore.AppDirectory, "debug-fixtures");
        Directory.CreateDirectory(path);
        return path;
    }
}
#endif
