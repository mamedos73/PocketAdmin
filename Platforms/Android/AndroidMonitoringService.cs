using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace PocketAdmin;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class AndroidMonitoringService : Service
{
    private const string StatusChannel = "monitoring_status";
    private const string AlertChannel = "monitoring_alerts";
    private const int StatusNotificationId = 8070;
    private string? stopReason;
    private static bool stopAfterStartup;
    private static bool requestingStart;
    private static int startGeneration;
    private static AndroidMonitoringService? runningService;
    private static string? requestedStop;
    private const string TraceTag = "PocketAdminDiag";

    public override IBinder? OnBind(Intent? intent) => null;

    internal static async Task<bool> RequestNotificationsAsync()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33)
            && await Permissions.RequestAsync<NotificationPermission>() != PermissionStatus.Granted)
            return false;
        return GetManager(Android.App.Application.Context)?.AreNotificationsEnabled() == true;
    }

    internal static async Task<bool> StartAsync(bool requestPermission = true, Func<bool>? stillAllowed = null, bool explicitResume = false)
    {
        if (requestingStart || MonitoringRuntime.BackgroundStarting || MonitoringRuntime.BackgroundRunning) return true;
        requestingStart = true;
        int generation = startGeneration;
        try
        {
            var context = Platform.CurrentActivity;
            if (context is null || !MonitoringRuntime.RunPolicy.CanStart(stillAllowed?.Invoke() != false, AppSecurity.CanInteract, explicitResume))
                return false;
            bool permitted = GetManager(context)?.AreNotificationsEnabled() == true;
            if (!permitted && requestPermission)
                permitted = await RequestNotificationsAsync();
            if (generation != startGeneration || !MonitoringRuntime.RunPolicy.CanStart(stillAllowed?.Invoke() != false, AppSecurity.CanInteract, explicitResume))
                return false;
            if (!permitted)
            {
                MonitoringRuntime.SetBackground(false, "Android не разрешил запуск или показ уведомления.");
                return false;
            }
            using var intent = new Intent(context, typeof(AndroidMonitoringService));
            stopAfterStartup = false;
            requestedStop = null;
            MonitoringRuntime.RunPolicy.Resume();
            MonitoringRuntime.StartPending();
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) context.StartForegroundService(intent);
            else context.StartService(intent);
            return true;
        }
        catch (Exception)
        {
            MonitoringRuntime.SetBackground(false, "Android отклонил запрос запуска фоновой службы.");
            return false;
        }
        finally { requestingStart = false; }
    }

    internal static void Pause()
    {
        MonitoringRuntime.RunPolicy.Pause();
        Stop();
    }

    internal static void Stop(string? reason = null)
    {
        startGeneration++;
        requestedStop = reason;
        if (MonitoringRuntime.BackgroundStarting && !MonitoringRuntime.BackgroundRunning)
        {
            // Android требует сначала опубликовать уведомление для принятого запроса запуска.
            stopAfterStartup = true;
            return;
        }
        var context = Android.App.Application.Context;
        using var intent = new Intent(context, typeof(AndroidMonitoringService));
        context.StopService(intent);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == "pocketadmin.monitoring.stop")
        {
            stopReason = "Фоновый мониторинг остановлен из уведомления.";
            Pause();
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        try
        {
            using var notification = CreateStatusNotification();
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(StatusNotificationId, notification, ForegroundService.TypeDataSync);
            else
                StartForeground(StatusNotificationId, notification);
            runningService = this;
            Android.Util.Log.Info(TraceTag, "fgs.started:dataSync");
            MonitoringRuntime.SetBackground(true);
            if (stopAfterStartup)
            {
                stopAfterStartup = false;
                StopSelf();
            }
        }
        catch (Java.Lang.RuntimeException)
        {
            stopReason = "Android отклонил запуск фоновой службы.";
            StopSelf();
        }
        return StartCommandResult.NotSticky;
    }

    internal static void RefreshLanguage()
    {
        if (runningService is not { } service) return;
        try
        {
            using var notification = service.CreateStatusNotification();
            GetManager(service)?.Notify(StatusNotificationId, notification);
        }
        catch (Java.Lang.RuntimeException) { }
    }

    private Notification CreateStatusNotification()
    {
            EnsureChannels(this);
            using var stopIntent = new Intent(this, typeof(AndroidMonitoringService)).SetAction("pocketadmin.monitoring.stop");
            using var stop = PendingIntent.GetService(this, 0, stopIntent, PendingIntentFlags.Immutable);
            using var openIntent = new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.SingleTop);
            using var open = PendingIntent.GetActivity(this, 0, openIntent, PendingIntentFlags.Immutable);
            using var builder = Build(this, StatusChannel, UiText.Get("PocketAdmin · мониторинг"), UiText.Get("Опрос подключённых серверов включён"));
            using var action = new Notification.Action.Builder(null, UiText.Get("Временно остановить"), stop).Build();
            return builder.SetOngoing(true).SetOnlyAlertOnce(true).SetContentIntent(open).AddAction(action).Build();
    }

    public override void OnTimeout(int startId, ForegroundService fgsType)
    {
        stopReason = "Android остановил фоновую службу по лимиту времени.";
        Android.Util.Log.Info(TraceTag, "fgs.timeout:dataSync");
        StopSelf();
    }

    public override void OnDestroy()
    {
        if (runningService == this) runningService = null;
        Android.Util.Log.Info(TraceTag, "fgs.destroyed");
        MonitoringRuntime.SetBackground(false, stopReason ?? requestedStop);
        requestedStop = null;
        base.OnDestroy();
    }

    internal static void ClearConnectionNotices(Guid server)
    {
        var manager = GetManager(Android.App.Application.Context);
        foreach (var code in new[] { "ssh-down", "ssh-up", "ssh-auth" })
            manager?.Cancel(server.ToString("N") + code, 8071);
    }

    internal static void ClearRecoveryNotice(Guid server) =>
        GetManager(Android.App.Application.Context)?.Cancel(server.ToString("N") + "ssh-auth", 8071);

    internal static bool Notify(MonitoringAlert alert, Guid server)
    {
        try
        {
            var context = Android.App.Application.Context;
            var manager = GetManager(context);
            if (manager?.AreNotificationsEnabled() != true)
                return false;
            EnsureChannels(context);
            using var builder = Build(context, AlertChannel, "PocketAdmin", alert.Message);
            using var openIntent = new Intent(context, typeof(MainActivity)).AddFlags(ActivityFlags.SingleTop);
            using var open = PendingIntent.GetActivity(context, 0, openIntent, PendingIntentFlags.Immutable);
            using var notification = builder.SetAutoCancel(true).SetOnlyAlertOnce(true).SetContentIntent(open).Build();
            string tag = server.ToString("N");
            if (alert.Code is "ssh-down" or "ssh-up")
                manager.Cancel(tag + (alert.Code == "ssh-down" ? "ssh-up" : "ssh-down"), 8071);
            manager.Notify(tag + alert.Code, 8071, notification);
            if (alert.Code is "ssh-down" or "ssh-up" or "ssh-auth")
                Android.Util.Log.Info(TraceTag, "notice.posted:" + alert.Code);
            return true;
        }
        catch (Java.Lang.RuntimeException) { return false; }
    }

    private static NotificationManager? GetManager(Context context) =>
        context.GetSystemService(NotificationService) as NotificationManager;

    private static void EnsureChannels(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return;
        var manager = GetManager(context);
        using var status = new NotificationChannel(StatusChannel, UiText.Get("Фоновый мониторинг"), NotificationImportance.Low);
        using var alerts = new NotificationChannel(AlertChannel, UiText.Get("Предупреждения серверов"), NotificationImportance.Default);
        manager?.CreateNotificationChannel(status);
        manager?.CreateNotificationChannel(alerts);
    }

    private static Notification.Builder Build(Context context, string channel, string title, string body)
    {
        var builder = OperatingSystem.IsAndroidVersionAtLeast(26) ? new Notification.Builder(context, channel) : new Notification.Builder(context);
        return builder.SetSmallIcon(Android.Resource.Drawable.IcDialogInfo).SetContentTitle(title).SetContentText(body)
            .SetVisibility(NotificationVisibility.Private);
    }

    private sealed class NotificationPermission : Permissions.BasePlatformPermission
    {
        public NotificationPermission() { }

        public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
            [("android.permission.POST_NOTIFICATIONS", true)];
    }
}
