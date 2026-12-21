using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Octopus.App.Voice;

/// <summary>Speech-to-text backend supported by <see cref="AwDesktopVoiceService"/>.</summary>
public enum AwVoiceProviderKind
{
    Native = 0,
    OpenAi = 1,
    Deepgram = 2,
    AzureSpeech = 3,
}

/// <summary>Structured error categories returned by <see cref="AwDesktopVoiceService"/>.</summary>
public enum AwVoiceErrorCode
{
    None = 0,
    Unavailable = 1,
    NotConfigured = 2,
    NoAudio = 3,
    Unauthorized = 4,
    NetworkError = 5,
    ProviderError = 6,
    Cancelled = 7,
}

/// <summary>Structured outcome of a desktop voice transcription attempt.</summary>
public sealed record AwVoiceTranscriptionResult(
    bool Succeeded,
    string? Transcript,
    AwVoiceErrorCode ErrorCode = AwVoiceErrorCode.None,
    string? ErrorMessage = null)
{
    public static AwVoiceTranscriptionResult Success(string transcript) =>
        new(true, transcript, AwVoiceErrorCode.None, null);

    public static AwVoiceTranscriptionResult Failure(AwVoiceErrorCode code, string message) =>
        new(false, null, code, message);
}

/// <summary>
/// NativeAOT-safe desktop voice capture and speech-to-text transcription service supporting pluggable
/// audio capture / OS speech delegates as well as OpenAI Whisper, Deepgram, and Azure Speech REST APIs.
/// </summary>
public sealed partial class AwDesktopVoiceService : ObservableObject, IDisposable
{
    public const string DefaultOpenAiEndpoint = "https://api.openai.com/v1";
    public const string DefaultOpenAiModel = "whisper-1";
    public const string DefaultDeepgramEndpoint = "https://api.deepgram.com/v1/listen";
    public const string DefaultDeepgramModel = "nova-2";
    public const string DefaultAzureRegion = "eastus";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private CancellationTokenSource? _sessionCts;
    private bool _disposed;

    public AwDesktopVoiceService()
        : this(httpClient: null, httpMessageHandler: null)
    {
    }

    public AwDesktopVoiceService(HttpMessageHandler httpMessageHandler)
        : this(
            httpClient: null,
            httpMessageHandler: httpMessageHandler ?? throw new ArgumentNullException(nameof(httpMessageHandler)))
    {
    }

    public AwDesktopVoiceService(HttpClient httpClient)
        : this(
            httpClient: httpClient ?? throw new ArgumentNullException(nameof(httpClient)),
            httpMessageHandler: null)
    {
    }

    private AwDesktopVoiceService(HttpClient? httpClient, HttpMessageHandler? httpMessageHandler)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else if (httpMessageHandler is not null)
        {
            _httpClient = new HttpClient(httpMessageHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(60),
            };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(60),
            };
            _ownsHttpClient = true;
        }
    }

    [ObservableProperty]
    public partial AwVoiceProviderKind Provider { get; set; } = AwVoiceProviderKind.Native;

    [ObservableProperty]
    public partial string Language { get; set; } = "en-US";

    [ObservableProperty]
    public partial string Hotwords { get; set; } = "Octopus, AwAUI, Claude, Codex";

    [ObservableProperty]
    public partial string OpenAiEndpoint { get; set; } = DefaultOpenAiEndpoint;

    [ObservableProperty]
    public partial string OpenAiApiKey { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string OpenAiModel { get; set; } = DefaultOpenAiModel;

    [ObservableProperty]
    public partial string DeepgramEndpoint { get; set; } = DefaultDeepgramEndpoint;

    [ObservableProperty]
    public partial string DeepgramApiKey { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DeepgramModel { get; set; } = DefaultDeepgramModel;

    [ObservableProperty]
    public partial string AzureSpeechRegion { get; set; } = DefaultAzureRegion;

    [ObservableProperty]
    public partial string AzureSpeechKey { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsAvailable { get; set; } = true;

    [ObservableProperty]
    public partial bool IsRecording { get; private set; }

    [ObservableProperty]
    public partial bool IsTranscribing { get; private set; }

    [ObservableProperty]
    public partial string? LastTranscript { get; private set; }

    [ObservableProperty]
    public partial string? LastError { get; private set; }

    [ObservableProperty]
    public partial AwVoiceErrorCode LastErrorCode { get; private set; } = AwVoiceErrorCode.None;

    /// <summary>Pluggable audio capture delegate invoked to obtain WAV/PCM bytes when transcribing via cloud STT.</summary>
    public Func<CancellationToken, Task<byte[]>>? CaptureAudioAsync { get; set; }

    /// <summary>Pluggable OS speech recognition delegate receiving the normalized locale tag and cancellation token.</summary>
    public Func<string, CancellationToken, Task<string>>? NativeRecognizer { get; set; }

    /// <summary>Optional hook invoked when <see cref="StartRecordingAsync"/> begins microphone capture.</summary>
    public Func<CancellationToken, Task>? OnStartCaptureAsync { get; set; }

    /// <summary>Raised whenever recording, transcribing, transcript, or error state transitions.</summary>
    public event Action? Changed;

    /// <summary>Raised with the trimmed transcript text whenever transcription succeeds with non-empty text.</summary>
    public event Action<string>? TranscriptReady;

    /// <summary>Begins a voice recording session.</summary>
    public async Task<bool> StartRecordingAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return false;
        }

        if (!IsAvailable)
        {
            SetError(AwVoiceErrorCode.Unavailable, "Microphone unavailable.");
            return false;
        }

        if (IsRecording || IsTranscribing)
        {
            return false;
        }

        var sessionCts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _sessionCts, sessionCts);
        previous?.Dispose();

        LastErrorCode = AwVoiceErrorCode.None;
        LastError = null;
        IsRecording = true;
        NotifyChanged();

        if (OnStartCaptureAsync is { } startHook)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionCts.Token);
            try
            {
                await startHook(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                IsRecording = false;
                LastErrorCode = AwVoiceErrorCode.Cancelled;
                LastError = "Voice recording was cancelled.";
                ClearSessionCts(sessionCts);
                NotifyChanged();
                return false;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                IsRecording = false;
                ClearSessionCts(sessionCts);
                SetError(AwVoiceErrorCode.Unavailable, ex.Message);
                return false;
            }
        }

        return true;
    }

    /// <summary>Stops the active recording session and transcribes using the configured <see cref="Provider"/>.</summary>
    public Task<AwVoiceTranscriptionResult> StopAndTranscribeAsync(CancellationToken ct = default) =>
        StopAndTranscribeCoreAsync(providedAudioBytes: null, requireRecordingState: true, ct);

    /// <summary>Stops the active recording session and transcribes <paramref name="audioBytes"/> directly.</summary>
    public Task<AwVoiceTranscriptionResult> StopAndTranscribeAsync(byte[]? audioBytes, CancellationToken ct = default) =>
        StopAndTranscribeCoreAsync(providedAudioBytes: audioBytes, requireRecordingState: true, ct);

    /// <summary>Transcribes pre-captured <paramref name="audioBytes"/> directly without requiring <see cref="StartRecordingAsync"/>.</summary>
    public Task<AwVoiceTranscriptionResult> TranscribeAudioAsync(byte[]? audioBytes, CancellationToken ct = default) =>
        StopAndTranscribeCoreAsync(providedAudioBytes: audioBytes, requireRecordingState: false, ct);

    /// <summary>Cancels any active recording or in-flight transcription session and resets state to idle.</summary>
    public void Cancel()
    {
        var cts = Interlocked.Exchange(ref _sessionCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        var hadActivity = IsRecording || IsTranscribing;
        IsRecording = false;
        IsTranscribing = false;
        if (hadActivity)
        {
            LastErrorCode = AwVoiceErrorCode.Cancelled;
            LastError = null;
        }

        NotifyChanged();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var cts = Interlocked.Exchange(ref _sessionCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<AwVoiceTranscriptionResult> StopAndTranscribeCoreAsync(
        byte[]? providedAudioBytes,
        bool requireRecordingState,
        CancellationToken ct)
    {
        if (_disposed)
        {
            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.Unavailable, "Voice service has been disposed.");
        }

        if (requireRecordingState && !IsRecording)
        {
            var failure = AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.Unavailable, "Voice recording is not active.");
            SetError(failure.ErrorCode, failure.ErrorMessage!);
            return failure;
        }

        var sessionCts = Volatile.Read(ref _sessionCts);
        var createdLocalSession = false;
        if (sessionCts is null)
        {
            sessionCts = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref _sessionCts, sessionCts);
            previous?.Dispose();
            createdLocalSession = true;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionCts.Token);
        var linkedToken = linkedCts.Token;

        IsRecording = false;
        IsTranscribing = true;
        LastErrorCode = AwVoiceErrorCode.None;
        LastError = null;
        NotifyChanged();

        try
        {
            linkedToken.ThrowIfCancellationRequested();

            var result = Provider == AwVoiceProviderKind.Native
                ? await RecognizeNativeAsync(linkedToken).ConfigureAwait(false)
                : await TranscribeCloudAsync(providedAudioBytes, linkedToken).ConfigureAwait(false);

            if (linkedToken.IsCancellationRequested || result.ErrorCode == AwVoiceErrorCode.Cancelled)
            {
                return ApplyCancelled();
            }

            if (!result.Succeeded)
            {
                IsTranscribing = false;
                SetError(result.ErrorCode, result.ErrorMessage ?? "Voice transcription failed.");
                return result;
            }

            var trimmed = (result.Transcript ?? string.Empty).Trim();
            var finalResult = AwVoiceTranscriptionResult.Success(trimmed);
            LastTranscript = trimmed;
            LastError = null;
            LastErrorCode = AwVoiceErrorCode.None;
            IsTranscribing = false;
            NotifyChanged();

            if (trimmed.Length > 0)
            {
                TranscriptReady?.Invoke(trimmed);
            }

            return finalResult;
        }
        catch (OperationCanceledException) when (linkedToken.IsCancellationRequested)
        {
            return ApplyCancelled();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or InvalidOperationException)
        {
            IsTranscribing = false;
            SetError(AwVoiceErrorCode.NetworkError, ex.Message);
            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.NetworkError, ex.Message);
        }
        finally
        {
            if (createdLocalSession || ReferenceEquals(Volatile.Read(ref _sessionCts), sessionCts))
            {
                ClearSessionCts(sessionCts);
            }
        }
    }

    private async Task<AwVoiceTranscriptionResult> RecognizeNativeAsync(CancellationToken ct)
    {
        if (NativeRecognizer is not { } recognizer)
        {
            return AwVoiceTranscriptionResult.Failure(
                AwVoiceErrorCode.NotConfigured,
                "Native OS speech recognition delegate is not configured.");
        }

        var locale = NormalizeLocaleTag(Language);
        var text = await recognizer(locale, ct).ConfigureAwait(false);
        return AwVoiceTranscriptionResult.Success((text ?? string.Empty).Trim());
    }

    private async Task<AwVoiceTranscriptionResult> TranscribeCloudAsync(byte[]? providedAudioBytes, CancellationToken ct)
    {
        var configError = ValidateCloudProviderConfiguration();
        if (configError is not null)
        {
            return configError;
        }

        var audioBytes = providedAudioBytes;
        if (audioBytes is null)
        {
            if (CaptureAudioAsync is not { } capture)
            {
                return AwVoiceTranscriptionResult.Failure(
                    AwVoiceErrorCode.NoAudio,
                    "Audio capture delegate is not configured.");
            }

            audioBytes = await capture(ct).ConfigureAwait(false);
        }

        if (audioBytes is null || audioBytes.Length == 0)
        {
            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.NoAudio, "No audio data was captured.");
        }

        return Provider switch
        {
            AwVoiceProviderKind.OpenAi => await TranscribeOpenAiAsync(audioBytes, ct).ConfigureAwait(false),
            AwVoiceProviderKind.Deepgram => await TranscribeDeepgramAsync(audioBytes, ct).ConfigureAwait(false),
            AwVoiceProviderKind.AzureSpeech => await TranscribeAzureSpeechAsync(audioBytes, ct).ConfigureAwait(false),
            _ => AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.NotConfigured, $"Unsupported voice provider '{Provider}'."),
        };
    }

    private AwVoiceTranscriptionResult? ValidateCloudProviderConfiguration()
    {
        switch (Provider)
        {
            case AwVoiceProviderKind.OpenAi:
                if (string.IsNullOrWhiteSpace(OpenAiApiKey))
                {
                    return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.NotConfigured, "OpenAI API key is not configured.");
                }

                var openAiBase = string.IsNullOrWhiteSpace(OpenAiEndpoint) ? DefaultOpenAiEndpoint : OpenAiEndpoint.Trim();
                if (!Uri.TryCreate(openAiBase.TrimEnd('/') + "/audio/transcriptions", UriKind.Absolute, out _))
                {
                    return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.NotConfigured, "OpenAI endpoint URL is invalid.");
                }

                return null;

            case AwVoiceProviderKind.Deepgram:
                if (string.IsNullOrWhiteSpace(DeepgramApiKey))
                {
                    return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.NotConfigured, "Deepgram API key is not configured.");
                }

                var deepgramBase = string.IsNullOrWhiteSpace(DeepgramEndpoint) ? DefaultDeepgramEndpoint : DeepgramEndpoint.Trim();
                if (!Uri.TryCreate(deepgramBase, UriKind.Absolute, out _))
                {
                    return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.NotConfigured, "Deepgram endpoint URL is invalid.");
                }

                return null;

            case AwVoiceProviderKind.AzureSpeech:
                if (string.IsNullOrWhiteSpace(AzureSpeechKey) || string.IsNullOrWhiteSpace(AzureSpeechRegion))
                {
                    return AwVoiceTranscriptionResult.Failure(
                        AwVoiceErrorCode.NotConfigured,
                        "Azure Speech key and region are required.");
                }

                return null;

            default:
                return null;
        }
    }

    private async Task<AwVoiceTranscriptionResult> TranscribeOpenAiAsync(byte[] audioBytes, CancellationToken ct)
    {
        var baseUrl = string.IsNullOrWhiteSpace(OpenAiEndpoint) ? DefaultOpenAiEndpoint : OpenAiEndpoint.Trim();
        var endpointUri = new Uri(baseUrl.TrimEnd('/') + "/audio/transcriptions");
        var model = string.IsNullOrWhiteSpace(OpenAiModel) ? DefaultOpenAiModel : OpenAiModel.Trim();

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(audioBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "speech.wav");
        form.Add(new StringContent(model), "model");

        if (NormalizeShortLanguage(Language) is { } langCode)
        {
            form.Add(new StringContent(langCode), "language");
        }

        if (!string.IsNullOrWhiteSpace(Hotwords))
        {
            form.Add(new StringContent(Hotwords.Trim()), "prompt");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = form,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", OpenAiApiKey.Trim());

        return await SendAndParseAsync(request, ParseOpenAiTranscript, ParseOpenAiError, ct).ConfigureAwait(false);
    }

    private async Task<AwVoiceTranscriptionResult> TranscribeDeepgramAsync(byte[] audioBytes, CancellationToken ct)
    {
        var baseUrl = string.IsNullOrWhiteSpace(DeepgramEndpoint) ? DefaultDeepgramEndpoint : DeepgramEndpoint.Trim();
        var model = string.IsNullOrWhiteSpace(DeepgramModel) ? DefaultDeepgramModel : DeepgramModel.Trim();
        var query = $"model={Uri.EscapeDataString(model)}&smart_format=true";
        if (NormalizeShortLanguage(Language) is { } langCode)
        {
            query += $"&language={Uri.EscapeDataString(langCode)}";
        }

        var separator = baseUrl.Contains('?') ? "&" : "?";
        var uri = new Uri($"{baseUrl}{separator}{query}");

        using var content = new ByteArrayContent(audioBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = content,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Token", DeepgramApiKey.Trim());

        return await SendAndParseAsync(request, ParseDeepgramTranscript, ParseGenericError, ct).ConfigureAwait(false);
    }

    private async Task<AwVoiceTranscriptionResult> TranscribeAzureSpeechAsync(byte[] audioBytes, CancellationToken ct)
    {
        var region = AzureSpeechRegion.Trim();
        var locale = NormalizeLocaleTag(Language);
        var uri = new Uri(
            $"https://{Uri.EscapeDataString(region)}.stt.speech.microsoft.com/speech/recognition/conversation/cognitiveservices/v1?language={Uri.EscapeDataString(locale)}");

        using var content = new ByteArrayContent(audioBytes);
        content.Headers.TryAddWithoutValidation("Content-Type", "audio/wav; codecs=audio/pcm; samplerate=16000");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = content,
        };
        request.Headers.Add("Ocp-Apim-Subscription-Key", AzureSpeechKey.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return await SendAndParseAsync(request, ParseAzureTranscript, ParseGenericError, ct).ConfigureAwait(false);
    }

    private async Task<AwVoiceTranscriptionResult> SendAndParseAsync(
        HttpRequestMessage request,
        Func<string, AwVoiceTranscriptionResult> parseSuccess,
        Func<string, string?> parseError,
        CancellationToken ct)
    {
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var code = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? AwVoiceErrorCode.Unauthorized
                    : AwVoiceErrorCode.ProviderError;
                var detail = parseError(body) ?? $"HTTP {(int)response.StatusCode}";
                return AwVoiceTranscriptionResult.Failure(code, detail);
            }

            return parseSuccess(body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.Cancelled, "Voice transcription was cancelled.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.NetworkError, ex.Message);
        }
    }

    internal static AwVoiceTranscriptionResult ParseOpenAiTranscript(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("text", out var textProp)
                && textProp.ValueKind == JsonValueKind.String)
            {
                return AwVoiceTranscriptionResult.Success((textProp.GetString() ?? string.Empty).Trim());
            }

            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.ProviderError, "OpenAI response did not contain a 'text' field.");
        }
        catch (JsonException ex)
        {
            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.ProviderError, $"Invalid OpenAI JSON response: {ex.Message}");
        }
    }

    internal static AwVoiceTranscriptionResult ParseDeepgramTranscript(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("results", out var results)
                && results.TryGetProperty("channels", out var channels)
                && channels.ValueKind == JsonValueKind.Array
                && channels.GetArrayLength() > 0)
            {
                var firstChannel = channels[0];
                if (firstChannel.TryGetProperty("alternatives", out var alternatives)
                    && alternatives.ValueKind == JsonValueKind.Array
                    && alternatives.GetArrayLength() > 0
                    && alternatives[0].TryGetProperty("transcript", out var transcriptProp)
                    && transcriptProp.ValueKind == JsonValueKind.String)
                {
                    return AwVoiceTranscriptionResult.Success((transcriptProp.GetString() ?? string.Empty).Trim());
                }
            }

            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.ProviderError, "Deepgram response did not contain a transcript.");
        }
        catch (JsonException ex)
        {
            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.ProviderError, $"Invalid Deepgram JSON response: {ex.Message}");
        }
    }

    internal static AwVoiceTranscriptionResult ParseAzureTranscript(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("RecognitionStatus", out var statusProp)
                && statusProp.ValueKind == JsonValueKind.String
                && !string.Equals(statusProp.GetString(), "Success", StringComparison.OrdinalIgnoreCase))
            {
                return AwVoiceTranscriptionResult.Failure(
                    AwVoiceErrorCode.ProviderError,
                    $"Azure Speech recognition status: {statusProp.GetString()}");
            }

            if (root.TryGetProperty("DisplayText", out var displayText)
                && displayText.ValueKind == JsonValueKind.String)
            {
                return AwVoiceTranscriptionResult.Success((displayText.GetString() ?? string.Empty).Trim());
            }

            return AwVoiceTranscriptionResult.Failure(
                AwVoiceErrorCode.ProviderError,
                "Azure Speech response did not contain 'DisplayText'.");
        }
        catch (JsonException ex)
        {
            return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.ProviderError, $"Invalid Azure Speech JSON response: {ex.Message}");
        }
    }

    private static string? ParseOpenAiError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var err)
                && err.ValueKind == JsonValueKind.Object
                && err.TryGetProperty("message", out var msg)
                && msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return ParseGenericError(json);
    }

    private static string? ParseGenericError(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("err_msg", out var errMsg) && errMsg.ValueKind == JsonValueKind.String)
                {
                    return errMsg.GetString();
                }

                if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                {
                    return msg.GetString();
                }

                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                {
                    return err.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string? NormalizeShortLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        var trimmed = language.Trim();
        if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var dash = trimmed.IndexOf('-');
        return dash > 0 ? trimmed[..dash].ToLowerInvariant() : trimmed.ToLowerInvariant();
    }

    private static string NormalizeLocaleTag(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)
            || string.Equals(language.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return "en-US";
        }

        var trimmed = language.Trim();
        return trimmed.ToLowerInvariant() switch
        {
            "en" => "en-US",
            "zh" => "zh-CN",
            _ => trimmed,
        };
    }

    private AwVoiceTranscriptionResult ApplyCancelled()
    {
        IsRecording = false;
        IsTranscribing = false;
        LastErrorCode = AwVoiceErrorCode.Cancelled;
        LastError = "Voice transcription was cancelled.";
        NotifyChanged();
        return AwVoiceTranscriptionResult.Failure(AwVoiceErrorCode.Cancelled, LastError);
    }

    private void SetError(AwVoiceErrorCode code, string message)
    {
        LastErrorCode = code;
        LastError = message;
        NotifyChanged();
    }

    private void ClearSessionCts(CancellationTokenSource expected)
    {
        var active = Interlocked.CompareExchange(ref _sessionCts, null, expected);
        if (ReferenceEquals(active, expected))
        {
            expected.Dispose();
        }
    }

    private void NotifyChanged() => Changed?.Invoke();
}
