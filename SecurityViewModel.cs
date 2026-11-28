namespace PocketAdmin;

internal sealed class SecurityViewModel(Func<IReadOnlyList<ServerProfile>> profiles)
{
    internal static IReadOnlyList<int> Days { get; } = [1, 7, 30];
    internal static IReadOnlyList<string> Periods { get; } = [UiText.Get("24 часа"), UiText.Get("7 дней"), UiText.Get("30 дней")];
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
            current.TryAdd(id, UiText.Get("Удалённый профиль ") + id.ToString("N")[..8]);
        return current.Select(pair => (pair.Key, pair.Value)).OrderBy(item => item.Value).ToArray();
    }

    internal Task<IReadOnlyList<AuditEvent>> LoadAsync(int count) =>
        AuditRuntime.Store.ReadAsync(Server, DateTimeOffset.UtcNow.AddDays(-Days[Period]), Action, count, LocalOnly);

    internal async Task<string> ExportAsync() => AuditService.Anonymize(await LoadAsync(AuditService.MaximumRows));

    internal static string Status(AuditOutcome outcome) => outcome switch
    {
        AuditOutcome.Success => UiText.Get("выполнено"), AuditOutcome.Failed => UiText.Get("ошибка"),
        AuditOutcome.Denied => UiText.Get("отклонено"), _ => UiText.Get("отменено")
    };

    internal static string Caption(AuditAction action) => action switch
    {
        AuditAction.SshConnect => UiText.Get("Подключение SSH"), AuditAction.SshDisconnect => UiText.Get("Отключение SSH"),
        AuditAction.SftpConnect => UiText.Get("Подключение SFTP"), AuditAction.SftpDisconnect => UiText.Get("Отключение SFTP"),
        AuditAction.Authentication => UiText.Get("Аутентификация SSH"),
        AuditAction.ProfileSave => UiText.Get("Сохранение профиля"), AuditAction.ProfileDelete => UiText.Get("Удаление профиля"),
        AuditAction.ProfileImport => UiText.Get("Импорт профиля"), AuditAction.HostTrust => UiText.Get("Доверие ключу сервера"),
        AuditAction.KeyReplace => UiText.Get("Сохранение ключа"), AuditAction.KeyDelete => UiText.Get("Удаление ключа"),
        AuditAction.FileCreate => UiText.Get("Создание каталога"), AuditAction.FileMove => UiText.Get("Перемещение объекта"),
        AuditAction.FileDelete => UiText.Get("Удаление объекта"), AuditAction.FileUpload => UiText.Get("Загрузка файла"),
        AuditAction.FileDownload => UiText.Get("Скачивание файла"), AuditAction.FileRead => UiText.Get("Чтение файла"),
        AuditAction.FileSave => UiText.Get("Сохранение файла"), AuditAction.SystemdStart => UiText.Get("Запуск службы"),
        AuditAction.SystemdStop => UiText.Get("Остановка службы"), AuditAction.SystemdRestart => UiText.Get("Перезапуск службы"),
        AuditAction.SystemdEnable => UiText.Get("Включение автозапуска"), AuditAction.SystemdDisable => UiText.Get("Отключение автозапуска"),
        AuditAction.EmergencyDisconnect => UiText.Get("Экстренное отключение"), AuditAction.ApplicationUnlock => UiText.Get("Разблокировка"),
        AuditAction.PolicyChange => UiText.Get("Настройка защиты"), _ => action.ToString()
    };
}
