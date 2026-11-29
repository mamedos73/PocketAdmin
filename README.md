# PocketAdmin 1.0.0-rc.7

Android-приложение для администрирования Linux-серверов через SSH. Поддерживает несколько профилей, терминал, SFTP, просмотр и управление systemd, мониторинг, предупреждения и локальный журнал действий.

## Установка

Подключите телефон с разрешённой USB-отладкой. Проверьте SHA-256 и подпись файла перед установкой.

```powershell
adb devices -l
Get-FileHash -Algorithm SHA256 .\PocketAdmin-1.0.0-rc.7-android-arm64.apk
apksigner verify --print-certs .\PocketAdmin-1.0.0-rc.7-android-arm64.apk
adb install -r .\PocketAdmin-1.0.0-rc.7-android-arm64.apk
```

Обновление установленного экземпляра требует того же идентификатора пакета, допустимой версии сборки и совместимой подписи. Порядок смены подписи описан в [SECURITY.md](SECURITY.md).

Фоновый опрос включён по умолчанию для новых профилей. При обновлении параметры существующих профилей сохраняются. После подключения SSH приложение запрашивает разрешение уведомлений при необходимости, затем запускает одну фоновую службу. Выключение переключателя сохраняется для профиля. Android ограничивает работу фоновой службы после ухода с экрана.

## Сборка

Требуются .NET 11 SDK, workload MAUI Android, Android SDK 37 и JDK 21. Выполните команды из корня репозитория. Для обновления существующего приложения передайте путь к тому же keystore, который подписал установленную сборку, через параметры локальной среды. Хранилище подписи и его пароли в репозитории не нужны.

```powershell
dotnet workload install maui-android
dotnet restore PocketAdmin.csproj -p:TargetFrameworks=net11.0-android
dotnet build PocketAdmin.csproj -c Release -p:TargetFrameworks=net11.0-android -p:PublishReadyToRun=false --no-restore
```

Релизный APK находится в `bin/Release/net11.0-android`. Для тестов нужны Node.js и .NET 11. Команды и базовые результаты перечислены в [TEST_REPORT.md](TEST_REPORT.md). Проверки фоновых соединений собраны в [отчёте RC.2](RC2_TEST_REPORT_RU.md) и [отчёте RC.3](RC3_TEST_REPORT_RU.md).

[Руководство](USER_GUIDE_RU.md) · [Архитектура](ARCHITECTURE.md) · [Безопасность](SECURITY.md) · [Лицензии](THIRD_PARTY_NOTICES.md) · [История изменений](CHANGELOG.md) · [Заметки о выпуске](RELEASE_NOTES.md)
