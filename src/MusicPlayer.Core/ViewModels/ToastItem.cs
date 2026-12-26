using CommunityToolkit.Mvvm.ComponentModel;

namespace MusicPlayer.ViewModels;

/// <summary>
/// One entry in the unified toast stack. Every toast — transient status
/// toasts and the live Sleep Timer countdown alike — is a normal queue
/// item: newest is inserted at index 0 (top of the bottom-aligned stack),
/// the oldest active item stays calmly at the bottom, and the countdown
/// text updates in place without ever moving. Dismissal is two-phase:
/// <see cref="IsDismissing"/> first plays the exit animation, and only
/// after it completes is the item removed from the collection.
/// </summary>
public partial class ToastItem : ObservableObject
{
    [ObservableProperty] private string _message = string.Empty;
    [ObservableProperty] private string _actionText = string.Empty;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isSleepTimer;
    [ObservableProperty] private bool _isDismissing;

    public bool HasAction => !string.IsNullOrEmpty(ActionText);

    partial void OnActionTextChanged(string value) => OnPropertyChanged(nameof(HasAction));
}
