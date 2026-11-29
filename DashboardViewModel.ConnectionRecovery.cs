using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace PocketAdmin;

public sealed partial class DashboardViewModel
{
    private bool reconnectAllowed;
    private int reconnectAttempt;
    private long lastReconnectAttempt;
    private int telemetryTimeouts;
    private RecoveryStage recoveryStage;
    private bool authenticationNotice;
    private bool watchingNetwork;
    private bool usedVpn;
    private bool checkingRoute;
    private string? pendingRouteLoss;

    private static bool? DefaultVpn
    {
        get
        {
#if ANDROID
            return (Platform.CurrentActivity as MainActivity)?.HasDefaultVpn;
#else
            return null;
#endif
        }
    }

    private string? ConfirmedRouteLoss()
    {
        if (NetworkUnavailable) return "Нет доступной сети Android.";
        return usedVpn && DefaultVpn == false ? "VPN-маршрут к серверу потерян." : null;
    }

    private async Task CheckRouteAsync(CancellationToken token)
    {
        checkingRoute = true;
        try
        {
            // Даём Android завершить смену маршрута. Ожидание SSH не задерживает локальное уведомление.
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            if (!CanMonitor || !tracking || retired || serverInfo is null) return;
            if (DefaultVpn == true && RecoverySchedule.IsOverlayAddress(endpoint.Host)) usedVpn = true;
            if (ConfirmedRouteLoss() is { } cause && pendingRouteLoss is null)
            {
                pendingRouteLoss = cause;
                WakeNetworkMonitor();
                await PostOutageAsync(cause);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { checkingRoute = false; }
    }

    private async Task PostOutageAsync(string cause)
    {
        if (alertService.ConfirmOutage(DateTimeOffset.UtcNow, UiText.Get(cause)) is not { } alert) return;
        MonitoringRuntime.Notify([alert], profile.Id);
        try { await MonitoringRuntime.History.RecordAsync(profile.Id, alert.Time, new Dictionary<string, double>(), [alert]); }
        catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException) { historyUnavailable = true; }
    }
    private static bool NetworkUnavailable
    {
        get
        {
#if ANDROID
            if (Platform.CurrentActivity is MainActivity activity && activity.NetworkAvailability is bool available)
                return !available;
#endif
            return Connectivity.Current.NetworkAccess == NetworkAccess.None;
        }
    }
    internal Func<Task>? SuspendFileTransport { get; set; }
    internal Func<Task>? RestoreFileTransport { get; set; }
    public bool IsRecovering => recoveryStage != RecoveryStage.None;
    public Command StopRecoveryCommand { get; private set; } = null!;

    internal void WakeNetworkMonitor(bool routeChanged = false)
    {
        if (routeChanged && !checkingRoute && tracking && serverInfo is not null && CanMonitor
            && monitoringCancellation is { IsCancellationRequested: false } monitor && ConfirmedRouteLoss() is not null)
            _ = CheckRouteAsync(monitor.Token);
        if (routeChanged && IsRecovering && reconnectAttempt > 1) reconnectAttempt = 1;
        if (tracking && refreshSignal.CurrentCount == 0) refreshSignal.Release();
    }

    private void NetworkChanged(object? sender, ConnectivityChangedEventArgs args) =>
        MainThread.BeginInvokeOnMainThread(() => WakeNetworkMonitor(routeChanged: true));

    private void WatchNetwork(bool enable)
    {
        if (watchingNetwork == enable) return;
        watchingNetwork = enable;
        if (enable)
        {
            usedVpn = DefaultVpn == true && RecoverySchedule.IsOverlayAddress(endpoint.Host);
            Connectivity.Current.ConnectivityChanged += NetworkChanged;
        }
        else Connectivity.Current.ConnectivityChanged -= NetworkChanged;
    }

    private void SetRecoveryStage(RecoveryStage stage)
    {
        if (stage == recoveryStage) return;
#if ANDROID
        if (recoveryStage == RecoveryStage.AuthenticationRequired && stage is RecoveryStage.NetworkUnavailable or RecoveryStage.WaitingForServer)
        {
            AndroidMonitoringService.ClearRecoveryNotice(profile.Id);
            authenticationNotice = false;
        }
#endif
        recoveryStage = stage;
        if (stage != RecoveryStage.None)
        {
            var status = UiText.Get(stage switch
            {
                RecoveryStage.NetworkUnavailable => "Сеть недоступна.",
                RecoveryStage.WaitingForServer => "Ожидание сервера SSH.",
                RecoveryStage.Reconnecting => "Переподключаем SSH…",
                RecoveryStage.AuthenticationRequired => "Сервер доступен. Требуется повторная аутентификация.",
                _ => "Автовосстановление остановлено. Подключитесь вручную."
            });
            SetConnectionStatus(status);
            AddConnectionLog(status);
        }
        Notify(nameof(IsRecovering));
        Notify(nameof(ConnectionAction));
    }

    private void ClearRecovery()
    {
        pendingRouteLoss = null;
        reconnectAttempt = 0;
        lastReconnectAttempt = 0;
        authenticationNotice = false;
        SetRecoveryStage(RecoveryStage.None);
#if ANDROID
        AndroidMonitoringService.ClearRecoveryNotice(profile.Id);
#endif
    }

    private async Task OnTransportLostAsync(string reason, string? alertCause = null)
    {
        pendingRouteLoss = null;
        serverInfo = null;
        telemetryTimeouts = 0;
        AddConnectionLog(reason);
#if ANDROID
        Android.Util.Log.Info("PocketAdminDiag", "ssh.transport_lost:" + (NetworkUnavailable ? "no_route" : "route_present"));
#endif
        ResetTelemetry(UiText.Get("Попробуем восстановить SSH."));
        RefreshSession();
        SetRecoveryStage(NetworkUnavailable ? RecoveryStage.NetworkUnavailable : RecoveryStage.WaitingForServer);
        await PostOutageAsync(alertCause ?? ConfirmedRouteLoss() ?? "SSH недоступен");
        if (SuspendFileTransport is { } suspend) await suspend();
        await ssh.DisconnectAsync();
        await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshDisconnect, AuditOutcome.Failed);
        await StoreMonitoringAsync(null, false);
    }

    private async Task<bool> ServerReachableAsync(CancellationToken token)
    {
        using var probe = new TcpClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            // Проверяем маршрут к порту профиля. Доверие подтверждает SSH.NET при подключении.
            await probe.ConnectAsync(endpoint.Host, endpoint.Port, deadline.Token);
            return true;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task TryReconnectAsync(CancellationToken token)
    {
        if (!tracking || retired || isBusy || !CanMonitor || ssh is not SshService transport
            || recoveryStage == RecoveryStage.Stopped)
            return;
        if (NetworkUnavailable)
        {
            lastReconnectAttempt = 0;
            reconnectAttempt = 0;
            SetRecoveryStage(RecoveryStage.NetworkUnavailable);
            return;
        }
        if (lastReconnectAttempt != 0 && Stopwatch.GetElapsedTime(lastReconnectAttempt) < RecoverySchedule.Delay(reconnectAttempt))
            return;

        byte[]? key = null;
        try
        {
            lastReconnectAttempt = Stopwatch.GetTimestamp();
            reconnectAttempt = Math.Min(6, reconnectAttempt + 1);
            if (!await ServerReachableAsync(token))
            {
                SetRecoveryStage(RecoveryStage.WaitingForServer);
                return;
            }
            if (!reconnectAllowed)
            {
                SetRecoveryStage(RecoveryStage.AuthenticationRequired);
#if ANDROID
                if (!authenticationNotice)
                    authenticationNotice = AndroidMonitoringService.Notify(
                        new(DateTimeOffset.UtcNow, "ssh-auth", UiText.Get("Сервер доступен. Откройте PocketAdmin для повторной аутентификации.")), profile.Id);
#endif
                return;
            }

            SetRecoveryStage(RecoveryStage.Reconnecting);
            // Парольная фраза прежнего входа не хранится. Загружаем исходный ключ из SecureStorage.
            key = await LoadPrivateKeyAsync();
            token.ThrowIfCancellationRequested();
            var restored = await transport.ReconnectAsync(endpoint, key, new Progress<string>(AddConnectionLog), token);
            token.ThrowIfCancellationRequested();
            serverInfo = restored;
            usedVpn = DefaultVpn == true && RecoverySchedule.IsOverlayAddress(endpoint.Host);
            _ = OnMonitoringSshAuthorizedAsync();
            ClearRecovery();
            SetConnectionStatus(UiText.Get("Подключено по SSH"));
            AddConnectionLog(UiText.Get("SSH восстановлен автоматически. Терминал нужно открыть заново."));
            RecordConnection();
            RefreshSession();
            await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshConnect, AuditOutcome.Success);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (transport.IsConnected && serverInfo is null) await transport.DisconnectAsync();
            throw;
        }
        catch (Exception error)
        {
            AddConnectionLog(error is SshUserException user ? user.Message :
                UiText.Get("Автоматическое подключение завершилось ошибкой."));
            SetRecoveryStage(error is SshTrustException or SshLoginException
                ? RecoveryStage.Stopped : RecoveryStage.WaitingForServer);
            await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshConnect, AuditOutcome.Failed);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }
}
