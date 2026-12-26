using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;

namespace Lumi.ViewModels;

internal enum AcpAccessChoice { Deny, Once, Remember }

public sealed partial class AcpApprovalViewModel : ObservableObject
{
    private readonly TaskCompletionSource<AcpAccessChoice> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IReadOnlyList<Project> _projects;

    internal AcpApprovalViewModel(string? reportedName, string? executable,
        IReadOnlyList<ApprovalChoiceOption<Guid?>> scopes, IReadOnlyList<Project> projects)
    {
        HasReportedName = reportedName is not null;
        ClientTitle = reportedName ?? (executable is null
            ? Loc.Get("Acp_UnknownClient") : Path.GetFileNameWithoutExtension(executable));
        Executable = executable;
        _projects = projects;
        Scopes = scopes;
        Scope = scopes[0];
    }

    public string ClientTitle { get; }
    public bool HasReportedName { get; }
    public string? Executable { get; }
    public bool CanRemember => Executable is not null;
    public IReadOnlyList<ApprovalChoiceOption<Guid?>> Scopes { get; }
    [ObservableProperty] private ApprovalChoiceOption<Guid?>? _scope;
    [ObservableProperty] private string? _folder;

    partial void OnScopeChanged(ApprovalChoiceOption<Guid?>? value) =>
        Folder = _projects.FirstOrDefault(p => p.Id == value?.Value)?.WorkingDirectory;

    internal Task<AcpAccessChoice> Decision => _decision.Task;

    [RelayCommand] private void Deny() => _decision.TrySetResult(AcpAccessChoice.Deny);
    [RelayCommand] private void AllowOnce() => _decision.TrySetResult(AcpAccessChoice.Once);
    [RelayCommand(CanExecute = nameof(CanRemember))]
    private void Remember()
    {
        if (CanRemember)
            _decision.TrySetResult(AcpAccessChoice.Remember);
    }
}
