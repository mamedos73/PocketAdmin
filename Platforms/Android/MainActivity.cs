using Android.App;
using Android.Content.PM;
using Android.Content;
using Android.OS;

namespace PocketAdmin;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, WindowSoftInputMode = Android.Views.SoftInput.AdjustResize, ConfigurationChanges = ConfigChanges.Locale | ConfigChanges.LayoutDirection | ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    private BackgroundBackCallback? backCallback;
    private string? lastDeviceLanguage;
    private Android.Net.ConnectivityManager? connectivity;
    private RouteCallback? routeCallback;
    private RouteCallback? underlayCallback;

    internal bool? HasDefaultVpn
    {
        get
        {
            if (connectivity is not { } manager) return null;
            using var active = manager.ActiveNetwork;
            if (active is null) return false;
            using var capabilities = manager.GetNetworkCapabilities(active);
            return capabilities?.HasTransport(Android.Net.TransportType.Vpn);
        }
    }

    internal bool? NetworkAvailability
    {
        get
        {
            if (connectivity is not { } manager) return null;
            using var active = manager.ActiveNetwork;
            if (active is null) return false;
            using var capabilities = manager.GetNetworkCapabilities(active);
            if (capabilities is null) return null;
            if (!capabilities.HasTransport(Android.Net.TransportType.Vpn)) return true;
            // VPN может остаться зарегистрированным, когда Wi-Fi и мобильная сеть уже исчезли.
#pragma warning disable CA1422
            foreach (var network in manager.GetAllNetworks())
#pragma warning restore CA1422
            {
                using var candidate = network;
                using var underlay = manager.GetNetworkCapabilities(candidate);
                if (underlay?.HasCapability(Android.Net.NetCapability.NotVpn) == true &&
                    (underlay.HasCapability(Android.Net.NetCapability.Internet) ||
                     underlay.HasTransport(Android.Net.TransportType.Wifi) ||
                     underlay.HasTransport(Android.Net.TransportType.Ethernet)))
                    return true;
            }
            return false;
        }
    }

    internal AndroidAppSecurity Security { get; private set; } = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Security = new AndroidAppSecurity(this);
        Security.Attach();
        base.OnCreate(savedInstanceState);
        lastDeviceLanguage = UiText.DeviceLanguage;
        connectivity = GetSystemService(ConnectivityService) as Android.Net.ConnectivityManager;
        if (connectivity is not null)
        {
            var callback = new RouteCallback(this);
            try
            {
                connectivity.RegisterDefaultNetworkCallback(callback);
                routeCallback = callback;
            }
            catch (Java.Lang.RuntimeException) { callback.Dispose(); }

            var underlay = new RouteCallback(this);
            try
            {
                using var builder = new Android.Net.NetworkRequest.Builder();
                builder.AddCapability(Android.Net.NetCapability.NotVpn);
                using var request = builder.Build();
                if (request is null) underlay.Dispose();
                else
                {
                    connectivity.RegisterNetworkCallback(request, underlay);
                    underlayCallback = underlay;
                }
            }
            catch (Java.Lang.RuntimeException) { underlay.Dispose(); }
        }
        backCallback = new BackgroundBackCallback(this);
        OnBackPressedDispatcher.AddCallback(this, backCallback);
    }

    protected override void OnResume()
    {
        base.OnResume();
        Security.Resume();
        Security.FinishResume();
    }

    public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        string language = UiText.DeviceLanguage;
        if (language == lastDeviceLanguage) return;
        lastDeviceLanguage = language;
        UiText.SystemLanguageChanged();
    }

    protected override void OnPause()
    {
        Security.Pause();
        base.OnPause();
    }

    protected override void OnStop()
    {
        Security.Stop();
        base.OnStop();
    }

    private bool TryMoveRootTaskToBackground()
    {
        var shell = Microsoft.Maui.Controls.Application.Current?.Windows
            .FirstOrDefault(window => window.Handler?.PlatformView == this)?.Page as AppShell;
        if (shell is null ||
            !BackNavigationPolicy.ShouldBackground(MonitoringRuntime.BackgroundRunning,
                AppSecurity.CanInteract, AppSecurity.AllowsBackgroundTransport,
                shell.Navigation.ModalStack.Count, shell.Navigation.NavigationStack.Count))
            return false;
        // MoveTaskToBack оставляет окно и рабочие пространства живыми. OnStop сохраняет политику блокировки.
        bool backgrounded = MoveTaskToBack(true);
        if (backgrounded) Android.Util.Log.Info("PocketAdminDiag", "back.root.backgrounded");
        return backgrounded;
    }

    private sealed class BackgroundBackCallback(MainActivity activity) : AndroidX.Activity.OnBackPressedCallback(true)
    {
        public override void HandleOnBackPressed()
        {
            if (activity.TryMoveRootTaskToBackground()) return;
            // Передаём вложенную навигацию и выход без фоновой службы существующему обработчику MAUI.
            Enabled = false;
            try { activity.OnBackPressedDispatcher.OnBackPressed(); }
            finally { Enabled = true; }
        }
    }

    private const int KeyPickerRequest = 4201;
    private const int TransferPickerRequest = 4202;
    private TaskCompletionSource<Android.Net.Uri?>? keyPicker;
    private TaskCompletionSource<Android.Net.Uri?>? transferPicker;

    internal async Task<Android.Net.Uri?> ChooseTransferDocumentAsync(string? downloadName, string? mimeType = null)
    {
        if (transferPicker is not null || !AppSecurity.CanInteract)
            return null;
        var completion = new TaskCompletionSource<Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        transferPicker = completion;
        try
        {
            using var intent = new Intent(downloadName is null ? Intent.ActionOpenDocument : Intent.ActionCreateDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType(mimeType ?? (downloadName is null ? "*/*" : "application/octet-stream"));
            if (downloadName is not null)
                intent.PutExtra(Intent.ExtraTitle, downloadName);
            StartActivityForResult(intent, TransferPickerRequest);
            var result = await completion.Task;
            if (result is null || await Security.AllowPickerResultAsync())
                return result;

            return null;
        }
        finally { transferPicker = null; }
    }

    internal async Task<Stream?> OpenPrivateKeyAsync()
    {
        if (keyPicker is not null || !AppSecurity.CanInteract)
            return null;
        var completion = new TaskCompletionSource<Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        keyPicker = completion;
        try
        {
            using var intent = new Intent(Intent.ActionOpenDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType("*/*");
            StartActivityForResult(intent, KeyPickerRequest);
            var result = await completion.Task;
            if (result is null || !await Security.AllowPickerResultAsync())
                return null;
            AppSecurity.Demand();
            // Открываем поток после разблокировки. Ключ не копируется в кэш.
            return ContentResolver?.OpenInputStream(result) ?? throw new IOException(UiText.Get("Не удалось открыть выбранный файл."));
        }
        finally
        {
            keyPicker = null;
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (Security.ActivityResult(requestCode, resultCode)) return;
        if (requestCode == TransferPickerRequest)
        {
            transferPicker?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
            return;
        }
        if (requestCode == KeyPickerRequest)
            keyPicker?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
    }

    private sealed class RouteCallback(MainActivity activity) : Android.Net.ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Android.Net.Network network) => Signal();
        public override void OnLost(Android.Net.Network network) => Signal();

        private void Signal() => activity.RunOnUiThread(() =>
        {
            if (activity.IsDestroyed || (activity.routeCallback != this && activity.underlayCallback != this)) return;
            if (Microsoft.Maui.Controls.Application.Current?.Windows
                .FirstOrDefault(window => window.Handler?.PlatformView == activity)?.Page is AppShell shell)
                shell.NetworkRouteChanged();
        });
    }

    protected override void OnDestroy()
    {
        var callbacks = new[] { routeCallback, underlayCallback };
        routeCallback = underlayCallback = null;
        foreach (var callback in callbacks)
        {
            if (callback is null) continue;
            try { connectivity?.UnregisterNetworkCallback(callback); }
            catch (Java.Lang.RuntimeException) { /* Android уже снял регистрацию. */ }
            callback.Dispose();
        }
        backCallback?.Remove();
        backCallback?.Dispose();
        backCallback = null;
        Security.Dispose();
        keyPicker?.TrySetResult(null);
        transferPicker?.TrySetResult(null);
        base.OnDestroy();
    }
}
