using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeployAgent.App.Services;

namespace DeployAgent.App.ViewModels;

public enum NotificationKind { Info, Success, Warning, Error }

public sealed record Notification(NotificationKind Kind, string Title, string Detail, DateTimeOffset Time)
{
    public string TimeText => Time.ToString("t");
    public string AccessibleText => $"{Kind}: {Title}. {Detail}";
}

public interface INotifier
{
    /// <summary>Shows a short message and keeps it in the notification list. Call from any thread.</summary>
    void Notify(NotificationKind kind, string title, string detail);
}

/// <summary>Holds the toasts on screen and the list behind the bell in the top bar.</summary>
public sealed partial class NotificationCenter(IUiDispatcher dispatcher, TimeProvider time) : ObservableObject, INotifier
{
    public const int Capacity = 50;
    public const int MaxToasts = 3;
    public static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(6);

    public ObservableCollection<Notification> Items { get; } = [];
    public ObservableCollection<Notification> Toasts { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread), nameof(BellText))]
    public partial int UnreadCount { get; private set; }

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    public bool HasUnread => UnreadCount > 0;
    public bool IsEmpty => Items.Count == 0;
    public string BellText => UnreadCount == 0 ? "Notifications" : $"Notifications, {UnreadCount} new";

    public void Notify(NotificationKind kind, string title, string detail)
    {
        var notification = new Notification(kind, title, detail, time.GetLocalNow());
        dispatcher.Post(() => Add(notification));
        // Errors stay until the user dismisses them.
        if (kind != NotificationKind.Error)
            _ = ExpireAsync(notification);
    }

    private void Add(Notification notification)
    {
        Items.Insert(0, notification);
        if (Items.Count > Capacity)
            Items.RemoveAt(Capacity);
        if (!IsOpen)
            UnreadCount++;
        OnPropertyChanged(nameof(IsEmpty));

        Toasts.Add(notification);
        // Make room by dropping the oldest toast that would have gone away by itself.
        if (Toasts.Count > MaxToasts)
            Toasts.Remove(Toasts.FirstOrDefault(t => t.Kind != NotificationKind.Error) ?? Toasts[0]);
    }

    private async Task ExpireAsync(Notification notification)
    {
        await Task.Delay(ToastDuration, time).ConfigureAwait(false);
        dispatcher.Post(() => Dismiss(notification));
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (value)
            UnreadCount = 0;
    }

    [RelayCommand]
    private void Dismiss(Notification notification)
    {
        // Compare by reference: two messages can have equal content.
        for (var i = 0; i < Toasts.Count; i++)
        {
            if (ReferenceEquals(Toasts[i], notification))
            {
                Toasts.RemoveAt(i);
                return;
            }
        }
    }

    [RelayCommand]
    private void Clear()
    {
        Items.Clear();
        OnPropertyChanged(nameof(IsEmpty));
    }
}
