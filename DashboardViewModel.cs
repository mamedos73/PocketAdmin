using System.ComponentModel;
using System.Diagnostics;

namespace PocketAdmin;

public sealed partial class DashboardViewModel : INotifyPropertyChanged
{

    private readonly SemaphoreSlim refreshSignal = new(0, 1);
    private readonly Queue<CpuPoint> cpuPoints = new();
    private CancellationTokenSource? monitoringCancellation;
    private Task monitoringTask = Task.CompletedTask;
    private bool isForeground = true;
    private bool isRefreshing;
    private bool isConnectionLogExpanded;
    private ServerTelemetry? telemetry;
    private CpuCounters? previousCpu;
    private double? cpuPercent;
    private string monitoringStatus = UiText.Get("Подключитесь к серверу, чтобы получить показатели.");
    private CpuChartFrame? cpuChart;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string MonitoringStatus => UiText.Relabel(monitoringStatus);
    public bool IsRefreshing => isRefreshing;
    public string CpuUsage => cpuPercent is double percent
        ? $"{percent:0.#}%"
        : telemetry?.Cpu is null ? UiText.Get("Загрузка недоступна") : UiText.Get("Ожидается следующее измерение");
    public string Processor => telemetry?.Processor ?? UiText.Get("Модель процессора недоступна");
    public string CpuCores => telemetry?.LogicalCores is int cores ? UiText.Format("Логических CPU: {0}", cores) : UiText.Get("Число логических CPU недоступно");
    public string CpuTemperature => telemetry?.Temperature is double degrees
        ? UiText.Format("Температура CPU: {0:0.#} °C", degrees) : UiText.Get("Температура CPU недоступна");
    public string MemoryUsage => telemetry?.Memory is { } memory
        ? UiText.Format("{0} из {1}", UbuntuTelemetry.FormatSize(memory.TotalKiB - memory.AvailableKiB), UbuntuTelemetry.FormatSize(memory.TotalKiB))
        : UiText.Get("Данные о памяти недоступны");
    public string MemoryAvailable => telemetry?.Memory is { } memory
        ? UiText.Format("Доступно: {0}", UbuntuTelemetry.FormatSize(memory.AvailableKiB)) : "";
    private bool showTechnicalFileSystems;
    public bool ShowTechnicalFileSystems
    {
        get => showTechnicalFileSystems;
        set
        {
            if (showTechnicalFileSystems == value)
                return;
            showTechnicalFileSystems = value;
            Notify();
            Notify(nameof(Disks));
            Notify(nameof(HasNoDisks));
        }
    }

    public IReadOnlyList<DiskUsage> Disks => telemetry is null ? [] : ShowTechnicalFileSystems
        ? telemetry.Disks : telemetry.Disks.Where(disk => !disk.IsTechnical).ToArray();
    public bool HasNoDisks => Disks.Count == 0;
    public IReadOnlyList<MonitoredService> Services => telemetry?.Services ?? [];
    public bool HasNoServices => Services.Count == 0;
    public CpuChartFrame? CpuChart => cpuChart;
    public bool IsConnectionLogExpanded => isConnectionLogExpanded;
    public string ConnectionLogAction => isConnectionLogExpanded ? UiText.Get("Свернуть журнал") : UiText.Get("Показать журнал подключения");
    public Command RefreshMetricsCommand { get; }
    public Command ToggleConnectionLogCommand { get; }

    public void SetForeground(bool foreground)
    {
        isForeground = foreground;
        if (CanMonitor)
            StartMonitoring();
        else
        {
            previousCpu = null;
            _ = monitoringCancellation?.CancelAsync();
        }
        RefreshMetricsCommand.ChangeCanExecute();
    }

    private bool CanRefreshMetrics() =>
        isForeground && serverInfo is not null && monitoringCancellation is { IsCancellationRequested: false } && !isRefreshing;

    private void RequestRefresh()
    {
        if (CanRefreshMetrics() && refreshSignal.CurrentCount == 0)
            refreshSignal.Release();
    }

    private void ToggleConnectionLog()
    {
        isConnectionLogExpanded = !isConnectionLogExpanded;
        Notify(nameof(IsConnectionLogExpanded));
        Notify(nameof(ConnectionLogAction));
    }

    private void StartMonitoring()
    {
        if (!CanMonitor || !tracking || retired || monitoringCancellation is not null)
            return;

        var cancellation = new CancellationTokenSource();
        monitoringCancellation = cancellation;
        monitoringTask = MonitorAsync(cancellation);
    }

    private async Task MonitorAsync(CancellationTokenSource cancellation)
    {
        // Задача цикла должна быть сохранена до начала первой операции и возможного отключения.
        await Task.Yield();
        var token = cancellation.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                long started = Stopwatch.GetTimestamp();
                if (refreshSignal.CurrentCount > 0)
                    refreshSignal.Wait(0);
                if (serverInfo is not null)
                {
                    if (pendingRouteLoss is { } confirmed)
                        await OnTransportLostAsync(UiText.Get(confirmed), confirmed);
                    else if (ConfirmedRouteLoss() is not null)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), token);
                        if (ConfirmedRouteLoss() is { } cause)
                            await OnTransportLostAsync(UiText.Get(cause), cause);
                    }
                }
                if (serverInfo is null)
                {
                    await TryReconnectAsync(token);
                    if (serverInfo is not null) continue;
                    await StoreMonitoringAsync(null, false);
                    await refreshSignal.WaitAsync(TimeSpan.FromSeconds(MonitoringSettings.PollSeconds), token);
                    continue;
                }

                if (RestoreFileTransport is { } restore) await restore();
                token.ThrowIfCancellationRequested();
                SetRefreshing(true);
                SetMonitoringStatus(UiText.Get("Обновляем показатели…"));
                try
                {
                    var sample = await ssh.ReadTelemetryAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (pendingRouteLoss is not null) continue;
                    if (DefaultVpn == true && RecoverySchedule.IsOverlayAddress(endpoint.Host)) usedVpn = true;
                    telemetryTimeouts = 0;
                    ApplyTelemetry(sample);
                    await StoreMonitoringAsync(sample, true);
                    token.ThrowIfCancellationRequested();
                    SetMonitoringStatus(UiText.Format("Последнее обновление: {0:HH:mm:ss}", DateTime.Now) +
                        (historyUnavailable ? UiText.Get(" · история недоступна") : ""));
                }
                catch (SshConnectionLostException error) when (!token.IsCancellationRequested)
                {
                    await OnTransportLostAsync(error.Message);
                }
                catch (Renci.SshNet.Common.SshOperationTimeoutException) when (!token.IsCancellationRequested)
                {
                    previousCpu = null;
                    UpdateCpuChart(null);
                    await StoreMonitoringAsync(null, false);
                    if (!await ServerReachableAsync(token))
                        await OnTransportLostAsync(UiText.Get("Порт SSH сервера недоступен."), "Порт SSH сервера недоступен.");
                    else if (++telemetryTimeouts >= 2)
                        await OnTransportLostAsync(UiText.Get("Два последовательных тайм-аута команды мониторинга SSH."));
                    else
                        SetMonitoringStatus(UiText.Get("Тайм-аут команды мониторинга SSH. Повторим опрос."));
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    previousCpu = null;
                    UpdateCpuChart(null);
                    await StoreMonitoringAsync(null, ssh.IsConnected);
                    SetMonitoringStatus(UiText.Get("Не удалось обновить показатели. Последние доступные данные сохранены."));
                }
                finally
                {
                    SetRefreshing(false);
                }

                TimeSpan delay = TimeSpan.FromSeconds(MonitoringSettings.PollSeconds) - Stopwatch.GetElapsedTime(started);
                if (delay > TimeSpan.Zero)
                    await refreshSignal.WaitAsync(delay, token);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // При уходе в фон или отключении результаты отменённого опроса не отображаем.
        }
        finally
        {
            monitoringCancellation = null;
            cancellation.Dispose();
            RefreshMetricsCommand.ChangeCanExecute();
            StartMonitoring();
        }
    }

    private void ApplyTelemetry(ServerTelemetry sample)
    {
        telemetry = sample;
        cpuPercent = previousCpu is not null ? sample.Cpu?.UsageSince(previousCpu) : null;
        previousCpu = sample.Cpu;
        UpdateCpuChart(cpuPercent);
        NotifyTelemetry();
    }

    private void UpdateCpuChart(double? percent)
    {
        double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        while (cpuPoints.TryPeek(out var point) && now - point.Time > 60)
            cpuPoints.Dequeue();
        cpuPoints.Enqueue(new CpuPoint(now, percent));
        cpuChart = new CpuChartFrame(now, cpuPoints.ToArray());
        Notify(nameof(CpuChart));
    }

    private void ResetTelemetry(string status)
    {
        lastExtended = null;
        lastExtendedTime = 0;
        extendedSummary = UiText.Get("Данные недоступны");
        Notify(nameof(ExtendedSummary));
        telemetry = null;
        previousCpu = null;
        cpuPercent = null;
        cpuPoints.Clear();
        cpuChart = null;
        Notify(nameof(CpuChart));
        NotifyTelemetry();
        SetMonitoringStatus(status);
    }

    private void NotifyTelemetry()
    {
        Notify(nameof(CpuUsage));
        Notify(nameof(Processor));
        Notify(nameof(CpuCores));
        Notify(nameof(CpuTemperature));
        Notify(nameof(MemoryUsage));
        Notify(nameof(MemoryAvailable));
        Notify(nameof(Disks));
        Notify(nameof(HasNoDisks));
        Notify(nameof(Services));
        Notify(nameof(HasNoServices));
        Notify(nameof(ServerUptime));
    }

    private void SetRefreshing(bool value)
    {
        isRefreshing = value;
        Notify(nameof(IsRefreshing));
        RefreshMetricsCommand.ChangeCanExecute();
    }

    private void SetMonitoringStatus(string status)
    {
        monitoringStatus = status;
        Notify(nameof(MonitoringStatus));
    }
}
