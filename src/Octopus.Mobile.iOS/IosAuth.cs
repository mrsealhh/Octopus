using System.Diagnostics;
using System.Text;
using AuthenticationServices;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Native iOS authentication helpers:
/// <list type="bullet">
///   <item>Native Sign in with Apple via <see cref="ASAuthorizationController"/>.</item>
///   <item>In-app OAuth sign-in via <see cref="ASWebAuthenticationSession"/>.</item>
/// </list>
/// </summary>
internal static class IosAuth
{
    private static readonly Lock Gate = new();
    private static object? s_activeAppleFlow;
    private static object? s_activeWebFlow;

    public static Task<NativeAppleSignInResult> SignInWithAppleAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Cancelled));
        }

        var tcs = new TaskCompletionSource<NativeAppleSignInResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Cancelled));
                return;
            }

            try
            {
                var provider = new ASAuthorizationAppleIdProvider();
                var request = provider.CreateRequest();
                request.RequestedScopes = [ASAuthorizationScope.FullName, ASAuthorizationScope.Email];

                var controller = new ASAuthorizationController([request]);
                var flow = new AppleSignInFlow(controller, tcs);
                controller.Delegate = flow;
                controller.PresentationContextProvider = flow;

                lock (Gate)
                {
                    s_activeAppleFlow = flow;
                }

                var reg = cancellationToken.Register(() =>
                    tcs.TrySetResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Cancelled)));
                _ = tcs.Task.ContinueWith(_ =>
                {
                    reg.Dispose();
                    lock (Gate)
                    {
                        if (ReferenceEquals(s_activeAppleFlow, flow)) s_activeAppleFlow = null;
                    }
                }, TaskScheduler.Default);

                controller.PerformRequests();
            }
            catch (Exception ex) when (ex is InvalidOperationException or NSErrorException)
            {
                Debug.WriteLine($"[iOS AUTH] Native Apple Sign In could not start: {ex.Message}");
                tcs.TrySetResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Unavailable, ErrorMessage: ex.Message));
            }
        });

        return tcs.Task;
    }

    public static Task<Uri?> AuthenticateInBrowserAsync(Uri authorizeUrl, string callbackScheme, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromResult<Uri?>(null);

        var tcs = new TaskCompletionSource<Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetResult(null);
                return;
            }

            try
            {
                var nsUrl = new NSUrl(authorizeUrl.AbsoluteUri);
                WebAuthFlow? flow = null;
                void HandleCallback(NSUrl? callbackUrl, NSError? error)
                {
                    lock (Gate)
                    {
                        if (ReferenceEquals(s_activeWebFlow, flow)) s_activeWebFlow = null;
                    }

                    if (error is not null)
                    {
                        if (error.Code == (long)ASWebAuthenticationSessionErrorCode.CanceledLogin)
                        {
                            tcs.TrySetResult(null);
                        }
                        else
                        {
                            tcs.TrySetException(new IOException(error.LocalizedDescription ?? "Web authentication failed."));
                        }

                        return;
                    }

                    if (callbackUrl?.AbsoluteString is { Length: > 0 } raw && Uri.TryCreate(raw, UriKind.Absolute, out var parsed))
                    {
                        tcs.TrySetResult(parsed);
                    }
                    else
                    {
                        tcs.TrySetResult(null);
                    }
                }

                ASWebAuthenticationSession session;
                if (OperatingSystem.IsIOSVersionAtLeast(17, 4))
                {
                    session = new ASWebAuthenticationSession(nsUrl, ASWebAuthenticationSessionCallback.Create(callbackScheme), HandleCallback);
                }
                else
                {
#pragma warning disable CA1422 // Fallback constructor for iOS 15.0-17.3
                    session = new ASWebAuthenticationSession(nsUrl, callbackScheme, HandleCallback);
#pragma warning restore CA1422
                }

                flow = new WebAuthFlow(session);
                session.PresentationContextProvider = flow;
                session.PrefersEphemeralWebBrowserSession = false;

                lock (Gate)
                {
                    s_activeWebFlow = flow;
                }

                var reg = cancellationToken.Register(() =>
                    UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
                    {
                        session.Cancel();
                        tcs.TrySetResult(null);
                    }));
                _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);

                if (!session.Start())
                {
                    lock (Gate)
                    {
                        if (ReferenceEquals(s_activeWebFlow, flow)) s_activeWebFlow = null;
                    }

                    tcs.TrySetException(new IOException("Could not start ASWebAuthenticationSession."));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NSErrorException)
            {
                tcs.TrySetException(new IOException(ex.Message, ex));
            }
        });

        return tcs.Task;
    }

    internal static UIWindow FindPresentationAnchor()
    {
        UIWindowScene? fallbackScene = null;
        foreach (var scene in UIApplication.SharedApplication.ConnectedScenes)
        {
            if (scene is UIWindowScene windowScene)
            {
                fallbackScene ??= windowScene;
                foreach (var window in windowScene.Windows)
                {
                    if (window.IsKeyWindow) return window;
                }

                if (windowScene.Windows.Length > 0) return windowScene.Windows[0];
            }
        }

        if (fallbackScene is not null) return new UIWindow(fallbackScene);
#pragma warning disable CA1422 // Last-resort anchor when no UIWindowScene is attached yet
        return new UIWindow();
#pragma warning restore CA1422
    }

    private sealed class AppleSignInFlow(
        ASAuthorizationController controller,
        TaskCompletionSource<NativeAppleSignInResult> tcs)
        : NSObject, IASAuthorizationControllerDelegate, IASAuthorizationControllerPresentationContextProviding
    {
        private readonly ASAuthorizationController _controller = controller;

        public UIWindow GetPresentationAnchor(ASAuthorizationController controller) => FindPresentationAnchor();

        [Export("authorizationController:didCompleteWithAuthorization:")]
        public void DidComplete(ASAuthorizationController controller, ASAuthorization authorization)
        {
            _ = _controller;
            if (authorization.GetCredential<ASAuthorizationAppleIdCredential>() is not { } credential)
            {
                tcs.TrySetResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Failed));
                return;
            }

            var idToken = DecodeUtf8(credential.IdentityToken);
            if (string.IsNullOrWhiteSpace(idToken))
            {
                tcs.TrySetResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Failed));
                return;
            }

            var authCode = DecodeUtf8(credential.AuthorizationCode);
            var fullName = FormatPersonName(credential.FullName);
            tcs.TrySetResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Succeeded, idToken, authCode, fullName));
        }

        [Export("authorizationController:didCompleteWithError:")]
        public void DidComplete(ASAuthorizationController controller, NSError error)
        {
            _ = _controller;
            var code = (ASAuthorizationError)(long)error.Code;
            if (code == ASAuthorizationError.Canceled)
            {
                tcs.TrySetResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Cancelled));
                return;
            }

            if (code is ASAuthorizationError.Unknown or ASAuthorizationError.NotHandled or ASAuthorizationError.Failed or ASAuthorizationError.NotInteractive)
            {
                Debug.WriteLine($"[iOS AUTH] Native Apple Sign In unavailable ({code}: {error.LocalizedDescription}).");
                tcs.TrySetResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Unavailable, ErrorMessage: error.LocalizedDescription));
                return;
            }

            tcs.TrySetResult(new NativeAppleSignInResult(NativeAppleSignInStatus.Failed, ErrorMessage: error.LocalizedDescription));
        }

        private static string? DecodeUtf8(NSData? data) =>
            data is { Length: > 0 } ? Encoding.UTF8.GetString(data.ToArray()) : null;

        private static string? FormatPersonName(NSPersonNameComponents? name)
        {
            if (name is null) return null;
            var given = name.GivenName?.Trim();
            var family = name.FamilyName?.Trim();
            if (string.IsNullOrEmpty(given)) return string.IsNullOrEmpty(family) ? null : family;
            if (string.IsNullOrEmpty(family)) return given;
            return IsCjk(given) || IsCjk(family) ? family + given : $"{given} {family}";
        }

        private static bool IsCjk(string text) =>
            text.Any(static c => c is (>= '\u3040' and <= '\u30FF') or (>= '\u3400' and <= '\u4DBF') or (>= '\u4E00' and <= '\u9FFF') or (>= '\uAC00' and <= '\uD7AF') or (>= '\uF900' and <= '\uFAFF'));
    }

    private sealed class WebAuthFlow(ASWebAuthenticationSession session)
        : NSObject, IASWebAuthenticationPresentationContextProviding
    {
        private readonly ASWebAuthenticationSession _session = session;

        public UIWindow GetPresentationAnchor(ASWebAuthenticationSession session)
        {
            _ = _session;
            return FindPresentationAnchor();
        }
    }
}
