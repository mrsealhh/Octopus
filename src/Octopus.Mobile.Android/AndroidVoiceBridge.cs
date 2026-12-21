using System.Buffers.Binary;
using Android;
using Android.Content;
using Android.Media;
using Android.OS;
using Android.Speech;
using Android.Util;
using AudioEncoding = Android.Media.Encoding;
using SystemOperationCanceledException = System.OperationCanceledException;
using TextEncoding = System.Text.Encoding;

namespace Octopus.Mobile.Android;

/// <summary>
/// Safe Android voice bridge backing <see cref="MobileHost.NativeVoiceRecognizer"/> (via <see cref="SpeechRecognizer"/>)
/// and <see cref="MobileHost.CaptureAudioAsync"/> (via 16 kHz mono PCM16 <see cref="AudioRecord"/> encoded as WAV).
/// Guards against missing <c>RECORD_AUDIO</c> permissions and unavailable recognition services without crashing.
/// </summary>
internal static class AndroidVoiceBridge
{
    private const string LogTag = "OctopusVoice";
    private const int SampleRate = 16000;
    private const int Channels = 1;
    private const int BitsPerSample = 16;
    private const int ChunkBytes = SampleRate * (BitsPerSample / 8) / 10; // 100 ms
    private static readonly TimeSpan RecognitionTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxCaptureDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TrailingSilenceDuration = TimeSpan.FromMilliseconds(1200);
    private const int SpeechEnergyThreshold = 450;

    public static bool IsSpeechRecognitionAvailable(Context context)
    {
        try
        {
            return SpeechRecognizer.IsRecognitionAvailable(context)
                || (OperatingSystem.IsAndroidVersionAtLeast(31) && SpeechRecognizer.IsOnDeviceRecognitionAvailable(context));
        }
        catch (Exception ex) when (ex is Java.Lang.RuntimeException or InvalidOperationException)
        {
            Log.Warn(LogTag, $"Android speech recognizer availability probe failed: {ex.Message}");
            return false;
        }
    }

    public static async Task<string> RecognizeAsync(Context context, string language, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsSpeechRecognitionAvailable(context))
        {
            throw new InvalidOperationException("Android speech recognition service is unavailable on this device.");
        }

        var granted = await AndroidPermissions.EnsureAsync(Manifest.Permission.RecordAudio).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!granted)
        {
            throw new InvalidOperationException("Microphone permission (RECORD_AUDIO) is not granted.");
        }

        var looper = Looper.MainLooper
            ?? throw new InvalidOperationException("Android main looper is unavailable.");
        var mainHandler = new Handler(looper);

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        SpeechRecognizer? recognizer = null;
        SingleShotRecognitionListener? listener = null;

        void CleanupOnMain()
        {
            mainHandler.Post(() =>
            {
                try
                {
                    recognizer?.Destroy();
                }
                catch (Exception ex) when (ex is Java.Lang.RuntimeException or InvalidOperationException)
                {
                }
                recognizer = null;
                listener?.Dispose();
                listener = null;
            });
        }

        using var cancelReg = cancellationToken.Register(() =>
        {
            mainHandler.Post(() =>
            {
                try
                {
                    recognizer?.Cancel();
                }
                catch (Exception ex) when (ex is Java.Lang.RuntimeException or InvalidOperationException)
                {
                }
            });
            tcs.TrySetCanceled(cancellationToken);
        });

        mainHandler.Post(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                if (SpeechRecognizer.IsRecognitionAvailable(context))
                {
                    recognizer = SpeechRecognizer.CreateSpeechRecognizer(context);
                }
                else if (OperatingSystem.IsAndroidVersionAtLeast(31) && SpeechRecognizer.IsOnDeviceRecognitionAvailable(context))
                {
                    recognizer = SpeechRecognizer.CreateOnDeviceSpeechRecognizer(context);
                }

                if (recognizer is null)
                {
                    tcs.TrySetException(new InvalidOperationException("Could not create Android SpeechRecognizer."));
                    return;
                }

                listener = new SingleShotRecognitionListener(tcs);
                recognizer.SetRecognitionListener(listener);

                using var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
                intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
                intent.PutExtra(RecognizerIntent.ExtraPartialResults, true);
                intent.PutExtra(RecognizerIntent.ExtraMaxResults, 1);
                intent.PutExtra(RecognizerIntent.ExtraCallingPackage, context.PackageName);

                var resolvedLocale = NormalizeLocaleTag(language);
                if (!string.IsNullOrWhiteSpace(resolvedLocale))
                {
                    intent.PutExtra(RecognizerIntent.ExtraLanguage, resolvedLocale);
                    intent.PutExtra(RecognizerIntent.ExtraLanguagePreference, resolvedLocale);
                }

                recognizer.StartListening(intent);
            }
            catch (Exception ex) when (ex is Java.Lang.SecurityException or Java.Lang.RuntimeException or InvalidOperationException)
            {
                tcs.TrySetException(new InvalidOperationException($"Android speech recognition failed to start: {ex.Message}", ex));
            }
        });

        try
        {
            return (await tcs.Task.WaitAsync(RecognitionTimeout, cancellationToken).ConfigureAwait(false)).Trim();
        }
        catch (TimeoutException)
        {
            return listener?.LatestPartial.Trim() ?? string.Empty;
        }
        finally
        {
            CleanupOnMain();
        }
    }

    public static async Task<byte[]> CaptureWavAsync(Context context, CancellationToken cancellationToken)
    {
        _ = context;
        cancellationToken.ThrowIfCancellationRequested();

        var granted = await AndroidPermissions.EnsureAsync(Manifest.Permission.RecordAudio).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!granted)
        {
            throw new InvalidOperationException("Microphone permission (RECORD_AUDIO) is not granted.");
        }

        return await Task.Run(() => RecordBoundedWav(cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static byte[] RecordBoundedWav(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        AudioRecord? record = null;
        try
        {
            var minBuffer = AudioRecord.GetMinBufferSize(SampleRate, ChannelIn.Mono, AudioEncoding.Pcm16bit);
            if (minBuffer <= 0)
            {
                throw new InvalidOperationException("Android audio input buffer size is unsupported on this device.");
            }

            var bufferSize = Math.Max(minBuffer, ChunkBytes * 4);
            record = new AudioRecord(AudioSource.VoiceRecognition, SampleRate, ChannelIn.Mono, AudioEncoding.Pcm16bit, bufferSize);
            if (record.State != State.Initialized)
            {
                throw new InvalidOperationException("Android AudioRecord could not be initialized.");
            }

            record.StartRecording();

            using var pcm = new MemoryStream(SampleRate * 2 * 2);
            var chunk = new byte[ChunkBytes];
            var startedAt = DateTime.UtcNow;
            var heardSpeech = false;
            var lastVoiceAt = startedAt;

            while (DateTime.UtcNow - startedAt < MaxCaptureDuration)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var read = record.Read(chunk, 0, chunk.Length);
                if (read < 0)
                {
                    break;
                }

                if (read == 0)
                {
                    continue;
                }

                pcm.Write(chunk, 0, read);
                if (ComputePeakAmplitude(chunk.AsSpan(0, read)) >= SpeechEnergyThreshold)
                {
                    heardSpeech = true;
                    lastVoiceAt = DateTime.UtcNow;
                }
                else if (heardSpeech && DateTime.UtcNow - lastVoiceAt >= TrailingSilenceDuration)
                {
                    break;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return EncodePcm16ToWav(pcm.ToArray());
        }
        catch (SystemOperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Java.Lang.SecurityException or Java.Lang.IllegalStateException or Java.Lang.RuntimeException)
        {
            throw new InvalidOperationException($"Android audio capture failed: {ex.Message}", ex);
        }
        finally
        {
            if (record is not null)
            {
                try
                {
                    if (record.RecordingState == RecordState.Recording)
                    {
                        record.Stop();
                    }
                }
                catch (Exception ex) when (ex is Java.Lang.IllegalStateException or Java.Lang.RuntimeException)
                {
                }

                try
                {
                    record.Release();
                }
                catch (Exception ex) when (ex is Java.Lang.RuntimeException)
                {
                }

                record.Dispose();
            }
        }
    }

    private static int ComputePeakAmplitude(ReadOnlySpan<byte> pcm16)
    {
        var peak = 0;
        for (var i = 0; i + 1 < pcm16.Length; i += 2)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i, 2));
            var magnitude = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
            if (magnitude > peak) peak = magnitude;
        }
        return peak;
    }

    private static byte[] EncodePcm16ToWav(ReadOnlySpan<byte> pcmBytes)
    {
        const int headerSize = 44;
        var wav = new byte[headerSize + pcmBytes.Length];
        var span = wav.AsSpan();

        TextEncoding.ASCII.GetBytes("RIFF", span[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), 36 + pcmBytes.Length);
        TextEncoding.ASCII.GetBytes("WAVE", span.Slice(8, 4));
        TextEncoding.ASCII.GetBytes("fmt ", span.Slice(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(22, 2), Channels);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(24, 4), SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(28, 4), SampleRate * Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(32, 2), Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(34, 2), BitsPerSample);
        TextEncoding.ASCII.GetBytes("data", span.Slice(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(40, 4), pcmBytes.Length);
        pcmBytes.CopyTo(span[headerSize..]);
        return wav;
    }

    private static string? NormalizeLocaleTag(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return language.Trim();
    }

    private sealed class SingleShotRecognitionListener(TaskCompletionSource<string> completion) : Java.Lang.Object, IRecognitionListener
    {
        private string _latestPartial = string.Empty;

        public string LatestPartial => _latestPartial;

        public void OnBeginningOfSpeech()
        {
        }

        public void OnBufferReceived(byte[]? buffer)
        {
        }

        public void OnEndOfSpeech()
        {
        }

        public void OnError(SpeechRecognizerError error)
        {
            switch (error)
            {
                case SpeechRecognizerError.InsufficientPermissions:
                    completion.TrySetException(new InvalidOperationException("Microphone permission (RECORD_AUDIO) is not granted."));
                    break;

                case SpeechRecognizerError.NoMatch:
                case SpeechRecognizerError.SpeechTimeout:
                    completion.TrySetResult(_latestPartial);
                    break;

                default:
                    if (!string.IsNullOrWhiteSpace(_latestPartial))
                    {
                        completion.TrySetResult(_latestPartial);
                    }
                    else
                    {
                        completion.TrySetException(new InvalidOperationException($"Android speech recognition failed ({error})."));
                    }
                    break;
            }
        }

        public void OnEvent(int eventType, Bundle? @params)
        {
        }

        public void OnPartialResults(Bundle? partialResults)
        {
            var text = FirstResult(partialResults);
            if (string.IsNullOrWhiteSpace(text)) return;
            _latestPartial = text;
            MobileHost.Voice.UpdatePartialTranscript(text);
        }

        public void OnReadyForSpeech(Bundle? @params)
        {
        }

        public void OnResults(Bundle? results)
        {
            var text = FirstResult(results);
            completion.TrySetResult(string.IsNullOrWhiteSpace(text) ? _latestPartial : text);
        }

        public void OnRmsChanged(float rmsdB)
        {
        }

        private static string? FirstResult(Bundle? results) =>
            results?.GetStringArrayList(SpeechRecognizer.ResultsRecognition)?.FirstOrDefault();
    }
}
