using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Settings;

public enum SettingsDeviceKind
{
    Local,
    Cloud,
    Peer,
}

/// <summary>One target device selectable in the Settings sidebar device switcher (local computer, Octopus Cloud, or paired remote host).</summary>
public sealed partial class SettingsDeviceOption : ObservableObject
{
    public const string LocalKey = "local";

    public static string RemoteKey(string hostId) => $"remote:{hostId}";

    private readonly Action<SettingsDeviceOption> _select;

    public SettingsDeviceOption(
        string key,
        string? hostId,
        SettingsDeviceKind kind,
        string name,
        string subtitle,
        string statusBadge,
        bool isOnline,
        bool isConnecting,
        bool isHibernated,
        string? cloudMachineId,
        Action<SettingsDeviceOption> select)
    {
        Key = key;
        HostId = hostId;
        Kind = kind;
        Name = name;
        Subtitle = subtitle;
        StatusBadge = statusBadge;
        IsOnline = isOnline;
        IsConnecting = isConnecting;
        IsHibernated = isHibernated;
        CloudMachineId = cloudMachineId;
        _select = select;
        SelectCommand = new RelayCommand(() => _select(this));
    }

    public string Key { get; }
    public string? HostId { get; }
    public SettingsDeviceKind Kind { get; }
    public string Name { get; }
    public string Subtitle { get; }
    public string StatusBadge { get; }
    public bool IsOnline { get; }
    public bool IsConnecting { get; }
    public bool IsHibernated { get; }
    public bool IsOffline => !IsOnline && !IsConnecting;
    public string? CloudMachineId { get; }

    public bool IsLocal => Kind == SettingsDeviceKind.Local;
    public bool IsCloud => Kind == SettingsDeviceKind.Cloud;
    public bool IsPeer => Kind == SettingsDeviceKind.Peer;

    public LucideIconKind IconKind => Kind switch
    {
        SettingsDeviceKind.Cloud => LucideIconKind.Cloud,
        SettingsDeviceKind.Peer => LucideIconKind.Monitor,
        _ => LucideIconKind.Laptop,
    };

    public IBrush AvatarBrush => Kind switch
    {
        SettingsDeviceKind.Cloud => CloudBrush,
        SettingsDeviceKind.Peer when IsOffline => OfflineBrush,
        SettingsDeviceKind.Peer => PeerBrush,
        _ => LocalBrush,
    };

    public BadgeTone StatusBadgeTone => Kind switch
    {
        SettingsDeviceKind.Local => BadgeTone.Info,
        SettingsDeviceKind.Cloud when IsOnline => BadgeTone.Info,
        SettingsDeviceKind.Cloud when IsConnecting => BadgeTone.Info,
        SettingsDeviceKind.Cloud => BadgeTone.Neutral,
        SettingsDeviceKind.Peer when IsOnline => BadgeTone.Success,
        SettingsDeviceKind.Peer when IsConnecting => BadgeTone.Warning,
        _ => BadgeTone.Warning,
    };

    [ObservableProperty]
    private bool _isSelected;

    public IRelayCommand SelectCommand { get; }

    private static readonly IBrush LocalBrush = new SolidColorBrush(Color.Parse("#5b5bd6"));
    private static readonly IBrush CloudBrush = new SolidColorBrush(Color.Parse("#0284c7"));
    private static readonly IBrush PeerBrush = new SolidColorBrush(Color.Parse("#7c3aed"));
    private static readonly IBrush OfflineBrush = new SolidColorBrush(Color.Parse("#525866"));
}
