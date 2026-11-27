using System.Globalization;

namespace PocketAdmin;

public sealed record TransferCounters(ulong Read, ulong Written);
public sealed record SensorReading(string Name, double Degrees, bool IsCpu);
public sealed record ProcessReading(int Pid, double Cpu, ulong RamKiB, string Name);
public sealed record ExtendedTelemetry(
    IReadOnlyDictionary<string, CpuCounters> Cores, double? Load1, double? Load5, double? Load15,
    MemoryUsage? Swap, IReadOnlyDictionary<string, TransferCounters> Network,
    IReadOnlyDictionary<string, TransferCounters> Block, IReadOnlyList<SensorReading> Sensors,
    int? ProcessCount, IReadOnlyList<ProcessReading> TopCpu, IReadOnlyList<ProcessReading> TopRam);

internal static partial class UbuntuTelemetry
{
    private const string ExtendedCommand = """
        printf '\n@load\n'; cat /proc/loadavg 2>/dev/null
        printf '\n@network\n'; cat /proc/net/dev 2>/dev/null
        printf '\n@block\n'
        for dev in /sys/block/*; do
            case "${dev##*/}" in loop*|ram*|zram*) continue;; esac
            set -- "$dev"/slaves/*
            [ -e "$1" ] && continue
            if read -r counters < "$dev/stat" 2>/dev/null; then
                printf '%s %s\n' "${dev##*/}" "$counters"
            fi
        done
        printf '\n@sensors\n'
        for chip in /sys/class/hwmon/hwmon*; do
            [ -r "$chip/name" ] && read -r name < "$chip/name" || continue
            for input in "$chip"/temp*_input; do
                [ -r "$input" ] && read -r value < "$input" || continue
                label="${input##*/}"
                if [ -r "${input%_input}_label" ]; then read -r label < "${input%_input}_label"; fi
                printf '%s\t%s/%s %s\t%s\n' "$name" "${chip##*/}" "$name" "$label" "$value"
            done
        done
        for zone in /sys/class/thermal/thermal_zone*; do
            [ -r "$zone/type" ] && read -r name < "$zone/type" || continue
            [ -r "$zone/temp" ] && read -r value < "$zone/temp" || continue
            printf '%s\t%s %s\t%s\n' "$name" "${zone##*/}" "$name" "$value"
        done
        printf '\n@processcount\n'
        if pids=$(timeout 1s ps -e -o pid= 2>/dev/null); then printf '%s\n' "$pids" | wc -l; fi
        printf '\n@topcpu\n'; timeout 1s ps -eo pid=,pcpu=,rss=,comm= --sort=-pcpu 2>/dev/null | head -n 8
        printf '\n@topram\n'; timeout 1s ps -eo pid=,pcpu=,rss=,comm= --sort=-rss 2>/dev/null | head -n 8
        :
        """;

    private static ExtendedTelemetry ParseExtended(Func<string, IReadOnlyList<string>> lines)
    {
        var load = SplitFields(lines("load").FirstOrDefault());
        double? Load(int index) => index < load.Length ? PositiveNumber(load[index]) : null;
        var memory = lines("memory");
        MemoryUsage? swap = ulong.TryParse(SplitFields(FindField(memory, "SwapTotal")).FirstOrDefault(), out var total)
            && ulong.TryParse(SplitFields(FindField(memory, "SwapFree")).FirstOrDefault(), out var free)
            && free <= total ? new(total, free) : null;
        var cores = new Dictionary<string, CpuCounters>(StringComparer.Ordinal);
        foreach (var line in lines("stat"))
        {
            var name = SplitFields(line).FirstOrDefault();
            if (name is { Length: > 3 } && name.StartsWith("cpu", StringComparison.Ordinal)
                && int.TryParse(name.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out _)
                && ParseCpu(line) is { } counters)
                cores[name] = counters;
        }

        var sensors = new List<SensorReading>();
        foreach (var line in lines("sensors"))
        {
            var fields = line.Split('\t');
            if (fields.Length != 3 || ParseTemperature([fields[2]]) is not double temperature)
                continue;
            var type = fields[0].ToLowerInvariant();
            bool cpu = type.StartsWith("cpu", StringComparison.Ordinal)
                || type is "coretemp" or "k10temp" or "zenpower" or "x86_pkg_temp";
            sensors.Add(new(fields[1], temperature, cpu));
        }

        return new(cores, Load(0), Load(1), Load(2), swap,
            ParseTransfers(lines("network"), true), ParseTransfers(lines("block"), false), sensors,
            int.TryParse(lines("processcount").FirstOrDefault(), out int count) && count >= 0 ? count : null,
            ParseProcesses(lines("topcpu")), ParseProcesses(lines("topram")));
    }

    private static Dictionary<string, TransferCounters> ParseTransfers(IReadOnlyList<string> rows, bool network)
    {
        var result = new Dictionary<string, TransferCounters>(StringComparer.Ordinal);
        foreach (string row in rows)
        {
            if (network && !row.Contains(':'))
                continue;
            var fields = SplitFields(network ? row.Replace(':', ' ') : row);
            int read = network ? 1 : 3;
            int write = network ? 9 : 7;
            ulong scale = network ? 1UL : 512UL; // Ядро сообщает секторы по 512 байт.
            if (fields.Length > write && ulong.TryParse(fields[read], out var rx)
                && ulong.TryParse(fields[write], out var tx) && rx <= ulong.MaxValue / scale && tx <= ulong.MaxValue / scale)
                result[fields[0]] = new(rx * scale, tx * scale);
        }
        return result;
    }

    private static List<ProcessReading> ParseProcesses(IReadOnlyList<string> lines)
    {
        var rows = new List<ProcessReading>();
        foreach (var line in lines)
        {
            var fields = line.Split([' ', '\t'], 4, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 4 && int.TryParse(fields[0], out int pid) && pid > 0
                && PositiveNumber(fields[1]) is double cpu && ulong.TryParse(fields[2], out ulong ram))
                rows.Add(new(pid, cpu, ram, fields[3]));
        }
        return rows;
    }

    private static double? PositiveNumber(string input) =>
        double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
        && double.IsFinite(value) && value >= 0 ? value : null;
}

internal sealed record TransferRate(double? Read, double? Written)
{
    public static TransferRate Since(TransferCounters current, TransferCounters previous, double seconds)
    {
        // После перезапуска устройства или сброса счётчика скорость неизвестна.
        return new(seconds > 0 && current.Read >= previous.Read ? (current.Read - previous.Read) / seconds : null,
            seconds > 0 && current.Written >= previous.Written ? (current.Written - previous.Written) / seconds : null);
    }
}
