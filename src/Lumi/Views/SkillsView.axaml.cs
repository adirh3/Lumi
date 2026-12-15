using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Lumi.Localization;
using Lumi.ViewModels;
using Lumi.Views.Management;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class SkillsView : UserControl
{
    public SkillsView()
    {
        InitializeComponent();
        if (this.FindControl<TextBlock>("SkillSaveHint") is { } hint)
            hint.Text = ManagementPage.SaveHint;
        ManagementPage.ResetScrollOn(this, "SkillDetailScroll", nameof(SkillsViewModel.SelectedSkill));
        ManagementPage.FocusNameWhenNew(this, "SkillNameInput", nameof(SkillsViewModel.IsNewSkill),
            static dc => dc is SkillsViewModel { IsNewSkill: true });
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SkillsViewModel { CanSave: false })
            ManagementPage.AskForName(this, "SkillNameInput");
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (ManagementPage.IsSaveGesture(e)
            && DataContext is SkillsViewModel { IsEditing: true } vm)
        {
            ManagementPage.SaveOrAskForName(this, "SkillNameInput", vm.CanSave, () => vm.SaveSkillCommand.Execute(null));
            e.Handled = true;
            return;
        }

        if (DataContext is SkillsViewModel page
            && ManagementPage.TryHandleEscape(e, page.IsEditing || page.External.IsViewing, page.IsConfirmingDelete,
                page.IsEditing && (page.HasUnsavedChanges || page.IsNewSkill),
                () => page.CancelDeleteCommand.Execute(null), () => page.CloseDetailCommand.Execute(null)))
            return;

        base.OnKeyDown(e);
    }

    private void OnIconSelected(object? sender, RoutedEventArgs e)
    {
        if (sender is StrataIconPicker picker && DataContext is SkillsViewModel vm)
            vm.EditIconGlyph = picker.SelectedIcon ?? "⚡";

        this.FindControl<Button>("SkillIconPickerButton")?.Flyout?.Hide();
    }

    private async void OnAddFilesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SkillsViewModel { CanAddFiles: true } vm
            || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage)
            return;

        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true,
            Title = Loc.Skills_AddFiles,
        });

        var paths = new List<string>();
        foreach (var file in picked)
        {
            if (file.TryGetLocalPath() is { Length: > 0 } path)
                paths.Add(path);
        }

        if (paths.Count > 0)
            vm.AddFiles(paths);
    }
}
