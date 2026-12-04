using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

/// <summary>
/// <c>octopus.browser.cookies</c>: reads the user's own browser cookies for one allow-listed host, so a plugin can
/// pick up an existing login instead of asking for a pasted session. High risk, explicit consent, read-only, local:
/// Firefox is plain SQLite; Chromium is SQLite plus DPAPI/AES-GCM (Windows). Never writes to a browser store.
/// </summary>
public sealed class BrowserCookiesModule : IPluginApiModule
{
    private const string Permission = "browser.cookies";

    public void Register(PluginApiRouter router) => router.Request("browser.cookies", ReadAsync);

    private static Task<PluginReply> ReadAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var grants = call.Plugin.Grants;
        grants.Require(Permission);
        var host = NormalizeHost(call.RequiredString("host"));
        var allowed = grants.Details(Permission);
        if (!allowed.Any(entry => string.Equals(NormalizeHost(entry), host, StringComparison.OrdinalIgnoreCase)))
        {
            throw PluginApiException.Denied($"{Permission}:{host}", canRequest: false);
        }
        var preferred = call.String("browser");
        return Task.Run(() => PluginReply.Of(Read(host, preferred)), cancellationToken);
    }

    private static string NormalizeHost(string value) => value.Trim().TrimStart('.').ToLowerInvariant();

    private static JsonObject Read(string host, string? preferred)
    {
        var reasons = new List<string>();
        var readers = new (string Name, Func<string, (string Cookie, int Count)?> Read)[]
        {
            ("firefox", h => ReadFirefox(h, reasons)),
            ("chrome", h => ReadChromium("chrome", h, reasons)),
            ("edge", h => ReadChromium("edge", h, reasons)),
            ("brave", h => ReadChromium("brave", h, reasons)),
        };
        foreach (var (name, reader) in readers)
        {
            if (preferred is { Length: > 0 } && !string.Equals(preferred, name, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (reader(host) is { } found)
                {
                    return new JsonObject
                    {
                        ["found"] = true,
                        ["browser"] = name,
                        ["cookie"] = found.Cookie,
                        ["count"] = found.Count,
                    };
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException or CryptographicException or PlatformNotSupportedException or ArgumentException)
            {
                reasons.Add($"{name}: {e.Message}");
            }
        }
        if (reasons.Count == 0) reasons.Add(preferred is { Length: > 0 } ? $"{preferred}: no session cookie for {host}" : $"no browser session cookie for {host}");
        return new JsonObject { ["found"] = false, ["reason"] = string.Join("; ", reasons) };
    }

    // ---------------------------------------------------------------- Firefox (plain SQLite)

    private static (string Cookie, int Count)? ReadFirefox(string host, List<string> reasons)
    {
        var profiles = FirefoxRoots()
            .Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateDirectories(root))
            .Select(directory => Path.Combine(directory, "cookies.sqlite"))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
        if (profiles.Count == 0)
        {
            reasons.Add("firefox: no profile");
            return null;
        }
        foreach (var database in profiles)
        {
            var copy = CopyForRead(database);
            try
            {
                using var connection = new SqliteConnection($"Data Source={copy};Mode=ReadOnly");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT name, value FROM moz_cookies WHERE host LIKE '%' || $host AND (expiry = 0 OR expiry > strftime('%s','now')) ORDER BY name";
                command.Parameters.AddWithValue("$host", host);
                using var reader = command.ExecuteReader();
                var cookies = new List<string>();
                while (reader.Read())
                {
                    var name = reader.GetString(0);
                    var value = reader.GetString(1);
                    if (name.Length > 0) cookies.Add($"{name}={value}");
                }
                if (cookies.Count > 0) return (string.Join("; ", cookies), cookies.Count);
            }
            finally
            {
                TryDelete(copy);
            }
        }
        return null;
    }

    private static IEnumerable<string> FirefoxRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mozilla", "Firefox", "Profiles");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(home, "Library", "Application Support", "Firefox", "Profiles");
        }
        else
        {
            yield return Path.Combine(home, ".mozilla", "firefox");
            yield return Path.Combine(home, "snap", "firefox", "common", ".mozilla", "firefox");
        }
    }

    // ---------------------------------------------------------------- Chromium (SQLite + DPAPI/AES-GCM)

    private static (string Cookie, int Count)? ReadChromium(string browser, string host, List<string> reasons)
    {
        if (!OperatingSystem.IsWindows())
        {
            reasons.Add($"{browser}: only Windows cookie decryption is implemented");
            return null;
        }
        if (ChromiumRoot(browser) is not { } root || !Directory.Exists(root))
        {
            reasons.Add($"{browser}: not installed");
            return null;
        }
        byte[]? key = null;
        var profiles = new List<string> { "Default" };
        profiles.AddRange(Directory.EnumerateDirectories(root)
            .Select(Path.GetFileName)
            .Where(name => name is not null && name.StartsWith("Profile", StringComparison.OrdinalIgnoreCase))!
            .Select(name => name!));
        foreach (var profile in profiles)
        {
            var database = Path.Combine(root, profile, "Network", "Cookies");
            if (!File.Exists(database)) database = Path.Combine(root, profile, "Cookies");
            if (!File.Exists(database)) continue;
            var copy = CopyForRead(database);
            try
            {
                key ??= ChromiumKey(root, reasons);
                if (key is null) return null;
                using var connection = new SqliteConnection($"Data Source={copy};Mode=ReadOnly");
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT name, value, encrypted_value, expires_utc FROM cookies WHERE host_key LIKE '%' || $host ORDER BY name";
                command.Parameters.AddWithValue("$host", host);
                using var reader = command.ExecuteReader();
                var cookies = new List<string>();
                while (reader.Read())
                {
                    var name = reader.GetString(0);
                    var plain = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    var encrypted = reader.IsDBNull(2) ? Array.Empty<byte>() : (byte[])reader.GetValue(2);
                    var expires = reader.IsDBNull(3) ? 0L : reader.GetInt64(3);
                    if (expires > 0 && ChromiumTime(expires) < DateTimeOffset.UtcNow) continue;
                    var value = plain.Length > 0 ? plain : DecryptChromium(encrypted, key, reasons);
                    if (value is null || name.Length == 0) continue;
                    cookies.Add($"{name}={value}");
                }
                if (cookies.Count > 0) return (string.Join("; ", cookies), cookies.Count);
            }
            finally
            {
                TryDelete(copy);
            }
        }
        return null;
    }

    private static string? ChromiumRoot(string browser) => browser switch
    {
        "chrome" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data"),
        "edge" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "User Data"),
        "brave" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BraveSoftware", "Brave-Browser", "User Data"),
        _ => null,
    };

    /// <summary>The browser's DPAPI-wrapped AES key from <c>Local State</c>; null when App-Bound Encryption is in use.</summary>
    private static byte[]? ChromiumKey(string root, List<string> reasons)
    {
        try
        {
            var state = Path.Combine(root, "Local State");
            if (!File.Exists(state)) return null;
            if (JsonNode.Parse(File.ReadAllText(state))?["os_crypt"]?["encrypted_key"]?.GetValue<string>() is not { Length: > 0 } encoded)
            {
                return null;
            }
            var raw = Convert.FromBase64String(encoded);
            var payload = raw.Length > 5 && Encoding.ASCII.GetString(raw, 0, 5) == "DPAPI" ? raw[5..] : raw;
            var key = UnprotectDpapi(payload);
            if (key is { Length: 32 }) return key;
            reasons.Add("chromium: unexpected key length");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException or CryptographicException)
        {
            reasons.Add($"chromium: key unavailable ({e.Message})");
            return null;
        }
    }

    private static string? DecryptChromium(byte[] encrypted, byte[] key, List<string> reasons)
    {
        if (encrypted.Length < 3) return null;
        var prefix = Encoding.ASCII.GetString(encrypted, 0, 3);
        if (prefix == "v20")
        {
            reasons.Add("chromium: App-Bound Encryption (v20) cannot be read outside the browser");
            return null;
        }
        if (prefix is not ("v10" or "v11") || encrypted.Length < 3 + 12 + 16) return null;
        try
        {
            var nonce = encrypted.AsSpan(3, 12);
            var tag = encrypted.AsSpan(encrypted.Length - 16, 16);
            var cipher = encrypted.AsSpan(3 + 12, encrypted.Length - 3 - 12 - 16);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException e)
        {
            reasons.Add($"chromium: decrypt failed ({e.Message})");
            return null;
        }
    }

    private static DateTimeOffset ChromiumTime(long microsecondsSince1601) =>
        DateTimeOffset.FromFileTime(microsecondsSince1601 * 10);

    // ---------------------------------------------------------------- DPAPI

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    private static byte[]? UnprotectDpapi(byte[] payload)
    {
        if (!OperatingSystem.IsWindows() || payload.Length == 0) return null;
        var input = new DataBlob { Size = payload.Length, Data = Marshal.AllocHGlobal(payload.Length) };
        try
        {
            Marshal.Copy(payload, 0, input.Data, payload.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output)) return null;
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
        }
    }

    // ---------------------------------------------------------------- files

    /// <summary>Copies a live browser database (and its WAL) to a temp file so a lock never blocks the read.</summary>
    private static string CopyForRead(string database)
    {
        var copy = Path.Combine(Path.GetTempPath(), $"octopus-cookies-{Guid.NewGuid():N}.db");
        CopyShared(database, copy);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            if (!File.Exists(database + suffix)) continue;
            // A running browser keeps the WAL locked; the main database alone still opens.
            try { CopyShared(database + suffix, copy + suffix); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return copy;
    }

    /// <summary>Copies a file another process holds open: File.Copy asks for a share mode the browsers often deny.</summary>
    private static void CopyShared(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static void TryDelete(string path)
    {
        foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
        {
            try { if (File.Exists(candidate)) File.Delete(candidate); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
