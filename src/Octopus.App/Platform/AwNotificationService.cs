using AwAUI.Platform;

namespace Octopus.App.Platform;

/// <summary>Platform-neutral system notification adapter backed by <see cref="NotificationService"/>.</summary>
public sealed class AwNotificationService : IDisposable
{
    private NotificationService? _service;
    private bool _disposed;

    public AwNotificationService(NotificationService? service)
    {
        Attach(service);
    }

    public bool IsSupported => _service is not null;

    public NotificationCapabilities Capabilities => _service?.Capabilities ?? NotificationCapabilities.None;

    public event Action<NotificationActivatedEventArgs>? Activated;

    public event Action<NotificationDismissedEventArgs>? Dismissed;

    /// <summary>Attaches or replaces the backing <see cref="NotificationService"/> after construction.</summary>
    public void Attach(NotificationService? service)
    {
        if (_disposed || ReferenceEquals(_service, service))
        {
            return;
        }

        if (_service is not null)
        {
            _service.Activated -= OnActivated;
            _service.Dismissed -= OnDismissed;
        }

        _service = service;
        if (_service is not null)
        {
            _service.Activated += OnActivated;
            _service.Dismissed += OnDismissed;
        }
    }

    public Task<NotificationPermission> GetPermissionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _service is not null
            ? _service.GetPermissionAsync()
            : Task.FromResult(NotificationPermission.Unsupported);
    }

    public Task<NotificationPermission> RequestPermissionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _service is not null
            ? _service.RequestPermissionAsync()
            : Task.FromResult(NotificationPermission.Unsupported);
    }

    public Task RegisterChannelAsync(NotificationChannel channel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        cancellationToken.ThrowIfCancellationRequested();
        return _service is not null ? _service.RegisterChannelAsync(channel) : Task.CompletedTask;
    }

    public Task<string?> ShowAsync(NotificationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return _service is not null
            ? _service.ShowAsync(request, cancellationToken)
            : Task.FromResult<string?>(null);
    }

    public Task<string?> ShowAsync(string title, string body, string? id = null, CancellationToken cancellationToken = default) =>
        ShowAsync(new NotificationRequest { Id = id, Title = title, Body = body }, cancellationToken);

    public Task CloseAsync(string notificationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notificationId);
        cancellationToken.ThrowIfCancellationRequested();
        return _service is not null ? _service.CloseAsync(notificationId) : Task.CompletedTask;
    }

    public Task ClearAllAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _service is not null ? _service.ClearAllAsync() : Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_service is not null)
        {
            _service.Activated -= OnActivated;
            _service.Dismissed -= OnDismissed;
        }
    }

    private void OnActivated(NotificationActivatedEventArgs args) => Activated?.Invoke(args);

    private void OnDismissed(NotificationDismissedEventArgs args) => Dismissed?.Invoke(args);
}
