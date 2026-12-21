using AwAUI.UI;
using Octopus.App.Shell;

namespace Octopus.App.Windows;

/// <summary>
/// Tracks live detached session windows created from <see cref="DetachedSessionWindowHost"/>,
/// manages focus and re-docking on window close, and degrades gracefully when no desktop
/// <see cref="DesktopApplicationLifetime"/> is active (e.g. headless node unit tests).
/// </summary>
public sealed class DetachedSessionWindowManager : IDisposable
{
    private readonly Dictionary<string, DetachedEntry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    public int ActiveCount => _entries.Count;

    public IReadOnlyCollection<string> DetachedKeys => _entries.Keys;

    public event EventHandler? Changed;

    public bool IsDetached(string key) => !string.IsNullOrEmpty(key) && _entries.ContainsKey(key);

    public DetachedSessionWindowModel? FindModel(string key) =>
        !string.IsNullOrEmpty(key) && _entries.TryGetValue(key, out var entry) ? entry.Model : null;

    public Window? FindWindow(string key) =>
        !string.IsNullOrEmpty(key) && _entries.TryGetValue(key, out var entry) ? entry.Window : null;

    /// <summary>
    /// Detaches a session from its dock into a frameless standalone window via <see cref="DetachedSessionWindowHost"/>.
    /// Closing the detached window automatically re-docks the live content back into the main workspace.
    /// </summary>
    public bool Detach(
        DetachedSessionWindowModel model,
        Func<Node, Node?> detachFromDock,
        Action<Node?> reattachToDock,
        Window? owner = null,
        Node? rightDrawerContent = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(detachFromDock);
        ArgumentNullException.ThrowIfNull(reattachToDock);

        if (_entries.ContainsKey(model.Key))
        {
            Focus(model.Key);
            return true;
        }

        var placeholder = new DetachedSessionPlaceholderView
        {
            SessionTitle = model.Title,
            OnFocusWindow = () => Focus(model.Key),
            OnReattach = () => Reattach(model.Key),
        };

        var liveContent = detachFromDock(placeholder);
        if (liveContent is null)
        {
            return false;
        }

        var window = DetachedSessionWindowHost.CreateDetachedWindow(model, liveContent, rightDrawerContent, owner);
        var chrome = window.Content is DetachedSessionWindowHost host ? host.Chrome : null;

        void OnClosed(Window _) => CompleteReattach(model.Key, closeWindow: false);
        void OnModelCloseRequested(object? sender, EventArgs e)
        {
            // When running without a DesktopApplicationLifetime (headless MountNode tests), the window is not shown,
            // so Chrome.Close()/Window.Close() does not raise Closed; complete re-dock explicitly.
            if (!window.IsShown)
            {
                CompleteReattach(model.Key, closeWindow: false);
            }
        }

        var entry = new DetachedEntry(model, window, chrome, liveContent, reattachToDock, OnClosed, OnModelCloseRequested);
        _entries[model.Key] = entry;
        window.Closed += OnClosed;
        model.CloseRequested += OnModelCloseRequested;

        if (CanShowStandaloneWindows())
        {
            ShowWindowSafely(entry, owner);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool Focus(string key)
    {
        if (_disposed || !_entries.TryGetValue(key, out var entry))
        {
            return false;
        }

        if (entry.Window.IsShown && !entry.Window.IsClosed)
        {
            if (entry.Chrome is not null)
            {
                entry.Chrome.RestoreForeground();
            }
            else
            {
                WindowsMinimizeRestoreGuard.EnsureRestoredAndForeground(entry.Window);
            }
        }

        return true;
    }

    public bool Reattach(string key) => CompleteReattach(key, closeWindow: true);

    public void CloseAll()
    {
        foreach (var key in _entries.Keys.ToList())
        {
            CompleteReattach(key, closeWindow: true);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseAll();
    }

    private static bool CanShowStandaloneWindows() =>
        Application.Current?.Lifetime is DesktopApplicationLifetime;

    private void ShowWindowSafely(DetachedEntry entry, Window? owner)
    {
        var mountedRoot = DetachedSessionWindowHost.FindMountedRoot(entry.SessionContent);
        if (mountedRoot is null)
        {
            entry.Window.Show();
            return;
        }

        // Fallback for callers without a viewFactory: the returned node may still be mounted in the
        // owner window's UIRoot until it reconciles the placeholder in place. Flush synchronously when
        // outside an active frame, or defer onto the UI dispatcher so UIRoot.Mount never throws.
        if (mountedRoot.NeedsFrame)
        {
            try
            {
                mountedRoot.RunFrame();
            }
            catch (InvalidOperationException)
            {
                // Currently inside RunFrame/Pipeline; defer showing until after the current frame finishes.
            }

            mountedRoot = DetachedSessionWindowHost.FindMountedRoot(entry.SessionContent);
        }

        if (mountedRoot is null)
        {
            entry.Window.Show();
            return;
        }

        var dispatcher = mountedRoot.Host?.Dispatcher
            ?? owner?.Host?.Dispatcher
            ?? (Application.Current?.Lifetime as DesktopApplicationLifetime)?.MainWindow?.Host?.Dispatcher;

        if (dispatcher is null)
        {
            CompleteReattach(entry.Model.Key, closeWindow: false);
            return;
        }

        void TryShowDeferred(int remainingAttempts)
        {
            if (_disposed
                || !_entries.TryGetValue(entry.Model.Key, out var current)
                || !ReferenceEquals(current, entry)
                || entry.Window.IsShown
                || entry.Window.IsClosed)
            {
                return;
            }

            var stillMountedRoot = DetachedSessionWindowHost.FindMountedRoot(entry.SessionContent);
            if (stillMountedRoot is not null && stillMountedRoot.NeedsFrame)
            {
                try
                {
                    stillMountedRoot.RunFrame();
                }
                catch (InvalidOperationException)
                {
                    // Still inside an active frame; retry on next dispatcher turn.
                }

                stillMountedRoot = DetachedSessionWindowHost.FindMountedRoot(entry.SessionContent);
            }

            if (stillMountedRoot is null)
            {
                entry.Window.Show();
                return;
            }

            if (remainingAttempts > 0)
            {
                dispatcher.Post(() => TryShowDeferred(remainingAttempts - 1));
            }
            else
            {
                // Abort rather than letting UIRoot.Mount throw on an already-mounted component.
                CompleteReattach(entry.Model.Key, closeWindow: false);
            }
        }

        dispatcher.Post(() => TryShowDeferred(remainingAttempts: 3));
    }

    private bool CompleteReattach(string key, bool closeWindow)
    {
        if (!_entries.Remove(key, out var entry))
        {
            return false;
        }

        entry.Window.Closed -= entry.ClosedHandler;
        entry.Model.CloseRequested -= entry.ModelCloseHandler;
        entry.Chrome?.Dispose();

        // Close the detached window first so its UIHost unmounts DetachedSessionWindowHost and
        // SessionContent before returning control to the main dock (and never mutate Window.Content
        // while IsShown is true, which AwAUI.UI.Window forbids).
        if (closeWindow && entry.Window.IsShown && !entry.Window.IsClosed)
        {
            entry.Window.Close();
        }

        // When invoked from Window.Closed (user closed the OS window), UIHost.Dispose() runs in a
        // finally block after Closed returns. Unmount the detached window's own UIRoot proactively
        // without invoking its render pipeline so fallback callers without a viewFactory never receive
        // a node that is still mounted in the closing window.
        if (entry.Window.IsClosed
            && entry.Window.Content is Component { IsMounted: true, Root: { RootNode: not null } detachedRoot })
        {
            var pipeline = detachedRoot.Pipeline;
            detachedRoot.Pipeline = null;
            try
            {
                detachedRoot.Unmount();
            }
            catch (InvalidOperationException)
            {
                // If closing occurred re-entrantly inside a frame, UIHost.Dispose() will finish unmounting.
            }
            finally
            {
                detachedRoot.Pipeline = pipeline;
            }
        }

        if (!entry.Window.IsShown)
        {
            entry.Window.Content = null;
        }

        entry.ReattachToDock(entry.SessionContent);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private sealed record DetachedEntry(
        DetachedSessionWindowModel Model,
        Window Window,
        AwWindowChromeController? Chrome,
        Node SessionContent,
        Action<Node?> ReattachToDock,
        Action<Window> ClosedHandler,
        EventHandler ModelCloseHandler);
}
