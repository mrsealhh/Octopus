using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Octopus.Mobile.Voice;

public enum VoiceEngineKind
{
    System = 0,
    OctopusCloud = 1,
    OpenAi = 2,
    Aliyun = 3,
    Volcengine = 4,
    Deepgram = 5,
    AzureSpeech = 6,
}

public enum VoiceCaptureState
{
    Idle = 0,
    Listening = 1,
    Processing = 2,
    Cancelled = 3,
    Error = 4,
}

public enum VoiceErrorCode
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

/// <summary>Structured outcome of a voice transcription attempt.</summary>
public sealed record VoiceTranscriptionResult(
    bool Succeeded,
    string? Transcript,
    VoiceErrorCode ErrorCode = VoiceErrorCode.None,
    string? ErrorMessage = null)
{
    public static VoiceTranscriptionResult Success(string transcript) =>
        new(true, transcript, VoiceErrorCode.None, null);

    public static VoiceTranscriptionResult Failure(VoiceErrorCode code, string message) =>
        new(false, null, code, message);
}

/// <summary>
/// Hold-to-talk mobile voice input controller and NativeAOT-safe STT client supporting:
/// Native OS recognition (<see cref="MobileHost.NativeVoiceRecognizer"/>), OpenAI Whisper / compatible
/// <c>/audio/transcriptions</c>, Deepgram <c>/v1/listen</c>, and Azure Speech REST STT.
/// </summary>
public sealed partial class MobileVoiceService : ObservableObject, IDisposable
{
    public const string DefaultOpenAiEndpoint = "https://api.openai.com/v1";
    public const string DefaultOpenAiModel = "whisper-1";
    public const string DefaultDeepgramModel = "nova-2";
    public const string DefaultAzureRegion = "eastus";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    public MobileVoiceService()
        : this(httpClient: null, httpMessageHandler: null)
    {
    }

    public MobileVoiceService(HttpMessageHandler httpMessageHandler)
        : this(httpClient: null, httpMessageHandler: httpMessageHandler ?? throw new ArgumentNullException(nameof(httpMessageHandler)))
    {
    }

    public MobileVoiceService(HttpClient httpClient)
        : this(httpClient: httpClient ?? throw new ArgumentNullException(nameof(httpClient)), httpMessageHandler: null)
    {
    }

    private MobileVoiceService(HttpClient? httpClient, HttpMessageHandler? httpMessageHandler)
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

    [ObservableProperty] public partial VoiceEngineKind Engine { get; set; } = VoiceEngineKind.System;
    [ObservableProperty] public partial VoiceCaptureState State { get; set; } = VoiceCaptureState.Idle;
    [ObservableProperty] public partial string PartialTranscript { get; set; } = string.Empty;
    [ObservableProperty] public partial string Hotwords { get; set; } = "Octopus, AwAUI, Claude, Codex";
    [ObservableProperty] public partial string Language { get; set; } = "en-US";
    [ObservableProperty] public partial string OpenAiEndpoint { get; set; } = DefaultOpenAiEndpoint;
    [ObservableProperty] public partial string OpenAiApiKey { get; set; } = string.Empty;
    [ObservableProperty] public partial string OpenAiModel { get; set; } = DefaultOpenAiModel;
    [ObservableProperty] public partial string DeepgramApiKey { get; set; } = string.Empty;
    [ObservableProperty] public partial string DeepgramModel { get; set; } = DefaultDeepgramModel;
    [ObservableProperty] public partial string AzureSpeechRegion { get; set; } = DefaultAzureRegion;
    [ObservableProperty] public partial string AzureSpeechKey { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsAvailable { get; set; } = true;
    [ObservableProperty] public partial string? ErrorMessage { get; set; }
    [ObservableProperty] public partial VoiceErrorCode ErrorCode { get; set; } = VoiceErrorCode.None;

    /// <summary>Optional per-instance native recognizer callback (takes precedence over <see cref="MobileHost.NativeVoiceRecognizer"/>).</summary>
    public Func<CancellationToken, Task<string?>>? NativeRecognizer { get; set; }

    /// <summary>Optional per-instance audio capture callback (takes precedence over <see cref="MobileHost.CaptureAudioAsync"/>).</summary>
    public Func<CancellationToken, Task<byte[]>>? CaptureAudioAsync { get; set; }

    public event Action<string>? TranscriptCommitted;

    public void BeginHoldToTalk()
    {
        if (!IsAvailable)
        {
            SetError(VoiceErrorCode.Unavailable, "Microphone unavailable.");
            return;
        }
        ErrorCode = VoiceErrorCode.None;
        ErrorMessage = null;
        PartialTranscript = string.Empty;
        State = VoiceCaptureState.Listening;
    }

    public void UpdatePartialTranscript(string text)
    {
        if (State != VoiceCaptureState.Listening) return;
        PartialTranscript = text ?? string.Empty;
    }

    public void CancelHoldToTalk()
    {
        PartialTranscript = string.Empty;
        ErrorCode = VoiceErrorCode.Cancelled;
        ErrorMessage = null;
        State = VoiceCaptureState.Cancelled;
        State = VoiceCaptureState.Idle;
    }

    public async Task<string?> FinishHoldToTalkAsync(CancellationToken cancellationToken = default)
    {
        if (State != VoiceCaptureState.Listening) return null;
        State = VoiceCaptureState.Processing;
        ErrorCode = VoiceErrorCode.None;
        ErrorMessage = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            VoiceTranscriptionResult result;
            if (Engine == VoiceEngineKind.System)
            {
                result = await RecognizeNativeAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (Engine is VoiceEngineKind.OpenAi or VoiceEngineKind.Deepgram or VoiceEngineKind.AzureSpeech)
            {
                var capture = CaptureAudioAsync ?? MobileHost.CaptureAudioAsync;
                if (capture is null)
                {
                    result = VoiceTranscriptionResult.Failure(
                        VoiceErrorCode.NoAudio,
                        "Audio capture is unavailable on this platform.");
                }
                else
                {
                    var audioBytes = await capture(cancellationToken).ConfigureAwait(false);
                    result = await TranscribeAudioCoreAsync(audioBytes, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                result = await RecognizeFallbackAsync(cancellationToken).ConfigureAwait(false);
            }

            PartialTranscript = string.Empty;

            if (!result.Succeeded)
            {
                if (result.ErrorCode == VoiceErrorCode.Cancelled)
                {
                    ErrorCode = VoiceErrorCode.Cancelled;
                    ErrorMessage = result.ErrorMessage;
                    State = VoiceCaptureState.Cancelled;
                }
                else
                {
                    SetError(result.ErrorCode, result.ErrorMessage ?? "Voice transcription failed.");
                }
                return null;
            }

            State = VoiceCaptureState.Idle;
            if (!string.IsNullOrWhiteSpace(result.Transcript))
            {
                var trimmed = result.Transcript.Trim();
                TranscriptCommitted?.Invoke(trimmed);
                return trimmed;
            }
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            PartialTranscript = string.Empty;
            ErrorCode = VoiceErrorCode.Cancelled;
            ErrorMessage = "Voice recognition was cancelled.";
            State = VoiceCaptureState.Cancelled;
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or InvalidOperationException)
        {
            PartialTranscript = string.Empty;
            SetError(VoiceErrorCode.NetworkError, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Transcribes captured audio bytes using the currently selected engine (<see cref="Engine"/>),
    /// returning a structured <see cref="VoiceTranscriptionResult"/> without blocking the UI thread.
    /// </summary>
    public async Task<VoiceTranscriptionResult> TranscribeAudioAsync(
        byte[]? audioBytes,
        CancellationToken cancellationToken = default)
    {
        State = VoiceCaptureState.Processing;
        ErrorCode = VoiceErrorCode.None;
        ErrorMessage = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = Engine == VoiceEngineKind.System
                ? await RecognizeNativeAsync(cancellationToken).ConfigureAwait(false)
                : await TranscribeAudioCoreAsync(audioBytes, cancellationToken).ConfigureAwait(false);

            if (!result.Succeeded)
            {
                if (result.ErrorCode == VoiceErrorCode.Cancelled)
                {
                    ErrorCode = VoiceErrorCode.Cancelled;
                    ErrorMessage = result.ErrorMessage;
                    State = VoiceCaptureState.Cancelled;
                }
                else
                {
                    SetError(result.ErrorCode, result.ErrorMessage ?? "Voice transcription failed.");
                }
                return result;
            }

            State = VoiceCaptureState.Idle;
            if (!string.IsNullOrWhiteSpace(result.Transcript))
            {
                TranscriptCommitted?.Invoke(result.Transcript.Trim());
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ErrorCode = VoiceErrorCode.Cancelled;
            ErrorMessage = "Voice recognition was cancelled.";
            State = VoiceCaptureState.Cancelled;
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.Cancelled, "Voice recognition was cancelled.");
        }
    }

    private async Task<VoiceTranscriptionResult> RecognizeNativeAsync(CancellationToken cancellationToken)
    {
        if (NativeRecognizer is not null)
        {
            var text = await NativeRecognizer(cancellationToken).ConfigureAwait(false);
            return VoiceTranscriptionResult.Success((text ?? string.Empty).Trim());
        }

        if (MobileHost.NativeVoiceRecognizer is { } hostRecognizer)
        {
            var text = await hostRecognizer(Language, cancellationToken).ConfigureAwait(false);
            return VoiceTranscriptionResult.Success((text ?? string.Empty).Trim());
        }

        if (!string.IsNullOrWhiteSpace(PartialTranscript))
        {
            return VoiceTranscriptionResult.Success(PartialTranscript.Trim());
        }

        return VoiceTranscriptionResult.Failure(
            VoiceErrorCode.Unavailable,
            "Native OS speech recognition is unavailable on this platform.");
    }

    private async Task<VoiceTranscriptionResult> RecognizeFallbackAsync(CancellationToken cancellationToken)
    {
        if (NativeRecognizer is not null)
        {
            var text = await NativeRecognizer(cancellationToken).ConfigureAwait(false);
            return VoiceTranscriptionResult.Success((text ?? string.Empty).Trim());
        }

        if (!string.IsNullOrWhiteSpace(PartialTranscript))
        {
            return VoiceTranscriptionResult.Success(PartialTranscript.Trim());
        }

        return VoiceTranscriptionResult.Failure(
            VoiceErrorCode.NotConfigured,
            $"{Engine} speech engine requires provider configuration.");
    }

    private Task<VoiceTranscriptionResult> TranscribeAudioCoreAsync(
        byte[]? audioBytes,
        CancellationToken cancellationToken) => Engine switch
        {
            VoiceEngineKind.OpenAi => TranscribeOpenAiAsync(audioBytes, cancellationToken),
            VoiceEngineKind.Deepgram => TranscribeDeepgramAsync(audioBytes, cancellationToken),
            VoiceEngineKind.AzureSpeech => TranscribeAzureSpeechAsync(audioBytes, cancellationToken),
            _ => RecognizeFallbackAsync(cancellationToken),
        };

    private async Task<VoiceTranscriptionResult> TranscribeOpenAiAsync(
        byte[]? audioBytes,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(OpenAiApiKey))
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.NotConfigured, "OpenAI API key is not configured.");
        }
        if (audioBytes is null || audioBytes.Length == 0)
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.NoAudio, "No audio data was captured.");
        }

        var baseUrl = string.IsNullOrWhiteSpace(OpenAiEndpoint) ? DefaultOpenAiEndpoint : OpenAiEndpoint.Trim();
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/audio/transcriptions", UriKind.Absolute, out var endpointUri))
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.NotConfigured, "OpenAI endpoint URL is invalid.");
        }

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

        return await SendAndParseAsync(request, ParseOpenAiTranscript, ParseOpenAiError, cancellationToken).ConfigureAwait(false);
    }

    private async Task<VoiceTranscriptionResult> TranscribeDeepgramAsync(
        byte[]? audioBytes,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(DeepgramApiKey))
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.NotConfigured, "Deepgram API key is not configured.");
        }
        if (audioBytes is null || audioBytes.Length == 0)
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.NoAudio, "No audio data was captured.");
        }

        var model = string.IsNullOrWhiteSpace(DeepgramModel) ? DefaultDeepgramModel : DeepgramModel.Trim();
        var query = $"model={Uri.EscapeDataString(model)}&smart_format=true";
        if (NormalizeShortLanguage(Language) is { } langCode)
        {
            query += $"&language={Uri.EscapeDataString(langCode)}";
        }

        var uri = new Uri($"https://api.deepgram.com/v1/listen?{query}");
        using var content = new ByteArrayContent(audioBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = content,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Token", DeepgramApiKey.Trim());

        return await SendAndParseAsync(request, ParseDeepgramTranscript, ParseGenericError, cancellationToken).ConfigureAwait(false);
    }

    private async Task<VoiceTranscriptionResult> TranscribeAzureSpeechAsync(
        byte[]? audioBytes,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(AzureSpeechKey) || string.IsNullOrWhiteSpace(AzureSpeechRegion))
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.NotConfigured, "Azure Speech key and region are required.");
        }
        if (audioBytes is null || audioBytes.Length == 0)
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.NoAudio, "No audio data was captured.");
        }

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

        return await SendAndParseAsync(request, ParseAzureTranscript, ParseGenericError, cancellationToken).ConfigureAwait(false);
    }

    private async Task<VoiceTranscriptionResult> SendAndParseAsync(
        HttpRequestMessage request,
        Func<string, VoiceTranscriptionResult> parseSuccess,
        Func<string, string?> parseError,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var code = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? VoiceErrorCode.Unauthorized
                    : VoiceErrorCode.ProviderError;
                var detail = parseError(body) ?? $"HTTP {(int)response.StatusCode}";
                return VoiceTranscriptionResult.Failure(code, detail);
            }

            return parseSuccess(body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.Cancelled, "Voice recognition was cancelled.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.NetworkError, ex.Message);
        }
    }

    internal static VoiceTranscriptionResult ParseOpenAiTranscript(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("text", out var textProp)
                && textProp.ValueKind == JsonValueKind.String)
            {
                return VoiceTranscriptionResult.Success((textProp.GetString() ?? string.Empty).Trim());
            }
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.ProviderError, "OpenAI response did not contain a 'text' field.");
        }
        catch (JsonException ex)
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.ProviderError, $"Invalid OpenAI JSON response: {ex.Message}");
        }
    }

    internal static VoiceTranscriptionResult ParseDeepgramTranscript(string json)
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
                    return VoiceTranscriptionResult.Success((transcriptProp.GetString() ?? string.Empty).Trim());
                }
            }
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.ProviderError, "Deepgram response did not contain a transcript.");
        }
        catch (JsonException ex)
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.ProviderError, $"Invalid Deepgram JSON response: {ex.Message}");
        }
    }

    internal static VoiceTranscriptionResult ParseAzureTranscript(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("RecognitionStatus", out var statusProp)
                && statusProp.ValueKind == JsonValueKind.String
                && !string.Equals(statusProp.GetString(), "Success", StringComparison.OrdinalIgnoreCase))
            {
                return VoiceTranscriptionResult.Failure(
                    VoiceErrorCode.ProviderError,
                    $"Azure Speech recognition status: {statusProp.GetString()}");
            }
            if (root.TryGetProperty("DisplayText", out var displayText)
                && displayText.ValueKind == JsonValueKind.String)
            {
                return VoiceTranscriptionResult.Success((displayText.GetString() ?? string.Empty).Trim());
            }
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.ProviderError, "Azure Speech response did not contain 'DisplayText'.");
        }
        catch (JsonException ex)
        {
            return VoiceTranscriptionResult.Failure(VoiceErrorCode.ProviderError, $"Invalid Azure Speech JSON response: {ex.Message}");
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
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("err_msg", out var errMsg) && errMsg.ValueKind == JsonValueKind.String) return errMsg.GetString();
                if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String) return msg.GetString();
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String) return err.GetString();
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static string? NormalizeShortLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        var trimmed = language.Trim();
        if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase)) return null;
        var dash = trimmed.IndexOf('-');
        return dash > 0 ? trimmed[..dash].ToLowerInvariant() : trimmed.ToLowerInvariant();
    }

    private static string NormalizeLocaleTag(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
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

    private void SetError(VoiceErrorCode code, string message)
    {
        ErrorCode = code;
        ErrorMessage = message;
        State = VoiceCaptureState.Error;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
