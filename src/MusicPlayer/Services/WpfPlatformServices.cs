using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using MusicPlayer.Abstractions;
using MusicPlayer.Views;

namespace MusicPlayer.Services;

/// <summary>
/// Preserved WPF implementations of the platform-agnostic abstractions defined in
/// <c>MusicPlayer.Core/Abstractions/PlatformAbstractions.cs</c>:
/// <list type="bullet">
///   <item><description><see cref="WpfUiDispatcher"/> (<see cref="IUiDispatcher"/>)</description></item>
///   <item><description><see cref="WpfAppTimer"/> / <see cref="WpfAppTimerFactory"/> (<see cref="IAppTimer"/> / <see cref="IAppTimerFactory"/>)</description></item>
///   <item><description><see cref="WpfDialogFilePicker"/> (<see cref="IDialogFilePicker"/>)</description></item>
///   <item><description><see cref="WpfAppLifecycle"/> (<see cref="IAppLifecycle"/>)</description></item>
/// </list>
/// Currently unused by the WPF application (retained for future architectural decoupling).
/// </summary>
public sealed class WpfUiDispatcher : IUiDispatcher
{
    private readonly Dispatcher _dispatcher;

    public WpfUiDispatcher(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    public bool HasThreadAccess => _dispatcher.CheckAccess();

    public void Enqueue(Action action)
    {
        if (HasThreadAccess) action();
        else _dispatcher.BeginInvoke(action);
    }

    public Task EnqueueAsync(Action action)
    {
        if (HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }
        return _dispatcher.InvokeAsync(action).Task;
    }

    public async Task EnqueueAsync(Func<Task> asyncAction)
    {
        if (HasThreadAccess)
        {
            await asyncAction();
            return;
        }
        await await _dispatcher.InvokeAsync(asyncAction).Task;
    }
}

public sealed class WpfAppTimer : IAppTimer
{
    private readonly DispatcherTimer _timer = new();

    public TimeSpan Interval
    {
        get => _timer.Interval;
        set => _timer.Interval = value;
    }

    public bool IsRunning => _timer.IsEnabled;

    public event EventHandler? Tick;

    public WpfAppTimer()
    {
        _timer.Tick += OnTick;
    }

    private void OnTick(object? sender, EventArgs e) => Tick?.Invoke(this, e);

    public void Start() => _timer.Start();

    public void Stop() => _timer.Stop();

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
    }
}

public sealed class WpfAppTimerFactory : IAppTimerFactory
{
    public IAppTimer CreateTimer() => new WpfAppTimer();
}

public sealed class WpfDialogFilePicker : IDialogFilePicker
{
    public Task<string?> PickFolderAsync(string? title = null)
    {
        var dlg = new OpenFolderDialog
        {
            Title = title ?? "Select Folder"
        };
        return Task.FromResult(dlg.ShowDialog().GetValueOrDefault() ? dlg.FolderName : null);
    }

    public Task<string?> PickFileAsync(string title, string filterDescription, params string[] extensions)
    {
        string extFilter = extensions is { Length: > 0 }
            ? string.Join(";", System.Linq.Enumerable.Select(extensions, e => e.StartsWith("*") ? e : $"*{e}"))
            : "*.*";
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = $"{filterDescription}|{extFilter}|All files (*.*)|*.*"
        };
        return Task.FromResult(dlg.ShowDialog().GetValueOrDefault() ? dlg.FileName : null);
    }

    public Task<bool> ConfirmAsync(string title, string message)
    {
        var result = MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question);
        return Task.FromResult(result == MessageBoxResult.Yes);
    }

    public Task ShowMessageAsync(string title, string message)
    {
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        return Task.CompletedTask;
    }

    public Task<string?> PromptTextAsync(string title, string prompt, string? defaultValue = null)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 380,
            Height = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };
        if (Application.Current?.MainWindow != null)
            dialog.Owner = Application.Current.MainWindow;

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 8) });
        var input = new System.Windows.Controls.TextBox { Text = defaultValue ?? string.Empty, Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(input);
        var okBtn = new System.Windows.Controls.Button { Content = "OK", Width = 80, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
        okBtn.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        panel.Children.Add(okBtn);
        dialog.Content = panel;

        return Task.FromResult(dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(input.Text)
            ? input.Text.Trim()
            : null);
    }
}

public sealed class WpfAppLifecycle : IAppLifecycle
{
    public void Shutdown()
    {
        try { Application.Current?.Shutdown(); } catch { }
    }
}
