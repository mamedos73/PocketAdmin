using System.Diagnostics;
using System.Security.Cryptography;

namespace PocketAdmin;

public sealed partial class DashboardViewModel
{
    private bool reconnectAllowed;
    private int reconnectAttempt;
    private long lastReconnectAttempt;
    private int telemetryTimeouts;

    private async Task OnTransportLostAsync(string reason)
    {
        serverInfo = null;
        telemetryTimeouts = 0;
        AddConnectionLog(reason);
        if (Connectivity.Current.NetworkAccess == NetworkAccess.None)
            AddConnectionLog(UiText.Get("Android не видит доступной сети."));
#if ANDROID
        Android.Util.Log.Info("PocketAdminDiag", "ssh.transport_lost:" + Connectivity.Current.NetworkAccess);
#endif
        ResetTelemetry(reconnectAllowed ? UiText.Get("Попробуем восстановить SSH.") : UiText.Get("Для восстановления подключитесь вручную."));
        ShowConnectionError(reason);
        RefreshSession();
        await ssh.DisconnectAsync();
        await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshDisconnect, AuditOutcome.Failed);
        await StoreMonitoringAsync(null, false);
    }

    private async Task TryReconnectAsync(CancellationToken token)
    {
        if (!reconnectAllowed || !tracking || retired || isBusy || !CanMonitor || ssh is not SshService transport)
            return;
        int delay = Math.Min(120, 5 << reconnectAttempt);
        if (lastReconnectAttempt != 0 && Stopwatch.GetElapsedTime(lastReconnectAttempt).TotalSeconds < delay)
            return;
        lastReconnectAttempt = Stopwatch.GetTimestamp();
        reconnectAttempt++;

        byte[]? key = null;
        try
        {
            // Используем защищённое хранилище, а не объект ключа или парольную фразу прежнего входа.
            key = await LoadPrivateKeyAsync();
            token.ThrowIfCancellationRequested();
            var restored = await transport.ReconnectAsync(endpoint, key, new Progress<string>(AddConnectionLog), token);
            token.ThrowIfCancellationRequested();
            serverInfo = restored;
            reconnectAttempt = 0;
            lastReconnectAttempt = 0;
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
            if (reconnectAttempt >= 5 || error is SshTrustException or SshLoginException)
                reconnectAllowed = false;
            var message = error is SshUserException user ? user.Message : UiText.Get("Автоматическое подключение завершилось ошибкой.");
            AddConnectionLog(message);
            SetConnectionStatus(reconnectAllowed ? UiText.Get("SSH недоступен. Повторим подключение.") :
                UiText.Get("Автовосстановление остановлено. Подключитесь вручную."));
            await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshConnect, AuditOutcome.Failed);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }
}
