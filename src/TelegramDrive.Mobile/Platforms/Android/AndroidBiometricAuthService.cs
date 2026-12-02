using TelegramDrive.Mobile.Services;
#if ANDROID
using AndroidX.Biometric;
using AndroidX.Core.Content;
using AndroidX.Fragment.App;
using Java.Lang;
using Java.Util.Concurrent;
using Microsoft.Maui.ApplicationModel;
#endif

namespace TelegramDrive.Mobile.Platforms.Android;

/// <summary>
/// AndroidX BiometricPrompt implementation supporting strong biometrics and device credential fallback.
/// </summary>
public sealed class AndroidBiometricAuthService : IBiometricAuthService
{
#if ANDROID
    private const int AllowedAuthenticators =
        BiometricManager.Authenticators.BiometricStrong |
        BiometricManager.Authenticators.DeviceCredential;

    public Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        try
        {
            global::Android.Content.Context? context = Platform.CurrentActivity ?? global::Android.App.Application.Context;
            if (context is null)
            {
                return Task.FromResult(false);
            }

            BiometricManager? biometricManager = BiometricManager.From(context);
            if (biometricManager is null)
            {
                return Task.FromResult(false);
            }

            int status = biometricManager.CanAuthenticate(AllowedAuthenticators);
            return Task.FromResult(status == BiometricManager.BiometricSuccess);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    public async Task<bool> AuthenticateAsync(string title, string subtitle, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return false;
        }

        if (!await IsAvailableAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        BiometricPrompt? prompt = null;

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetResult(false);
                return;
            }

            if (Platform.CurrentActivity is not FragmentActivity activity)
            {
                tcs.TrySetResult(false);
                return;
            }

            try
            {
                IExecutor? executor = ContextCompat.GetMainExecutor(activity);
                if (executor is null)
                {
                    tcs.TrySetResult(false);
                    return;
                }

                var callback = new BiometricAuthCallback(tcs);
                prompt = new BiometricPrompt(activity, executor, callback);

                BiometricPrompt.PromptInfo promptInfo = new BiometricPrompt.PromptInfo.Builder()
                    .SetTitle(string.IsNullOrWhiteSpace(title) ? "Kimlik Doğrulama" : title)
                    .SetSubtitle(subtitle ?? string.Empty)
                    .SetAllowedAuthenticators(AllowedAuthenticators)
                    .Build();

                prompt.Authenticate(promptInfo);
            }
            catch
            {
                tcs.TrySetResult(false);
            }
        }).ConfigureAwait(false);

        using CancellationTokenRegistration registration = ct.Register(() =>
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    prompt?.CancelAuthentication();
                }
                catch
                {
                    // Ignore cancellation races when prompt is already dismissed.
                }
            });

            tcs.TrySetResult(false);
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private sealed class BiometricAuthCallback : BiometricPrompt.AuthenticationCallback
    {
        private readonly TaskCompletionSource<bool> _tcs;

        public BiometricAuthCallback(TaskCompletionSource<bool> tcs)
        {
            _tcs = tcs;
        }

        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult result)
        {
            base.OnAuthenticationSucceeded(result);
            _tcs.TrySetResult(true);
        }

        public override void OnAuthenticationError(int errorCode, ICharSequence errString)
        {
            base.OnAuthenticationError(errorCode, errString);
            _tcs.TrySetResult(false);
        }

        public override void OnAuthenticationFailed()
        {
            // Keep prompt open for retry; final cancellation or lockout routes to OnAuthenticationError.
            base.OnAuthenticationFailed();
        }
    }
#else
    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);

    public Task<bool> AuthenticateAsync(string title, string subtitle, CancellationToken ct = default) =>
        Task.FromResult(false);
#endif
}
