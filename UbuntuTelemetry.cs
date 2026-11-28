using System.Globalization;
using System.Text.RegularExpressions;

namespace PocketAdmin;

public sealed record CpuCounters(ulong Total, ulong Idle)
{
    public double? UsageSince(CpuCounters previous)
    {
        if (Total <= previous.Total || Idle < previous.Idle)
            return null;
        ulong elapsed = Total - previous.Total;
        ulong idle = Idle - previous.Idle;
        return idle <= elapsed ? 100d * (elapsed - idle) / elapsed : null;
    }
}

public sealed record MemoryUsage(ulong TotalKiB, ulong AvailableKiB);
public sealed record DiskUsage(string Device, string Mount, string Usage, string FileSystem = "", bool IsTechnical = false, double? Percent = null)
{
    public string Description => FileSystem.Length == 0 ? Device : $"{Device} · {FileSystem}";
}
public sealed record MonitoredService(string Name, string Unit, string Status, bool IsActive, string? State = null);
public sealed record ServerTelemetry(
    CpuCounters? Cpu, string? Processor, int? LogicalCores, MemoryUsage? Memory,
    IReadOnlyList<DiskUsage> Disks, double? Temperature, TimeSpan? Uptime,
    IReadOnlyList<MonitoredService> Services, ExtendedTelemetry? Extended = null);
public sealed record CpuPoint(double Time, double? Percent);
public sealed record CpuChartFrame(double Time, IReadOnlyList<CpuPoint> Points);

internal static partial class UbuntuTelemetry
{
    // Один запрос на снимок. Ошибка отдельной команды не останавливает остальные измерения.
    internal static readonly string Command = """
        export LC_ALL=C
        printf '\n@stat\n'; cat /proc/stat 2>/dev/null
        printf '\n@cpuinfo\n'; cat /proc/cpuinfo 2>/dev/null
        printf '\n@memory\n'; cat /proc/meminfo 2>/dev/null
        printf '\n@disks\n'; timeout 2s df -aPTk 2>/dev/null
        printf '\n@temperature\n'
        for chip in /sys/class/hwmon/hwmon*; do
            [ -r "$chip/name" ] || continue
            case "$(cat "$chip/name" 2>/dev/null)" in
                coretemp|k10temp|zenpower|cpu_thermal|cpu-thermal)
                    for input in "$chip"/temp*_input; do
                        [ -r "$input" ] && cat "$input" 2>/dev/null
                    done ;;
            esac
        done
        for zone in /sys/class/thermal/thermal_zone*; do
            [ -r "$zone/type" ] || continue
            case "$(cat "$zone/type" 2>/dev/null)" in
                cpu*|CPU*|x86_pkg_temp)
                    [ -r "$zone/temp" ] && cat "$zone/temp" 2>/dev/null ;;
            esac
        done
        printf '\n@uptime\n'; cat /proc/uptime 2>/dev/null
        printf '\n@ssh\n'; timeout 1s systemctl show --property=LoadState --property=ActiveState ssh.service 2>/dev/null
        printf '\n@tailscale\n'; timeout 1s systemctl show --property=LoadState --property=ActiveState tailscaled.service 2>/dev/null
        :
        """.ReplaceLineEndings("\n") + "\n" + ExtendedCommand.ReplaceLineEndings("\n");

    internal static ServerTelemetry Parse(string text)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? section = null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('@'))
            {
                section = [];
                sections[line[1..]] = section;
            }
            else if (line.Length > 0)
                section?.Add(line);
        }

        IReadOnlyList<string> Lines(string name) => sections.TryGetValue(name, out var lines) ? lines : [];
        var stat = Lines("stat");
        var info = Lines("cpuinfo");
        int cores = info.Count(line => FieldName(line) == "processor");
        string? model = FindField(info, "model name") ?? FindField(info, "Hardware")
            ?? FindField(info, "Processor") ?? FindField(info, "cpu model");
        var extended = ParseExtended(Lines);
        return new ServerTelemetry(
            ParseCpu(stat.FirstOrDefault(line => line.StartsWith("cpu ") || line.StartsWith("cpu\t"))),
            model, cores > 0 ? cores : null, ParseMemory(Lines("memory")),
            ParseDisks(Lines("disks")), extended.Sensors.Where(sensor => sensor.IsCpu).Select(sensor => (double?)sensor.Degrees).Max() ?? ParseTemperature(Lines("temperature")),
            ParseUptime(Lines("uptime").FirstOrDefault()),
            [ParseService("SSH", "ssh.service", Lines("ssh")), ParseService("Tailscale", "tailscaled.service", Lines("tailscale"))], extended);
    }

    private static CpuCounters? ParseCpu(string? line)
    {
        var parts = SplitFields(line);
        if (parts.Length < 5)
            return null;

        // guest и guest_nice уже учтены в user и nice. iowait считаем временем простоя.
        ulong total = 0;
        ulong idle = 0;
        for (int index = 1; index < Math.Min(parts.Length, 9); index++)
        {
            if (!ulong.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out ulong ticks)
                || ticks > ulong.MaxValue - total)
                return null;
            total += ticks;
            if (index is 4 or 5)
                idle += ticks;
        }
        return new CpuCounters(total, idle);
    }

    private static MemoryUsage? ParseMemory(IReadOnlyList<string> lines)
    {
        var total = SplitFields(FindField(lines, "MemTotal")).FirstOrDefault();
        var available = SplitFields(FindField(lines, "MemAvailable")).FirstOrDefault();
        return ulong.TryParse(total, NumberStyles.None, CultureInfo.InvariantCulture, out ulong totalKiB)
            && ulong.TryParse(available, NumberStyles.None, CultureInfo.InvariantCulture, out ulong availableKiB)
            && totalKiB > 0 && availableKiB <= totalKiB
            ? new MemoryUsage(totalKiB, availableKiB) : null;
    }

    private static IReadOnlyList<DiskUsage> ParseDisks(IReadOnlyList<string> lines)
    {
        var disks = new List<DiskUsage>();
        foreach (string line in lines)
        {
            var match = DiskLine().Match(line);
            if (!match.Success)
                continue;
            string type = match.Groups["type"].Value;
            bool hasCapacity = ulong.TryParse(match.Groups["size"].Value, out ulong size)
                && size > 0;
            string usage = hasCapacity && ulong.TryParse(match.Groups["used"].Value, out ulong used)
                ? UiText.Format("{0} из {1} · {2}", FormatSize(used), FormatSize(size), match.Groups["percent"].Value)
                : UiText.Get("Ёмкость не указана");
            // В расширенном режиме видны также системные и виртуальные точки монтирования.
            bool technical = !hasCapacity || type is "tmpfs" or "devtmpfs" or "squashfs"
                or "proc" or "sysfs" or "devpts" or "ramfs";
            disks.Add(new DiskUsage(match.Groups["device"].Value, match.Groups["mount"].Value,
                usage, type, technical, hasCapacity ? PositiveNumber(match.Groups["percent"].Value.TrimEnd('%')) : null));
        }
        return disks;
    }

    private static double? ParseTemperature(IReadOnlyList<string> lines)
    {
        double? maximum = null;
        foreach (string line in lines)
        {
            if (int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out int milliDegrees)
                && milliDegrees is >= -40000 and <= 150000)
                maximum = Math.Max(maximum ?? double.MinValue, milliDegrees / 1000d);
        }
        return maximum;
    }

    private static TimeSpan? ParseUptime(string? line)
    {
        var seconds = SplitFields(line).FirstOrDefault();
        return double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && double.IsFinite(value) && value >= 0 && value < TimeSpan.MaxValue.TotalSeconds
            ? TimeSpan.FromSeconds(value) : null;
    }

    private static MonitoredService ParseService(string name, string unit, IReadOnlyList<string> lines)
    {
        if (lines.Contains("LoadState=not-found"))
            return new MonitoredService(name, unit, UiText.Get("Служба не найдена"), false);

        string? state = lines.FirstOrDefault(line => line.StartsWith("ActiveState=", StringComparison.Ordinal))?[12..];
        return new MonitoredService(name, unit, state switch
        {
            "active" => UiText.Get("Работает"),
            "inactive" => UiText.Get("Остановлена"),
            "failed" => UiText.Get("Сбой"),
            "activating" => UiText.Get("Запускается"),
            "deactivating" => UiText.Get("Останавливается"),
            "reloading" => UiText.Get("Перезагружается"),
            "maintenance" => UiText.Get("Обслуживание"),
            _ => UiText.Get("Состояние недоступно")
        }, state == "active", state);
    }

    private static string[] SplitFields(string? line) => (line ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    private static string? FieldName(string line)
    {
        int separator = line.IndexOf(':');
        return separator >= 0 ? line[..separator].Trim() : null;
    }
    private static string? FindField(IReadOnlyList<string> lines, string name) =>
        lines.Select(line => line.Split(':', 2))
            .Where(parts => parts.Length == 2 && parts[0].Trim() == name)
            .Select(parts => parts[1].Trim()).FirstOrDefault(value => value.Length > 0);

    internal static string FormatSize(ulong kiB) => kiB switch
    {
        >= 1073741824 => UiText.Format("{0:0.#} ТиБ", kiB / 1073741824d),
        >= 1048576 => UiText.Format("{0:0.#} ГиБ", kiB / 1048576d),
        >= 1024 => UiText.Format("{0:0.#} МиБ", kiB / 1024d),
        _ => UiText.Format("{0} КиБ", kiB)
    };

    [GeneratedRegex(@"^(?<device>.+?)\s+(?<type>\S+)\s+(?<size>\d+|-)\s+(?<used>\d+|-)\s+(?:-?\d+|-)\s+(?<percent>\d+%|-)\s+(?<mount>.+)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex DiskLine();
}
