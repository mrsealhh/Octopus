namespace Octopus.Mobile.Platform;

/// <summary>
/// Marshals state updates and <c>Invalidate()</c> calls from async background continuations
/// back onto the AwAUI UI thread whenever a platform dispatcher is attached.
/// </summary>
internal static class MobileUiDispatcher
{
    public static void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var dispatcher = MobileHost.PlatformBridge?.Platform?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Post(action);
            return;
        }

        action();
    }
}
