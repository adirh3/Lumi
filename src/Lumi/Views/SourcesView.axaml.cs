using Avalonia.Controls;
using Lumi.Services.Sources;
using Lumi.ViewModels;

namespace Lumi.Views;

public partial class SourcesView : UserControl
{
    private SourcesViewModel? _viewModel;

    public SourcesView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Follow(DataContext as SourcesViewModel);
        AttachedToVisualTree += (_, _) => Follow(DataContext as SourcesViewModel);
        DetachedFromVisualTree += (_, _) => Follow(null);
    }

    private void Follow(SourcesViewModel? viewModel)
    {
        if (_viewModel is not null) _viewModel.LoginRequested -= ShowSignIn;
        _viewModel = viewModel;
        if (_viewModel is not null) _viewModel.LoginRequested += ShowSignIn;
    }

    private async void ShowSignIn(SourceLogin login)
    {
        SourceSignInHost.Content = new SourceSignInView(login, _viewModel!.Store);
        SourceSignInHost.IsVisible = true;
        SourcesContent.IsVisible = false;
        await login.Completion;
        SourceSignInHost.Content = null;
        SourceSignInHost.IsVisible = false;
        SourcesContent.IsVisible = true;
    }
}
