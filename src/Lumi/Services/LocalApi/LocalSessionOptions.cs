using System.Security.Cryptography;
using System.Text;
using Lumi.Models;
using Lumi.ViewModels;

namespace Lumi.Services.LocalApi;

/// <summary>A session's picker snapshot. Resolve a sequence of dependent choices before touching the chat.</summary>
internal sealed class LocalSessionOptions(Chat chat, ChatViewModel? picker, AgentRuntimeRegistry runtimes)
{
    private readonly Dictionary<string, string> _models = (picker?.LocalModelsFor(chat) ?? [])
        .Distinct(StringComparer.Ordinal).ToDictionary(ModelValue, StringComparer.Ordinal);
    private string? _model = chat.LastModelUsed;
    private string? _effort = chat.LastReasoningEffortUsed;
    private string? _tier = chat.LastContextWindowTierUsed;
    private ChatRunOptions _mode = chat.LocalApiRunOptions;

    // Qualified Copilot selections contain the account identity. Only the desktop needs it to route a pick.
    private static string ModelValue(string selection) => CopilotAccountSelection.IsQualified(selection)
        ? "copilot:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(selection)))
        : selection;

    private bool SupportsModes => runtimes.ForModel(_model).Capabilities.HasRunOptions;

    public LocalConfigOption[] Describe()
    {
        var options = new List<LocalConfigOption>();
        if (_models.Count != 0)
        {
            var models = _models.Select(pair => new LocalConfigChoice(pair.Key,
                ChatViewModel.FormatModelDisplay(pair.Value) ?? pair.Key)).ToList();
            var current = _model is null ? "" : ModelValue(_model);
            if (!_models.ContainsKey(current))
            {
                current = "_current";
                models.Insert(0, new(current, "Current model"));
            }
            options.Add(new("model", "Model", "model", current, [.. models]));
        }

        if (picker is not null && !CopilotModelCatalog.IsAutoSelection(_model)
            && picker.GetQualityLevelsFor(_model) is { Length: > 0 } levels)
        {
            var efforts = levels.Select(level => new LocalConfigChoice(ModelSelectionHelper.DisplayToEffort(level)!, level)).ToArray();
            var effort = picker.NormalizeReasoningEffortFor(_model, _effort) ?? efforts[0].Value;
            options.Add(new("reasoning", "Reasoning effort", "thought_level", effort, efforts));
        }
        if (picker?.NormalizeContextWindowTierFor(_model, _tier) is { } tier)
            options.Add(new("context", "Context window", "model_config", tier,
                [new(ModelContextWindowTiers.Default, "Default"), new(ModelContextWindowTiers.LongContext, "Long")]));

        var modes = new List<LocalConfigChoice> { new("interactive", "Interactive") };
        if (SupportsModes)
            modes.Add(new("autopilot", "Autopilot"));
        options.Add(new("mode", "Mode", "mode", SupportsModes && _mode == ChatRunOptions.Autopilot
            ? "autopilot" : "interactive", [.. modes]));
        return [.. options];
    }

    public void Select(LocalConfigChange[] changes, bool initial)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var options = Describe();
        foreach (var change in changes)
        {
            if (change is not { ConfigId: not null, Value: not null } || !seen.Add(change.ConfigId))
                throw new LocalApiException(400, "invalid_config", "Expected distinct configId and value pairs.");
            var (id, value) = change;
            var option = options.FirstOrDefault(option => option.Id == id);
            if (option is null || !option.Options.Any(choice => choice.Value == value))
            {
                // Setup choices can go stale between session/options and session/new. Explicit picks cannot.
                if (initial)
                    continue;
                throw new LocalApiException(400, "invalid_config", "Choose an available option and value for this session.");
            }
            if (id == "model" && value == option.CurrentValue)
                continue;

            // Cancelling an edit restores the model, effort and context saved when the edit began.
            if (id is "model" or "reasoning" or "context" && picker is { IsEditingMessage: true } && picker.CurrentChat == chat)
            {
                if (initial)
                    continue;
                throw new LocalApiException(409, "session_editing", "Finish editing the message in Lumi before changing model settings.");
            }

            switch (id)
            {
                case "model":
                    _model = _models[value];
                    _effort = picker?.DefaultReasoningEffortFor(_model);
                    _tier = picker?.NormalizeContextWindowTierFor(_model, _tier);
                    if (!SupportsModes)
                        _mode = ChatRunOptions.None;
                    options = Describe();
                    break;
                case "reasoning": _effort = value; break;
                case "context": _tier = value; break;
                case "mode": _mode = value == "autopilot" ? ChatRunOptions.Autopilot : ChatRunOptions.None; break;
            }
        }
    }

    public bool Apply(out bool modelChanged)
    {
        modelChanged = chat.LastModelUsed != _model || chat.LastReasoningEffortUsed != _effort
            || chat.LastContextWindowTierUsed != _tier;
        if (!modelChanged && chat.LocalApiRunOptions == _mode)
            return false;
        chat.LastModelUsed = _model;
        chat.LastReasoningEffortUsed = _effort;
        chat.LastContextWindowTierUsed = _tier;
        chat.LocalApiRunOptions = _mode;
        return true;
    }
}
