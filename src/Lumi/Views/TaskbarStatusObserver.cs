using System.ComponentModel;
using Avalonia.Threading;
using Lumi.ViewModels;

namespace Lumi.Views;

/// <summary>Coalesces inbox and activity changes before updating a shell icon on the UI thread.</summary>
internal sealed class TaskbarStatusObserver : IDisposable
{
    private readonly MainViewModel _main;
    private readonly Func<TaskbarStatus, bool> _apply;
    private TaskbarStatus? _shown = default(TaskbarStatus);
    private bool _queued;
    private bool _disposed;

    internal TaskbarStatusObserver(MainViewModel main, Func<TaskbarStatus, bool> apply)
    {
        _main = main;
        _apply = apply;
        main.PropertyChanged += OnStateChanged;
        QueueRefresh();
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.HasNotifications) or nameof(MainViewModel.CanPauseAllChats)
            or nameof(MainViewModel.HasRunningJobs))
            QueueRefresh();
    }

    internal void Invalidate()
    {
        _shown = null;
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_queued)
            return;
        _queued = true;
        Dispatcher.UIThread.Post(Refresh);
    }

    private void Refresh()
    {
        _queued = false;
        if (_disposed)
            return;

        var status = _main.TaskbarStatus;
        if (status != _shown)
            _shown = _apply(status) ? status : null;
    }

    public void Dispose()
    {
        _disposed = true;
        _main.PropertyChanged -= OnStateChanged;
    }
}
