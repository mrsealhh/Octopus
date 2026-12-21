using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Core.Updates;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Remote.Relay;
using Octopus.Updates;

namespace Octopus.Mobile.Updates;

public interface IMobileUpdatePlatform
{
    string Target { get; }
    string? InstalledVersion { get; }
    string DownloadDirectory { get; }
    bool Install(string packagePath);
}

public enum MobileUpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Ready,
    Failed,
}

/// <summary>
/// Mobile in-app update coordinator wrapping <see cref="ServerUpdateFeed"/>,
/// <see cref="ManifestVerifier"/> (<see cref="UpdateEndpoints.PublicKeys"/>), and
/// <see cref="UpdateDownloader"/> (HTTP Range resume + SHA-256 verification).
/// </summary>
public sealed partial class MobileUpdater : ObservableObject
{
    private readonly IMobileUpdatePlatform? _platform;
    private readonly MobilePreferences _preferences;
    private readonly Func<CancellationToken, Task<UpdateOffer?>>? _checkOverride;
    private readonly IUpdateFeed? _feed;
    private readonly UpdateDownloader? _downloader;
    private readonly AppVersion? _installed;
    private UpdateOffer? _currentOffer;
    private string? _downloadedPackagePath;

    public static MobileUpdater Unsupported { get; } = new(null, MobilePreferences.Current);

    public MobileUpdater(
        IMobileUpdatePlatform? platform,
        MobilePreferences preferences,
        Func<CancellationToken, Task<UpdateOffer?>>? checkOverride = null,
        IUpdateFeed? feed = null,
        UpdateDownloader? downloader = null)
    {
        _platform = platform;
        _preferences = preferences;
        _checkOverride = checkOverride;
        InstalledVersion = platform?.InstalledVersion ?? "1.0.0";
        _ = AppVersion.TryParse(platform?.InstalledVersion, out _installed);

        if (feed is not null || downloader is not null)
        {
            _feed = feed;
            _downloader = downloader;
        }
        else if (platform is not null && checkOverride is null)
        {
            var http = new HttpClient(RelayHttp.CreateHandler(automaticDecompression: true))
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Octopus-Mobile-Updater");
            _feed = new ServerUpdateFeed(http, new ManifestVerifier(UpdateEndpoints.PublicKeys), UpdateEndpoints.UpdateCheckUrl);
            _downloader = new UpdateDownloader(http);
        }
    }

    public bool IsSupported => _platform is not null || _checkOverride is not null || _feed is not null;

    public string InstalledVersion { get; }

    [ObservableProperty] public partial MobileUpdateState State { get; set; } = MobileUpdateState.Idle;
    [ObservableProperty] public partial string? AvailableVersion { get; set; }
    [ObservableProperty] public partial string? ReleaseNotes { get; set; }
    [ObservableProperty] public partial double DownloadProgress { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }

    public async Task CheckQuietlyAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported) return;
        if (_preferences.UpdateDeferredUntil is { } until && until > DateTimeOffset.UtcNow) return;
        await CheckNowAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            State = MobileUpdateState.UpToDate;
            return;
        }

        State = MobileUpdateState.Checking;
        ErrorMessage = null;
        try
        {
            UpdateOffer? offer = null;
            if (_checkOverride is not null)
            {
                offer = await _checkOverride(cancellationToken).ConfigureAwait(false);
            }
            else if (_feed is not null && _platform is not null)
            {
                var floor = _installed
                    ?? (AppVersion.TryParse(InstalledVersion, out var parsed) ? parsed : AppVersion.Parse("0.0.0"));
                var channel = floor.IsPreview ? UpdateChannel.Preview : UpdateChannel.Stable;
                offer = await _feed.FindAsync(floor, channel, _platform.Target, cancellationToken).ConfigureAwait(false);
            }

            _currentOffer = offer?.Asset is not null ? offer : null;
            _downloadedPackagePath = null;

            if (_currentOffer is null)
            {
                State = MobileUpdateState.UpToDate;
                AvailableVersion = null;
                ReleaseNotes = null;
            }
            else
            {
                AvailableVersion = _currentOffer.Version.ToString();
                ReleaseNotes = _currentOffer.Notes;
                State = MobileUpdateState.Available;
                _preferences.UpdateLastSeenVersion = AvailableVersion;
            }
        }
        catch (OperationCanceledException)
        {
            State = MobileUpdateState.Idle;
        }
        catch (Exception ex) when (ex is UpdateException or IOException or HttpRequestException or InvalidOperationException)
        {
            ErrorMessage = DescribeError(ex);
            State = MobileUpdateState.Failed;
        }
    }

    public async Task DownloadAndInstallAsync(CancellationToken cancellationToken = default)
    {
        if (State == MobileUpdateState.Ready
            && _platform is not null
            && _downloadedPackagePath is not null
            && File.Exists(_downloadedPackagePath))
        {
            _ = _platform.Install(_downloadedPackagePath);
            return;
        }

        if (State != MobileUpdateState.Available || _currentOffer?.Asset is not { } asset) return;

        // Unit tests with checkOverride and null platform exercise state transitions without real HTTP/disk I/O.
        if (_platform is null || _downloader is null)
        {
            State = MobileUpdateState.Downloading;
            DownloadProgress = 1.0;
            State = MobileUpdateState.Ready;
            return;
        }

        State = MobileUpdateState.Downloading;
        DownloadProgress = 0;
        ErrorMessage = null;

        try
        {
            var progress = new Progress<Octopus.Updates.DownloadProgress>(p =>
            {
                if (State == MobileUpdateState.Downloading)
                {
                    DownloadProgress = p.Fraction;
                }
            });

            var verifiedPath = await _downloader.DownloadAsync(asset, _platform.DownloadDirectory, progress, cancellationToken)
                .ConfigureAwait(false);
            DeleteOlderPackages(_platform.DownloadDirectory, verifiedPath);

            _downloadedPackagePath = verifiedPath;
            DownloadProgress = 1.0;
            State = MobileUpdateState.Ready;
            _ = _platform.Install(verifiedPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DownloadProgress = 0;
            State = _currentOffer is not null ? MobileUpdateState.Available : MobileUpdateState.Idle;
        }
        catch (Exception ex) when (ex is UpdateException or IOException or HttpRequestException or UnauthorizedAccessException or InvalidOperationException)
        {
            ErrorMessage = DescribeError(ex);
            State = MobileUpdateState.Failed;
        }
    }

    public void Defer(int days = 3)
    {
        _preferences.UpdateDeferredUntil = DateTimeOffset.UtcNow.AddDays(Math.Max(1, days));
        _currentOffer = null;
        _downloadedPackagePath = null;
        State = MobileUpdateState.Idle;
    }

    private static void DeleteOlderPackages(string directory, string keepPath)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (!string.Equals(file, keepPath, StringComparison.Ordinal))
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string DescribeError(Exception ex) => ex switch
    {
        UpdateException { Kind: UpdateErrorKind.Integrity } => MobileLangResources.Get(MobileLangResourceKind.UpdateFailedIntegrity),
        UpdateException { Kind: UpdateErrorKind.Disk } or IOException or UnauthorizedAccessException => MobileLangResources.Get(MobileLangResourceKind.UpdateFailedDisk),
        UpdateException { Kind: UpdateErrorKind.RateLimited } => MobileLangResources.Get(MobileLangResourceKind.UpdateFailedBusy),
        _ => ex.Message,
    };
}
