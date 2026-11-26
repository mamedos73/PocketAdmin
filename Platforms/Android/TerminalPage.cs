using System.Text.Json;
using Android.Webkit;
using Java.Interop;
using NativeWebView = Android.Webkit.WebView;

namespace PocketAdmin;

internal sealed class TerminalPage : ContentPage
{
    private const string TerminalUrl = "file:///android_asset/terminal/index.html";
    private readonly TerminalViewModel model;
    private readonly Label status = new() { TextColor = Color.FromArgb("#B1BDD0"), VerticalTextAlignment = TextAlignment.Center };
    private readonly Button toggle = new();
    private NativeWebView? browser;
    private bool ready;
    private uint columns = 80;
    private uint rows = 24;
    private int outputSequence;
    private TaskCompletionSource? outputRendered;

    public TerminalPage(TerminalViewModel model)
    {
        this.model = model;
        Title = "Терминал";
        SafeAreaEdges = SafeAreaEdges.All;
        BackgroundColor = Color.FromArgb("#0C121C");
        toggle.Clicked += async (_, _) =>
        {
            if (model.IsOpen)
                model.Close();
            else
                await OpenAsync();
        };
        model.Changed += UpdateStatus;
        UpdateStatus();

        var header = new Grid { Padding = new Thickness(8, 2), ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        header.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        header.Add(status);
        header.Add(toggle, 1);

        var keys = new HorizontalStackLayout { Spacing = 4, Padding = new Thickness(4, 0) };
        foreach (var (label, key) in new (string, string)[]
        {
            ("ESC", "Escape"), ("TAB", "Tab"), ("CTRL", "Control"), ("ALT", "Alt"),
            ("←", "ArrowLeft"), ("↑", "ArrowUp"), ("↓", "ArrowDown"), ("→", "ArrowRight"),
            ("HOME", "Home"), ("END", "End"), ("PgUp", "PageUp"), ("PgDn", "PageDown"),
            ("^C", "CtrlC"), ("^D", "CtrlD"), ("^Z", "CtrlZ"), ("^L", "CtrlL"),
            ("Выделить всё", "SelectAll"), ("Копировать", "Copy"), ("Вставить", "Paste"),
            ("Вниз", "Bottom")
        })
        {
            var button = new Button { Text = label, FontSize = 12, Padding = new Thickness(8, 2) };
            button.Clicked += async (_, _) =>
            {
                if (key == "Paste")
                {
                    string? value = await Clipboard.Default.GetTextAsync();
                    if (value is not null && model.IsOpen)
                        Evaluate($"terminalUi.paste({JsonSerializer.Serialize(value)})");
                }
                else
                    Evaluate($"terminalUi.key({JsonSerializer.Serialize(key)})");
            };
            keys.Add(button);
        }

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        content.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        content.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        content.Add(header);
        var host = new Microsoft.Maui.Controls.WebView();
        host.HandlerChanged += (_, _) =>
        {
            if (host.Handler?.PlatformView is not NativeWebView native || browser is not null)
                return;

            native.SetBackgroundColor(Android.Graphics.Color.Rgb(12, 18, 28));
            var settings = native.Settings!;
            settings.JavaScriptEnabled = true;
            settings.BlockNetworkLoads = true;
            settings.AllowContentAccess = false;
            settings.AllowFileAccess = false;
            settings.DomStorageEnabled = false;
            native.SetWebViewClient(new LocalClient());
            native.AddJavascriptInterface(new Bridge(this), "PocketAdminBridge");
            browser = native;
            native.LoadUrl(TerminalUrl);
        };
        content.Add(host, 0, 1);
        content.Add(new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = keys }, 0, 2);
        Content = content;
    }

    internal void Shutdown()
    {
        ready = false;
        model.Close();
        outputRendered?.TrySetCanceled();
        if (browser is { } view)
        {
            view.RemoveJavascriptInterface("PocketAdminBridge");
            view.StopLoading();
            view.LoadUrl("about:blank");
            browser = null;
        }
    }

    private async Task OpenAsync()
    {
        if (!ready)
            return;
        Evaluate("terminalUi.reset()");
        await model.RunAsync(columns, rows, async bytes =>
        {
            // Следующая порция ждёт разбора предыдущей, чтобы не переполнить очередь xterm.js.
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            outputRendered = completion;
            int sequence = ++outputSequence;
            try
            {
                Evaluate($"terminalUi.write('{Convert.ToBase64String(bytes)}',{sequence})");
                await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            finally { outputRendered = null; }
        });
    }

    private void UpdateStatus()
    {
        status.Text = model.Status;
        toggle.Text = model.IsOpen ? "Закрыть" : "Открыть";
        toggle.IsEnabled = ready;
    }

    private void Evaluate(string javascript)
    {
        if (ready)
            browser?.EvaluateJavascript(javascript, null);
    }

    private sealed class LocalClient : WebViewClient
    {
        // Мост доступен только встроенной странице терминала.
        public override bool ShouldOverrideUrlLoading(NativeWebView? view, IWebResourceRequest? request) => true;
    }

    private sealed class Bridge(TerminalPage page) : Java.Lang.Object
    {
        [JavascriptInterface, Export("resize")]
        public void Resize(int cols, int lines) => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (page.browser is null || cols is < 2 or > 1000 || lines is < 1 or > 1000)
                return;
            page.columns = (uint)cols;
            page.rows = (uint)lines;
            page.ready = true;
            page.UpdateStatus();
            page.model.Resize(page.columns, page.rows);
        });

        [JavascriptInterface, Export("input")]
        public void Input(string value) => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (page.ready && value.Length <= 262144)
                page.model.Send(System.Text.Encoding.UTF8.GetBytes(value));
        });

        [JavascriptInterface, Export("rendered")]
        public void Rendered(int sequence) => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (sequence == page.outputSequence)
                page.outputRendered?.TrySetResult();
        });

        [JavascriptInterface, Export("copy")]
        public void Copy(string value) => MainThread.BeginInvokeOnMainThread(async () =>
        {
            if (page.ready && !string.IsNullOrEmpty(value))
                await Clipboard.Default.SetTextAsync(value);
        });
    }
}
