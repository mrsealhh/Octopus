using System.Globalization;
using System.Text;

namespace Octopus.SignalForwarder;

/// <summary>
/// Keeps a chatty source (a status line refreshes several times a second) from flooding Octopus. Each forwarder is
/// a new process, so the last send per item and channel is kept in a small file.
/// </summary>
internal sealed class SignalThrottle(string directory)
{
    /// <summary>The same payload again within this window is never resent, whatever the minimum interval.</summary>
    public const int RepeatWindowMs = 2000;

    public static SignalThrottle ForCurrentUser() =>
        new(Path.Combine(Path.GetTempPath(), $"octopus-signal-{Environment.UserName}"));

    public bool ShouldSend(string item, string channel, string payload, int minIntervalMs, long nowMs)
    {
        var file = Path.Combine(directory, Hash($"{item}\n{channel}")[..24]);
        var payloadHash = Hash(payload);
        try
        {
            if (File.Exists(file))
            {
                var parts = File.ReadAllText(file).Split(' ');
                if (parts.Length == 2 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var last))
                {
                    var elapsed = nowMs - last;
                    if (elapsed >= 0 && (elapsed < minIntervalMs || (elapsed < RepeatWindowMs && parts[1] == payloadHash)))
                    {
                        return false;
                    }
                }
            }
            Directory.CreateDirectory(directory);
            File.WriteAllText(file, $"{nowMs.ToString(CultureInfo.InvariantCulture)} {payloadHash}");
        }
        catch (IOException)
        {
            // An unwritable temp directory only costs a duplicate signal.
        }
        catch (UnauthorizedAccessException)
        {
        }
        return true;
    }

    /// <summary>
    /// Fast, allocation-free 128-bit non-cryptographic digest for temp filenames and 2-second payload dedup.
    /// Avoids pulling <c>System.Security.Cryptography</c> and platform crypto shims into the tiny NativeAOT forwarder.
    /// </summary>
    private static string Hash(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var h1 = 14695981039346656037UL;
        var h2 = 7809847782465536322UL;
        foreach (var b in bytes)
        {
            h1 = (h1 ^ b) * 1099511628211UL;
            h2 = (h2 ^ (byte)(b ^ 0xA5)) * 1099511628211UL;
        }

        h1 ^= (ulong)bytes.Length * 0x9E3779B97F4A7C15UL;
        h2 ^= (ulong)bytes.Length * 0xBF58476D1CE4E5B9UL;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{h1:X16}{h2:X16}");
    }
}
