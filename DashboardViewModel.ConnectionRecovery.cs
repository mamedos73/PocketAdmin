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
        ResetTelemetry(reconnectAllowed ? "Попробуем восстановить SSH." : "Для восстановления подключитесь вручную.");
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
            AddConnectionLog("SSH восстановлен автоматически. Терминал нужно открыть заново.");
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
            var message = error is SshUserException user ? user.Message : "Автоматическое подключение завершилось ошибкой.";
            AddConnectionLog(message);
            SetConnectionStatus(reconnectAllowed ? "SSH недоступен. Повторим подключение." :
                "Автовосстановление остановлено. Подключитесь вручную.");
            await AuditRuntime.RecordAsync(profile.Id, AuditAction.SshConnect, AuditOutcome.Failed);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }
}
