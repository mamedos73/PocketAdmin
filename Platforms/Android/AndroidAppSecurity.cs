using Android.App;
using Android.Content;
using Android.Hardware.Biometrics;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AView = Android.Views.View;

namespace PocketAdmin;

internal sealed class AndroidAppSecurity(MainActivity activity)
{
    private const int CredentialRequest = 4203;
    private readonly KeyguardManager keyguard = (KeyguardManager)activity.GetSystemService(Context.KeyguardService)!;
    private SecurityPolicy? policy;
    private Dialog? curtain;
    private TextView? message;
    private CancellationSignal? signal;
    private TaskCompletionSource<bool>? request;
    private TaskCompletionSource<bool>? unlocked;
    private ScreenReceiver? receiver;
    private bool resumed;
    private bool stopped;
    private bool credentialActivity;
    private bool disposed;
    private int timerVersion;
    private bool disconnecting;
    private const int StrongBiometricOrCredential = 0x000f | 0x8000;
    private bool lockEngaged;
    private string lockReason = UiText.Get("Блокировка при запуске приложения.");

    private long Now => SystemClock.ElapsedRealtime();
    internal SecurityOptions Options => AppSecurity.ReadOptions(keyguard.IsDeviceSecure);
    internal bool CanAuthenticate => keyguard.IsDeviceSecure;
    internal bool IsLocked => policy?.Locked != false;

    internal void Attach()
    {
        policy = new SecurityPolicy(Options.Enabled);
        AppSecurity.Attach(this, () => resumed && policy.CanInteract && !disconnecting, () => IsLocked, ConfirmAsync);
        receiver = new ScreenReceiver(this);
        using var filter = new IntentFilter(Intent.ActionScreenOff);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            activity.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
        else
            activity.RegisterReceiver(receiver, filter);
        ApplyWindowPolicy();
    }

    internal void Resume()
    {
        if (disposed || policy is null) return;
        resumed = true;
        stopped = false;
        timerVersion++;
        if (policy.Evaluate(Options, Now)) lockReason = UiText.Get("Истёк интервал блокировки в фоне.");
        policy.Resume();
        if (policy.Locked)
            Engage();
        else
            ApplyWindowPolicy();
    }

    internal void Pause()
    {
        resumed = false;
        ApplyWindowPolicy();
    }

    internal void Stop()
    {
        if (disposed || policy is null) return;
        stopped = true;
        if (credentialActivity) return;
        CancelAuthentication();
        policy.Suspend(Now);
        if (policy.Evaluate(Options, Now)) Engage(UiText.Get("Блокировка при сворачивании без задержки."));
        if (!policy.Locked && Options.Enabled)
            _ = DelayAsync(++timerVersion, Options.DelaySeconds);
    }

    private async Task DelayAsync(int version, int seconds)
    {
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        if (!disposed && stopped && version == timerVersion && policy?.Evaluate(Options, Now) == true)
            Engage(UiText.Get("Истёк интервал блокировки в фоне."));
    }

    private void ScreenOff()
    {
        if (disposed || policy is null) return;
        if (!credentialActivity)
            CancelAuthentication();
        if (policy.Evaluate(Options, Now, screenOff: true))
            Engage(UiText.Get("Выключение экрана Android."));
    }

    internal void LockNow()
    {
        if (policy?.Lock() == true)
            Engage(UiText.Get("Ручная блокировка приложения."));
    }

    internal void SettingsChanged() => ApplyWindowPolicy();

    private void Engage(string? reason = null)
    {
        if (reason is not null) lockReason = reason;
        ApplyWindowPolicy();
        if (!lockEngaged)
        {
            lockEngaged = true;
            AppSecurity.LockSessions();
            if (Options.Disconnect && !disconnecting)
                _ = DisconnectAsync(lockReason);
        }
        SetContentVisibility(false);
        if (resumed)
            ShowCurtain();
    }

    private async Task DisconnectAsync(string? reason = null)
    {
        disconnecting = true;
        try
        {
            if (reason is null)
                await AuditRuntime.TrackAsync(null, AuditAction.EmergencyDisconnect, AppSecurity.DisconnectAllAsync);
            else
                await AppSecurity.DisconnectAllAsync(UiText.Get("Политика безопасности закрыла соединения. ") + reason);
        }
        catch (Exception) { if (message is not null) message.Text = UiText.Get("Не удалось подтвердить закрытие всех соединений."); }
        finally { disconnecting = false; }
    }

    private void SetContentVisibility(bool visible)
    {
        if (activity.FindViewById(Android.Resource.Id.Content) is { } root)
        {
            root.Visibility = visible ? ViewStates.Visible : ViewStates.Invisible;
            root.ImportantForAccessibility = visible ? ImportantForAccessibility.Auto : ImportantForAccessibility.NoHideDescendants;
        }
    }

    private void ApplyWindowPolicy()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            activity.SetRecentsScreenshotEnabled(false);
        var window = activity.Window;
        if (window is null) return;
        if (!resumed || IsLocked || Options.SecureScreens)
            window.AddFlags(WindowManagerFlags.Secure);
        else
            window.ClearFlags(WindowManagerFlags.Secure);
    }

    private void ShowCurtain()
    {
        if (curtain?.IsShowing == true) return;
        var body = new LinearLayout(activity)
        {
            Orientation = Android.Widget.Orientation.Vertical
        };
        body.SetGravity(GravityFlags.Center);
        body.SetPadding(40, 32, 40, 32);
        body.SetBackgroundColor(Android.Graphics.Color.Rgb(12, 18, 28));
        message = new TextView(activity) { Text = UiText.Get("PocketAdmin заблокирован"), TextSize = 22, Gravity = GravityFlags.Center };
        message.SetTextColor(Android.Graphics.Color.White);
        var unlock = new Android.Widget.Button(activity) { Text = UiText.Get("Разблокировать") };
        var emergency = new Android.Widget.Button(activity) { Text = UiText.Get("Отключить все соединения") };
        body.AddView(message);
        body.AddView(unlock);
        body.AddView(emergency);
        unlock.Click += async (_, _) => await UnlockAsync();
        emergency.Click += async (_, _) => await DisconnectAsync();
        curtain = new Dialog(activity, Android.Resource.Style.ThemeMaterialNoActionBar);
        curtain.SetCancelable(false);
        curtain.SetContentView(body);
        curtain.Window?.AddFlags(WindowManagerFlags.Secure);
        curtain.Window?.SetSoftInputMode(SoftInput.StateAlwaysHidden);
        if (activity.GetSystemService(Context.InputMethodService) is InputMethodManager keyboard)
            keyboard.HideSoftInputFromWindow(activity.CurrentFocus?.WindowToken, HideSoftInputFlags.None);
        curtain.Show();
        curtain.Window?.SetLayout(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
    }

    private async Task UnlockAsync()
    {
        if (!resumed || policy?.Locked != true) return;
        long generation = policy.Generation;
        bool result = await AuthenticateAsync(UiText.Get("Разблокировать PocketAdmin"));
        if (disposed || !resumed || !policy.CompleteAuthentication(generation, result))
        {
            if (message is not null) message.Text = UiText.Get("PocketAdmin заблокирован. Повторите проверку.");
            await AuditRuntime.RecordAsync(null, AuditAction.ApplicationUnlock, AuditOutcome.Denied);
            return;
        }
        _ = AuditRuntime.RecordAsync(null, AuditAction.ApplicationUnlock, AuditOutcome.Success);
        if (disposed || !resumed || policy.Locked) return;
        lockEngaged = false;
        curtain?.Dismiss();
        curtain?.Dispose();
        curtain = null;
        message = null;
        SetContentVisibility(true);
        ApplyWindowPolicy();
        AppSecurity.UnlockSessions();
        unlocked?.TrySetResult(true);
        unlocked = null;
    }

    internal async Task<bool> AllowPickerResultAsync()
    {
        if (disposed || policy is null) return false;
        if (resumed && policy.CanInteract) return true;
        var waiting = unlocked ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        return await waiting.Task;
    }

    internal void FinishResume()
    {
        if (resumed && policy?.CanInteract == true)
        {
            unlocked?.TrySetResult(true);
            unlocked = null;
        }
    }

    private async Task<bool> ConfirmAsync(string title)
    {
        if (!resumed || policy?.CanInteract != true) return false;
        long generation = policy.Generation;
        return await AuthenticateAsync(title) && resumed && policy.CanInteract && policy.Generation == generation;
    }

    private Task<bool> AuthenticateAsync(string title)
    {
        if (request is not null || !keyguard.IsDeviceSecure)
            return Task.FromResult(false);
        var current = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        request = current;
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                using var builder = new BiometricPrompt.Builder(activity);
                // Android проверяет актуальный набор отпечатков и системный PIN при каждом запросе.
                var prompt = builder.SetTitle(title).SetAllowedAuthenticators(StrongBiometricOrCredential).Build();
                signal = new CancellationSignal();
                prompt.Authenticate(signal, activity.MainExecutor!, new Callback(this, current, prompt));
            }
            else if (OperatingSystem.IsAndroidVersionAtLeast(28) && HasLegacyFingerprint())
            {
                using var builder = new BiometricPrompt.Builder(activity);
                var prompt = builder.SetTitle(title)
                    .SetNegativeButton(UiText.Get("Код устройства"), activity.MainExecutor!,
                        new PinFallback(() => StartCredential(title, current))).Build();
                signal = new CancellationSignal();
                prompt.Authenticate(signal, activity.MainExecutor!, new Callback(this, current, prompt));
            }
            else
                StartCredential(title, current);
        }
        catch (Exception) { credentialActivity = false; Complete(current, false); }
        return current.Task;
    }

    private bool HasLegacyFingerprint()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
#pragma warning disable CA1422
            return activity.GetSystemService(Context.BiometricService) is BiometricManager manager &&
                manager.CanAuthenticate() == BiometricCode.Success;
#pragma warning restore CA1422
        }
#pragma warning disable CA1422
        return activity.GetSystemService(Context.FingerprintService) is Android.Hardware.Fingerprints.FingerprintManager fingerprint
            && fingerprint.HasEnrolledFingerprints;
#pragma warning restore CA1422
    }

    private void StartCredential(string title, TaskCompletionSource<bool> current)
    {
        try
        {
#pragma warning disable CA1422
            using var intent = keyguard.CreateConfirmDeviceCredentialIntent(title, UiText.Get("Подтвердите блокировку устройства"));
#pragma warning restore CA1422
            if (intent is null) Complete(current, false);
            else
            {
                credentialActivity = true;
                activity.StartActivityForResult(intent, CredentialRequest);
            }
        }
        catch (Exception)
        {
            credentialActivity = false;
            Complete(current, false);
        }
    }

    private sealed class PinFallback(Action invoke) : Java.Lang.Object, IDialogInterfaceOnClickListener
    {
        public void OnClick(IDialogInterface? dialog, int which) => invoke();
    }

    internal bool ActivityResult(int code, Result result)
    {
        if (code != CredentialRequest) return false;
        credentialActivity = false;
        // OnResume завершает переход из системного экрана ввода кода до выдачи результата.
        activity.Window?.DecorView?.Post(() =>
        {
            if (request is { } current) Complete(current, result == Result.Ok);
        });
        return true;
    }

    private void Complete(TaskCompletionSource<bool> current, bool result)
    {
        if (request != current) return;
        request = null;
        signal?.Dispose();
        signal = null;
        current.TrySetResult(result);
    }

    private void CancelAuthentication()
    {
        signal?.Cancel();
        if (request is { } current) Complete(current, false);
    }

    internal void Dispose()
    {
        disposed = true;
        resumed = false;
        timerVersion++;
        AppSecurity.Detach(this);
        CancelAuthentication();
        unlocked?.TrySetResult(false);
        if (receiver is not null)
        {
            activity.UnregisterReceiver(receiver);
            receiver.Dispose();
        }
        curtain?.Dismiss();
        curtain?.Dispose();
    }

    private sealed class ScreenReceiver(AndroidAppSecurity owner) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action == Intent.ActionScreenOff) owner.ScreenOff();
        }
    }

    private sealed class Callback(AndroidAppSecurity owner, TaskCompletionSource<bool> current, BiometricPrompt prompt)
        : BiometricPrompt.AuthenticationCallback
    {
        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult? result)
        {
            owner.Complete(current, true);
            prompt.Dispose();
        }

        public override void OnAuthenticationError(BiometricErrorCode errorCode, Java.Lang.ICharSequence? errString)
        {
            if (!owner.credentialActivity) owner.Complete(current, false);
            prompt.Dispose();
        }
    }
}
