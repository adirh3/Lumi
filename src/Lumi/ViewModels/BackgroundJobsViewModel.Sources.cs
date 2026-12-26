using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Services;
using Lumi.Services.Sources;

namespace Lumi.ViewModels;

/// <summary>A list a job can follow: a watchable operation on one of the user's accounts.</summary>
public sealed record SourceList(Guid ConnectionId, string Operation, string Label, SourceOperation Definition);

/// <summary>One of a list's inputs, as the user types it.</summary>
public sealed partial class SourceInputEditor(string name, SourceField definition, string text) : ObservableObject
{
    internal string Name => name;
    internal SourceField Definition => definition;
    public string Label => ToolDisplayHelper.FormatSnakeCaseToTitle(name) + (definition.Required ? " *" : "");
    public string? Hint => definition.Description;
    [ObservableProperty] private string _text = text;
}

/// <summary>One comparison an item has to pass, as a row of the filter.</summary>
public sealed partial class SourceConditionEditor : ObservableObject
{
    private readonly KeyValuePair<string, SourceField>[] _fields;

    internal SourceConditionEditor(SourceOperation list, SourceFilter? filter, Action<SourceConditionEditor> remove)
    {
        _fields = [.. list.Fields];
        RemoveCommand = new RelayCommand(() => remove(this));
        if (filter is null) return;
        _fieldIndex = Array.FindIndex(_fields, known => known.Key == filter.Field);
        _operatorIndex = Array.IndexOf(Operators, filter.Operator);
        _text = filter.Value.ToString() ?? "";
    }

    public IRelayCommand RemoveCommand { get; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FieldName), nameof(Comparison))] private int _fieldIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Comparison))] private int _operatorIndex;
    [ObservableProperty] private string _text = "";

    // A list box reports -1 while its choices are being replaced.
    private KeyValuePair<string, SourceField> Field => _fields[Math.Max(0, FieldIndex)];
    private string[] Operators => SourceFilter.Operators(Field.Value.Type, watch: true);
    public string[] Fields => [.. _fields.Select(known => ToolDisplayHelper.FormatSnakeCaseToTitle(known.Key))];
    public string[] Comparisons => [.. Operators.Select(name => name switch
    {
        "lessThan" => "<",
        "greaterThan" => ">",
        _ => Loc.Get("Sources_" + char.ToUpperInvariant(name[0]) + name[1..])
    })];

    /// <summary>Tells a screen reader what the comparison and the value beside it belong to.</summary>
    public string FieldName => Fields[Math.Max(0, FieldIndex)];
    public string Comparison => $"{FieldName} {Comparisons[Math.Max(0, OperatorIndex)]}";
    public string Hint => Field.Value.Type switch
    {
        "string" => Loc.Get("FieldLabel_Text"),
        "boolean" => "true / false",
        "datetime" => "2026-12-31",
        _ => "0"
    };

    partial void OnFieldIndexChanged(int value)
    {
        OnPropertyChanged(nameof(Comparisons));
        OnPropertyChanged(nameof(Hint));
        OperatorIndex = 0;
    }

    internal SourceFilter Build() => new(Field.Key, Operators[Math.Max(0, OperatorIndex)], Field.Value.Parse(Text));
}

/// <summary>One list a job follows, as the user edits it: which list, its inputs, and which of its changes matter.</summary>
public sealed partial class SourceFeedEditor : ObservableObject
{
    private readonly Action _edited;
    private (Guid Connection, string Operation)? _chosen;
    private SourceOperation? _shown;

    internal SourceFeedEditor(SourceList[] lists, SourceFeed? feed, Action<SourceFeedEditor> remove, Action edited)
    {
        _edited = edited;
        RemoveCommand = new RelayCommand(() => remove(this));
        _chosen = feed is null ? null : (feed.ConnectionId, feed.Operation);
        Offer(lists);
        if (feed is not null) Show(feed);
    }

    public IRelayCommand RemoveCommand { get; }
    public ObservableCollection<SourceConditionEditor> Conditions { get; } = [];
    [ObservableProperty] private SourceList[] _lists = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasList))] private SourceList? _list;
    [ObservableProperty] private SourceInputEditor[] _inputs = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasEventChoice))] private string[] _events = [];
    [ObservableProperty] private int _eventIndex;
    [ObservableProperty] private string _meaning = "";
    /// <summary>A rule the rows can't show, as JSON.</summary>
    [ObservableProperty] private string _rule = "";

    public bool HasList => List is not null;
    public bool HasEventChoice => Events.Length > 1;

    /// <summary>What the user entered, valid or not, to tell whether anything changed.</summary>
    internal string Key => string.Join('\0',
    [
        List?.ConnectionId.ToString(), List?.Operation, EventIndex.ToString(), Meaning, Rule, .. Inputs.Select(input => input.Text),
        .. Conditions.Select(condition => $"{condition.FieldIndex} {condition.OperatorIndex} {condition.Text}")
    ]);

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        _edited();
    }

    /// <summary>Follows the lists there are now. An editor whose list is gone waits for the user to choose another.</summary>
    internal void Offer(SourceList[] lists)
    {
        Lists = lists;
        List = lists.FirstOrDefault(list => _chosen is null || (list.ConnectionId, list.Operation) == _chosen);
    }

    partial void OnListChanged(SourceList? value)
    {
        if (value is null) return;
        _chosen = (value.ConnectionId, value.Operation);
        // The same list of another account takes the same inputs and filter.
        if (_shown == value.Definition) return;
        _shown = value.Definition;
        Show(feed: null);
    }

    private void Show(SourceFeed? feed)
    {
        if (_shown is not { } list) return;
        var args = feed?.Args is { } json ? JsonSerializer.Deserialize(json, SourceJson.Default.DictionaryStringJsonElement) : null;
        Inputs = [.. (list.Input ?? []).Select(input => Followed(new SourceInputEditor(input.Key, input.Value, args?.GetValueOrDefault(input.Key).ToString() ?? "")))];
        Events = [.. list.Events.Select(name => Loc.Get(name switch
        {
            "created" => "Sources_Created",
            "updated" => "Sources_Updated",
            _ => "Sources_Events"
        }))];
        EventIndex = Math.Max(0, Array.IndexOf(list.Events, feed?.Event));

        Conditions.Clear();
        (Meaning, Rule) = ("", "");
        if (feed?.Filter is not { } filter) return;
        try
        {
            var rule = SourceFilter.Parse(filter, list, watch: true)!;
            foreach (var part in rule.All ?? [rule])
            {
                if (part.Field is not null) Add(part);
                else Meaning = part.Semantic ?? "";
            }
            if (Filter() == filter) return;
        }
        catch (SourceException)
        {
            // The source changed since the job was saved. The rule stays readable, and saving says what is wrong with it.
        }
        Conditions.Clear();
        (Meaning, Rule) = ("", filter);
    }

    [RelayCommand]
    private void AddCondition() => Add(null);

    private void Add(SourceFilter? filter)
    {
        Conditions.Add(Followed(new SourceConditionEditor(_shown!, filter, condition =>
        {
            Conditions.Remove(condition);
            _edited();
        })));
        _edited();
    }

    private T Followed<T>(T part) where T : ObservableObject
    {
        part.PropertyChanged += (_, _) => _edited();
        return part;
    }

    internal SourceFeed Build()
    {
        if (List is not { } list) throw new SourceException(Loc.Get("Sources_Choose"));
        var args = Inputs.Where(input => input.Text.Trim().Length > 0).ToDictionary(input => input.Name, input => input.Definition.Parse(input.Text));
        return new(list.ConnectionId, list.Operation, list.Definition.Bind(args), list.Definition.Events[Math.Max(0, EventIndex)], Filter());
    }

    private string? Filter()
    {
        var parts = Conditions.Select(condition => condition.Build()).ToList();
        if (Meaning.Trim().Length > 0) parts.Add(new(Semantic: Meaning.Trim()));
        if (SourceFilter.Parse(Rule, _shown!, watch: true) is { } rule) parts.Add(rule);
        return parts.Count switch { 0 => null, 1 => parts[0].ToJson(), _ => new SourceFilter(All: [.. parts]).ToJson() };
    }
}

public partial class BackgroundJobsViewModel
{
    private SourceList[] _sourceLists = [];

    internal event Action? ManageSourcesRequested;

    public bool IsSourceTrigger => EditTriggerTypeIndex == 4;
    public bool ChecksWebsite => IsBrowserScriptTrigger || IsSourceTrigger;
    public bool EditUsesSourceTrigger
    {
        get => IsSourceTrigger;
        set { if (value) EditTriggerTypeIndex = 4; }
    }

    public ObservableCollection<SourceFeedEditor> SourceFeeds { get; } = [];
    public bool HasSourceLists => _sourceLists.Length > 0;
    [ObservableProperty] private string _sourcePreview = "";

    private string SourceKey => IsSourceTrigger ? string.Join('\n', SourceFeeds.Select(feed => feed.Key)) : "";

    /// <summary>Follows the accounts connected now, keeping what the user entered.</summary>
    internal void RefreshSources()
    {
        var catalog = _jobService.Sources.Catalog;
        SourceList[] lists = [.. from connection in catalog.Connections
            let source = catalog.Find(connection.Source)
            from operation in source.Watchable
            select new SourceList(connection.Id, operation.Key,
                $"{source.Name} · {connection.Account} · {SourceAbility.TitleOf(source, operation.Key)}" +
                (connection.NeedsSignIn ? $" · {Loc.Get("EasyConnect_FoundryReconnect")}" : ""), operation.Value)];
        if (lists.SequenceEqual(_sourceLists)) return;
        _sourceLists = lists;
        foreach (var feed in SourceFeeds) feed.Offer(lists);
        OnPropertyChanged(nameof(HasSourceLists));
    }

    private void ShowWatch(SourceWatch? watch)
    {
        SourceFeeds.Clear();
        foreach (var feed in watch?.Feeds ?? []) AddFeed(feed);
        if (SourceFeeds.Count == 0) AddFeed(null);
    }

    private void AddFeed(SourceFeed? feed)
    {
        SourceFeeds.Add(new(_sourceLists, feed, editor =>
        {
            SourceFeeds.Remove(editor);
            if (SourceFeeds.Count == 0) AddFeed(null);
            OnSourcesEdited();
        }, OnSourcesEdited));
        OnSourcesEdited();
    }

    private void OnSourcesEdited()
    {
        SourcePreview = "";
        UpdateDirtyState();
    }

    [RelayCommand]
    private void AddSourceFeed() => AddFeed(null);

    [RelayCommand]
    private void ManageSources() => ManageSourcesRequested?.Invoke();

    /// <summary>Starts a job for an account, from its page.</summary>
    internal void NewSourceJob(SourceConnection account)
    {
        NewJob();
        EditUsesSourceTrigger = true;
        ShowWatch(new(Guid.NewGuid(), [new(account.Id, _jobService.Sources.Catalog.Find(account.Source).Watchable.First().Key)]));
    }

    private bool TryBuildWatch(out SourceWatch? watch)
    {
        watch = null;
        try
        {
            if (IsSourceTrigger) watch = new(Guid.NewGuid(), [.. SourceFeeds.Select(feed => feed.Build())]);
            return true;
        }
        catch (SourceException ex)
        {
            ValidationMessage = ex.Message;
            return false;
        }
    }

    /// <summary>Shows what the job would find now. It doesn't change what the job has already seen.</summary>
    [RelayCommand]
    private async Task PreviewSources()
    {
        var key = SourceKey;
        var lines = new List<string>();
        try
        {
            foreach (var editor in SourceFeeds.ToArray())
            {
                var feed = editor.Build();
                var found = await _jobService.Sources.FindAsync(new(feed.ConnectionId, feed.Operation, feed.Args),
                    SourceFilter.Parse(feed.Filter, editor.List!.Definition, watch: true), show: 3, enough: 1, CancellationToken.None);
                lines.Add(found.Complete ? Loc.Get("Sources_Matches", found.Matched) : Loc.Get("Sources_PartialMatches", found.Matched, found.Read));
                lines.AddRange(found.Items.Select(match => match.Item.Fields.Values.Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()!).FirstOrDefault(text => text.Length > 0) ?? match.Item.Key));
            }
        }
        catch (SourceException ex)
        {
            lines.Add($"{Loc.Get("Sources_Failed")} {ex.Message}");
        }
        if (SourceKey == key) SourcePreview = string.Join('\n', lines);
    }
}
