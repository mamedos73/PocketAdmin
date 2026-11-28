using System.Globalization;
using System.Text.RegularExpressions;

namespace PocketAdmin;

internal sealed partial class SystemdService(Func<IRemoteCommandSession> openSession, Func<bool> connected) : ISystemdService
{
    private const string Environment = "export LC_ALL=C SYSTEMD_COLORS=0 SYSTEMD_PAGER=cat; ";
    private const string Systemctl = "systemctl --system --no-pager --no-ask-password --full ";
    private const string Properties = "Id,Names,Description,ActiveState,SubState,LoadState,UnitFileState,MainPID," +
        "ExecMainStartTimestamp,ActiveEnterTimestamp,CPUUsageNSec,MemoryCurrent,TasksCurrent,FragmentPath,SourcePath," +
        "DropInPaths,Conflicts,ConflictedBy,Requires,Wants,BindsTo,RequiredBy,RequisiteOf,BoundBy,ConsistsOf," +
        "PropagatesStopTo,OnFailure,OnSuccess,CanStart,CanStop";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(22);

    public bool IsConnected => connected();
    private volatile bool readOnly = true;
    public bool ReadOnly { get => readOnly; set => readOnly = value; }

    public async Task<IReadOnlyList<SystemdUnit>> ListAsync(CancellationToken token)
    {
        var session = openSession();
        string loaded = await ReadAsync(session, Systemctl + "list-units --type=service --all --plain --no-legend", 768 * 1024, token);
        string files = await ReadAsync(session, Systemctl + "list-unit-files --type=service --no-legend", 384 * 1024, token);
        return ParseUnits(loaded, files);
    }

    public async Task<SystemdDetails> ReadDetailsAsync(string name, CancellationToken token)
    {
        ValidateUnit(name);
        var properties = await GetPropertiesAsync(openSession(), name, token);
        var unit = new SystemdUnit(name, Value(properties, "Description"), Value(properties, "ActiveState"),
            Value(properties, "SubState"), Value(properties, "LoadState"), Value(properties, "UnitFileState"));
        return new SystemdDetails(unit, Number(properties, "MainPID") is > 0 and <= long.MaxValue and var pid ? (long)pid : null,
            Optional(properties, "ExecMainStartTimestamp") ?? Optional(properties, "ActiveEnterTimestamp"),
            Number(properties, "CPUUsageNSec"), Number(properties, "MemoryCurrent"), Number(properties, "TasksCurrent"),
            ProtectedReason(name, properties));
    }

    public async Task<string> ReadJournalAsync(string name, CancellationToken token)
    {
        ValidateUnit(name);
        var result = await openSession().ExecuteAsync(Environment +
            "journalctl --system --no-pager --quiet --output=short-iso --lines=150 --unit " + Quote(name),
            ReadTimeout, 192 * 1024, token);
        if (result.ExitStatus != 0)
            throw ReadError(result);
        string text = CleanJournal(result.Output);
        return text.Length == 0 ? UiText.Get("Журнал пуст или недоступен для текущего пользователя.") :
            result.Truncated ? text + UiText.Get("\n[Вывод ограничен приложением]") : text;
    }

    public async Task ApplyAsync(string name, SystemdAction action, bool confirmed, CancellationToken token)
    {
        if (ReadOnly || !confirmed)
            throw new SshUserException(UiText.Get("Для изменения службы отключите режим чтения и подтвердите действие."));
        ValidateUnit(name);
        if (IsProtected(name))
            throw new SshUserException(UiText.Get("Управление этой службой заблокировано."));

        string verb = action switch
        {
            SystemdAction.Start => "start",
            SystemdAction.Stop => "stop",
            SystemdAction.Restart => "restart",
            SystemdAction.Enable => "enable",
            SystemdAction.Disable => "disable",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        var session = openSession();
        var details = await GetPropertiesAsync(session, name, token);
        if (ProtectedReason(name, details) is { } reason)
            throw new SshUserException(reason);
        string unit = Value(details, "Id");
        ValidateUnit(unit);
        if (Value(details, "LoadState") != "loaded")
            throw new SshUserException(UiText.Get("Изменение доступно только для загруженных определений служб."));

        bool install = action is SystemdAction.Enable or SystemdAction.Disable;
        if (!install)
        {
            if (action is SystemdAction.Start or SystemdAction.Restart && Value(details, "CanStart") != "yes" ||
                action is SystemdAction.Stop or SystemdAction.Restart && Value(details, "CanStop") != "yes")
                throw new SshUserException(UiText.Get("Systemd запрещает ручное выполнение этой операции для службы."));
        }
        else
        {
            string definition = await ReadAsync(session, Systemctl + "cat -- " + Quote(unit), 96 * 1024, token);
            if (HasInstallLinks(definition))
                throw new SshUserException(UiText.Get("Автозапуск этой службы связан с другими юнитами. Изменение заблокировано."));
        }

        string policy = install ? "org.freedesktop.systemd1.manage-unit-files" : "org.freedesktop.systemd1.manage-units";
        // Для polkit указываем PID оболочки, время её запуска и UID; пароль не запрашиваем.
        string permission = "uid=$(id -u) || exit 90; [ \"$uid\" = 0 ] && exit 0; " +
            "command -v pkcheck >/dev/null 2>&1 || exit 91; " +
            "stat=$(cat \"/proc/$$/stat\") || exit 92; set -f; set -- ${stat##*) }; " +
            "[ \"$#\" -ge 20 ] || exit 92; " +
            "pkcheck --action-id " + Quote(policy) + " --process \"$$,${20},$uid\" --detail unit " +
            Quote(unit) + " --detail verb " + Quote(verb);
        var access = await session.ExecuteAsync(Environment + permission, ReadTimeout, 4096, token);
        if (access.ExitStatus != 0)
            throw new SshUserException(UiText.Get("Для действия нет подтверждённых полномочий. Ubuntu должна разрешать его текущему пользователю без запроса пароля."));
        if (ReadOnly)
            throw new SshUserException(UiText.Get("Режим только для чтения снова включён."));

        // Фактические полномочия повторно проверяет systemd. Команда содержит только известный глагол и проверенный юнит.
        var result = await session.ExecuteAsync(Environment + Systemctl +
            (install ? "" : "--job-mode=fail ") + verb + " -- " + Quote(unit), ChangeTimeout, 8192, token);
        if (result.ExitStatus != 0)
            throw ChangeError(result);
    }

    private static async Task<Dictionary<string, string>> GetPropertiesAsync(IRemoteCommandSession session, string name, CancellationToken token)
    {
        string output = await ReadAsync(session, Systemctl + "show --property=" + Properties + " -- " + Quote(name), 96 * 1024, token);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in output.Split('\n'))
        {
            int index = line.IndexOf('=');
            if (index > 0)
                values[line[..index]] = line[(index + 1)..].TrimEnd('\r');
        }
        return values;
    }

    internal static IReadOnlyList<SystemdUnit> ParseUnits(string loaded, string installed)
    {
        var units = new Dictionary<string, SystemdUnit>(StringComparer.Ordinal);
        foreach (string row in installed.Split('\n'))
        {
            string[] fields = Fields(row, 3);
            if (fields.Length >= 2 && ValidUnit(fields[0]))
                units[fields[0]] = new SystemdUnit(fields[0], "", "—", "—", "—", fields[1]);
        }
        foreach (string row in loaded.Split('\n'))
        {
            string[] fields = Fields(row.TrimStart(' ', '\t', '●'), 5);
            if (fields.Length >= 4 && ValidUnit(fields[0]))
                units[fields[0]] = new SystemdUnit(fields[0], fields.Length > 4 ? fields[4] : "",
                    fields[2], fields[3], fields[1], units.GetValueOrDefault(fields[0])?.UnitFileState ?? "—");
        }
        return units.Values.ToArray();
    }

    internal static bool IsProtected(string name)
    {
        string decoded = HexEscape().Replace(name, match => ((char)byte.Parse(match.Groups[1].Value,
            NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
        return CriticalName().IsMatch(decoded);
    }

    private static string? ProtectedReason(string requested, IReadOnlyDictionary<string, string> details)
    {
        if (IsProtected(requested) || IsProtected(Value(details, "Id")) ||
            new[] { "Names", "FragmentPath", "SourcePath", "DropInPaths" }.Any(
                field => Fields(Value(details, field)).Any(IsProtected)))
            return UiText.Get("Управление критической службой или её псевдонимом заблокировано.");
        if (new[] { "Conflicts", "ConflictedBy", "Requires", "Wants", "BindsTo", "RequiredBy", "RequisiteOf",
            "BoundBy", "ConsistsOf", "PropagatesStopTo", "OnFailure", "OnSuccess" }.Any(
            field => Fields(Value(details, field)).Any(IsProtected)))
            return UiText.Get("Операция затрагивает зависимость критического юнита.");
        return null;
    }

    private static bool HasInstallLinks(string definition)
    {
        bool install = false;
        foreach (string raw in definition.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('['))
                install = line == "[Install]";
            if (!install)
                continue;
            int equals = line.IndexOf('=');
            if (equals > 0 && line[..equals].Trim() is "Also" or "Alias" && line[(equals + 1)..].Trim().Length > 0)
                return true;
        }
        return false;
    }

    private static async Task<string> ReadAsync(IRemoteCommandSession session, string command, int limit, CancellationToken token)
    {
        var result = await session.ExecuteAsync(Environment + command, ReadTimeout, limit, token);
        if (result.ExitStatus != 0)
            throw ReadError(result);
        if (result.Truncated)
            throw new SshUserException(UiText.Get("Ответ systemd превышает ограничение приложения."));
        return result.Output;
    }

    private static SshUserException ReadError(RemoteCommandResult result) => new(
        result.Error.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
        result.Error.Contains("access denied", StringComparison.OrdinalIgnoreCase)
            ? UiText.Get("Недостаточно прав для чтения systemd или журнала.")
            : result.ExitStatus == 127 ? UiText.Get("На сервере отсутствует systemctl или journalctl.")
            : UiText.Get("Сервер не вернул данные systemd. Проверьте, что systemd запущен."));

    private static SshUserException ChangeError(RemoteCommandResult result) => new(
        result.Error.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
        result.Error.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
        result.Error.Contains("permission", StringComparison.OrdinalIgnoreCase)
            ? UiText.Get("Systemd отклонил действие по правам доступа.")
            : result.Error.Contains("masked", StringComparison.OrdinalIgnoreCase) ? UiText.Get("Служба замаскирована в systemd.")
            : UiText.Get("Systemd не выполнил действие. Проверьте состояние и журнал службы."));

    private static string CleanJournal(string text) => new(text.Where(c =>
        !char.IsControl(c) || c is '\n' or '\t').ToArray());

    private static string[] Fields(string value, int max = int.MaxValue) =>
        value.Trim().Split((char[]?)null, max, StringSplitOptions.RemoveEmptyEntries);
    private static string Value(IReadOnlyDictionary<string, string> values, string name) =>
        Optional(values, name) ?? "—";
    private static string? Optional(IReadOnlyDictionary<string, string> values, string name) =>
        values.GetValueOrDefault(name) is { Length: > 0 } value && value is not ("n/a" or "[not set]") ? value : null;
    private static ulong? Number(IReadOnlyDictionary<string, string> values, string name) =>
        ulong.TryParse(Value(values, name), NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) &&
        value != ulong.MaxValue ? value : null;
    internal static bool ValidUnit(string name) => name.Length <= 255 && UnitName().IsMatch(name);
    private static void ValidateUnit(string name)
    {
        if (!ValidUnit(name))
            throw new SshUserException(UiText.Get("Имя службы не соответствует формату systemd."));
    }
    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    [GeneratedRegex(@"\A[A-Za-z0-9_](?:[A-Za-z0-9_.:@-]|\\x[0-9A-Fa-f]{2})*\.service\z", RegexOptions.CultureInvariant)]
    private static partial Regex UnitName();
    [GeneratedRegex(@"\\x([0-9A-Fa-f]{2})", RegexOptions.CultureInvariant)]
    private static partial Regex HexEscape();
    [GeneratedRegex(@"(?:^|[/\s])(?:ssh(?:d)?|sshguard|tailscale(?:d)?|network(?:ing|manager|d)?|systemd-(?:networkd|resolved|journald|logind|udev(?:d)?|sysctl|sysusers|user-sessions|userdbd|cryptsetup|oomd|random-seed|remount-fs|modules-load)|netplan|connman|dhcpd?|dhclient|dnsmasq|wpa_supplicant|iwd|wicked|ifup|ifdown|vpn|wireguard|wg-quick|openvpn|strongswan|ipsec|ufw|firewalld|nftables|iptables|ip6tables|netfilter|fail2ban|crowdsec|auditd|apparmor|selinux|polkit|dbus(?:-broker)?|security|sssd|clamav|shutdown|reboot|poweroff|emergency|rescue)(?:$|[.@/_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CriticalName();
}
