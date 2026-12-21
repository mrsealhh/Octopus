using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;

namespace Octopus.Remote.Relay;

/// <summary>
/// Creates the shared <see cref="HttpMessageHandler"/> for relay and mobile HTTP traffic, configures optional
/// WebSocket and QUIC relay TLS root validation, and formats nested transport exceptions so TLS/socket failures on
/// mobile devices retain their root cause.
/// </summary>
public static class RelayHttp
{
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly IWebProxy? DefaultWebSocketProxy = GetDefaultWebSocketProxy();

    /// <summary>
    /// Optional platform override (for example, Android's native <c>AndroidMessageHandler</c>) configured at app
    /// startup before the first HTTP request. Parameter is <c>true</c> when automatic decompression is requested.
    /// </summary>
    public static Func<bool, HttpMessageHandler>? HandlerFactory { get; set; }

    /// <summary>
    /// Optional TLS certificate validation callback applied to outbound <c>wss://</c> WebSocket and <c>quic://</c>
    /// relay tunnel connections (for example, to trust bundled public roots missing from older Android / HarmonyOS
    /// system CA stores).
    /// </summary>
    public static RemoteCertificateValidationCallback? WebSocketCertificateValidationCallback { get; set; }

    /// <summary>
    /// Optional factory returning a fresh <see cref="X509ChainPolicy"/> per outbound <c>wss://</c> WebSocket or
    /// <c>quic://</c> connection. When set, <see cref="ConnectWebSocketAsync"/> passes it via a one-shot
    /// <see cref="SocketsHttpHandler"/> with <c>RemoteCertificateValidationCallback</c> left <see langword="null"/>,
    /// avoiding .NET 11's early <c>SSLStreamGetCipherSuite</c> query during Android handshake validation (which crashes
    /// with SIGSEGV on API 27 and throws <see cref="ArgumentException"/> for <c>SSL_NULL_WITH_NULL_NULL</c> on API 28 /
    /// Android 9).
    /// </summary>
    public static Func<X509ChainPolicy>? WebSocketCertificateChainPolicyFactory { get; set; }

    /// <summary>Creates an <see cref="HttpMessageHandler"/> appropriate for the current platform.</summary>
    public static HttpMessageHandler CreateHandler(bool automaticDecompression = false) => CreateHandler(automaticDecompression, bypassLoopbackProxy: false);

    /// <summary>Uses the platform's relay policy, bypassing a desktop system proxy for loopback requests only.</summary>
    internal static HttpMessageHandler CreateRelayHandler() => CreateHandler(automaticDecompression: false, bypassLoopbackProxy: true);

    private static HttpMessageHandler CreateHandler(bool automaticDecompression, bool bypassLoopbackProxy)
    {
        if (HandlerFactory is { } factory)
        {
            var handler = factory(automaticDecompression);
            return OperatingSystem.IsAndroid() && bypassLoopbackProxy
                ? new TailnetRelayHttpHandler(handler, TailnetRelayHttpHandler.CreateDirectTransport())
                : handler;
        }

        if (OperatingSystem.IsAndroid())
        {
            return new HttpClientHandler
            {
                Proxy = bypassLoopbackProxy ? new LoopbackBypassProxy(HttpClient.DefaultProxy) : null,
                AutomaticDecompression = automaticDecompression ? DecompressionMethods.All : DecompressionMethods.None,
            };
        }

        return new SocketsHttpHandler
        {
            Proxy = bypassLoopbackProxy ? new LoopbackBypassProxy(HttpClient.DefaultProxy) : null,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = DefaultConnectTimeout,
            AutomaticDecompression = automaticDecompression ? DecompressionMethods.All : DecompressionMethods.None,
        };
    }

    // Delegate every non-loopback decision and credentials to the existing proxy. In particular, an automatic
    // redirect from a local relay to an external origin must use that origin's normal proxy policy.
    internal sealed class LoopbackBypassProxy(IWebProxy inner) : IWebProxy
    {
        public ICredentials? Credentials { get => inner.Credentials; set => inner.Credentials = value; }
        public Uri? GetProxy(Uri destination) => destination.IsLoopback ? destination : inner.GetProxy(destination);
        public bool IsBypassed(Uri host) => host.IsLoopback || inner.IsBypassed(host);
    }

    /// <summary>Parses all PEM-encoded X.509 certificates from <paramref name="pem"/>.</summary>
    public static X509Certificate2Collection LoadPemCertificates(string pem)
    {
        var certificates = new X509Certificate2Collection();
        if (!string.IsNullOrWhiteSpace(pem))
        {
            certificates.ImportFromPem(pem);
        }

        return certificates;
    }

    /// <summary>
    /// Builds a <see cref="RemoteCertificateValidationCallback"/> that falls back to <paramref name="extraRoots"/>
    /// only when the system trust store reports <see cref="SslPolicyErrors.RemoteCertificateChainErrors"/>, never
    /// bypassing hostname or missing-certificate errors.
    /// </summary>
    public static RemoteCertificateValidationCallback CreateCustomRootsValidator(X509Certificate2Collection extraRoots)
    {
        ArgumentNullException.ThrowIfNull(extraRoots);
        var roots = new X509Certificate2[extraRoots.Count];
        for (var i = 0; i < extraRoots.Count; i++)
        {
            roots[i] = extraRoots[i];
        }

        return (_, certificate, chain, sslPolicyErrors) =>
        {
            if (sslPolicyErrors == SslPolicyErrors.None)
            {
                return true;
            }

            if (sslPolicyErrors != SslPolicyErrors.RemoteCertificateChainErrors || certificate is null || roots.Length == 0)
            {
                return false;
            }

            if (certificate is X509Certificate2 existing)
            {
                return ValidateWithCustomRoots(existing, chain, roots);
            }

            using var loadedLeaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            return ValidateWithCustomRoots(loadedLeaf, chain, roots);
        };
    }

    /// <summary>
    /// Builds a fresh <see cref="X509ChainPolicy"/> using <see cref="X509ChainTrustMode.CustomRootTrust"/> for
    /// <paramref name="trustedRoots"/> with online revocation checks disabled (matching <see cref="SslStream"/>'s
    /// default). A new policy instance must be created per connection because <see cref="SslStream"/> appends peer
    /// certificates to <see cref="X509ChainPolicy.ExtraStore"/> during validation.
    /// </summary>
    public static X509ChainPolicy CreateCustomRootsChainPolicy(X509Certificate2Collection trustedRoots)
    {
        ArgumentNullException.ThrowIfNull(trustedRoots);
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            RevocationFlag = X509RevocationFlag.ExcludeRoot,
        };
        policy.CustomTrustStore.AddRange(trustedRoots);
        return policy;
    }

    /// <summary>
    /// Applies <see cref="WebSocketCertificateValidationCallback"/> to <paramref name="options"/> for <c>wss://</c>
    /// connections. Loopback relays bypass the proxy; non-loopback requests retain the original proxy policy.
    /// </summary>
    internal static void ConfigureWebSocket(ClientWebSocketOptions options, Uri address)
    {
        if (address.IsLoopback && options.Proxy is { } proxy)
        {
            // ClientWebSocket's default is an internal sentinel whose IWebProxy methods throw.
            // Resolve that marker to the actual default HTTP proxy before wrapping it. Explicit null means direct.
            options.Proxy = new LoopbackBypassProxy(ReferenceEquals(proxy, DefaultWebSocketProxy) ? HttpClient.DefaultProxy : proxy);
        }
        if (address.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)
            && WebSocketCertificateValidationCallback is { } validator)
        {
            options.RemoteCertificateValidationCallback = validator;
        }
    }

    /// <summary>
    /// Connects <paramref name="socket"/> to <paramref name="address"/> using the configured relay TLS trust policy.
    /// When <see cref="WebSocketCertificateChainPolicyFactory"/> is set for <c>wss://</c>, connects through a one-shot
    /// <see cref="HttpMessageInvoker"/> with <see cref="SslClientAuthenticationOptions.CertificateChainPolicy"/> and no
    /// <c>RemoteCertificateValidationCallback</c>.
    /// </summary>
    public static async Task ConnectWebSocketAsync(ClientWebSocket socket, Uri address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(address);

        if (address.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)
            && WebSocketCertificateChainPolicyFactory is { } chainPolicyFactory)
        {
            var handler = CreateWebSocketChainPolicyHandler(socket.Options, address, chainPolicyFactory());
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: true);
            await socket.ConnectAsync(address, invoker, cancellationToken).ConfigureAwait(false);
            return;
        }

        ConfigureWebSocket(socket.Options, address);
        await socket.ConnectAsync(address, cancellationToken).ConfigureAwait(false);
    }

    internal static SocketsHttpHandler CreateWebSocketChainPolicyHandler(
        ClientWebSocketOptions options,
        Uri address,
        X509ChainPolicy chainPolicy)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero,
            UseCookies = false,
            ConnectTimeout = DefaultConnectTimeout,
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = chainPolicy,
            },
        };

        var proxy = options.Proxy;
        if (proxy is null)
        {
            handler.UseProxy = false;
        }
        else if (ReferenceEquals(proxy, DefaultWebSocketProxy))
        {
            if (address.IsLoopback)
            {
                handler.Proxy = new LoopbackBypassProxy(HttpClient.DefaultProxy);
            }
            else
            {
                handler.UseProxy = true;
            }
        }
        else
        {
            handler.Proxy = address.IsLoopback ? new LoopbackBypassProxy(proxy) : proxy;
            // ClientWebSocket.ConnectAsync(uri, invoker) rejects a custom Proxy on ClientWebSocketOptions;
            // clearing it moves proxy handling cleanly onto the one-shot SocketsHttpHandler.
            options.Proxy = null;
        }

        return handler;
    }

    private static IWebProxy? GetDefaultWebSocketProxy()
    {
        using var socket = new ClientWebSocket();
        return socket.Options.Proxy;
    }

    /// <summary>
    /// Applies <see cref="WebSocketCertificateChainPolicyFactory"/> or <see cref="WebSocketCertificateValidationCallback"/>
    /// to <paramref name="options"/> for outbound <c>quic://</c> relay tunnels, leaving standard OS TLS validation active
    /// when neither is configured.
    /// </summary>
    internal static void ConfigureQuic(SslClientAuthenticationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (WebSocketCertificateChainPolicyFactory is { } chainPolicyFactory)
        {
            options.CertificateChainPolicy = chainPolicyFactory();
            options.RemoteCertificateValidationCallback = null;
            return;
        }

        options.RemoteCertificateValidationCallback = WebSocketCertificateValidationCallback;
    }

    private static bool ValidateWithCustomRoots(X509Certificate2 leaf, X509Chain? chain, X509Certificate2[] roots)
    {
        using var customChain = new X509Chain();
        customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        customChain.ChainPolicy.CustomTrustStore.AddRange(roots);

        if (chain is not null)
        {
            for (var i = 0; i < chain.ChainElements.Count; i++)
            {
                var elementCert = chain.ChainElements[i].Certificate;
                if (!string.Equals(elementCert.Thumbprint, leaf.Thumbprint, StringComparison.OrdinalIgnoreCase)
                    && !customChain.ChainPolicy.ExtraStore.Contains(elementCert))
                {
                    _ = customChain.ChainPolicy.ExtraStore.Add(elementCert);
                }
            }

            for (var i = 0; i < chain.ChainPolicy.ExtraStore.Count; i++)
            {
                var extraCert = chain.ChainPolicy.ExtraStore[i];
                if (!string.Equals(extraCert.Thumbprint, leaf.Thumbprint, StringComparison.OrdinalIgnoreCase)
                    && !customChain.ChainPolicy.ExtraStore.Contains(extraCert))
                {
                    _ = customChain.ChainPolicy.ExtraStore.Add(extraCert);
                }
            }
        }

        return customChain.Build(leaf);
    }

    /// <summary>
    /// Formats an exception together with its inner cause chain so trimmed/mobile builds do not hide the underlying
    /// TLS, certificate, or socket error behind a generic outer message.
    /// </summary>
    public static string DescribeError(Exception error)
    {
        List<string> parts = [with(capacity: 4)];
        var current = error;
        for (var depth = 0; current is not null && depth < 4; depth++, current = current.InnerException)
        {
            var message = current.Message?.Trim();
            if (string.IsNullOrEmpty(message))
            {
                message = current.GetType().Name;
            }
            else if (depth > 0)
            {
                var typeName = current.GetType().Name;
                if (!message.StartsWith(typeName, StringComparison.Ordinal))
                {
                    message = $"{typeName}: {message}";
                }
            }

            if (parts.Count == 0 || !string.Equals(parts[^1], message, StringComparison.Ordinal))
            {
                parts.Add(message);
            }
        }

        return parts.Count > 0 ? string.Join(" -> ", parts) : error.GetType().Name;
    }
}
