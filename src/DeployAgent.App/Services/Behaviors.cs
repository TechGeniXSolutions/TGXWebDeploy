using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DeployAgent.App.Services;

/// <summary>Small view-only behaviors that XAML can attach to controls.</summary>
public static class Behaviors
{
    /// <summary>Keeps the last item of a list in view while true.</summary>
    public static readonly DependencyProperty FollowNewestProperty = DependencyProperty.RegisterAttached(
        "FollowNewest", typeof(bool), typeof(Behaviors), new PropertyMetadata(false, OnFollowNewestChanged));

    public static bool GetFollowNewest(DependencyObject element) => (bool)element.GetValue(FollowNewestProperty);
    public static void SetFollowNewest(DependencyObject element, bool value) => element.SetValue(FollowNewestProperty, value);

    private static void OnFollowNewestChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var list = (ListBox)element;
        // Subscribe once per list; the handler itself checks whether following is still on.
        if (!(bool)list.GetValue(IsWatchedProperty))
        {
            list.SetValue(IsWatchedProperty, true);
            ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, _) =>
            {
                if (GetFollowNewest(list))
                    ScrollToNewest(list);
            };
        }
        if ((bool)e.NewValue)
            ScrollToNewest(list);
    }

    private static readonly DependencyProperty IsWatchedProperty = DependencyProperty.RegisterAttached(
        "IsWatched", typeof(bool), typeof(Behaviors), new PropertyMetadata(false));

    // Wait until the new row has been laid out.
    private static void ScrollToNewest(ListBox list) => list.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
    {
        if (list.Items.Count > 0)
            list.ScrollIntoView(list.Items[^1]);
    });

    /// <summary>Makes a button copy this text to the clipboard.</summary>
    public static readonly DependencyProperty CopyTextProperty = DependencyProperty.RegisterAttached(
        "CopyText", typeof(string), typeof(Behaviors), new PropertyMetadata(null, (element, e) =>
        {
            var button = (Button)element;
            if (e.OldValue is null)
                button.Click += OnCopyClick;
        }));

    public static string? GetCopyText(DependencyObject element) => (string?)element.GetValue(CopyTextProperty);
    public static void SetCopyText(DependencyObject element, string? value) => element.SetValue(CopyTextProperty, value);

    private static void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        try
        {
            Clipboard.SetText(GetCopyText(button) ?? "");
            button.Content = "Copied";
        }
        catch (ExternalException)
        {
            // Another program is holding the clipboard.
            button.Content = "Try again";
        }
    }

    /// <summary>Makes screen readers announce a live region when it appears.</summary>
    public static readonly DependencyProperty AnnounceOnLoadProperty = DependencyProperty.RegisterAttached(
        "AnnounceOnLoad", typeof(bool), typeof(Behaviors), new PropertyMetadata(false, (element, _) =>
            ((FrameworkElement)element).Loaded += (sender, _) =>
                UIElementAutomationPeer.CreatePeerForElement((UIElement)sender)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged)));

    public static bool GetAnnounceOnLoad(DependencyObject element) => (bool)element.GetValue(AnnounceOnLoadProperty);
    public static void SetAnnounceOnLoad(DependencyObject element, bool value) => element.SetValue(AnnounceOnLoadProperty, value);
}
