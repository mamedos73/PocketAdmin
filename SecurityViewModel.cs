namespace PocketAdmin;

internal sealed class SecurityViewModel(Func<IReadOnlyList<ServerProfile>> profiles)
{
    internal static IReadOnlyList<int> Days { get; } = [1, 7, 30];
    internal static IReadOnlyList<string> Periods { get; } = ["24 часа", "7 дней", "30 дней"];
    internal static IReadOnlyList<AuditAction> Actions { get; } = Enum.GetValues<AuditAction>();
    internal Guid? Server { get; set; }
    internal bool LocalOnly { get; set; }
    internal AuditAction? Action { get; set; }
    internal int Period { get; set; } = 1;

    internal async Task<IReadOnlyList<(Guid Id, string Name)>> ServersAsync()
    {
        var current = profiles().ToDictionary(profile => profile.Id, profile => profile.Name);
        var entries = await AuditRuntime.Store.ReadAsync(null, DateTimeOffset.UtcNow.AddDays(-30), null, AuditService.MaximumRows);
        foreach (Guid id in entries.Where(item => item.Server.HasValue).Select(item => item.Server!.Value).Distinct())
            current.TryAdd(id, "Удалённый профиль " + id.ToString("N")[..8]);
        return current.Select(pair => (pair.Key, pair.Value)).OrderBy(item => item.Value).ToArray();
    }

    internal Task<IReadOnlyList<AuditEvent>> LoadAsync(int count) =>
        AuditRuntime.Store.ReadAsync(Server, DateTimeOffset.UtcNow.AddDays(-Days[Period]), Action, count, LocalOnly);

    internal async Task<string> ExportAsync() => AuditService.Anonymize(await LoadAsync(AuditService.MaximumRows));

    internal static string Status(AuditOutcome outcome) => outcome switch
    {
        AuditOutcome.Success => "выполнено", AuditOutcome.Failed => "ошибка",
        AuditOutcome.Denied => "отклонено", _ => "отменено"
    };

    internal static string Caption(AuditAction action) => action switch
    {
        AuditAction.SshConnect => "Подключение SSH", AuditAction.SshDisconnect => "Отключение SSH",
        AuditAction.SftpConnect => "Подключение SFTP", AuditAction.SftpDisconnect => "Отключение SFTP",
        AuditAction.Authentication => "Аутентификация SSH",
        AuditAction.ProfileSave => "Сохранение профиля", AuditAction.ProfileDelete => "Удаление профиля",
        AuditAction.ProfileImport => "Импорт профиля", AuditAction.HostTrust => "Доверие ключу сервера",
        AuditAction.KeyReplace => "Сохранение ключа", AuditAction.KeyDelete => "Удаление ключа",
        AuditAction.FileCreate => "Создание каталога", AuditAction.FileMove => "Перемещение объекта",
        AuditAction.FileDelete => "Удаление объекта", AuditAction.FileUpload => "Загрузка файла",
        AuditAction.FileDownload => "Скачивание файла", AuditAction.FileRead => "Чтение файла",
        AuditAction.FileSave => "Сохранение файла", AuditAction.SystemdStart => "Запуск службы",
        AuditAction.SystemdStop => "Остановка службы", AuditAction.SystemdRestart => "Перезапуск службы",
        AuditAction.SystemdEnable => "Включение автозапуска", AuditAction.SystemdDisable => "Отключение автозапуска",
        AuditAction.EmergencyDisconnect => "Экстренное отключение", AuditAction.ApplicationUnlock => "Разблокировка",
        AuditAction.PolicyChange => "Настройка защиты", _ => action.ToString()
    };
}
