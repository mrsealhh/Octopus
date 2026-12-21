using System.Net;
using System.Net.Security;
using Octopus.Remote.Relay;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// Configures HarmonyOS TLS root trust for Alpine musl OpenSSL:
/// points <c>SSL_CERT_DIR</c> to <c>/etc/security/certificates</c> when present and registers the
/// embedded <c>ca_roots.pem</c> bundle as a fallback validator on <see cref="RelayHttp"/> without
/// bypassing hostname verification.
/// </summary>
public static class OhosTlsTrust
{
    internal const string BundledRootsResourceName = "Octopus.Mobile.Ohos.ca_roots.pem";
    private const string SystemCertDirectory = "/etc/security/certificates";

    private static int s_configured;

    public static int Configure()
    {
        if (Interlocked.Exchange(ref s_configured, 1) != 0)
        {
            return 0;
        }

        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SSL_CERT_DIR"))
            && Directory.Exists(SystemCertDirectory))
        {
            Environment.SetEnvironmentVariable("SSL_CERT_DIR", SystemCertDirectory);
        }

        using var stream = typeof(OhosTlsTrust).Assembly.GetManifestResourceStream(BundledRootsResourceName);
        if (stream is null)
        {
            return 0;
        }

        using var reader = new StreamReader(stream);
        var roots = RelayHttp.LoadPemCertificates(reader.ReadToEnd());
        if (roots.Count == 0)
        {
            return 0;
        }

        var validator = RelayHttp.CreateCustomRootsValidator(roots);
        RelayHttp.WebSocketCertificateValidationCallback = validator;
        RelayHttp.HandlerFactory = automaticDecompression => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = automaticDecompression ? DecompressionMethods.All : DecompressionMethods.None,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = validator,
            },
        };
        return roots.Count;
    }
}
