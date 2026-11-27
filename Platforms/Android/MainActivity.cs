using Android.App;
using Android.Content.PM;
using Android.Content;
using Android.OS;

namespace PocketAdmin;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, WindowSoftInputMode = Android.Views.SoftInput.AdjustResize, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    private const int KeyPickerRequest = 4201;
    private const int TransferPickerRequest = 4202;
    private TaskCompletionSource<Stream?>? keyPicker;
    private TaskCompletionSource<Android.Net.Uri?>? transferPicker;

    internal async Task<Android.Net.Uri?> ChooseTransferDocumentAsync(string? downloadName, string? mimeType = null)
    {
        if (transferPicker is not null)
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
            return await completion.Task;
        }
        finally { transferPicker = null; }
    }

    internal async Task<Stream?> OpenPrivateKeyAsync()
    {
        if (keyPicker is not null)
            return null;
        var completion = new TaskCompletionSource<Stream?>(TaskCreationOptions.RunContinuationsAsynchronously);
        keyPicker = completion;
        try
        {
            using var intent = new Intent(Intent.ActionOpenDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType("*/*");
            StartActivityForResult(intent, KeyPickerRequest);
            return await completion.Task;
        }
        finally
        {
            keyPicker = null;
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == TransferPickerRequest)
        {
            transferPicker?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
            return;
        }
        if (requestCode != KeyPickerRequest || keyPicker is not { } completion)
            return;

        if (resultCode != Result.Ok || data?.Data is not { } uri)
        {
            completion.TrySetResult(null);
            return;
        }

        try
        {
            // Читаем поток из SAF напрямую, чтобы ключ не копировался в кэш.
            completion.TrySetResult(ContentResolver?.OpenInputStream(uri) ??
                throw new IOException("Не удалось открыть выбранный файл."));
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }

    protected override void OnDestroy()
    {
        keyPicker?.TrySetResult(null);
        transferPicker?.TrySetResult(null);
        base.OnDestroy();
    }
}
