namespace Octopus.App.Settings.Remote;

/// <summary>
/// Singleton hand-off channel so any "Configure" entry point (sidebar device switcher, project panel header,
/// Remote Hosts page, or Account &amp; Cloud card) can select a specific target host in
/// <see cref="SettingsViewModel"/> whether the Settings overlay is freshly opened or already open.
/// </summary>
public sealed class RemoteHostSettingsBridge
{
    private readonly Lock _gate = new();
    private string? _pendingHostId;

    public event EventHandler<string>? HostRequested;

    public void Publish(string hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return;
        var trimmed = hostId.Trim();
        EventHandler<string>? handlers;
        lock (_gate)
        {
            handlers = HostRequested;
            if (handlers is null)
            {
                _pendingHostId = trimmed;
            }
        }
        handlers?.Invoke(this, trimmed);
    }

    public string? TakePending()
    {
        lock (_gate)
        {
            var pending = _pendingHostId;
            _pendingHostId = null;
            return pending;
        }
    }
}
