using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using NativeWebView = Android.Webkit.WebView;

namespace PocketAdmin;

internal sealed class TerminalWebView : Microsoft.Maui.Controls.WebView;

internal sealed class TerminalWebViewHandler : WebViewHandler
{
    protected override NativeWebView CreatePlatformView() =>
        new TerminalInputView(this, Context)
        {
            LayoutParameters = new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        };

    private sealed class TerminalInputView(WebViewHandler handler, Android.Content.Context context)
        : MauiWebView(handler, context)
    {
        public override IInputConnection? OnCreateInputConnection(EditorInfo? attributes)
        {
            var connection = base.OnCreateInputConnection(attributes);
            if (connection is not null && attributes is not null)
            {
                // Терминалу нужны символы сразу, без ожидания завершения слова в Samsung Keyboard.
                // Поле xterm остаётся невидимым. Подсказки и обучение на вводе терминала выключены.
                attributes.InputType = InputTypes.ClassText | InputTypes.TextVariationVisiblePassword |
                    InputTypes.TextFlagNoSuggestions | InputTypes.TextFlagMultiLine;
                attributes.ImeOptions |= ImeFlags.NoExtractUi | ImeFlags.NoFullscreen;
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    attributes.ImeOptions |= ImeFlags.NoPersonalizedLearning;
            }
            return connection;
        }
    }
}
