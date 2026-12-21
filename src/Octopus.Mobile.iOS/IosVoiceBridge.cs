using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AVFoundation;
using Speech;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Safe iOS voice bridge backing <see cref="MobileHost.NativeVoiceRecognizer"/> (via <see cref="SFSpeechRecognizer"/>)
/// and <see cref="MobileHost.CaptureAudioAsync"/> (via 16 kHz mono PCM16 <see cref="AVAudioEngine"/> encoded as WAV).
/// Guards against denied Speech / Microphone authorization and unavailable recognizers without crashing.
/// </summary>
internal static class IosVoiceBridge
{
    private const double SampleRate = 16000;
    private const int SampleRateInt = 16000;
    private const int Channels = 1;
    private const int BitsPerSample = 16;
    private static readonly TimeSpan RecognitionTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxCaptureDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TrailingSilenceDuration = TimeSpan.FromMilliseconds(1200);
    private const int SpeechEnergyThreshold = 450;

    public static bool IsSpeechRecognitionAvailable()
    {
        try
        {
            using var recognizer = new SFSpeechRecognizer();
            return recognizer.Available;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ObjCRuntime.ObjCException)
        {
            return false;
        }
    }

    public static async Task<string> RecognizeAsync(string language, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!await RequestSpeechAuthorizationAsync().ConfigureAwait(false))
        {
            throw new InvalidOperationException("Speech recognition permission was denied.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!await RequestMicrophoneAuthorizationAsync().ConfigureAwait(false))
        {
            throw new InvalidOperationException("Microphone permission was denied.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var recognizer = CreateRecognizer(language);
        if (recognizer is not { Available: true })
        {
            throw new InvalidOperationException("Apple speech recognition is unavailable for the selected language.");
        }

        using var engine = new AVAudioEngine();
        using var request = new SFSpeechAudioBufferRecognitionRequest { ShouldReportPartialResults = true };
        if (OperatingSystem.IsIOSVersionAtLeast(16))
        {
            request.AddsPunctuation = true;
        }

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var latestPartial = string.Empty;
        SFSpeechRecognitionTask? task = null;
        var audioStarted = false;

        try
        {
            ActivateAudioSession();

            var input = engine.InputNode;
            var format = input.GetBusOutputFormat(0);
            InstallTap(input, 1024, format, (buffer, _) => request.Append(buffer));

            engine.Prepare();
            if (!engine.StartAndReturnError(out var startError))
            {
                throw new InvalidOperationException(startError?.LocalizedDescription ?? "Could not start AVAudioEngine.");
            }
            audioStarted = true;

            task = recognizer.GetRecognitionTask(request, (result, error) =>
            {
                if (result is not null)
                {
                    var text = result.BestTranscription.FormattedString ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        latestPartial = text;
                        MobileHost.Voice.UpdatePartialTranscript(text);
                    }

                    if (result.Final)
                    {
                        tcs.TrySetResult(latestPartial);
                        return;
                    }
                }

                if (error is not null)
                {
                    if (!string.IsNullOrWhiteSpace(latestPartial))
                    {
                        tcs.TrySetResult(latestPartial);
                    }
                    else
                    {
                        tcs.TrySetException(new InvalidOperationException(error.LocalizedDescription ?? "Speech recognition failed."));
                    }
                }
            });

            using var cancelReg = cancellationToken.Register(() =>
            {
                task?.Cancel();
                tcs.TrySetCanceled(cancellationToken);
            });

            return (await tcs.Task.WaitAsync(RecognitionTimeout, cancellationToken).ConfigureAwait(false)).Trim();
        }
        catch (TimeoutException)
        {
            request.EndAudio();
            task?.Finish();
            return latestPartial.Trim();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is NSErrorException or ObjCRuntime.ObjCException)
        {
            throw new InvalidOperationException($"iOS speech recognition failed: {ex.Message}", ex);
        }
        finally
        {
            request.EndAudio();
            task?.Cancel();
            task?.Dispose();
            if (audioStarted)
            {
                try
                {
                    engine.InputNode.RemoveTapOnBus(0);
                    engine.Stop();
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjCRuntime.ObjCException)
                {
                    Debug.WriteLine($"[iOS VOICE] Failed stopping AVAudioEngine: {ex.Message}");
                }
            }
            DeactivateAudioSession();
        }
    }

    public static async Task<byte[]> CaptureWavAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!await RequestMicrophoneAuthorizationAsync().ConfigureAwait(false))
        {
            throw new InvalidOperationException("Microphone permission was denied.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var engine = new AVAudioEngine();
        using var targetFormat = new AVAudioFormat(AVAudioCommonFormat.PCMInt16, SampleRate, 1, interleaved: false);
        using var pcm = new MemoryStream(SampleRateInt * 2 * 2);
        var gate = new Lock();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AVAudioConverter? converter = null;
        var audioStarted = false;
        var heardSpeech = false;
        var startedAt = DateTime.UtcNow;
        var lastVoiceAt = startedAt;

        try
        {
            ActivateAudioSession();

            var input = engine.InputNode;
            var inputFormat = input.GetBusOutputFormat(0);
            converter = new AVAudioConverter(inputFormat, targetFormat);

            InstallTap(input, 4096, inputFormat, (buffer, _) =>
            {
                var bytes = ConvertToPcm16(converter, targetFormat, buffer);
                if (bytes is null || bytes.Length == 0) return;

                var shouldFinish = false;
                lock (gate)
                {
                    pcm.Write(bytes, 0, bytes.Length);
                    var now = DateTime.UtcNow;
                    if (ComputePeakAmplitude(bytes) >= SpeechEnergyThreshold)
                    {
                        heardSpeech = true;
                        lastVoiceAt = now;
                    }
                    else if (heardSpeech && now - lastVoiceAt >= TrailingSilenceDuration)
                    {
                        shouldFinish = true;
                    }
                }

                if (shouldFinish)
                {
                    done.TrySetResult();
                }
            });

            engine.Prepare();
            if (!engine.StartAndReturnError(out var startError))
            {
                throw new InvalidOperationException(startError?.LocalizedDescription ?? "Could not start AVAudioEngine.");
            }
            audioStarted = true;

            using var cancelReg = cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
            try
            {
                await done.Task.WaitAsync(MaxCaptureDuration, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                return EncodePcm16ToWav(pcm.ToArray());
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is NSErrorException or ObjCRuntime.ObjCException)
        {
            throw new InvalidOperationException($"iOS audio capture failed: {ex.Message}", ex);
        }
        finally
        {
            if (audioStarted)
            {
                try
                {
                    engine.InputNode.RemoveTapOnBus(0);
                    engine.Stop();
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjCRuntime.ObjCException)
                {
                    Debug.WriteLine($"[iOS VOICE] Failed stopping AVAudioEngine capture: {ex.Message}");
                }
            }
            converter?.Dispose();
            DeactivateAudioSession();
        }
    }

    private static Task<bool> RequestSpeechAuthorizationAsync()
    {
        var status = SFSpeechRecognizer.AuthorizationStatus;
        if (status != SFSpeechRecognizerAuthorizationStatus.NotDetermined)
        {
            return Task.FromResult(status == SFSpeechRecognizerAuthorizationStatus.Authorized);
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        SFSpeechRecognizer.RequestAuthorization(answer =>
            tcs.TrySetResult(answer == SFSpeechRecognizerAuthorizationStatus.Authorized));
        return tcs.Task;
    }

    private static async Task<bool> RequestMicrophoneAuthorizationAsync()
    {
        if (OperatingSystem.IsIOSVersionAtLeast(17))
        {
            return AVAudioApplication.SharedInstance.RecordPermission switch
            {
                AVAudioApplicationRecordPermission.Granted => true,
                AVAudioApplicationRecordPermission.Denied => false,
                _ => await AVAudioApplication.RequestRecordPermissionAsync().ConfigureAwait(false),
            };
        }

        var asked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CA1422 // Replaced by AVAudioApplication on iOS 17; this branch supports iOS 15-16.
        AVAudioSession.SharedInstance().RequestRecordPermission(granted => asked.TrySetResult(granted));
#pragma warning restore CA1422
        return await asked.Task.ConfigureAwait(false);
    }

    private static SFSpeechRecognizer? CreateRecognizer(string? language)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(language) && !string.Equals(language.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            {
                var localized = new SFSpeechRecognizer(new NSLocale(language.Trim()));
                if (localized.Available)
                {
                    return localized;
                }
                localized.Dispose();
            }

            return new SFSpeechRecognizer();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ObjCRuntime.ObjCException)
        {
            return null;
        }
    }

    private static void ActivateAudioSession()
    {
        var session = AVAudioSession.SharedInstance();
        session.SetCategory(
            AVAudioSessionCategory.PlayAndRecord,
            AVAudioSessionCategoryOptions.DuckOthers | AVAudioSessionCategoryOptions.DefaultToSpeaker,
            out _);
        session.SetMode(AVAudioSessionMode.Measurement, out _);
        if (!session.SetActive(true, AVAudioSessionSetActiveOptions.NotifyOthersOnDeactivation, out var error))
        {
            throw new InvalidOperationException(error?.LocalizedDescription ?? "Could not activate AVAudioSession.");
        }
    }

    private static void DeactivateAudioSession()
    {
        try
        {
            AVAudioSession.SharedInstance().SetActive(false, AVAudioSessionSetActiveOptions.NotifyOthersOnDeactivation, out _);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException or ObjCRuntime.ObjCException)
        {
        }
    }

    private static void InstallTap(AVAudioNode node, uint bufferSize, AVAudioFormat format, AVAudioNodeTapBlock block)
    {
        if (OperatingSystem.IsIOSVersionAtLeast(27))
        {
            if (!node.InstallTapOnBus(0, bufferSize, format, out var error, block))
            {
                throw new InvalidOperationException(error?.LocalizedDescription ?? "Could not install AVAudioNode tap.");
            }
            return;
        }

        node.InstallTapOnBus(0, bufferSize, format, block);
    }

    private static byte[]? ConvertToPcm16(AVAudioConverter converter, AVAudioFormat targetFormat, AVAudioPcmBuffer buffer)
    {
        if (buffer.FrameLength == 0 || buffer.Format.SampleRate <= 0) return null;

        var capacity = (uint)(buffer.FrameLength * SampleRate / buffer.Format.SampleRate) + 64;
        using var output = new AVAudioPcmBuffer(targetFormat, capacity);
        var given = false;
        converter.ConvertToBuffer(output, out var error, (uint _, out AVAudioConverterInputStatus status) =>
        {
            if (given)
            {
                status = AVAudioConverterInputStatus.NoDataNow;
                return null!;
            }
            given = true;
            status = AVAudioConverterInputStatus.HaveData;
            return buffer;
        });

        if (error is not null || output.FrameLength == 0 || output.Int16ChannelData == IntPtr.Zero) return null;
        var bytes = new byte[output.FrameLength * 2];
        Marshal.Copy(Marshal.ReadIntPtr(output.Int16ChannelData), bytes, 0, bytes.Length);
        return bytes;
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

        Encoding.ASCII.GetBytes("RIFF", span[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), 36 + pcmBytes.Length);
        Encoding.ASCII.GetBytes("WAVE", span.Slice(8, 4));
        Encoding.ASCII.GetBytes("fmt ", span.Slice(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(22, 2), Channels);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(24, 4), SampleRateInt);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(28, 4), SampleRateInt * Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(32, 2), Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(34, 2), BitsPerSample);
        Encoding.ASCII.GetBytes("data", span.Slice(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(40, 4), pcmBytes.Length);
        pcmBytes.CopyTo(span[headerSize..]);
        return wav;
    }
}
