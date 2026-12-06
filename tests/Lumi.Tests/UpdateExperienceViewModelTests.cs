using System.Reflection;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

public sealed class UpdateExperienceViewModelTests
{
    private const int SettingsNavIndex = 7;

    private static MainViewModel CreateMainViewModel(UpdateService? updateService = null, DataStore? store = null)
    {
        Loc.Load("en");

        var data = new AppData
        {
            Settings = new UserSettings
            {
                AutoSaveChats = false,
                EnableMemoryAutoSave = false
            }
        };

        return new MainViewModel(
            store ?? new DataStore(data),
            TestCopilot.Shared,
            updateService ?? new UpdateService());
    }

    private static void SetNonPublicProperty<T>(object instance, string propertyName, T value)
    {
        var property = instance.GetType().GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(property);
        property!.SetValue(instance, value);
    }

    [Fact]
    public async Task CheckForUpdateAsync_WhenReadyToRestart_PreservesPendingRestartState()
    {
        var service = new UpdateService();
        SetNonPublicProperty(service, nameof(UpdateService.CurrentStatus), UpdateStatus.ReadyToRestart);
        SetNonPublicProperty(service, nameof(UpdateService.AvailableVersion), "1.2.3");
        SetNonPublicProperty(service, nameof(UpdateService.DownloadProgress), 100);

        await service.CheckForUpdateAsync();

        Assert.Equal(UpdateStatus.ReadyToRestart, service.CurrentStatus);
        Assert.Equal("1.2.3", service.AvailableVersion);
        Assert.Equal(100, service.DownloadProgress);
    }

    [Fact]
    public async Task CheckForUpdateAsync_WhenReadyToRestart_IgnoresDebugSimulation()
    {
        var originalVersion = Environment.GetEnvironmentVariable("LUMI_DEBUG_UPDATE_VERSION");
        var originalNotes = Environment.GetEnvironmentVariable("LUMI_DEBUG_UPDATE_NOTES");

        try
        {
            Environment.SetEnvironmentVariable("LUMI_DEBUG_UPDATE_VERSION", "9.9.9");
            Environment.SetEnvironmentVariable("LUMI_DEBUG_UPDATE_NOTES", "## Simulated");

            var service = new UpdateService();
            SetNonPublicProperty(service, nameof(UpdateService.CurrentStatus), UpdateStatus.ReadyToRestart);
            SetNonPublicProperty(service, nameof(UpdateService.AvailableVersion), "1.2.3");

            await service.CheckForUpdateAsync();

            Assert.Equal(UpdateStatus.ReadyToRestart, service.CurrentStatus);
            Assert.Equal("1.2.3", service.AvailableVersion);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LUMI_DEBUG_UPDATE_VERSION", originalVersion);
            Environment.SetEnvironmentVariable("LUMI_DEBUG_UPDATE_NOTES", originalNotes);
        }
    }

    [Fact]
    public void InitialUpdateState_IsNeutralUntilFirstCheck()
    {
        var vm = CreateMainViewModel();

        Assert.Equal(Loc.Update_StatusIdle, vm.SettingsVM.UpdateStatusBadgeText);
        Assert.Equal(Loc.Update_HeroIdleTitle, vm.SettingsVM.UpdateHeroTitle);
        Assert.Equal(Loc.Update_HeroIdleBody, vm.SettingsVM.UpdateHeroDescription);
    }

    [Fact]
    public void SetNav_WhenUpdateNeedsAttention_OpensUpdateCenter()
    {
        var vm = CreateMainViewModel();

        vm.SettingsVM.IsUpdateAvailable = true;
        vm.SettingsVM.AvailableUpdateVersion = "1.2.3";
        vm.SettingsVM.ShouldAutoNavigateToUpdateCenter = true;
        vm.SettingsVM.SelectedPageIndex = 1;

        vm.SetNavCommand.Execute(SettingsNavIndex.ToString());

        Assert.Equal(SettingsNavIndex, vm.SelectedNavIndex);
        Assert.Equal(SettingsViewModel.AboutPageIndex, vm.SettingsVM.SelectedPageIndex);
        Assert.False(vm.SettingsVM.ShouldAutoNavigateToUpdateCenter);
    }

    [Fact]
    public void OpenUpdateCenterCommand_ShowsSettingsAboutPageAndHidesGlobalBanner()
    {
        var vm = CreateMainViewModel();

        vm.SettingsVM.IsUpdateAvailable = true;
        vm.SettingsVM.AvailableUpdateVersion = "1.2.3";

        Assert.True(vm.IsGlobalUpdateBannerVisible);

        vm.OpenUpdateCenterCommand.Execute(null);

        Assert.Equal(SettingsNavIndex, vm.SelectedNavIndex);
        Assert.Equal(SettingsViewModel.AboutPageIndex, vm.SettingsVM.SelectedPageIndex);
        Assert.False(vm.IsGlobalUpdateBannerVisible);
    }

    [Fact]
    public void DismissUpdateBanner_HidesGlobalBannerButKeepsUpdateBadge()
    {
        var vm = CreateMainViewModel();

        vm.SettingsVM.IsUpdateAvailable = true;
        vm.SettingsVM.AvailableUpdateVersion = "1.2.3";

        Assert.True(vm.IsGlobalUpdateBannerVisible);

        vm.SettingsVM.DismissUpdateBannerCommand.Execute(null);

        Assert.False(vm.IsGlobalUpdateBannerVisible);
        Assert.True(vm.SettingsVM.ShouldShowUpdateBadge);
        Assert.Equal("pending:1.2.3", vm.DataStore.Data.Settings.DismissedUpdateBannerToken);
    }

    [Fact]
    public void DismissUpdateBanner_StaysHiddenWhileUpdateDownloads()
    {
        var vm = CreateMainViewModel();

        vm.SettingsVM.IsUpdateAvailable = true;
        vm.SettingsVM.AvailableUpdateVersion = "1.2.3";
        vm.SettingsVM.DismissUpdateBannerCommand.Execute(null);

        vm.SettingsVM.IsUpdateAvailable = false;
        vm.SettingsVM.IsUpdateDownloading = true;

        Assert.False(vm.IsGlobalUpdateBannerVisible);
    }

    [Fact]
    public void DismissUpdateBanner_ReappearsWhenUpdateNeedsRestart()
    {
        var vm = CreateMainViewModel();

        vm.SettingsVM.IsUpdateAvailable = true;
        vm.SettingsVM.AvailableUpdateVersion = "1.2.3";
        vm.SettingsVM.DismissUpdateBannerCommand.Execute(null);

        vm.SettingsVM.IsUpdateAvailable = false;
        vm.SettingsVM.IsUpdateReadyToRestart = true;

        Assert.True(vm.IsGlobalUpdateBannerVisible);
    }

    [Fact]
    public void DismissUpdateBanner_DoesNotHideANewerVersion()
    {
        var vm = CreateMainViewModel();

        vm.SettingsVM.IsUpdateAvailable = true;
        vm.SettingsVM.AvailableUpdateVersion = "1.2.3";
        vm.SettingsVM.DismissUpdateBannerCommand.Execute(null);

        vm.SettingsVM.AvailableUpdateVersion = "1.2.4";

        Assert.True(vm.SettingsVM.ShouldShowUpdateBanner);
    }

    [Fact]
    public void UpdateReleaseNotesDisplayMarkdown_FallsBackWhenNotesAreMissing()
    {
        var vm = CreateMainViewModel();

        vm.SettingsVM.IsUpdateAvailable = true;
        vm.SettingsVM.UpdateReleaseNotesMarkdown = string.Empty;

        Assert.Equal(Loc.Update_ReleaseNotesFallback, vm.SettingsVM.UpdateReleaseNotesDisplayMarkdown);

        vm.SettingsVM.UpdateReleaseNotesMarkdown = "## Notes";

        Assert.Equal("## Notes", vm.SettingsVM.UpdateReleaseNotesDisplayMarkdown);
    }

    [Fact]
    public void BlockedUpdate_ShowsProcessesAndCanBeCancelled()
    {
        var service = new UpdateService();
        SetNonPublicProperty(
            service,
            nameof(UpdateService.BlockingProcesses),
            new[]
            {
                new UpdateBlockingProcess(
                    4242,
                    null,
                    "PowerShell",
                    @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
                    canClose: true)
            });
        SetNonPublicProperty(service, nameof(UpdateService.CurrentStatus), UpdateStatus.BlockedByProcesses);
        SetNonPublicProperty(service, nameof(UpdateService.AvailableVersion), "1.2.3");

        var vm = CreateMainViewModel(service);

        Assert.True(vm.SettingsVM.IsUpdateBlocked);
        Assert.True(vm.SettingsVM.IsUpdateBlockerDialogOpen);
        Assert.True(vm.SettingsVM.HasPendingUpdate);
        Assert.True(vm.SettingsVM.CanCloseAnyUpdateBlocker);
        Assert.Single(vm.SettingsVM.UpdateBlockingProcesses);
        Assert.Contains("1", vm.SettingsVM.UpdateBlockerDialogDescription);

        vm.SettingsVM.CancelUpdateRestartCommand.Execute(null);

        Assert.Equal(UpdateStatus.ReadyToRestart, service.CurrentStatus);
        var synchronizedVm = CreateMainViewModel(service);
        Assert.True(synchronizedVm.SettingsVM.IsUpdateReadyToRestart);
        Assert.False(synchronizedVm.SettingsVM.IsUpdateBlockerDialogOpen);
        Assert.Empty(synchronizedVm.SettingsVM.UpdateBlockingProcesses);
    }

    [Fact]
    public void FailedRestart_KeepsRestartActionAndShowsErrorPresentation()
    {
        var service = new UpdateService();
        SetNonPublicProperty(service, nameof(UpdateService.CurrentStatus), UpdateStatus.ReadyToRestart);
        SetNonPublicProperty(service, nameof(UpdateService.AvailableVersion), "1.2.3");
        SetNonPublicProperty(service, nameof(UpdateService.ErrorMessage), "Updater launch failed.");

        var vm = CreateMainViewModel(service);

        Assert.True(vm.SettingsVM.IsUpdateReadyToRestart);
        Assert.True(vm.SettingsVM.HasUpdateError);
        Assert.True(vm.SettingsVM.HasPendingUpdate);
        Assert.True(vm.SettingsVM.ShouldShowUpdateBanner);
        Assert.Equal(Loc.Update_HeroErrorTitle, vm.SettingsVM.UpdateHeroTitle);
        Assert.Equal(Loc.Update_StatusError, vm.SettingsVM.UpdateStatusBadgeText);
        Assert.Contains("Updater launch failed", vm.SettingsVM.UpdateStatusText);
    }

    [Fact]
    public void IncludePrereleases_PersistsCopiesInSnapshotAndResets()
    {
        var vm = CreateMainViewModel();

        Assert.False(vm.SettingsVM.IncludePrereleases);
        Assert.False(vm.SettingsVM.IsIncludePrereleasesModified);

        vm.SettingsVM.IncludePrereleases = true;

        Assert.True(vm.DataStore.Data.Settings.IncludePrereleases);
        Assert.True(vm.SettingsVM.IsIncludePrereleasesModified);
        Assert.True(AppDataSnapshotFactory.CreateIndexSnapshot(vm.DataStore.Data).Settings.IncludePrereleases);

        vm.SettingsVM.RevertIncludePrereleasesCommand.Execute(null);

        Assert.False(vm.SettingsVM.IncludePrereleases);
        Assert.False(vm.DataStore.Data.Settings.IncludePrereleases);
        Assert.False(vm.SettingsVM.IsIncludePrereleasesModified);
    }

    [Fact]
    public void IncludePrereleases_SyncsBetweenOpenWindowsAndResetsFromEither()
    {
        var updater = new UpdateService();
        using var first = CreateMainViewModel(updater);
        using var second = CreateMainViewModel(updater, first.DataStore);
        var secondReceivedChange = false;
        second.SettingsVM.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.IncludePrereleases))
                secondReceivedChange = true;
        };

        first.SettingsVM.IncludePrereleases = true;

        Assert.True(secondReceivedChange);
        Assert.True(second.SettingsVM.IncludePrereleases);

        second.SettingsVM.ResetSettingsCommand.Execute(null);

        Assert.False(first.SettingsVM.IncludePrereleases);
    }

#if DEBUG
    [Fact]
    public async Task DebugSimulation_PrereleaseOnlyAppearsWhenIncludePrereleasesEnabled()
    {
        var originalVersion = Environment.GetEnvironmentVariable("LUMI_DEBUG_UPDATE_VERSION");
        var originalNotes = Environment.GetEnvironmentVariable("LUMI_DEBUG_UPDATE_NOTES");

        try
        {
            Environment.SetEnvironmentVariable("LUMI_DEBUG_UPDATE_VERSION", "1.2.0-beta.1");
            Environment.SetEnvironmentVariable("LUMI_DEBUG_UPDATE_NOTES", "## Beta notes");

            var includePrereleases = false;
            var service = new UpdateService(() => includePrereleases);

            await service.CheckForUpdateAsync();
            Assert.Equal(UpdateStatus.UpToDate, service.CurrentStatus);
            Assert.Null(service.AvailableVersion);

            includePrereleases = true;
            Assert.Equal(UpdateStatus.UpToDate, service.CurrentStatus);
            await service.CheckForUpdateAsync();
            Assert.Equal(UpdateStatus.UpdateAvailable, service.CurrentStatus);
            Assert.Equal("1.2.0-beta.1", service.AvailableVersion);

            includePrereleases = false;
            await service.DismissPrereleaseOfferAsync();
            Assert.Equal(UpdateStatus.Idle, service.CurrentStatus);
            Assert.Null(service.AvailableVersion);

            includePrereleases = true;
            await service.CheckForUpdateAsync();
            await service.DownloadUpdateAsync();
            Assert.Equal(UpdateStatus.ReadyToRestart, service.CurrentStatus);

            includePrereleases = false;
            await service.DismissPrereleaseOfferAsync();
            await service.CheckForUpdateAsync();
            Assert.Equal(UpdateStatus.ReadyToRestart, service.CurrentStatus);
            Assert.Equal("1.2.0-beta.1", service.AvailableVersion);

            await service.ApplyUpdateAndRestartAsync();
            Assert.Equal(UpdateStatus.UpToDate, service.CurrentStatus);
            Assert.Null(service.AvailableVersion);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LUMI_DEBUG_UPDATE_VERSION", originalVersion);
            Environment.SetEnvironmentVariable("LUMI_DEBUG_UPDATE_NOTES", originalNotes);
        }
    }
#endif
}
