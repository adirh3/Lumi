using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// The phone's new chat as the PC's launchpad projects it: For you follows the project the chat starts in, each tab
/// holds its starters, and a starter fills the composer with its blanks. The starters row lights the most specific
/// starter that fits the draft, shows a draft none fits dashed with a pin, fits the screen and gathers the rest into a
/// stack whose speed dial rises above it; the starters' sheets and the new starter sheet ask the PC over the real wire,
/// naming a starter on the default model without a model. A PC from before the launchpad keeps its three setups.
/// </summary>
public sealed class MobileLaunchpadTests
{
    private static readonly Guid LumiId = Guid.NewGuid();
    private static readonly Guid TravelId = Guid.NewGuid();
    private static readonly Guid AgentId = Guid.NewGuid();
    private static readonly Guid WaitingChatId = Guid.NewGuid();

    /// <summary>
    /// A starter as the PC projects it. One on the default model (no <paramref name="model"/>) starts with the default
    /// model now, Model A with High effort, which the phone never names back. A kept one has an id of its own, which
    /// changes to what it starts with keep (<paramref name="id"/>, else its name's).
    /// </summary>
    internal static RemoteChatSetup Starter(
        string title, Guid? projectId = null, Guid? agentId = null, bool worktree = false, string? model = null,
        string? effort = null, bool kept = false, string? icon = null, string? note = null, string? id = null)
    {
        var place = projectId == LumiId ? "Lumi" : projectId == TravelId ? "Travel" : agentId is not null ? "Coding Lumi" : "Just chat";
        var isDefault = model is null;
        var startEffort = isDefault ? "high" : effort;
        return new RemoteChatSetup
        {
            Id = id ?? (kept ? $"kept:{title}" : $"{projectId:N}:{agentId:N}:{worktree}:{model}:{effort}"),
            Title = title,
            PlaceTitle = place,
            Description = place,
            Glyph = projectId is not null ? place[..1] : agentId is not null ? "⚡" : "✦",
            ProjectId = projectId,
            ProjectName = projectId is null ? null : place,
            AgentId = agentId,
            AgentName = agentId is null ? null : "Coding Lumi",
            AgentGlyph = agentId is null ? null : "⚡",
            UseWorktree = worktree,
            Model = model ?? "model-a",
            Effort = startEffort,
            Quality = startEffort is null ? null : char.ToUpperInvariant(startEffort[0]) + startEffort[1..],
            IsDefaultModel = isDefault,
            IsKept = kept,
            CanHide = !kept && (projectId is not null || agentId is not null),
            Icon = icon,
            Note = note,
            CanUseWorktree = projectId == LumiId
        };
    }

    /// <summary>
    /// Two kept starters (UI dev on Model B, Fixes on the default model, both Lumi in a worktree), then the places the
    /// user starts in: Lumi in its folder, Just chat and Coding Lumi.
    /// </summary>
    internal static RemoteNewChatExperience Experience() => new()
    {
        Greeting = "Good morning, Adir",
        Brief = "You're all caught up.",
        SetupsTitle = "Start with",
        DefaultModel = "Model A",
        StarterIcons = ["layers", "bug", "lightbulb"],
        Setups =
        [
            Starter("UI dev", LumiId, worktree: true, model: "model-b", effort: "high", kept: true, icon: "layers"),
            Starter("Fixes", LumiId, worktree: true, kept: true, icon: "bug"),
            Starter("Lumi", LumiId, note: "28 of your chats in the last 30 days."),
            Starter("Just chat", note: "21 of your chats in the last 30 days."),
            Starter("Coding Lumi", agentId: AgentId)
        ],
        Starters = [new() { Glyph = "🌙", Label = "Recap my day", Prompt = "Recap my day." }],
        Tabs =
        [
            new()
            {
                Id = "plan", Title = "Plan",
                Starters =
                [
                    new() { Id = "plan.trip", Icon = "globe", Label = "Plan a trip to [where?]", Prompt = "Plan a trip to [where?] in [when?]" },
                    new() { Id = "plan.meals", Icon = "checklist", Label = "Plan meals for the week", Prompt = "Plan meals for the week" }
                ]
            }
        ],
        Scopes =
        [
            new()
            {
                Subtitle = "What would you like to start?",
                ForYou = [new() { Id = "write.email", Icon = "mail", Label = "Write an email to [who]", Prompt = "Write an email to [who] about [what]" }]
            },
            new()
            {
                ProjectId = LumiId, Subtitle = "Lumi 1.0.2 is ready to publish.",
                ForYou = [new() { Icon = "bookmark", Label = "Publish Lumi 1.0.2", Prompt = "Publish Lumi 1.0.2", Reason = "From Lumi's brief" }]
            }
        ],
        Places =
        [
            new() { Id = TravelId, IsProject = true, Title = "Travel", Hint = "2h ago", Setup = Starter("Travel", TravelId) },
            new() { Id = AgentId, Title = "Coding Lumi", Hint = "40m ago", Setup = Starter("Coding Lumi", agentId: AgentId) }
        ],
        Labels = new()
        {
            ForYou = "For you", NewStarter = "New starter", DraftSetup = "This chat's setup", Keep = "Keep",
            DefaultModel = "Default model", MoreStarters = "{0} more starters", MoreStarter = "1 more starter",
            Customize = "Customize this starter"
        },
        NeedsYouCount = 1,
        NeedsYou = "1 chat needs you",
        NeedsYouChats =
        [
            new() { ChatId = WaitingChatId, Title = "Crash triage", IsWaiting = true, StateLabel = "Asked you something", Meta = "Fluent Search", TimeLabel = "2h ago" }
        ]
    };

    internal static RemoteLibrary Library() => new()
    {
        Projects =
        [
            new RemoteProject { Id = LumiId, Name = "Lumi", IsCodingProject = true },
            new RemoteProject { Id = TravelId, Name = "Travel" }
        ],
        Lumis = [new RemoteLumi { Id = AgentId, Name = "Coding Lumi", IconGlyph = "⚡" }]
    };

    internal static RemoteSettings Catalogs() => new()
    {
        PreferredModel = "model-a",
        AvailableModels = ["model-a", "model-b"],
        ModelDisplayNames = ["model-a=Model A", "model-b=Model B"],
        ModelReasoningEfforts = ["model-a=Low,High", "model-b=Low,High"]
    };

    private static MobileShellViewModel NewShell() => new(
        store: new MobileSettingsStore(Path.Combine(Path.GetTempPath(), "lumi-mobile-tests", Guid.NewGuid().ToString("N"))),
        post: action => action());

    private static MobileShellViewModel ShellWithLaunchpad()
    {
        var shell = NewShell();
        shell.Chat.ApplyLibraryCatalogs(Library());
        shell.Chat.ApplyCatalogs(Catalogs());
        shell.ApplyNewChatExperience(Experience());
        return shell;
    }

    [Fact]
    public async Task ForYouFollowsTheProjectTheChatStartsIn_AndEachTabHoldsItsStarters()
    {
        await using var shell = NewShell();
        shell.ApplyNewChatExperience(Experience());

        Assert.True(shell.Launchpad.IsSupported);
        Assert.True(shell.Launchpad.HasCategories);
        Assert.Equal(["for-you", "plan"], shell.Launchpad.Categories.Select(tab => tab.Id));
        Assert.Equal("For you", shell.Launchpad.Categories[0].Title);
        Assert.Same(shell.Launchpad.Categories[0], shell.Launchpad.SelectedCategory);
        Assert.Equal("Write an email to [who] about [what]", Assert.Single(shell.Launchpad.Suggestions).Prompt);
        Assert.Equal("What would you like to start?", shell.Launchpad.Subtitle);
        // Every tab's words as their capsules show them, for the room the starters keep.
        Assert.Equal(
            new[] { new[] { "Write an email to who" }, new[] { "Plan a trip to where?", "Plan meals for the week" } },
            shell.Launchpad.SuggestionTexts.Select(set => set.ToArray()));

        // In Lumi: Lumi's For you and the opening of its brief, its plans wearing the accent.
        shell.Chat.ProjectValue = LumiId.ToString();
        var plan = Assert.Single(shell.Launchpad.Suggestions);
        Assert.True(plan.IsFromBrief);
        Assert.Equal("bookmark", plan.IconKey);
        Assert.Equal("Lumi 1.0.2 is ready to publish.", shell.Launchpad.Subtitle);
        Assert.Equal(new[] { "Publish Lumi 1.0.2" }, shell.Launchpad.SuggestionTexts[0]);

        // A project the PC sent nothing for starts from no project's.
        shell.Chat.ProjectValue = Guid.NewGuid().ToString();
        Assert.Equal("write.email", Assert.Single(shell.Launchpad.Suggestions).Id);

        shell.Launchpad.SelectedCategory = shell.Launchpad.Categories[1];
        Assert.Equal(["plan.trip", "plan.meals"], shell.Launchpad.Suggestions.Select(starter => starter.Id));
        var trip = shell.Launchpad.Suggestions[0];
        Assert.Equal(["[where?]", "[when?]"], trip.Blanks);
        Assert.Equal("Plan a trip to where?", trip.AccessibleName);
        Assert.Equal([("Plan a trip to", false), ("where?", true)], trip.Parts.Select(part => (part.Text, part.IsBlank)));
        Assert.False(trip.IsFromBrief);

        // The PC sends the new chat again whenever its chats change: the open tab, and the rows it shows, stay.
        var starters = shell.Launchpad.Suggestions;
        var setups = shell.Launchpad.Setups;
        shell.ApplyNewChatExperience(Experience());
        Assert.Equal("plan", shell.Launchpad.SelectedCategory!.Id);
        Assert.Same(starters, shell.Launchpad.Suggestions);
        Assert.Same(setups, shell.Launchpad.Setups);
    }

    /// <summary>
    /// The lit starter is the most specific one that fits the draft: one on the default model fits whatever model the
    /// draft has, a chosen model counts more than a chosen effort, and a starter elsewhere never fits.
    /// </summary>
    [Fact]
    public async Task TheLitStarterIsTheMostSpecificThatFitsTheDraft()
    {
        await using var shell = ShellWithLaunchpad();
        var (uiDev, fixes, lumi, justChat) = (shell.Launchpad.Setups[0], shell.Launchpad.Setups[1], shell.Launchpad.Setups[2], shell.Launchpad.Setups[3]);

        // A new chat outside projects is Just chat, which starts with the default model whatever the draft's is.
        Assert.Same(justChat, shell.Launchpad.ActiveSetup);
        Assert.True(justChat.IsActive);
        Assert.True(justChat.ShowsMore);
        shell.Chat.Model = "model-b";
        Assert.Same(justChat, shell.Launchpad.ActiveSetup);

        // UI dev chose Model B and High: applied, it beats Fixes, the same place on the default model.
        uiDev.SelectCommand.Execute(null);
        Assert.Equal(LumiId.ToString(), shell.Chat.ProjectValue);
        Assert.True(shell.Chat.UseWorktree);
        Assert.Equal("model-b", shell.Chat.Model);
        Assert.Equal("High", shell.Chat.Quality);
        Assert.Same(uiDev, shell.Launchpad.ActiveSetup);
        Assert.True(uiDev.ShowsMore);
        Assert.False(fixes.IsActive);
        Assert.False(justChat.ShowsMore);

        // Another effort than UI dev's: Fixes, which leaves the model and effort to the chat, fits instead.
        shell.Chat.Quality = "Low";
        Assert.Same(fixes, shell.Launchpad.ActiveSetup);
        Assert.False(uiDev.IsActive);

        // In Lumi's folder rather than a worktree: Lumi, learned from where the user starts.
        shell.Chat.UseWorktree = false;
        Assert.Same(lumi, shell.Launchpad.ActiveSetup);
        Assert.False(shell.Launchpad.HasUnsavedDraft);
        Assert.Single(shell.Launchpad.Setups, setup => setup.IsActive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Starter_SwitchesAnActiveFilterOnlyBetweenProjectsAndRestoresTheDraft(bool projectless)
    {
        await using var shell = ShellWithLaunchpad();
        var travel = new ProjectPickViewModel { Id = TravelId, Name = "Travel" };
        shell.Projects.Add(travel);
        shell.SelectProjectCommand.Execute(travel);
        var starter = shell.Launchpad.Setups.Single(setup => setup.Title == (projectless ? "Just chat" : "UI dev"));

        starter.SelectCommand.Execute(null);

        Assert.Equal(projectless ? null : LumiId.ToString(), shell.Chat.ProjectValue);
        Assert.Equal(projectless ? TravelId : LumiId, shell.ChatList.ProjectFilterId);

        starter.SelectCommand.Execute(null);

        Assert.Equal(TravelId.ToString(), shell.Chat.ProjectValue);
        Assert.Equal(TravelId, shell.ChatList.ProjectFilterId);
    }

    /// <summary>
    /// A draft no starter fits (a project picked in the composer) shows where it starts, dashed, with a pin, and the new
    /// starter sheet starts from it: the starter's sheet for one not kept yet, its place among every place it can choose.
    /// A Copilot agent's draft is no place a starter holds.
    /// </summary>
    [Fact]
    public async Task ADraftNoStarterFitsShowsWhereItStartsDashedWithAPin()
    {
        await using var shell = ShellWithLaunchpad();
        Assert.False(shell.Launchpad.HasUnsavedDraft);

        // A project picked in the composer, named as soon as its name follows its id.
        shell.Chat.OpenContextPickerCommand.Execute("Project");
        shell.Chat.PickContextOptionCommand.Execute(shell.Chat.ContextOptions.Single(option => option.Name == "Travel"));
        Assert.Null(shell.Launchpad.ActiveSetup);
        Assert.DoesNotContain(shell.Launchpad.Setups, setup => setup.IsActive);
        Assert.True(shell.Launchpad.HasUnsavedDraft);
        Assert.True(shell.Launchpad.CanKeepDraft);
        Assert.Equal("Travel", shell.Launchpad.DraftPlace.Title);
        Assert.Equal("T", shell.Launchpad.DraftPlace.Badge.Initial);
        Assert.Equal("This chat's setup: Travel", shell.Launchpad.DraftAccessibleName);

        // Filled from the draft, on the default model, with no name yet.
        shell.Launchpad.OpenNewStarterCommand.Execute(null);
        Assert.True(shell.Launchpad.Editor.IsSheetOpen);
        Assert.True(shell.Launchpad.Editor.IsNew);
        Assert.True(shell.Launchpad.Editor.ShowsForm);
        Assert.False(shell.Launchpad.Editor.IsLearned);
        Assert.Equal("New starter", shell.Launchpad.Editor.SheetTitle);
        Assert.Equal("", shell.Launchpad.Editor.Name);
        Assert.Equal("Travel", shell.Launchpad.Editor.Starter.PlaceTitle);
        Assert.True(shell.Launchpad.Editor.Starter.IsDefaultModel);
        Assert.True(shell.Launchpad.Editor.Models[0].IsCurrent);

        // Its places: Just chat, the projects and the agents, its own checked. Back returns to its form, then closes it.
        shell.Launchpad.Editor.ChoosePlaceCommand.Execute(null);
        Assert.True(shell.Launchpad.Editor.IsChoosingPlace);
        Assert.False(shell.Launchpad.Editor.ShowsForm);
        Assert.Equal("Just chat", shell.Launchpad.Editor.JustChatPlace?.Title);
        Assert.False(shell.Launchpad.Editor.JustChatPlace!.IsCurrent);
        Assert.Equal(["Travel"], shell.Launchpad.Editor.PlaceProjects.Select(place => place.Title));
        Assert.True(shell.Launchpad.Editor.PlaceProjects.Single().IsCurrent);
        Assert.Equal(["Coding Lumi"], shell.Launchpad.Editor.PlaceAgents.Select(place => place.Title));
        shell.Launchpad.Editor.PlaceQuery = "COD";
        Assert.Null(shell.Launchpad.Editor.JustChatPlace);
        Assert.Empty(shell.Launchpad.Editor.PlaceProjects);
        Assert.Single(shell.Launchpad.Editor.PlaceAgents);
        shell.Launchpad.Editor.PlaceQuery = "nothing like it";
        Assert.True(shell.Launchpad.Editor.HasNoPlaceMatch);
        shell.GoBackCommand.Execute(null);
        Assert.True(shell.Launchpad.Editor.IsSheetOpen);
        Assert.False(shell.Launchpad.Editor.IsChoosingPlace);
        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Launchpad.Editor.IsSheetOpen);
        Assert.False(shell.Launchpad.Editor.IsNew);

        // A starter picked on the row takes the dashed chip's place.
        shell.Launchpad.Setups[3].SelectCommand.Execute(null);
        Assert.False(shell.Launchpad.HasUnsavedDraft);
        Assert.False(shell.Launchpad.CanKeepDraft);

        // A Copilot agent (one without a Lumi agent's id) lights nothing and offers nothing to keep.
        shell.Chat.AgentName = "Explore";
        Assert.Null(shell.Chat.AgentValue);
        Assert.Null(shell.Launchpad.ActiveSetup);
        Assert.False(shell.Launchpad.HasUnsavedDraft);
        Assert.False(shell.Launchpad.CanKeepDraft);
    }

    /// <summary>
    /// The row shows the starters that fit the screen, in order, and the lit one always, in the last place shown; the rest
    /// gather into the stack (its count and first three badges). With room for all, a round + takes the stack's place.
    /// </summary>
    [Fact]
    public async Task TheRowShowsWhatFits_TheLitStarterInALearnedOnesPlace_AndTheRestInTheStack()
    {
        await using var shell = ShellWithLaunchpad();
        var setups = shell.Launchpad.Setups;
        Assert.Same(setups[3], shell.Launchpad.ActiveSetup);
        Assert.All(setups, setup => Assert.True(setup.IsInRow));
        Assert.True(shell.Launchpad.ShowsNewStarterButton);

        // UI dev, Fixes and Lumi fill what the stack leaves. Just chat is lit, but even in Lumi's place it has no room beside
        // the kept starters, which never leave the row for it: it stays in the stack, which wears its light.
        shell.Launchpad.FitRow([100, 100, 100, 120, 100], available: 400, draftWidth: 70, newStarterWidth: 56, stackWidth: 90);
        Assert.Equal([true, true, true, false, false], setups.Select(setup => setup.IsInRow));
        Assert.True(shell.Launchpad.IsOverflowActive);
        Assert.Equal(2, shell.Launchpad.OverflowCount);
        Assert.Equal("+2", shell.Launchpad.OverflowLabel);
        Assert.Equal("2 more starters", shell.Launchpad.OverflowAccessibleName);
        Assert.Equal([setups[3], setups[4]], shell.Launchpad.Overflow);
        Assert.Equal([setups[3].Badge, setups[4].Badge], shell.Launchpad.OverflowPreview);
        Assert.False(shell.Launchpad.ShowsNewStarterButton);

        // With a little more room it takes the place of Lumi, the last learned starter shown.
        shell.Launchpad.FitRow([100, 100, 100, 120, 100], available: 410, draftWidth: 70, newStarterWidth: 56, stackWidth: 90);
        Assert.Equal([true, true, false, true, false], setups.Select(setup => setup.IsInRow));
        Assert.False(shell.Launchpad.IsOverflowActive);
        Assert.Equal([setups[2], setups[4]], shell.Launchpad.Overflow);

        // Room for all, the new starter + included: no stack.
        shell.Launchpad.FitRow([100, 100, 100, 120, 100], available: 600, draftWidth: 70, newStarterWidth: 56, stackWidth: 90);
        Assert.All(setups, setup => Assert.True(setup.IsInRow));
        Assert.Equal(0, shell.Launchpad.OverflowCount);
        Assert.Empty(shell.Launchpad.Overflow);
        Assert.False(shell.Launchpad.IsOverflowActive);
        Assert.True(shell.Launchpad.ShowsNewStarterButton);

        // The draft's dashed chip takes room of its own while no starter fits the draft: the same width no longer holds all.
        shell.Chat.ProjectValue = TravelId.ToString();
        shell.Chat.ProjectName = "Travel";
        Assert.True(shell.Launchpad.HasUnsavedDraft);
        shell.Launchpad.FitRow([100, 100, 100, 120, 100], available: 600, draftWidth: 70, newStarterWidth: 56, stackWidth: 90);
        Assert.Equal([true, true, true, true, false], setups.Select(setup => setup.IsInRow));
        Assert.Equal(1, shell.Launchpad.OverflowCount);

        // A refresh keeps the place each starter had until the row is fitted again.
        var refreshed = Experience();
        refreshed.Setups[0].Title = "UI work";
        shell.ApplyNewChatExperience(refreshed);
        Assert.NotSame(setups, shell.Launchpad.Setups);
        Assert.Equal([true, true, true, true, false], shell.Launchpad.Setups.Select(setup => setup.IsInRow));
        Assert.Equal(1, shell.Launchpad.OverflowCount);
        Assert.Same(shell.Launchpad.Setups[4], Assert.Single(shell.Launchpad.Overflow));
    }

    /// <summary>
    /// The stack's speed dial rises with the starters the row has no room for and folds back: a starter picked from it
    /// starts the draft there, Back folds it, and so do the welcome giving way and a row with room for all.
    /// </summary>
    [Fact]
    public async Task TheStacksSpeedDialRisesAndFolds()
    {
        await using var shell = ShellWithLaunchpad();
        var setups = shell.Launchpad.Setups;

        // Without a stack there is nothing to rise.
        shell.Launchpad.ToggleDialCommand.Execute(null);
        Assert.False(shell.Launchpad.IsDialOpen);

        shell.Launchpad.FitRow([100, 100, 100, 120, 100], available: 400, draftWidth: 0, newStarterWidth: 56, stackWidth: 90);
        shell.Launchpad.ToggleDialCommand.Execute(null);
        Assert.True(shell.Launchpad.IsDialOpen);
        Assert.True(shell.CanGoBack);
        Assert.False(shell.CanDragDrawer);
        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Launchpad.IsDialOpen);

        // The stack folds what it raised.
        shell.Launchpad.ToggleDialCommand.Execute(null);
        shell.Launchpad.ToggleDialCommand.Execute(null);
        Assert.False(shell.Launchpad.IsDialOpen);

        // A starter from the dial starts the draft there and folds it; lit, it takes the place of the last learned one shown.
        shell.Launchpad.ToggleDialCommand.Execute(null);
        var coding = Assert.Single(shell.Launchpad.Overflow, setup => setup.Title == "Coding Lumi");
        coding.SelectCommand.Execute(null);
        Assert.False(shell.Launchpad.IsDialOpen);
        Assert.Same(coding, shell.Launchpad.ActiveSetup);
        shell.Launchpad.FitRow([100, 100, 100, 120, 100], available: 400, draftWidth: 0, newStarterWidth: 56, stackWidth: 90);
        Assert.True(coding.IsInRow);
        Assert.False(setups[2].IsInRow);
        Assert.DoesNotContain(coding, shell.Launchpad.Overflow);
        Assert.False(shell.Launchpad.IsOverflowActive);

        // Opening a starter's sheet from the dial folds it.
        shell.Launchpad.ToggleDialCommand.Execute(null);
        shell.Launchpad.Overflow[0].EditCommand.Execute(null);
        Assert.False(shell.Launchpad.IsDialOpen);
        Assert.True(shell.Launchpad.Editor.IsSheetOpen);
        shell.GoBackCommand.Execute(null);

        // The welcome giving way to the keyboard folds it.
        shell.Launchpad.ToggleDialCommand.Execute(null);
        shell.IsKeyboardOpen = true;
        Assert.False(shell.Launchpad.IsDialOpen);
        shell.IsKeyboardOpen = false;

        // So does a row with room for every starter.
        shell.Launchpad.ToggleDialCommand.Execute(null);
        shell.Launchpad.FitRow([100, 100, 100, 120, 100], available: 800, draftWidth: 0, newStarterWidth: 56, stackWidth: 90);
        Assert.False(shell.Launchpad.IsDialOpen);
        Assert.All(setups, setup => Assert.True(setup.IsInRow));
    }

    /// <summary>
    /// The draft's pin keeps the draft as its pickers name it (its model and the effort as the picker shows it). The new
    /// starter sheet sends nothing until Add, then names the starter whole as the sheet has it: its place and checkout,
    /// the model chosen for it with its effort (kept even should it be the default model now), its name and its icon. On
    /// the default model it names no model, so it follows the default.
    /// </summary>
    [Fact]
    public async Task TheDraftAndTheNewStarterAskThePcOverTheWire()
    {
        await using var host = Desktop();
        await using var shell = await PairAsync(host);

        // A starter fills the composer, hands the view its blanks, and tells the PC which one was picked.
        IReadOnlyList<string>? blanks = null;
        shell.Launchpad.StarterApplied += applied => blanks = applied;
        shell.Launchpad.Suggestions.Single().UseCommand.Execute(null);
        Assert.Equal("Write an email to [who] about [what]", shell.Chat.PromptText);
        Assert.Equal(["[who]", "[what]"], blanks);
        var used = await ReceivedAsync(host, RemoteProtocol.Actions.UseStarter);
        Assert.Equal("write.email", used.Get("id"));
        Assert.Null(used.Get("projectId"));

        // The dashed chip's pin: the draft as the composer has it.
        shell.Chat.OpenContextPickerCommand.Execute("Project");
        shell.Chat.PickContextOptionCommand.Execute(shell.Chat.ContextOptions.Single(option => option.Name == "Travel"));
        Assert.True(shell.Launchpad.HasUnsavedDraft);
        await shell.Launchpad.KeepDraftCommand.ExecuteAsync(null);
        var keep = await ReceivedAsync(host, RemoteProtocol.Actions.KeepSetup);
        Assert.Equal(TravelId, keep.GetGuid("projectId"));
        Assert.Null(keep.Get("agentId"));
        Assert.False(keep.GetBool("worktree"));
        Assert.Equal("model-a", keep.Get("model"));
        // Its quality as the picker shows it, empty for a model without efforts: either way, it names the draft.
        Assert.Equal(shell.Chat.Quality ?? "", keep.Get("quality"));
        Assert.Null(keep.Get("effort"));
        Assert.Null(keep.Get("name"));
        Assert.True(keep.GetBool("kept"));

        // The new starter sheet: Coding Lumi as its place, Model B at High chosen for it, an icon and a name.
        shell.Launchpad.OpenNewStarterCommand.Execute(null);
        shell.Launchpad.Editor.ChoosePlaceCommand.Execute(null);
        shell.Launchpad.Editor.PlaceAgents.Single().SelectCommand.Execute(null);
        Assert.False(shell.Launchpad.Editor.IsChoosingPlace);
        Assert.Equal("Coding Lumi", shell.Launchpad.Editor.Starter.PlaceTitle);
        Assert.False(shell.Launchpad.Editor.Starter.CanUseWorktree);
        shell.Launchpad.Editor.Models.Single(model => model.ModelId == "model-b").SelectCommand.Execute(null);
        Assert.Equal(["Low", "High"], shell.Launchpad.Editor.Qualities.Select(quality => quality.Title));
        shell.Launchpad.Editor.Qualities.Single(quality => quality.Title == "High").SelectCommand.Execute(null);
        Assert.True(shell.Launchpad.Editor.Qualities.Single(quality => quality.Title == "High").IsCurrent);
        shell.Launchpad.Editor.Icons.Single(icon => icon.Key == "bug").SelectCommand.Execute(null);
        Assert.Equal(LaunchpadBadge.OfIcon("bug"), shell.Launchpad.Editor.Badge);
        shell.Launchpad.Editor.Name = "  Agent work ";
        lock (host.ReceivedCommands)
            Assert.Single(host.ReceivedCommands, command => command.Action == RemoteProtocol.Actions.KeepSetup);
        await shell.Launchpad.Editor.AddCommand.ExecuteAsync(null);
        Assert.False(shell.Launchpad.Editor.IsSheetOpen);
        var added = await ReceivedAsync(host, RemoteProtocol.Actions.KeepSetup, skip: 1);
        Assert.Null(added.Get("projectId"));
        Assert.Equal(AgentId, added.GetGuid("agentId"));
        Assert.False(added.GetBool("worktree"));
        Assert.Equal("model-b", added.Get("model"));
        Assert.Equal("High", added.Get("quality"));
        Assert.True(added.GetBool("ownModel"));
        Assert.Equal("Agent work", added.Get("name"));
        Assert.Equal("bug", added.Get("icon"));
        Assert.True(added.GetBool("kept"));
        // Making a starter isn't starting there: the draft stays as it was.
        Assert.Equal(TravelId.ToString(), shell.Chat.ProjectValue);
        Assert.Equal("model-a", shell.Chat.Model);

        // On the default model, as the draft is, it names no model.
        shell.Launchpad.OpenNewStarterCommand.Execute(null);
        await shell.Launchpad.Editor.AddCommand.ExecuteAsync(null);
        var plain = await ReceivedAsync(host, RemoteProtocol.Actions.KeepSetup, skip: 2);
        Assert.Equal(TravelId, plain.GetGuid("projectId"));
        Assert.Null(plain.Get("model"));
        Assert.Null(plain.Get("ownModel"));
        Assert.Equal("", plain.Get("name"));
        Assert.Equal("", plain.Get("icon"));
    }

    /// <summary>
    /// A learned starter's sheet keeps it, renames it (keeping it, then focusing its name once the PC sends it back
    /// kept) or stops suggesting it, naming it without a model; Just chat can't be dismissed.
    /// </summary>
    [Fact]
    public async Task ALearnedStartersSheetKeepsRenamesOrHidesItOverTheWire()
    {
        await using var host = Desktop();
        await using var shell = await PairAsync(host);
        var focused = 0;
        shell.Launchpad.Editor.NameFocusRequested += () => focused++;

        var lumi = shell.Launchpad.Setups.Single(setup => setup.Title == "Lumi");
        lumi.EditCommand.Execute(null);
        Assert.True(shell.Launchpad.Editor.IsSheetOpen);
        Assert.Same(lumi, shell.Launchpad.Editor.Starter);
        Assert.False(lumi.IsKept);
        Assert.True(lumi.CanHide);
        Assert.Equal("28 of your chats in the last 30 days.", lumi.Note);
        Assert.Empty(shell.Launchpad.Editor.Models);

        shell.Launchpad.Editor.RenameCommand.Execute(null);
        Assert.True(shell.Launchpad.Editor.IsBusy);
        var keep = await ReceivedAsync(host, RemoteProtocol.Actions.KeepSetup);
        Assert.Equal(LumiId, keep.GetGuid("projectId"));
        Assert.False(keep.GetBool("worktree"));
        Assert.Null(keep.Get("model"));
        Assert.Null(keep.Get("effort"));
        Assert.True(keep.GetBool("kept"));

        // The PC sends the row with Lumi kept: the sheet shows it kept, with its name ready to type.
        var kept = Experience();
        kept.Setups[2] = Starter("Lumi", LumiId, kept: true);
        PcSends(host, shell, kept);
        Assert.False(shell.Launchpad.Editor.IsBusy);
        Assert.True(shell.Launchpad.Editor.Starter.IsKept);
        Assert.Equal(1, focused);
        Assert.Equal("Lumi", shell.Launchpad.Editor.Name);
        Assert.Equal(["Default model", "Model A", "Model B"], shell.Launchpad.Editor.Models.Select(model => model.Title));
        Assert.True(shell.Launchpad.Editor.Models[0].IsCurrent);
        Assert.Equal("Model A", shell.Launchpad.Editor.Models[0].Hint);

        // The name typed is kept as the sheet closes.
        shell.Launchpad.Editor.Name = "Research";
        shell.Launchpad.Editor.IsSheetOpen = false;
        var renamed = await ReceivedAsync(host, RemoteProtocol.Actions.RetuneSetup);
        Assert.Equal("Research", renamed.Get("toName"));
        Assert.Equal(LumiId, renamed.GetGuid("projectId"));
        Assert.Null(renamed.Get("model"));

        // Don't suggest: a learned place goes, named without a model; the sheet closes.
        shell.Launchpad.Setups.Single(setup => setup.Title == "Coding Lumi").EditCommand.Execute(null);
        await shell.Launchpad.Editor.HideCommand.ExecuteAsync(null);
        Assert.False(shell.Launchpad.Editor.IsSheetOpen);
        var hide = await ReceivedAsync(host, RemoteProtocol.Actions.HideSetup);
        Assert.Equal(AgentId, hide.GetGuid("agentId"));
        Assert.Null(hide.GetGuid("projectId"));
        Assert.Null(hide.Get("model"));
        kept.Setups.RemoveAt(4);
        PcSends(host, shell, kept);

        // Just chat is always there; Keep shows it kept, without taking the keyboard.
        shell.Launchpad.Setups.Single(setup => setup.Title == "Just chat").EditCommand.Execute(null);
        Assert.False(shell.Launchpad.Editor.Starter.CanHide);
        await shell.Launchpad.Editor.HideCommand.ExecuteAsync(null);
        Assert.True(shell.Launchpad.Editor.IsSheetOpen);
        shell.Launchpad.Editor.KeepCommand.Execute(null);
        var keptJustChat = await ReceivedAsync(host, RemoteProtocol.Actions.KeepSetup, skip: 1);
        Assert.Null(keptJustChat.Get("projectId"));
        Assert.Null(keptJustChat.Get("agentId"));
        Assert.Null(keptJustChat.Get("model"));
        Assert.True(keptJustChat.GetBool("kept"));
        kept.Setups[3] = Starter("Just chat", kept: true);
        PcSends(host, shell, kept);
        Assert.True(shell.Launchpad.Editor.Starter.IsKept);
        Assert.Equal(1, focused);
        lock (host.ReceivedCommands)
            Assert.Single(host.ReceivedCommands, command => command.Action == RemoteProtocol.Actions.HideSetup);
    }

    /// <summary>
    /// A kept starter's sheet changes its name, its icon, its model and its checkout, naming it whole each time: with its
    /// model and effort while it has a model of its own, without them on the default model. A change to what it starts
    /// with waits for the PC's row, and the sheet follows the starter it became.
    /// </summary>
    [Fact]
    public async Task AKeptStartersSheetChangesItOverTheWire()
    {
        await using var host = Desktop();
        await using var shell = await PairAsync(host);

        var uiDev = shell.Launchpad.Setups[0];
        uiDev.EditCommand.Execute(null);
        Assert.True(uiDev.IsKept);
        Assert.Equal("UI dev", shell.Launchpad.Editor.Name);
        Assert.Equal([null, "layers", "bug", "lightbulb"], shell.Launchpad.Editor.Icons.Select(icon => icon.Key));
        Assert.True(shell.Launchpad.Editor.Icons[0].Badge.HasInitial);
        Assert.Equal("Lumi", shell.Launchpad.Editor.Icons[0].AccessibleName);
        Assert.True(shell.Launchpad.Editor.Icons[1].IsCurrent);
        Assert.Equal(["Default model", "Model A", "Model B"], shell.Launchpad.Editor.Models.Select(model => model.Title));
        Assert.True(shell.Launchpad.Editor.Models[2].IsCurrent);
        Assert.True(shell.Launchpad.Editor.IsWorktree);

        // Its name, on Done; Done again sends nothing new. A kept starter is named by its id too.
        shell.Launchpad.Editor.Name = "UI work";
        shell.Launchpad.Editor.CommitNameCommand.Execute(null);
        shell.Launchpad.Editor.CommitNameCommand.Execute(null);
        var name = await ReceivedAsync(host, RemoteProtocol.Actions.RetuneSetup);
        Assert.Equal("UI work", name.Get("toName"));
        Assert.Equal("kept:UI dev", name.Get("id"));
        Assert.Equal(LumiId, name.GetGuid("projectId"));
        Assert.True(name.GetBool("worktree"));
        Assert.Equal("model-b", name.Get("model"));
        Assert.Equal("high", name.Get("effort"));

        // Its icon, then its place's badge back.
        shell.Launchpad.Editor.Icons[2].SelectCommand.Execute(null);
        Assert.True(shell.Launchpad.Editor.Icons[2].IsCurrent);
        Assert.False(shell.Launchpad.Editor.Icons[1].IsCurrent);
        var icon = await ReceivedAsync(host, RemoteProtocol.Actions.RetuneSetup, skip: 1);
        Assert.Equal("bug", icon.Get("toIcon"));
        Assert.Null(icon.Get("toName"));
        shell.Launchpad.Editor.Icons[0].SelectCommand.Execute(null);
        var badge = await ReceivedAsync(host, RemoteProtocol.Actions.RetuneSetup, skip: 2);
        Assert.Equal("", badge.Get("toIcon"));

        // The default model changes what it starts with: the sheet waits for the PC's row, taking nothing else meanwhile.
        shell.Launchpad.Editor.Models[0].SelectCommand.Execute(null);
        Assert.True(shell.Launchpad.Editor.IsBusy);
        Assert.True(shell.Launchpad.Editor.Models[0].IsCurrent);
        shell.Launchpad.Editor.Models[1].SelectCommand.Execute(null);
        var toDefault = await ReceivedAsync(host, RemoteProtocol.Actions.RetuneSetup, skip: 3);
        Assert.True(toDefault.GetBool("toDefaultModel"));
        Assert.Equal("model-b", toDefault.Get("model"));
        // Fixes, kept the same way now under a name of its own, stays; the sheet follows UI dev by its id.
        var onDefault = Experience();
        onDefault.Setups[0] = Starter("UI work", LumiId, worktree: true, kept: true, id: "kept:UI dev");
        PcSends(host, shell, onDefault);
        Assert.False(shell.Launchpad.Editor.IsBusy);
        Assert.True(shell.Launchpad.Editor.Starter.IsDefaultModel);
        Assert.Equal("UI work", shell.Launchpad.Editor.Starter.Title);
        Assert.Equal("UI work", shell.Launchpad.Editor.Name);
        Assert.True(shell.Launchpad.Editor.Models[0].IsCurrent);

        // On the default model it is named without one.
        shell.Launchpad.Editor.Models[2].SelectCommand.Execute(null);
        var toModel = await ReceivedAsync(host, RemoteProtocol.Actions.RetuneSetup, skip: 4);
        Assert.Equal("model-b", toModel.Get("toModel"));
        Assert.Null(toModel.Get("model"));
        Assert.Null(toModel.Get("effort"));
        var onModel = Experience();
        onModel.Setups[0] = Starter("UI work", LumiId, worktree: true, model: "model-b", effort: "high", kept: true, id: "kept:UI dev");
        PcSends(host, shell, onModel);
        Assert.False(shell.Launchpad.Editor.Starter.IsDefaultModel);
        Assert.True(shell.Launchpad.Editor.Models[2].IsCurrent);

        // Its checkout.
        shell.Launchpad.Editor.ToggleWorktreeCommand.Execute(null);
        var checkout = await ReceivedAsync(host, RemoteProtocol.Actions.RetuneSetup, skip: 5);
        Assert.False(checkout.GetBool("toWorktree"));
        Assert.True(checkout.GetBool("worktree"));
        Assert.Equal("model-b", checkout.Get("model"));
        Assert.Equal("high", checkout.Get("effort"));
        var local = Experience();
        local.Setups[0] = Starter("UI work", LumiId, model: "model-b", effort: "high", kept: true, id: "kept:UI dev");
        PcSends(host, shell, local);
        Assert.False(shell.Launchpad.Editor.IsBusy);
        Assert.False(shell.Launchpad.Editor.Starter.IsWorktree);
        Assert.False(shell.Launchpad.Editor.IsWorktree);

        // A refused change shows the starter as it still is, and says why in the chat.
        host.CommandResultFactory = _ => new RemoteCommandResult { Error = "That starter isn't on this computer." };
        shell.Launchpad.Editor.ToggleWorktreeCommand.Execute(null);
        await WaitUntilAsync(() => !shell.Launchpad.Editor.IsBusy && !shell.Launchpad.Editor.IsWorktree);
        Assert.Equal("That starter isn't on this computer.", shell.Chat.ErrorText);
        host.CommandResultFactory = null;

        // Remove lets it go, without keeping a name on the way out.
        shell.Launchpad.Editor.Name = "Never kept";
        await shell.Launchpad.Editor.RemoveCommand.ExecuteAsync(null);
        Assert.False(shell.Launchpad.Editor.IsSheetOpen);
        var remove = await ReceivedAsync(host, RemoteProtocol.Actions.KeepSetup);
        Assert.False(remove.GetBool("kept"));
        Assert.Equal("kept:UI dev", remove.Get("id"));
        Assert.False(remove.GetBool("worktree"));
        Assert.Equal("model-b", remove.Get("model"));
        Assert.Equal("high", remove.Get("effort"));
        lock (host.ReceivedCommands)
            Assert.Equal(7, host.ReceivedCommands.Count(command => command.Action == RemoteProtocol.Actions.RetuneSetup));
    }

    [Fact]
    public async Task ARefusalIsSaidInTheChatThatAsked()
    {
        await using var host = Desktop();
        await using var shell = await PairAsync(host);

        host.CommandResultFactory = _ => new RemoteCommandResult { Error = "That setup isn't available on this computer." };
        shell.Launchpad.Setups.Single(setup => setup.Title == "Coding Lumi").EditCommand.Execute(null);
        await shell.Launchpad.Editor.HideCommand.ExecuteAsync(null);
        Assert.Equal("That setup isn't available on this computer.", shell.Chat.ErrorText);

        // ...in that chat only: a refusal that arrives after the user opened another chat isn't said there.
        const string lateRefusal = "The PC refused after the user moved on.";
        using var answer = new ManualResetEventSlim();
        host.CommandResultFactory = command =>
        {
            if (command?.Action != RemoteProtocol.Actions.HideSetup)
                return new RemoteCommandResult { Ok = true, Message = "ok" };
            answer.Wait(TimeSpan.FromSeconds(10));
            return new RemoteCommandResult { Error = lateRefusal };
        };
        host.Transcript = new RemoteTranscript { ChatId = WaitingChatId, Title = "Crash triage" };
        shell.Launchpad.Setups.Single(setup => setup.Title == "Coding Lumi").EditCommand.Execute(null);
        var refused = shell.Launchpad.Editor.HideCommand.ExecuteAsync(null);
        await ReceivedAsync(host, RemoteProtocol.Actions.HideSetup, skip: 1);

        // What waits on the user opens.
        shell.OpenNeedsYouCommand.Execute(null);
        shell.Launchpad.NeedsYouItems.Single().OpenCommand.Execute(null);
        Assert.False(shell.IsNeedsYouSheetOpen);
        Assert.Equal(WaitingChatId, shell.ChatList.SelectedChatId);
        await WaitUntilAsync(() => shell.Chat.ChatId == WaitingChatId && !shell.Chat.IsLoading);
        answer.Set();
        await refused;
        Assert.NotEqual(lateRefusal, shell.Chat.ErrorText);
    }

    [Fact]
    public async Task AStartersSheetListsModelsAsThePicker_FusionOnce_WithItsTiersAsEfforts()
    {
        await using var host = Desktop();
        await using var shell = await PairAsync(host);
        var catalogs = Catalogs();
        catalogs.AvailableModels = ["model-a", "auto", "auto:balance", "auto:hydrafusion", "auto:hydrafusion-max"];
        catalogs.ModelDisplayNames =
        [
            "model-a=Model A", "auto=Auto", "auto:balance=Copilot Fusion Standard",
            "auto:hydrafusion=Copilot Fusion High", "auto:hydrafusion-max=Copilot Fusion Max"
        ];
        string[] tiers = ["auto:balance", "auto:hydrafusion", "auto:hydrafusion-max"];
        catalogs.ModelReasoningEfforts = ["model-a=Low,High", .. tiers.Select(static tier => $"{tier}=Standard,High,Max")];
        catalogs.ModelDefaults =
        [
            new RemoteModelDefaults { Model = "auto:balance", Quality = "Standard" },
            new RemoteModelDefaults { Model = "auto:hydrafusion", Quality = "High" },
            new RemoteModelDefaults { Model = "auto:hydrafusion-max", Quality = "Max" }
        ];
        // The picker lists Auto and the tiers as one row, with the tier as its effort, as the PC's picker does.
        catalogs.ModelOptions =
        [
            new RemoteModelOption { Model = "model-a", DisplayName = "Model A" },
            new RemoteModelOption { Model = "auto:balance", DisplayName = "Copilot Fusion", SelectionAliases = [.. tiers, "auto"] }
        ];
        var experience = Experience();
        experience.Setups[0] = Starter("UI dev", LumiId, worktree: true, model: "auto:hydrafusion", kept: true);
        catalogs.NewChat = experience;
        host.Snapshot.Settings = catalogs;
        shell.Chat.ApplyCatalogs(catalogs);
        PcSends(host, shell, experience);

        shell.Launchpad.Setups[0].EditCommand.Execute(null);
        Assert.Equal(["Default model", "Model A", "Copilot Fusion"], shell.Launchpad.Editor.Models.Select(model => model.Title));
        Assert.True(shell.Launchpad.Editor.Models[2].IsCurrent);
        Assert.Equal([("Standard", false), ("High", true), ("Max", false)],
            shell.Launchpad.Editor.Qualities.Select(quality => (quality.Title, quality.IsCurrent)));
        Assert.True(shell.Launchpad.Editor.HasQualities);

        // Max is Fusion's tier, asked of the Fusion row; the sheet waits for the PC's row to show it.
        shell.Launchpad.Editor.Qualities[2].SelectCommand.Execute(null);
        var tuned = await ReceivedAsync(host, RemoteProtocol.Actions.RetuneSetup);
        Assert.Equal(("auto:balance", "Max", "kept:UI dev"), (tuned.Get("toModel"), tuned.Get("toQuality"), tuned.Get("id")));
        Assert.True(shell.Launchpad.Editor.IsBusy);
        experience.Setups[0] = Starter("UI dev", LumiId, worktree: true, model: "auto:hydrafusion-max", kept: true);
        PcSends(host, shell, experience);
        Assert.False(shell.Launchpad.Editor.IsBusy);
        Assert.Equal("Max", shell.Launchpad.Editor.Qualities.Single(quality => quality.IsCurrent).Title);

        // On the default model it brings the default's effort, so there is none to pick.
        shell.Launchpad.Editor.Models[0].SelectCommand.Execute(null);
        Assert.False(shell.Launchpad.Editor.HasQualities);
    }

    [Fact]
    public async Task APcFromBeforeTheLaunchpadKeepsItsThreeSetupsAndStarters()
    {
        await using var shell = NewShell();
        shell.ApplyNewChatExperience(new RemoteNewChatExperience
        {
            Greeting = "Good evening, Adir",
            Brief = "1 new reply",
            SetupsTitle = "Start with",
            Setups = [.. Enumerable.Range(1, 4).Select(index => new RemoteChatSetup { Id = $"setup-{index}", Title = $"Project {index}", ProjectId = Guid.NewGuid() })],
            Starters =
            [
                new() { Glyph = "🌙", Label = "Recap my day", Prompt = "Recap my day." },
                new() { Glyph = "🗓️", Label = "Plan tomorrow", Prompt = "Help me plan tomorrow." }
            ]
        });

        Assert.False(shell.Launchpad.IsSupported);
        Assert.False(shell.Launchpad.HasCategories);
        Assert.True(shell.Launchpad.ShowsSetups);
        Assert.Equal(3, shell.Launchpad.Setups.Count);
        Assert.Equal("1 new reply", shell.Launchpad.Subtitle);
        Assert.Equal(["Recap my day.", "Help me plan tomorrow."], shell.Launchpad.Suggestions.Select(starter => starter.Prompt));
        Assert.All(shell.Launchpad.Suggestions, starter => Assert.True(starter.HasGlyph));

        // Nothing fits a plain draft, yet no dashed chip or + offers what the PC couldn't keep.
        Assert.Null(shell.Launchpad.ActiveSetup);
        Assert.False(shell.Launchpad.HasUnsavedDraft);
        Assert.False(shell.Launchpad.CanKeepDraft);
        Assert.False(shell.Launchpad.ShowsNewStarterButton);

        // Its setups apply as before, without a sheet the PC couldn't answer.
        shell.Launchpad.Setups[0].SelectCommand.Execute(null);
        Assert.True(shell.Launchpad.Setups[0].IsActive);
        Assert.False(shell.Launchpad.Setups[0].ShowsMore);
        shell.Launchpad.Setups[0].EditCommand.Execute(null);
        Assert.False(shell.Launchpad.Editor.IsSheetOpen);
        shell.Launchpad.OpenNewStarterCommand.Execute(null);
        Assert.False(shell.Launchpad.Editor.IsSheetOpen);

        // One that doesn't fit the screen still gathers into the stack.
        shell.Launchpad.FitRow([150, 150, 150], available: 340, draftWidth: 0, newStarterWidth: 56, stackWidth: 90);
        Assert.Equal([true, false, false], shell.Launchpad.Setups.Select(setup => setup.IsInRow));
        Assert.Equal(2, shell.Launchpad.OverflowCount);
    }

    [Fact]
    public async Task APcWithTheEarlierLaunchpad_KeepsItsThreeSetupsAndStartersToo()
    {
        await using var shell = NewShell();
        // The launchpad before starters: tabs, but no starter icons, and other words for the row.
        var experience = Experience();
        experience.StarterIcons = [];
        shell.ApplyNewChatExperience(experience);

        Assert.False(shell.Launchpad.IsSupported);
        Assert.False(shell.Launchpad.HasCategories);
        Assert.Equal(3, shell.Launchpad.Setups.Count);
        shell.Launchpad.Setups[0].EditCommand.Execute(null);
        Assert.False(shell.Launchpad.Editor.IsSheetOpen);
    }

    [Fact]
    public async Task EveryLaunchpadIconTheProtocolNamesIsDrawn()
    {
        Assert.Equal("lightbulb", RemoteProtocol.LaunchpadIcons[^1]);

        // Geometry needs the render platform, so the icons are checked inside a headless app.
        using var session = HeadlessMobileSession.Start();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            try
            {
                Assert.All(RemoteProtocol.LaunchpadIcons, key =>
                    Assert.True(LaunchpadIcons.Find(key) is not null, $"'{key}' has no icon."));
                Assert.Null(LaunchpadIcons.Find("not-an-icon"));
                Assert.NotNull(LaunchpadIcons.Of("not-an-icon"));
            }
            catch (Exception ex)
            {
                failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            }
            return Task.CompletedTask;
        }, CancellationToken.None);
        failure?.Throw();
    }

    private static FakeLumiDesktop Desktop()
    {
        var host = new FakeLumiDesktop
        {
            Snapshot = new RemoteSnapshot
            {
                Settings = new RemoteSettings
                {
                    PreferredModel = "model-a",
                    AvailableModels = ["model-a", "model-b"],
                    ModelDisplayNames = ["model-a=Model A", "model-b=Model B"],
                    ModelReasoningEfforts = ["model-a=Low,High", "model-b=Low,High"],
                    NewChat = Experience()
                },
                Library = Library()
            }
        };
        host.Start();
        return host;
    }

    private static async Task<MobileShellViewModel> PairAsync(FakeLumiDesktop host)
    {
        var shell = new MobileShellViewModel(
            new LumiRemoteClient("launchpad-test", "Test phone"),
            store: new MobileSettingsStore(Path.Combine(Path.GetTempPath(), "lumi-mobile-tests", Guid.NewGuid().ToString("N"))),
            post: action => action());
        shell.Connect.ManualAddress = host.BaseUrl;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount > 0 && shell.Launchpad.IsSupported);
        return shell;
    }

    /// <summary>The PC sends the row as it now is, and serves it from now on.</summary>
    private static void PcSends(FakeLumiDesktop host, MobileShellViewModel shell, RemoteNewChatExperience experience)
    {
        host.Snapshot.Settings.NewChat = experience;
        shell.ApplyNewChatExperience(experience);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(condition());
    }

    /// <summary>The PC's copy of a command the phone sent, once it arrives.</summary>
    private static async Task<RemoteCommand> ReceivedAsync(FakeLumiDesktop host, string action, int skip = 0)
    {
        RemoteCommand? found = null;
        await WaitUntilAsync(() =>
        {
            lock (host.ReceivedCommands)
                found = host.ReceivedCommands.Where(command => command.Action == action).Skip(skip).FirstOrDefault();
            return found is not null;
        });
        return found!;
    }
}
