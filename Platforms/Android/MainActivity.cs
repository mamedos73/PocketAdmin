using Android.App;
using Android.Content.PM;
using Android.Content;
using Android.OS;

namespace PocketAdmin;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, WindowSoftInputMode = Android.Views.SoftInput.AdjustResize, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    private const int KeyPickerRequest = 4201;
    private TaskCompletionSource<Stream?>? keyPicker;

    internal async Task<Stream?> OpenPrivateKeyAsync()
    {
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
        base.OnDestroy();
    }
}
