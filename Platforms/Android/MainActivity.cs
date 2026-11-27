using Android.App;
using Android.Content.PM;
using Android.Content;
using Android.OS;

namespace PocketAdmin;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, WindowSoftInputMode = Android.Views.SoftInput.AdjustResize, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    internal AndroidAppSecurity Security { get; private set; } = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Security = new AndroidAppSecurity(this);
        Security.Attach();
        base.OnCreate(savedInstanceState);
    }

    protected override void OnResume()
    {
        base.OnResume();
        Security.Resume();
        Security.FinishResume();
    }

    protected override void OnPause()
    {
        Security.Pause();
        base.OnPause();
    }

    protected override void OnStop()
    {
        Security.Stop();
        base.OnStop();
    }

    private const int KeyPickerRequest = 4201;
    private const int TransferPickerRequest = 4202;
    private TaskCompletionSource<Android.Net.Uri?>? keyPicker;
    private TaskCompletionSource<Android.Net.Uri?>? transferPicker;

    internal async Task<Android.Net.Uri?> ChooseTransferDocumentAsync(string? downloadName, string? mimeType = null)
    {
        if (transferPicker is not null || !AppSecurity.CanInteract)
            return null;
        var completion = new TaskCompletionSource<Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        transferPicker = completion;
        try
        {
            using var intent = new Intent(downloadName is null ? Intent.ActionOpenDocument : Intent.ActionCreateDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType(mimeType ?? (downloadName is null ? "*/*" : "application/octet-stream"));
            if (downloadName is not null)
                intent.PutExtra(Intent.ExtraTitle, downloadName);
            StartActivityForResult(intent, TransferPickerRequest);
            var result = await completion.Task;
            if (result is null || await Security.AllowPickerResultAsync())
                return result;

            return null;
        }
        finally { transferPicker = null; }
    }

    internal async Task<Stream?> OpenPrivateKeyAsync()
    {
        if (keyPicker is not null || !AppSecurity.CanInteract)
            return null;
        var completion = new TaskCompletionSource<Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        keyPicker = completion;
        try
        {
            using var intent = new Intent(Intent.ActionOpenDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType("*/*");
            StartActivityForResult(intent, KeyPickerRequest);
            var result = await completion.Task;
            if (result is null || !await Security.AllowPickerResultAsync())
                return null;
            AppSecurity.Demand();
            // Открываем поток после разблокировки. Ключ не копируется в кэш.
            return ContentResolver?.OpenInputStream(result) ?? throw new IOException("Не удалось открыть выбранный файл.");
        }
        finally
        {
            keyPicker = null;
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (Security.ActivityResult(requestCode, resultCode)) return;
        if (requestCode == TransferPickerRequest)
        {
            transferPicker?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
            return;
        }
        if (requestCode == KeyPickerRequest)
            keyPicker?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
    }

    protected override void OnDestroy()
    {
        Security.Dispose();
        keyPicker?.TrySetResult(null);
        transferPicker?.TrySetResult(null);
        base.OnDestroy();
    }
}
