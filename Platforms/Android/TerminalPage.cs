using System.Text.Json;
using Android.Webkit;
using Java.Interop;
using AndroidView = Android.Views.View;
using NativeWebView = Android.Webkit.WebView;

namespace PocketAdmin;

internal sealed class TerminalPage : ContentPage
{
    private const string TerminalUrl = "file:///android_asset/terminal/index.html";
    private readonly TerminalViewModel model;
    private readonly Label status = new() { TextColor = Color.FromArgb("#B8C7D9"), VerticalTextAlignment = TextAlignment.Center };
    private readonly Button toggle = new();
    private Button? controlButton;
    private Button? altButton;
    private NativeWebView? browser;
    private bool ready;
    private uint columns = 80;
    private uint rows = 24;
    private int outputSequence;
    private TaskCompletionSource? outputRendered;
    private readonly List<(Button Control, string Key)> captions = [];
    private readonly Queue<byte[]> backlog = new();
    private readonly SemaphoreSlim renderGate = new(1, 1);
    private int backlogBytes;
    private bool visible;

    public TerminalPage(TerminalViewModel model, string profileName)
    {
        this.model = model;
        Title = UiText.Get("Терминал");
        SafeAreaEdges = SafeAreaEdges.Container;
        BackgroundColor = Color.FromArgb("#0B1220");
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
        header.Add(new VerticalStackLayout
        {
            Children =
            {
                new Label { Text = profileName, TextColor = Color.FromArgb("#5EEAD4"), LineBreakMode = LineBreakMode.TailTruncation },
                status
            }
        });
        header.Add(toggle, 1);

        var keys = new HorizontalStackLayout { Spacing = 4, Padding = new Thickness(4, 0) };
        foreach (var (label, key) in new (string, string)[]
        {
            ("ESC", "Escape"), ("TAB", "Tab"), ("CTRL", "Control"), ("ALT", "Alt"),
            ("Ctrl+X", "CtrlX"),
            ("←", "ArrowLeft"), ("↑", "ArrowUp"), ("↓", "ArrowDown"), ("→", "ArrowRight"),
            ("HOME", "Home"), ("END", "End"), ("PgUp", "PageUp"), ("PgDn", "PageDown"),
            ("^C", "CtrlC"), ("^D", "CtrlD"), ("^Z", "CtrlZ"), ("^L", "CtrlL"),
            ("Выделить всё", "SelectAll"), ("Копировать", "Copy"), ("Вставить", "Paste"),
            ("Вниз", "Bottom")
        })
        {
            var button = new Button { Text = UiText.Get(label), FontSize = 12, Padding = new Thickness(8, 2) };
            captions.Add((button, label));
            // Нажатие панели не должно уводить фокус с поля ввода WebView.
            button.HandlerChanged += (_, _) =>
            {
                if (button.Handler?.PlatformView is Android.Views.View view)
                {
                    view.Focusable = false;
                    view.FocusableInTouchMode = false;
                }
            };
            if (key == "Control")
                controlButton = button;
            if (key == "Alt")
                altButton = button;
            button.Clicked += async (_, _) =>
            {
                if (!AppSecurity.CanInteract) return;
                if (key == "Paste")
                {
                    string? value;
                    try { value = await Clipboard.Default.GetTextAsync(); }
                    catch (Exception) { return; }
                    if (AppSecurity.CanInteract && value is { Length: > 0 and <= 100000 } && model.IsOpen)
                    {
                        browser?.RequestFocus();
                        Evaluate($"terminalUi.paste({JsonSerializer.Serialize(value)})");
                    }
                }
                else
                    PressKey(key);
            };
            keys.Add(button);
        }
        UpdateModifiers(false, false);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        content.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        content.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        content.Add(header);
        content.Add(new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = keys }, 0, 2);
        var host = new TerminalWebView();
        host.HandlerChanging += (_, args) =>
        {
            if (args.OldHandler?.PlatformView == browser && browser is not null) DetachBrowser();
        };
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
        var keyboardInsets = new KeyboardInsets(content);
        content.HandlerChanged += (_, _) => keyboardInsets.Attach(content.Handler?.PlatformView as AndroidView);
        content.HandlerChanging += (_, _) => keyboardInsets.Attach(null);
        Content = content;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        visible = true;
        RefreshDisplay();
        _ = FlushOutputAsync();
    }

    protected override void OnDisappearing()
    {
        visible = false;
        outputRendered?.TrySetResult();
        base.OnDisappearing();
    }

    internal void CloseForLock()
    {
        ClearBacklog();
        model.Close();
        outputRendered?.TrySetCanceled();
        Evaluate("terminalUi.reset()");
    }

    internal void Shutdown()
    {
        ClearBacklog();
        model.Close();
        DetachBrowser();
    }

    private void DetachBrowser()
    {
        ready = false;
        outputRendered?.TrySetResult();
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
        ClearBacklog();
        await model.RunAsync(columns, rows, bytes =>
        {
            // Скрытая вкладка не должна блокировать чтение PTY или удерживать неограниченный буфер.
            backlog.Enqueue(bytes);
            backlogBytes += bytes.Length;
            while (backlogBytes > 256 * 1024) backlogBytes -= backlog.Dequeue().Length;
            return FlushOutputAsync();
        });
    }

    private void ClearBacklog()
    {
        backlog.Clear();
        backlogBytes = 0;
    }

    private async Task FlushOutputAsync()
    {
        if (!visible || !ready || backlog.Count == 0) return;
        await renderGate.WaitAsync();
        try
        {
            while (visible && ready && backlog.TryDequeue(out var bytes))
            {
                backlogBytes -= bytes.Length;
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                outputRendered = completion;
                try
                {
                    Evaluate($"terminalUi.write('{Convert.ToBase64String(bytes)}',{++outputSequence})");
                    await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception error) when (error is TimeoutException or OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
                finally { outputRendered = null; }
            }
        }
        finally { renderGate.Release(); }
    }

    private void RefreshDisplay()
    {
        Title = UiText.Get("Терминал");
        foreach (var (control, key) in captions) control.Text = UiText.Get(key);
        Evaluate($"terminalUi.language({JsonSerializer.Serialize(UiText.Language)}, {JsonSerializer.Serialize(UiText.Get("SSH-терминал"))})");
        Evaluate($"terminalUi.fontSize({(TerminalAppearance.Large ? 17 : 13)})");
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        status.Text = UiText.Relabel(model.Status);
        toggle.Text = model.IsOpen ? UiText.Get("Закрыть") : UiText.Get("Открыть");
        toggle.IsEnabled = ready;
        if (!model.IsOpen)
            UpdateModifiers(false, false);
    }

    private void Evaluate(string javascript)
    {
        if (ready)
            browser?.EvaluateJavascript(javascript, null);
    }

    private void PressKey(string key)
    {
        if (!AppSecurity.CanInteract || !ready || browser is not { } view)
            return;
        if (key is "SelectAll" or "Copy" or "Bottom")
        {
            Evaluate($"terminalUi.key({JsonSerializer.Serialize(key)})");
            return;
        }
        if (!model.IsOpen)
            return;

        view.RequestFocus();
        Evaluate($"terminalUi.key({JsonSerializer.Serialize(key)})");
        if (key is "Control" or "Alt")
        {
            // Samsung Keyboard должна видеть активное окно после фокусировки textarea.
            view.PostDelayed(() =>
            {
                if (model.IsOpen && view.HasWindowFocus && view.HasFocus &&
                    view.Context?.GetSystemService(Android.Content.Context.InputMethodService) is
                        Android.Views.InputMethods.InputMethodManager keyboard)
                    keyboard.ShowSoftInput(view, Android.Views.InputMethods.ShowFlags.Implicit);
            }, 120);
        }
    }

    private void UpdateModifiers(bool control, bool alt)
    {
        SetModifier(controlButton, "CTRL", control);
        SetModifier(altButton, "ALT", alt);
    }

    private static void SetModifier(Button? button, string name, bool active)
    {
        if (button is null)
            return;
        button.BackgroundColor = Color.FromArgb(active ? "#5EEAD4" : "#29374B");
        button.TextColor = Color.FromArgb(active ? "#0A2524" : "#F1F5F9");
        SemanticProperties.SetDescription(button, active ? UiText.Format("{0}, включён", name) : UiText.Format("{0}, выключен", name));
    }

    private sealed class LocalClient : WebViewClient
    {
        // Мост доступен только встроенной странице терминала.
        public override bool ShouldOverrideUrlLoading(NativeWebView? view, IWebResourceRequest? request) => true;
    }

    private sealed class KeyboardInsets(Grid layout) : Java.Lang.Object, AndroidView.IOnApplyWindowInsetsListener
    {
        private AndroidView? view;

        public void Attach(AndroidView? next)
        {
            if (view is { } old)
            {
                if (old.ViewTreeObserver is { IsAlive: true } observer)
                    observer.GlobalLayout -= OnLayout;
                old.SetOnApplyWindowInsetsListener(null);
            }
            view = next;
            if (next is null)
                return;

            next.SetOnApplyWindowInsetsListener(this);
            if (next.ViewTreeObserver is { IsAlive: true } current)
                current.GlobalLayout += OnLayout;
            next.RequestApplyInsets();
        }

        public Android.Views.WindowInsets OnApplyWindowInsets(AndroidView? target, Android.Views.WindowInsets? insets)
        {
            target?.Post(Update);
            return target?.OnApplyWindowInsets(insets) ?? insets!;
        }

        private void OnLayout(object? sender, EventArgs e) => Update();

        private void Update()
        {
            if (view is not { Height: > 0 } current ||
                current.Resources?.DisplayMetrics?.Density is not > 0f)
                return;

            using var visible = new Android.Graphics.Rect();
            current.GetWindowVisibleDisplayFrame(visible);
            var keyboardTop = visible.Bottom;
            if (OperatingSystem.IsAndroidVersionAtLeast(30) && current.RootWindowInsets is { } insets)
            {
                var ime = Android.Views.WindowInsets.Type.Ime();
                if (!insets.IsVisible(ime))
                {
                    layout.Padding = Thickness.Zero;
                    return;
                }
                if (current.Context?.GetSystemService(Android.Content.Context.WindowService) is Android.Views.IWindowManager manager &&
                    manager.CurrentWindowMetrics?.Bounds is { } window)
                    keyboardTop = window.Bottom - insets.GetInsets(ime).Bottom;
            }

            // Учитываем только перекрытие: в режиме AdjustResize Android может уже уменьшить окно.
            var position = new int[2];
            current.GetLocationOnScreen(position);
            var overlap = Math.Max(0, position[1] + current.Height - keyboardTop);
            var padding = new Thickness(0, 0, 0, overlap / current.Resources.DisplayMetrics.Density);
            if (layout.Padding != padding)
                layout.Padding = padding;
        }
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
            bool firstReady = !page.ready;
            page.ready = true;
            if (firstReady)
            {
                page.RefreshDisplay();
                _ = page.FlushOutputAsync();
            }
            page.UpdateStatus();
            page.model.Resize(page.columns, page.rows);
        });

        [JavascriptInterface, Export("inputBytes")]
        public void InputBytes(string value) => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (page.ready && TerminalInput.Decode(value) is { } bytes)
                page.model.Send(bytes);
        });

        [JavascriptInterface, Export("modifiers")]
        public void Modifiers(bool control, bool alt) => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (page.ready)
                page.UpdateModifiers(control, alt);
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
            if (!AppSecurity.CanInteract || !page.ready || value is not { Length: > 0 and <= 100000 }) return;
            try { await Clipboard.Default.SetTextAsync(value); }
            catch (Exception) { /* Буфер устройства может быть недоступен. */ }
        });
    }
}
