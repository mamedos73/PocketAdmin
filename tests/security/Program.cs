using Microsoft.Data.Sqlite;
using PocketAdmin;

static void Check(bool value, string label)
{
    if (!value) throw new Exception(label);
    Console.WriteLine("PASS " + label);
}

Check(BackNavigationPolicy.ShouldBackground(true, true, true, 0, 1), "root Back backgrounds only with active monitoring");
Check(!BackNavigationPolicy.ShouldBackground(true, true, true, 1, 1) &&
    !BackNavigationPolicy.ShouldBackground(true, true, true, 0, 2), "nested Back stays with normal navigation");
Check(!BackNavigationPolicy.ShouldBackground(false, true, true, 0, 1) &&
    !BackNavigationPolicy.ShouldBackground(true, false, true, 0, 1) &&
    !BackNavigationPolicy.ShouldBackground(true, true, false, 0, 1), "root Back respects monitoring and security");
var originalCulture = System.Globalization.CultureInfo.CurrentUICulture;
try
{
    System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
    Check(UiText.Get("Серверы") == "Серверы", "Russian interface label");
    System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
    Check(UiText.Get("Серверы") == "Servers" && UiText.Get("Парольная фраза, если есть") == "Passphrase, if set",
        "English interface and punctuation");
    Check(UiText.Format("Открытые сеансы: {0} / {1}", 2, 3) == "Open sessions: 2 / 3", "localized formatted diagnostics");
    Check(UiText.MatchAction("Delete profile", "Редактировать", "Удалить профиль") == "Удалить профиль", "translated menu resolves original action");
}
finally { System.Globalization.CultureInfo.CurrentUICulture = originalCulture; }
Check(UiText.Select("ru") && UiText.Get("Настройки") == "Настройки", "explicit Russian locale");
Check(UiText.Select("en") && UiText.Get("Настройки") == "Settings", "explicit English locale");
Check(!UiText.Select("invalid") && UiText.Language == "en" && UiText.Select("system"), "invalid locale and return to Android default");

Check(Enumerable.Range(1, 8).Select(attempt => (int)RecoverySchedule.Delay(attempt).TotalSeconds)
    .SequenceEqual(new[] { 5, 10, 20, 40, 80, 120, 120, 120 }), "recovery backoff grows and is capped");
Check(RecoverySchedule.IsOverlayAddress("100.64.0.1") && RecoverySchedule.IsOverlayAddress("100.127.255.254") &&
    RecoverySchedule.IsOverlayAddress("fd7a:115c:a1e0::42") && RecoverySchedule.IsOverlayAddress("fixture.example.ts.net.") &&
    !RecoverySchedule.IsOverlayAddress("100.128.0.1") && !RecoverySchedule.IsOverlayAddress("192.0.2.20"),
    "overlay VPN hint uses only tailnet-shaped addresses");
var monitoringRun = new BackgroundRunPolicy();
Check(monitoringRun.CanStart(true, true) && !monitoringRun.CanStart(false, true), "automatic monitoring respects saved profile permission");
monitoringRun.Pause();
Check(!monitoringRun.CanStart(true, true) && monitoringRun.CanStart(true, true, true), "pause blocks automatic start until explicit resume");
Check(!monitoringRun.CanStart(true, false, true) && !monitoringRun.CanStart(false, true, true), "explicit resume respects lock and profile");
monitoringRun.Resume();
Check(monitoringRun.CanStart(true, true) && new BackgroundRunPolicy().CanStart(true, true), "new process discards pause");
var options = new SecurityOptions(true, 30, true, false, true);
Check(options.AllowsTransport(false) && !options.AllowsTransport(true), "background versus locked disconnect policy");
Check((options with { Disconnect = false }).AllowsTransport(true), "retained background transport when explicitly permitted");
var state = new SecurityPolicy(true);
Check(state.Locked && !state.CanInteract, "cold start locked");
Check(!state.CompleteAuthentication(0, false) && state.Locked, "cancellation leaves lock");
Check(!state.CompleteAuthentication(1, true) && state.Locked, "stale callback rejected");
Check(state.CompleteAuthentication(0, true) && state.CanInteract, "successful system authentication");
state.Suspend(1000);
Check(!state.CanInteract && !state.CompleteAuthentication(state.Generation, true), "no background authorization");
Check(state.Evaluate(options, 1001, screenOff: true), "screen-off lock");
foreach (int seconds in SecurityOptions.Delays)
{
    var policy = new SecurityPolicy(false);
    policy.Suspend(0);
    if (seconds > 0) Check(!policy.Evaluate(options with { DelaySeconds = seconds }, seconds * 1000L - 1), $"grace before {seconds}s");
    Check(policy.Evaluate(options with { DelaySeconds = seconds }, seconds * 1000L), $"lock at {seconds}s");
}
foreach (int seconds in new[] { 5, 30, 60, 300 })
{
    var returning = new SecurityPolicy(false);
    returning.Suspend(1000);
    UiText.Select("ru");
    UiText.Select("en");
    returning.Evaluate(options with { DelaySeconds = 60 }, 1000L + seconds * 1000L);
    returning.Resume();
    Check(returning.Locked == (seconds >= 60) && returning.CanInteract == (seconds < 60),
        $"return after {seconds}s with a 60s policy and locale changes");
}
UiText.Select("system");
var disabled = new SecurityPolicy(false);
disabled.Suspend(0);
Check(!disabled.Evaluate(options with { Enabled = false }, 999999, true), "automatic lock disabled");

string directory = Path.Combine(Path.GetTempPath(), "pa-audit-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    string path = Path.Combine(directory, "audit.sqlite3");
    var now = DateTimeOffset.UtcNow;
    var a = Guid.NewGuid();
    var b = Guid.NewGuid();
    var log = new AuditService(path);
    await log.RecordAsync(new(now.AddDays(-31), a, AuditAction.SshConnect, AuditOutcome.Success));
    await log.RecordAsync(new(now.AddDays(-2), a, AuditAction.SshConnect, AuditOutcome.Success));
    await log.RecordAsync(new(now.AddHours(-2), a, AuditAction.FileDelete, AuditOutcome.Denied));
    await log.RecordAsync(new(now.AddHours(-1), b, AuditAction.FileDelete, AuditOutcome.Success));
    await log.RecordAsync(new(now, null, AuditAction.ApplicationUnlock, AuditOutcome.Success));
    var all = await log.ReadAsync(null, now.AddDays(-90), null, 100);
    Check(all.Count == 4 && all[0].Server is null, "audit retention and ordering");
    var selection = await log.ReadAsync(a, now.AddDays(-1), AuditAction.FileDelete, 100);
    Check(selection.Single().Outcome == AuditOutcome.Denied && selection[0].Server == a, "server, time and type isolation");
    Check((await log.ReadAsync(null, now.AddDays(-90), null, 100, localOnly: true)).Count == 1, "device events filter");
    string json = AuditService.Anonymize(all);
    Check(!json.Contains(a.ToString("N")) && !json.Contains(a.ToString()) && !json.Contains(b.ToString())
        && json.Contains("server-1") && json.Contains("server-2") && json.Contains("device"), "anonymized export");
    using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False");
    db.Open();
    using var command = db.CreateCommand();
    command.CommandText = "SELECT sqlite_version()";
    string? version = command.ExecuteScalar()?.ToString();
    Check(Version.TryParse(version, out var parsed) && parsed >= new Version(3, 50, 3), "updated SQLite " + version);
    command.CommandText = """
        WITH RECURSIVE n(x) AS(select 1 union all select x+1 from n where x<10020)
        INSERT INTO audit(stamp,server,action,outcome) SELECT $t,'',1,1 FROM n;
        """;
    command.Parameters.AddWithValue("$t", now.ToUnixTimeMilliseconds());
    command.ExecuteNonQuery();
    await log.RecordAsync(new(now, a, AuditAction.SshDisconnect, AuditOutcome.Success));
    command.CommandText = "SELECT count(*) FROM audit";
    Check(Convert.ToInt64(command.ExecuteScalar()) == AuditService.MaximumRows, "audit row cap");
}
finally { Directory.Delete(directory, true); }
