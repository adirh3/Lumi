using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.Services.Discover;
using Lumi.ViewModels;
using Lumi.Views;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class DiscoverGridUiTests
{
    [Fact]
    public async Task PluginTool_RefreshesLoadedGalleryWithoutStartingAnUnusedOne()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc();
            var gallery = PluginGallery(fixture, rpc);
            await gallery.RefreshInstalledPluginsAsync();
            Assert.Empty(rpc.Calls);
            await gallery.EnsureLoadedAsync();
            var card = Assert.Single(gallery.PluginPreview);
            Assert.True(card.IsAdded);
            fixture.WriteCatalog("0.3.1");
            await gallery.ApplyMarketplaceRefreshAsync(await fixture.Service(rpc).RefreshMarketplacesAsync(null, CancellationToken.None));
            Assert.True(card.HasUpdate);
            card.OpenCommand.Execute(null);
            gallery.ResultMessage = Loc.Discover_PluginAdded;
            gallery.PostInstallMessage = "Setup instructions";
            await PluginTool.RunAsync(fixture.Service(rpc), "uninstall", card.Listing!.Spec);
            await gallery.RefreshInstalledPluginsAsync();
            Assert.False(card.IsAdded);
            Assert.False(gallery.HasResult);
            Assert.False(gallery.HasPostInstallMessage);
            gallery.CloseDetailCommand.Execute(null);
            Assert.Same(card, Assert.Single(gallery.PluginPreview));

            rpc.OnMarketplaceAdd = () => rpc.MarketplaceAdd.SetResult("team-tools");
            await PluginTool.RunAsync(fixture.Service(rpc), "add_marketplace", "contoso/plugin-catalog");
            await gallery.RefreshInstalledPluginsAsync();
            Assert.Contains(gallery.SourceRows, row => row.Title == "team-tools");
            Assert.Contains(gallery.PluginPreview, item => item.Listing?.Marketplace == "team-tools");
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(null, true, "Update from source")]
    [InlineData("0.3.1", true, "Update to 0.3.1")]
    [InlineData("0.3.0", false, "Update to 0.3.0")]
    public async Task PluginDetail_DistinguishesUnknownFromKnownUpdates(string? candidate, bool canUpdate, string label)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc();
            var vm = PluginDetail(fixture, rpc, candidate);
            Assert.Equal(canUpdate, vm.CanUpdate);
            Assert.Equal(label, vm.UpdateButtonText);
            Assert.Equal(candidate is null, vm.IsUpdateUnknown);
            Assert.Equal(candidate == "0.3.1", vm.OpenCard!.HasUpdate);

            vm.OpenCard.Installation = vm.OpenCard.Installation! with { IsManaged = true };
            Assert.False(vm.CanUpdate);
            vm.OpenCard.Installation = null;
            Assert.False(vm.CanUpdate);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_RefreshKeepsTheOpenOperationAndClearsMissingVersionHints()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc();
            var vm = PluginDetail(fixture, rpc, "0.3.1");
            var open = vm.OpenCard!;
            var installed = open.Installation!;
            open.IsBusy = true;

            vm.ApplyPlugins([], [installed]);
            Assert.Same(open, vm.OpenCard);
            Assert.True(vm.IsDetailBusy);
            Assert.True(vm.IsUpdateUnknown);
            Assert.False(vm.CanUpdate);

            vm.ApplyPlugins([open.Listing! with { Version = "0.3.2" }], [installed]);
            Assert.Same(open, vm.OpenCard);
            Assert.True(vm.IsDetailBusy);
            Assert.False(vm.CanUpdate);
            open.IsBusy = false;
            Assert.True(vm.CanUpdate);
            Assert.Equal("0.3.2", open.Listing!.Version);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_FailedUpdatePreservesVersion_AndMissingVersionNeverClaimsCurrent()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc { FailUpdate = true };
            var vm = PluginDetail(fixture, rpc, "0.3.1");
            await vm.UpdateCommand.ExecuteAsync(null);
            Assert.Contains("os error 5", vm.ActionError);
            Assert.Equal("0.3.0", vm.OpenCard!.Installation!.Version);
            Assert.False(vm.HasResult);
            Assert.False(vm.IsDetailBusy);

            rpc.FailUpdate = false;
            rpc.UpdatedVersion = null;
            await vm.UpdateCommand.ExecuteAsync(null);
            Assert.Null(vm.OpenCard.Installation.Version);
            Assert.False(vm.OpenCard.HasVersion);
            Assert.Equal(Loc.Discover_UpdatedVersionUnknown, vm.ResultMessage);
            Assert.True(vm.IsUpdateUnknown);
            Assert.False(vm.HasActionError);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_APluginCopilotListsAsOff_OffersTurnOn_AndTurningItOnEnablesIt()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc
            {
                Enabled = false,
                RootPath = Directory.CreateDirectory(Path.Combine(fixture.Root, "local-plugin")).FullName,
            };
            var vm = PluginDetail(fixture, rpc, null);
            var card = vm.OpenCard!;
            card.Installation = card.Installation! with { Enabled = false, IsManaged = true };
            Assert.False(vm.CanTurnOn);

            card.Installation = card.Installation with { IsManaged = false };
            Assert.True(card.IsAdded);
            Assert.True(card.IsTurnedOff);
            Assert.False(card.ShowsAddedChip);
            Assert.True(vm.IsDetailTurnedOff);
            Assert.False(vm.ShowsDetailAddedChip);
            Assert.True(vm.CanTurnOn);
            Assert.True(vm.CanRemove);

            await vm.TurnOnCommand.ExecuteAsync(null);

            Assert.Equal(["enable private-plugin@private-plugin", "list"], rpc.Calls);
            Assert.True(card.Installation!.Enabled);
            Assert.False(card.IsTurnedOff);
            Assert.True(card.ShowsAddedChip);
            Assert.False(vm.CanTurnOn);
            Assert.True(vm.CanRemove);
            Assert.Equal(Loc.Discover_PluginAdded, vm.ResultMessage);
            Assert.False(vm.HasActionError);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_TurningOnAPluginWhoseFolderIsGone_ShowsItUnavailable_NotInstalledOrReady()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc { Enabled = false };
            var vm = PluginDetail(fixture, rpc, null);
            var card = vm.OpenCard!;
            card.Installation = card.Installation! with { Enabled = false, IsAvailable = false };

            // Off and its folder missing are separate facts, shown together.
            Assert.True(vm.IsDetailTurnedOff);
            Assert.True(vm.IsDetailUnavailable);
            Assert.True(vm.CanTurnOn);
            Assert.False(vm.ShowsWhatItAdds);

            await vm.TurnOnCommand.ExecuteAsync(null);

            Assert.Equal(["enable private-plugin@private-plugin", "list"], rpc.Calls);
            Assert.True(card.Installation!.Enabled);
            Assert.False(card.Installation.IsAvailable);
            Assert.False(card.ShowsAddedChip);
            Assert.False(vm.ShowsDetailAddedChip);
            Assert.Null(vm.ResultMessage);
            Assert.False(vm.HasActionError);
            Assert.True(card.IsUnavailable);
            Assert.True(vm.IsDetailUnavailable);
            Assert.False(vm.ShowsWhatItAdds);
            Assert.False(vm.CanTurnOn);
            Assert.True(vm.CanRemove);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginGallery_AnOnPluginWhoseFolderIsGone_OpensUnavailable_UntilCopilotFindsItAgain()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc();
            fixture.WriteCatalog("0.3.0");
            var vm = PluginGallery(fixture, rpc);
            await vm.EnsureLoadedAsync();
            var card = Assert.Single(vm.PluginPreview);
            var view = new DiscoverView { DataContext = vm };
            var window = new Window { Content = view, Width = 1100, Height = 900 };
            window.Show();
            try
            {
                bool Shows(string text)
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    return Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == text).IsEffectivelyVisible;
                }

                card.OpenCommand.Execute(null);

                Assert.Same(card, vm.OpenCard);
                Assert.True(card.IsAdded);
                Assert.False(card.ShowsAddedChip);
                Assert.False(vm.ShowsDetailAddedChip);
                Assert.True(card.IsUnavailable);
                Assert.True(vm.IsDetailUnavailable);
                Assert.False(vm.HasActionError);
                Assert.True(vm.CanRemove);
                Assert.True(Shows(Loc.Discover_PluginFolderMissing));
                Assert.False(Shows(Loc.Discover_WhatItAdds));

                rpc.RootPath = Directory.CreateDirectory(Path.Combine(fixture.Root, "local-plugin")).FullName;
                await vm.RefreshCommand.ExecuteAsync(null);

                Assert.Same(card, vm.OpenCard);
                Assert.False(card.IsUnavailable);
                Assert.True(card.ShowsAddedChip);
                Assert.False(vm.IsDetailUnavailable);
                Assert.True(vm.ShowsDetailAddedChip);
                Assert.False(Shows(Loc.Discover_PluginFolderMissing));
                Assert.True(Shows(Loc.Discover_WhatItAdds));
                Assert.True(Shows(Loc.Discover_WhatItAddedCaption));
            }
            finally
            {
                view.DataContext = null;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_ReopeningAfterTheFolderMovedAwayOrBack_RechecksIt_WithoutARefresh()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "local-plugin")).FullName;
            var away = Path.Combine(fixture.Root, "moved-away");
            using var rpc = new PluginCatalogRpc { RootPath = folder, InstalledFrom = fixture.Root };
            fixture.WriteCatalog("0.3.0");
            // What chats loaded when they started, without this plugin's folder.
            var loaded = new CapabilitySnapshot(CapabilityQuery.Empty, [], isComplete: true);
            var reloads = 0;
            var vm = PluginGallery(fixture, fixture.Service(rpc, changed: () => reloads++), capabilities: () => loaded);
            await vm.EnsureLoadedAsync();
            var card = Assert.Single(vm.PluginPreview);
            Assert.True(card.ShowsAddedChip);

            async Task Reopen(bool available)
            {
                vm.CloseDetailCommand.Execute(null);
                card.OpenCommand.Execute(null);
                await WaitFor(() => card.IsUnavailable != available);
                Assert.Same(card, vm.OpenCard);
                Assert.Equal(!available, vm.IsDetailUnavailable);
                Assert.Equal(available, card.ShowsAddedChip);
                Assert.Equal(available, vm.ShowsDetailAddedChip);
                Assert.Equal(available, vm.ShowsWhatItAdds);
                // A plugin Copilot runs from a folder is turned off, never removed, with or without its folder.
                Assert.True(vm.CanTurnOff);
                Assert.False(vm.CanRemove);
            }

            Directory.Move(folder, away);
            await Reopen(available: false);

            Directory.Move(away, folder);
            await Reopen(available: true);

            Assert.DoesNotContain("refresh", rpc.Calls);
            // Browsing Discover never has chats reload their plugins; only plugin actions do.
            Assert.Equal(0, reloads);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_AFolderPluginOffersTurnOff_NotRemoveOrUpdate_AndTurningItOffLeavesItOff()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc
            {
                RootPath = Directory.CreateDirectory(Path.Combine(fixture.Root, "local-plugin")).FullName,
                InstalledFrom = fixture.Root,
            };
            // A source whose version Discover can't read, as for any local folder.
            var vm = PluginDetail(fixture, rpc, null);
            var card = vm.OpenCard!;
            // A copy Copilot installed: Remove uninstalls it, and Update installs the source's version.
            Assert.True(vm.CanRemove);
            Assert.True(vm.CanUpdate);
            Assert.False(vm.CanTurnOff);

            // A plugin Copilot runs from a folder added as a marketplace is only ever on or off.
            card.Installation = card.Installation! with { IsFolderBacked = true, IsManaged = true };
            Assert.False(vm.CanTurnOff);
            card.Installation = card.Installation with { IsManaged = false };
            Assert.True(vm.CanTurnOff);
            Assert.False(vm.CanRemove);
            Assert.False(vm.CanUpdate);
            Assert.False(vm.IsUpdateUnknown);
            Assert.False(vm.CanTurnOn);

            await vm.TurnOffCommand.ExecuteAsync(null);

            Assert.Equal(["disable private-plugin@private-plugin", "list"], rpc.Calls);
            Assert.True(card.IsTurnedOff);
            Assert.True(card.Installation!.IsFolderBacked);
            Assert.True(vm.IsDetailTurnedOff);
            Assert.False(vm.ShowsDetailAddedChip);
            Assert.True(vm.CanTurnOn);
            Assert.False(vm.CanTurnOff);
            Assert.False(vm.CanRemove);
            Assert.False(vm.CanUpdate);
            Assert.False(vm.HasResult);
            Assert.False(vm.HasActionError);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_WhenCopilotNoLongerListsAPluginAfterUpdate_ShowsItNotAdded_NotUpdated()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc();
            var vm = PluginDetail(fixture, rpc, "0.3.1");
            var card = vm.OpenCard!;
            Assert.True(vm.CanUpdate);
            rpc.Listed = false;

            await vm.UpdateCommand.ExecuteAsync(null);

            Assert.Equal(["update", "list"], rpc.Calls);
            Assert.False(card.IsAdded);
            Assert.False(vm.HasResult);
            Assert.False(vm.HasActionError);
            Assert.True(vm.CanAdd);
            Assert.False(vm.CanUpdate);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PluginDetail_AfterAdd_SaysItIsReady_OnlyWhenCopilotFindsItsFolder(bool folderThere)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc
            {
                RootPath = folderThere ? Directory.CreateDirectory(Path.Combine(fixture.Root, "installed")).FullName : null,
            };
            var vm = PluginGallery(fixture, rpc);
            var card = DiscoverCard.ForPlugin(Plugin("private-plugin", "Fixture") with { Marketplace = "private-plugin" }, _ => { });
            vm.OpenCard = card;

            await vm.AddCommand.ExecuteAsync(null);

            Assert.Equal(["install private-plugin@private-plugin", "list"], rpc.Calls);
            Assert.True(card.IsAdded);
            Assert.Equal(folderThere ? Loc.Discover_PluginAdded : null, vm.ResultMessage);
            Assert.Equal(folderThere, vm.ShowsDetailAddedChip);
            Assert.Equal(!folderThere, vm.IsDetailUnavailable);
            Assert.False(vm.HasActionError);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_AnInstallCopilotDoesNotConfirm_ShowsTheError_NotInstalled()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc { Listed = false };
            var vm = PluginGallery(fixture, rpc);
            var card = DiscoverCard.ForPlugin(Plugin("private-plugin", "Fixture") with { Marketplace = "private-plugin" }, _ => { });
            vm.OpenCard = card;
            Assert.True(vm.CanAdd);

            await vm.AddCommand.ExecuteAsync(null);

            Assert.Equal(["install private-plugin@private-plugin", "list"], rpc.Calls);
            Assert.Equal(string.Format(Loc.Discover_AddFailed, Loc.Setup_NotConfirmed), vm.ActionError);
            Assert.Null(card.Installation);
            Assert.False(card.IsAdded);
            Assert.False(vm.IsDetailAdded);
            Assert.True(vm.CanAdd);
            Assert.False(vm.HasResult);
            Assert.Null(vm.Toast);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_RemovingAPluginCopilotStillLists_LeavesItOff_WithTurnOn()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc
            {
                KeepsAfterUninstall = true,
                RootPath = Directory.CreateDirectory(Path.Combine(fixture.Root, "local-plugin")).FullName,
            };
            var vm = PluginDetail(fixture, rpc, null);
            var card = vm.OpenCard!;

            vm.RequestRemoveCommand.Execute(null);
            await vm.ConfirmRemoveCommand.ExecuteAsync(null);

            Assert.True(card.IsAdded);
            Assert.True(card.IsTurnedOff);
            Assert.False(card.ShowsAddedChip);
            Assert.True(vm.IsDetailTurnedOff);
            Assert.True(vm.CanTurnOn);
            Assert.False(vm.CanAdd);
            Assert.Null(vm.Toast);
            Assert.False(vm.HasResult);
            Assert.False(vm.HasActionError);
            Assert.Equal(["uninstall private-plugin@private-plugin", "list"], rpc.Calls);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginDetail_RemovingAPluginCopilotNoLongerLists_OffersAddAgain()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc();
            var vm = PluginDetail(fixture, rpc, null);
            var card = vm.OpenCard!;

            vm.RequestRemoveCommand.Execute(null);
            await vm.ConfirmRemoveCommand.ExecuteAsync(null);

            Assert.Equal(["uninstall private-plugin@private-plugin", "list"], rpc.Calls);
            Assert.Null(card.Installation);
            Assert.False(card.IsAdded);
            Assert.True(vm.CanAdd);
            Assert.Equal(string.Format(Loc.Discover_RemovedToast, card.Title), vm.Toast);
            Assert.False(vm.HasActionError);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginRefreshFailure_IsVisibleInEveryGalleryFilter()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc { RefreshSucceeds = false };
            fixture.WriteCatalog("0.3.1");
            var vm = PluginGallery(fixture, rpc);
            await vm.EnsureLoadedAsync();
            Assert.True(Assert.Single(vm.PluginPreview).HasUpdate);
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.True(vm.HasPluginError);
            Assert.True(Assert.Single(vm.PluginPreview).IsUpdateUnknown);

            var view = new DiscoverView { DataContext = vm };
            var window = new Window { Content = view, Width = 1100, Height = 900 };
            window.Show();
            try
            {
                Action[] filters =
                [
                    () => vm.ShowAllCommand.Execute(null),
                    () => vm.ShowPluginsCommand.Execute(null),
                    () => vm.ShowInstalledCommand.Execute(null),
                    () => vm.ShowServersCommand.Execute(null),
                    () => Assert.Single(vm.SourceRows, row => row.Kind == DiscoverKind.Plugin).SelectCommand.Execute(null),
                ];
                foreach (var filter in filters)
                {
                    filter();
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var error = Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(),
                        text => text.Text == vm.PluginError);
                    Assert.True(error.IsEffectivelyVisible, $"Refresh error hidden in {vm.Filter} ({vm.SourceKey}).");
                    Assert.True(error.Bounds.Width > 0);
                    Assert.True(error.Bounds.Height > 0);
                }
            }
            finally
            {
                view.DataContext = null;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginRefreshFailure_RetryRepeatsRefreshUntilRecovery_ThenOnlyReloadsLoadFailures()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc { RefreshSucceeds = false };
            fixture.WriteCatalog("0.3.1");
            var vm = PluginGallery(fixture, rpc);
            await vm.EnsureLoadedAsync();
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(1, rpc.Calls.Count(call => call == "refresh"));
            var view = new DiscoverView { DataContext = vm };
            var window = new Window { Content = view, Width = 1100, Height = 900 };
            window.Show();
            try
            {
                async Task RetryPluginError()
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var button = Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                        button => button.IsEffectivelyVisible && button.Content?.ToString() == Loc.Discover_Retry);
                    await Assert.IsAssignableFrom<IAsyncRelayCommand>(button.Command).ExecuteAsync(null);
                }

                await RetryPluginError();
                Assert.Equal(2, rpc.Calls.Count(call => call == "refresh"));
                Assert.True(vm.HasPluginError);
                Assert.Null(Assert.Single(vm.PluginPreview).Listing!.Version);

                rpc.RefreshSucceeds = true;
                await RetryPluginError();
                Assert.Equal(3, rpc.Calls.Count(call => call == "refresh"));
                Assert.False(vm.HasPluginError);
                var recovered = Assert.Single(vm.PluginPreview);
                Assert.Equal("0.3.1", recovered.Listing!.Version);
                Assert.True(recovered.HasUpdate);

                rpc.FailList = true;
                await vm.RetryCommand.ExecuteAsync(null);
                Assert.True(vm.HasPluginError);
                rpc.FailList = false;
                await RetryPluginError();
                Assert.False(vm.HasPluginError);
                Assert.Equal(3, rpc.Calls.Count(call => call == "refresh"));
            }
            finally
            {
                view.DataContext = null;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PluginRefreshFailure_ServerRetryDoesNotClearItOrRefreshMarketplaces()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc { RefreshSucceeds = false };
            fixture.WriteCatalog("0.3.1");
            var registryAvailable = false;
            var vm = PluginGallery(fixture, rpc, _ => registryAvailable ? Page(0, 0, null) : null);
            await vm.EnsureLoadedAsync();
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.True(vm.HasServerError);
            Assert.True(vm.HasPluginError);
            var refreshError = vm.PluginError;

            registryAvailable = true;
            await vm.RetryCommand.ExecuteAsync(null);
            Assert.False(vm.HasServerError);
            Assert.Equal(refreshError, vm.PluginError);
            Assert.Equal(1, rpc.Calls.Count(call => call == "refresh"));
            Assert.Null(Assert.Single(vm.PluginPreview).Listing!.Version);
        }, CancellationToken.None);
    }

    private static DiscoverViewModel PluginGallery(
        PluginCatalogFixture fixture, PluginCatalogRpc rpc, Func<string, string?>? registry = null)
        => PluginGallery(fixture, fixture.Service(rpc), registry);

    private static DiscoverViewModel PluginGallery(
        PluginCatalogFixture fixture, PluginCatalogService plugins, Func<string, string?>? registry = null, Func<CapabilitySnapshot?>? capabilities = null)
        => new(
            new DataStore(
                new AppData { Settings = new UserSettings { McpRegistryUrls = ["https://registry.test"] } },
                Path.Combine(fixture.Root, "skills")),
            plugins,
            new McpRegistryClient(new HttpClient(new StubRegistry(registry ?? (_ => Page(0, 0, null))))),
            capabilities ?? (static () => null));

    private static DiscoverViewModel PluginDetail(PluginCatalogFixture fixture, PluginCatalogRpc rpc, string? candidate)
    {
        var vm = PluginGallery(fixture, rpc);
        var card = DiscoverCard.ForPlugin(Plugin("private-plugin", "Fixture") with { Marketplace = "private-plugin", Version = candidate }, _ => { });
        card.Installation = new("private-plugin", "private-plugin", "0.3.0", true, null, false);
        vm.OpenCard = card;
        return vm;
    }

    [Fact]
    public async Task Grid_ShowsAPageAtATime_BuildsItAfterTheClick_AndFetchesMoreAtTheEnd()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var requests = new List<string>();
            var vm = new DiscoverViewModel(
                new DataStore(
                    new AppData { Settings = new UserSettings { McpRegistryUrls = ["https://registry.test"] } },
                    Path.Combine(Path.GetTempPath(), $"lumi-discover-grid-{Guid.NewGuid():N}")),
                new PluginCatalogService(static () => null, static () => { }),
                new McpRegistryClient(new HttpClient(new StubRegistry(url =>
                {
                    requests.Add(url);
                    return url.Contains("cursor=next", StringComparison.Ordinal) ? Page(60, 10, cursor: null) : Page(0, 60, cursor: "next");
                }))),
                static () => null);

            await vm.EnsureLoadedAsync();
            vm.ShowServersCommand.Execute(null);

            // The click builds no cards itself: placeholders show until the first ones land.
            Assert.True(vm.IsPreparingGrid);
            Assert.True(vm.IsGridLoading);
            Assert.Empty(vm.Cards);

            await WaitFor(() => vm.Cards.Count == 24);
            Assert.False(vm.IsPreparingGrid);
            Assert.True(vm.HasMoreCards);
            Assert.False(vm.CanLoadMoreServers);

            vm.ShowMoreCards();
            await WaitFor(() => vm.Cards.Count == 48);
            vm.ShowMoreCards();
            await WaitFor(() => vm.Cards.Count == 60);
            Assert.False(vm.HasMoreCards);
            Assert.True(vm.CanLoadMoreServers);
            Assert.Single(requests);

            // Past everything loaded, the registry's next page is fetched and shown as it arrives.
            vm.ShowMoreCards();
            await WaitFor(() => vm.Cards.Count == 70);
            Assert.Equal(2, requests.Count);
            Assert.Contains("cursor=next", requests[1]);

            // Another filter starts again at its first page.
            vm.ShowAllCommand.Execute(null);
            Assert.Empty(vm.Cards);
            vm.ShowServersCommand.Execute(null);
            await WaitFor(() => vm.Cards.Count == 24);
            Assert.True(vm.HasMoreCards);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Grid_FetchesOnlyFromTheSourceInView_AndScrollingNeverRetriesAFailedPage()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var requests = new List<string>();
            var vm = new DiscoverViewModel(
                new DataStore(
                    new AppData { Settings = new UserSettings { McpRegistryUrls = ["https://a.test", "https://b.test"] } },
                    Path.Combine(Path.GetTempPath(), $"lumi-discover-grid-{Guid.NewGuid():N}")),
                new PluginCatalogService(static () => null, static () => { }),
                new McpRegistryClient(new HttpClient(new StubRegistry(url =>
                {
                    requests.Add(url);
                    if (url.StartsWith("https://a.test", StringComparison.Ordinal))
                        return Page(0, 6, cursor: null, owner: "alpha");
                    return url.Contains("cursor=next", StringComparison.Ordinal) ? null : Page(0, 6, cursor: "next", owner: "beta");
                }))),
                static () => null);
            await vm.EnsureLoadedAsync();
            Assert.Equal(2, requests.Count);

            // Registry A has no more pages; B's cursor cannot add anything to A's list.
            vm.SourceRows.Single(row => row.Key == "reg:https://a.test").SelectCommand.Execute(null);
            await WaitFor(() => vm.Cards.Count == 6);
            Assert.False(vm.CanLoadMoreServers);
            vm.ShowMoreCards();
            Assert.Equal(2, requests.Count);

            // B's next page fails: the error shows, and reaching the end again does not retry it.
            vm.SourceRows.Single(row => row.Key == "reg:https://b.test").SelectCommand.Execute(null);
            await WaitFor(() => vm.Cards.Count == 6);
            Assert.True(vm.CanLoadMoreServers);
            vm.ShowMoreCards();
            await WaitFor(() => vm.HasServerError && !vm.IsLoadingMoreServers);
            Assert.Equal(3, requests.Count);
            vm.ShowMoreCards();
            await Task.Delay(100);
            Assert.Equal(3, requests.Count);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Search_RanksPluginsInTheBackground_AndKeepsTheListUntilTheRankingLands()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var vm = new DiscoverViewModel(
                new DataStore(
                    new AppData { Settings = new UserSettings { McpRegistryUrls = ["https://registry.test"] } },
                    Path.Combine(Path.GetTempPath(), $"lumi-discover-grid-{Guid.NewGuid():N}")),
                new PluginCatalogService(static () => null, static () => { }),
                new McpRegistryClient(new HttpClient(new StubRegistry(_ => Page(0, 0, cursor: null)))),
                static () => null);
            await vm.EnsureLoadedAsync();
            var listings = Enumerable.Range(0, 200)
                .Select(i => Plugin($"helper-{i:000}", "Keeps things tidy"))
                .Append(Plugin("weather-forecast", "Forecasts for any city"))
                .ToList();
            vm.ApplyPlugins(listings, []);
            vm.ShowAllCommand.Execute(null);
            var shown = vm.PluginPreview.ToList();
            Assert.Equal(DiscoverViewModel.PreviewCount, shown.Count);

            // Typing never ranks on the UI thread: the list keeps what it shows until the ranking lands.
            vm.SearchQuery = "weather";
            Assert.Equal(shown, vm.PluginPreview);
            await WaitFor(() => vm.PluginPreview.Count == 1);
            Assert.Equal("weather-forecast", vm.PluginPreview[0].Listing!.Name);

            // Coming back to a query already ranked shows its plugins at once.
            vm.SearchQuery = "weath";
            vm.SearchQuery = "weather";
            Assert.Equal("weather-forecast", Assert.Single(vm.PluginPreview).Listing!.Name);

            // Plugins that load later are ranked for the query too.
            vm.ApplyPlugins(listings.Append(Plugin("weather-radar", "Rain maps")), []);
            vm.ShowAllCommand.Execute(null);
            await WaitFor(() => vm.PluginPreview.Count == 2);

            // Clearing the search shows everything again at once.
            vm.SearchQuery = "";
            Assert.Equal(shown, vm.PluginPreview);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AddingAMarketplace_ShowsItsDownload_AndCancelStopsIt()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc();
            var download = new FakeMarketplaceDownload(fixture.Root, rpc);
            rpc.OnMarketplaceAdd = () =>
            {
                download.Begin();
                download.Receive(2048);
            };
            var vm = PluginGallery(fixture, download.Service(rpc));
            vm.ShowSourcesCommand.Execute(null);
            var view = new DiscoverView { DataContext = vm };
            var window = new Window { Content = view, Width = 1100, Height = 900 };
            window.Show();
            try
            {
                vm.NewMarketplace = "contoso/plugin-catalog";
                var adding = vm.AddMarketplaceCommand.ExecuteAsync(null);
                await WaitFor(() => vm.AddMarketplaceStatus.StartsWith("Downloading · 2.0 KB · 0:0", StringComparison.Ordinal));
                Assert.Equal("Adding contoso/plugin-catalog", vm.AddingMarketplaceTitle);
                Assert.False(vm.IsAddingRegistry);

                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var row = view.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "DiscoverMarketplaceProgress");
                var cancel = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "DiscoverCancelMarketplaceButton");
                Assert.True(row.IsEffectivelyVisible);
                Assert.True(row.Bounds.Height > 0);
                Assert.True(cancel.IsEffectivelyEnabled);
                Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == vm.AddMarketplaceStatus && text.IsEffectivelyVisible);

                vm.CancelAddMarketplaceCommand.Execute(null);
                Assert.Equal("Stopping the download…", vm.AddMarketplaceStatus);
                Assert.False(vm.CancelAddMarketplaceCommand.CanExecute(null));
                await adding;

                Assert.Equal("Stopped adding contoso/plugin-catalog", vm.Toast);
                Assert.False(vm.HasSourceError);
                Assert.False(vm.IsAddingMarketplace);
                Assert.False(vm.IsAddingSource);
                Assert.Equal("contoso/plugin-catalog", vm.NewMarketplace);
                Assert.Equal([FakeMarketplaceDownload.GitProcessId], download.Stopped);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.False(row.IsEffectivelyVisible);
            }
            finally
            {
                view.DataContext = null;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Failed to fetch git marketplace from the provided URL.", false)]
    [InlineData(null, true)]
    public async Task AnAddLumiStoppedWaitingFor_ShowsHowItEnded_UnlessANewerStatusReplacedItsWarning(string? failure, bool newerStatus)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc();
            var download = new FakeMarketplaceDownload(fixture.Root, rpc);
            var vm = PluginGallery(fixture, download.Service(rpc));
            vm.ShowSourcesCommand.Execute(null);

            // Lumi never stops an add at a ref, so Cancel only stops waiting for it.
            vm.NewMarketplace = "contoso/plugin-catalog#main";
            var adding = vm.AddMarketplaceCommand.ExecuteAsync(null);
            await WaitFor(() => vm.CancelAddMarketplaceCommand.CanExecute(null));
            vm.CancelAddMarketplaceCommand.Execute(null);
            await adding;
            var warning = string.Format(Loc.Discover_AddStillRunning, "contoso/plugin-catalog#main");
            Assert.Equal(warning, vm.SourceError);
            Assert.DoesNotContain(vm.MarketplaceRows, row => row.Name == "plugin-catalog");
            if (newerStatus)
            {
                vm.NewRegistry = "not a registry";
                await vm.AddRegistryCommand.ExecuteAsync(null);
            }

            var status = vm.SourceError;

            // The runtime finishes the add on its own.
            if (failure is null)
            {
                rpc.MarketplaceAdd.SetResult("plugin-catalog");
                await WaitFor(() => vm.MarketplaceRows.Any(row => row.Name == "plugin-catalog"));
                Assert.Equal(newerStatus ? status : null, vm.SourceError);
            }
            else
            {
                rpc.MarketplaceAdd.SetException(new InvalidOperationException(failure));
                await WaitFor(() => vm.SourceError != warning);
                Assert.Contains(failure, vm.SourceError);
                Assert.StartsWith("Couldn't add that source", vm.SourceError);
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAddThatEndsInTheBackground_ReportsAFailedReload_UnlessANewerStatusShows(bool newerStatus)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            using var fixture = new PluginCatalogFixture();
            using var rpc = new PluginCatalogRpc();
            var download = new FakeMarketplaceDownload(fixture.Root, rpc);
            var vm = PluginGallery(fixture, download.Service(rpc));
            vm.ShowSourcesCommand.Execute(null);
            vm.NewMarketplace = "contoso/plugin-catalog#main";
            var adding = vm.AddMarketplaceCommand.ExecuteAsync(null);
            await WaitFor(() => vm.CancelAddMarketplaceCommand.CanExecute(null));
            vm.CancelAddMarketplaceCommand.Execute(null);
            await adding;

            // The runtime adds it later; Discover's reload waits for the list...
            var list = rpc.MarketplaceList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rpc.MarketplaceAdd.SetResult("plugin-catalog");
            await WaitFor(() => vm.SourceError is null);
            if (newerStatus)
            {
                vm.NewRegistry = "not a registry";
                await vm.AddRegistryCommand.ExecuteAsync(null);
            }

            var status = vm.SourceError;

            // ...which then fails. Only the reload of Sources rebuilds its rows after a failed list.
            var reloaded = false;
            vm.MarketplaceRows.CollectionChanged += (_, _) => reloaded = true;
            list.SetException(new InvalidOperationException("The marketplace list is unavailable."));
            await WaitFor(() => reloaded);
            if (newerStatus)
                Assert.Same(status, vm.SourceError);
            else
                Assert.Contains("The marketplace list is unavailable.", vm.SourceError);
        }, CancellationToken.None);
    }

    [Fact]
    public void DownloadStatus_SaysWhatHasArrivedAndForHowLong()
    {
        Loc.Load("en");
        Assert.Equal("Starting the download · 0:04", DiscoverViewModel.DescribeDownload(null, TimeSpan.FromSeconds(4)));
        Assert.Equal("Downloading · 547.0 MB · 6:32", DiscoverViewModel.DescribeDownload(
            new MarketplaceDownloadProgress(MarketplaceDownloadPhase.Downloading, 547L * 1024 * 1024), new TimeSpan(0, 6, 32)));
        Assert.Equal("Writing files · 618.0 MB downloaded · 1:02:05", DiscoverViewModel.DescribeDownload(
            new MarketplaceDownloadProgress(MarketplaceDownloadPhase.Unpacking, 618L * 1024 * 1024), new TimeSpan(1, 2, 5)));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(10))
                throw new TimeoutException("The grid did not reach the expected state.");
            await Task.Delay(5);
        }
    }

    private static PluginListing Plugin(string name, string description)
        => new(name, "market", description, "1.0.0", null, null, null, null, null, [], null);

    private static string Page(int first, int count, string? cursor, string owner = "acme")
    {
        var servers = Enumerable.Range(first, count).Select(i =>
            $$"""{ "server": { "name": "{{owner}}/server-{{i:000}}", "title": "Server {{i}}", "version": "1.0.0", "remotes": [ { "type": "streamable-http", "url": "https://{{owner}}.example/{{i}}" } ] } }""");
        var next = cursor is null ? "" : $$""", "nextCursor": "{{cursor}}" """;
        return $$"""{ "servers": [ {{string.Join(",", servers)}} ], "metadata": { "count": {{count}}{{next}} } }""";
    }

    /// <summary>Answers with the given body, or fails with 500 when there is none.</summary>
    private sealed class StubRegistry(Func<string, string?> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request.RequestUri!.ToString()) is { } body
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.InternalServerError));
    }
}
