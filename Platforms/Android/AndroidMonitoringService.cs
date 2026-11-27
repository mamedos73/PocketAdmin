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

    public override IBinder? OnBind(Intent? intent) => null;

    internal static async Task<bool> RequestNotificationsAsync()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33)
            && await Permissions.RequestAsync<NotificationPermission>() != PermissionStatus.Granted)
            return false;
        return GetManager(Android.App.Application.Context)?.AreNotificationsEnabled() == true;
    }

    internal static async Task<bool> StartAsync()
    {
        if (MonitoringRuntime.BackgroundStarting || MonitoringRuntime.BackgroundRunning) return true;
        if (!await RequestNotificationsAsync() || !AppSecurity.CanInteract)
            return false;
        try
        {
            var context = Platform.CurrentActivity;
            if (context is null)
                return false;
            using var intent = new Intent(context, typeof(AndroidMonitoringService));
            stopAfterStartup = false;
            MonitoringRuntime.StartPending();
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                context.StartForegroundService(intent);
            else
                context.StartService(intent);
            return true;
        }
        catch (Java.Lang.RuntimeException)
        {
            MonitoringRuntime.SetBackground(false, "Android отклонил запрос запуска фоновой службы.");
            return false;
        }
    }

    internal static void Stop()
    {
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
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        try
        {
            EnsureChannels(this);
            using var stopIntent = new Intent(this, typeof(AndroidMonitoringService)).SetAction("pocketadmin.monitoring.stop");
            using var stop = PendingIntent.GetService(this, 0, stopIntent, PendingIntentFlags.Immutable);
            using var openIntent = new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.SingleTop);
            using var open = PendingIntent.GetActivity(this, 0, openIntent, PendingIntentFlags.Immutable);
            using var builder = Build(this, StatusChannel, "PocketAdmin · мониторинг", "Опрос подключённых серверов включён");
            using var action = new Notification.Action.Builder(null, "Остановить", stop).Build();
            using var notification = builder.SetOngoing(true).SetOnlyAlertOnce(true).SetContentIntent(open).AddAction(action).Build();
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(StatusNotificationId, notification, ForegroundService.TypeDataSync);
            else
                StartForeground(StatusNotificationId, notification);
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

    public override void OnTimeout(int startId, ForegroundService fgsType)
    {
        stopReason = "Android остановил фоновую службу по лимиту времени.";
        StopSelf();
    }

    public override void OnDestroy()
    {
        MonitoringRuntime.SetBackground(false, stopReason);
        base.OnDestroy();
    }

    internal static void Notify(MonitoringAlert alert, Guid server)
    {
        try
        {
            var context = Android.App.Application.Context;
            var manager = GetManager(context);
            if (manager?.AreNotificationsEnabled() != true)
                return;
            EnsureChannels(context);
            using var builder = Build(context, AlertChannel, "PocketAdmin", alert.Message);
            using var openIntent = new Intent(context, typeof(MainActivity)).AddFlags(ActivityFlags.SingleTop);
            using var open = PendingIntent.GetActivity(context, 0, openIntent, PendingIntentFlags.Immutable);
            using var notification = builder.SetAutoCancel(true).SetContentIntent(open).Build();
            manager.Notify(server.ToString("N") + alert.Code, 8071, notification);
        }
        catch (Java.Lang.RuntimeException) { /* История предупреждений доступна в приложении. */ }
    }

    private static NotificationManager? GetManager(Context context) =>
        context.GetSystemService(NotificationService) as NotificationManager;

    private static void EnsureChannels(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return;
        var manager = GetManager(context);
        using var status = new NotificationChannel(StatusChannel, "Фоновый мониторинг", NotificationImportance.Low);
        using var alerts = new NotificationChannel(AlertChannel, "Предупреждения серверов", NotificationImportance.Default);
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
