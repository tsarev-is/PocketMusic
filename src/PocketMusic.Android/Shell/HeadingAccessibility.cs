using Android.OS;
using Android.Views;
using Android.Views.Accessibility;
using Avalonia.Android;
using PocketMusic.Shell;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Passes <c>AutomationProperties.HeadingLevel</c> on to TalkBack until Avalonia does (AvaloniaUI #23142).
/// </summary>
/// <remarks>
/// Avalonia's access helper copies each peer's automation id into <see cref="AccessibilityNodeInfo.ViewIdResourceName"/>.
/// <see cref="HeadingMarker"/> gives every heading a marked automation id; this wrapper of the view's accessibility delegate
/// marks those nodes as headings. Only public API: the delegate and the node provider are forwarded unchanged otherwise.
/// </remarks>
internal static class HeadingAccessibility
{
    /// <summary>
    /// Wraps the accessibility delegate of the Avalonia view, now and whenever the layout brings a new one.
    /// </summary>
    /// <param name="activity">
    /// The activity.
    /// </param>
    public static void Attach(global::Android.App.Activity activity)
    {
        if (activity.Window?.DecorView is not { } decor)
        {
            return;
        }

        decor.ViewTreeObserver?.AddOnGlobalLayoutListener(new LayoutListener(() => Wrap(decor)));
        Wrap(decor);
    }

    private static void Wrap(View view)
    {
        if (view is AvaloniaView && view.GetAccessibilityDelegate() is { } original and not HeadingDelegate)
        {
            view.SetAccessibilityDelegate(new HeadingDelegate(original));
        }

        if (view is ViewGroup group)
        {
            for (var i = 0; i < group.ChildCount; i++)
            {
                if (group.GetChildAt(i) is { } child)
                {
                    Wrap(child);
                }
            }
        }
    }

    private sealed class LayoutListener(System.Action changed) : Java.Lang.Object, ViewTreeObserver.IOnGlobalLayoutListener
    {
        public void OnGlobalLayout() => changed();
    }

    private sealed class HeadingDelegate(View.AccessibilityDelegate inner) : View.AccessibilityDelegate
    {
        private HeadingProvider? _provider;

        public override AccessibilityNodeProvider? GetAccessibilityNodeProvider(View host)
        {
            var provider = inner.GetAccessibilityNodeProvider(host);
            if (provider is null)
            {
                return null;
            }

            if (_provider is null || !ReferenceEquals(_provider.Inner, provider))
            {
                _provider = new HeadingProvider(provider);
            }

            return _provider;
        }

        public override void OnInitializeAccessibilityNodeInfo(View host, AccessibilityNodeInfo info) => inner.OnInitializeAccessibilityNodeInfo(host, info);

        public override bool DispatchPopulateAccessibilityEvent(View host, AccessibilityEvent e) => inner.DispatchPopulateAccessibilityEvent(host, e);

        public override void OnInitializeAccessibilityEvent(View host, AccessibilityEvent e) => inner.OnInitializeAccessibilityEvent(host, e);

        public override void OnPopulateAccessibilityEvent(View host, AccessibilityEvent e) => inner.OnPopulateAccessibilityEvent(host, e);

        public override bool OnRequestSendAccessibilityEvent(ViewGroup host, View child, AccessibilityEvent e) =>
            inner.OnRequestSendAccessibilityEvent(host, child, e);

        public override bool PerformAccessibilityAction(View host, global::Android.Views.Accessibility.Action action, Bundle? args) =>
            inner.PerformAccessibilityAction(host, action, args);

        public override void SendAccessibilityEvent(View host, EventTypes eventType) => inner.SendAccessibilityEvent(host, eventType);

        public override void SendAccessibilityEventUnchecked(View host, AccessibilityEvent e) => inner.SendAccessibilityEventUnchecked(host, e);

        public override void AddExtraDataToAccessibilityNodeInfo(View host, AccessibilityNodeInfo info, string extraDataKey, Bundle? arguments) =>
            inner.AddExtraDataToAccessibilityNodeInfo(host, info, extraDataKey, arguments);
    }

    private sealed class HeadingProvider(AccessibilityNodeProvider inner) : AccessibilityNodeProvider
    {
        public AccessibilityNodeProvider Inner => inner;

        public override AccessibilityNodeInfo? CreateAccessibilityNodeInfo(int virtualViewId)
        {
            var info = inner.CreateAccessibilityNodeInfo(virtualViewId);
            if (info is not null && HeadingMarker.IsMarked(info.ViewIdResourceName))
            {
                info.Heading = true;
            }

            // A control whose touch has a name («Перемотать к строке»): the click action carries it, so TalkBack reads what the
            // double tap does.
            if (info is not null && ActionMarker.LabelOf(info.ViewIdResourceName) is { Length: > 0 } label)
            {
                info.AddAction(new AccessibilityNodeInfo.AccessibilityAction((int)global::Android.Views.Accessibility.Action.Click, new Java.Lang.String(label)));
            }

            return info;
        }

        public override bool PerformAction(int virtualViewId, global::Android.Views.Accessibility.Action action, Bundle? arguments) =>
            inner.PerformAction(virtualViewId, action, arguments);

        public override IList<AccessibilityNodeInfo>? FindAccessibilityNodeInfosByText(string? text, int virtualViewId) =>
            inner.FindAccessibilityNodeInfosByText(text, virtualViewId);

        public override AccessibilityNodeInfo? FindFocus(NodeFocus focus) => inner.FindFocus(focus);

        public override void AddExtraDataToAccessibilityNodeInfo(int virtualViewId, AccessibilityNodeInfo? info, string? extraDataKey, Bundle? arguments) =>
            inner.AddExtraDataToAccessibilityNodeInfo(virtualViewId, info, extraDataKey, arguments);
    }
}
