using System;
using System.Threading.Tasks;

namespace MusicPlayer.Abstractions;

/// <summary>
/// Marshals work onto the application's UI thread without coupling ViewModels to WPF or WinUI dispatchers.
/// </summary>
public interface IUiDispatcher
{
    bool HasThreadAccess { get; }
    void Enqueue(Action action);
    Task EnqueueAsync(Action action);
    Task EnqueueAsync(Func<Task> asyncAction);
}

/// <summary>
/// Platform-agnostic repeating UI timer (replaces WPF DispatcherTimer / WinUI DispatcherQueueTimer).
/// </summary>
public interface IAppTimer : IDisposable
{
    TimeSpan Interval { get; set; }
    bool IsRunning { get; }
    event EventHandler? Tick;
    void Start();
    void Stop();
}

/// <summary>
/// Factory for creating <see cref="IAppTimer"/> instances bound to the UI dispatcher.
/// </summary>
public interface IAppTimerFactory
{
    IAppTimer CreateTimer();
}

/// <summary>
/// Platform-agnostic file/folder picker and user confirmation/alert dialogs.
/// </summary>
public interface IDialogFilePicker
{
    Task<string?> PickFolderAsync(string? title = null);
    Task<string?> PickFileAsync(string title, string filterDescription, params string[] extensions);
    Task<bool> ConfirmAsync(string title, string message);
    Task ShowMessageAsync(string title, string message);
    Task<string?> PromptTextAsync(string title, string prompt, string? defaultValue = null);
}

/// <summary>
/// Platform-agnostic application lifecycle operations.
/// </summary>
public interface IAppLifecycle
{
    void Shutdown();
}
