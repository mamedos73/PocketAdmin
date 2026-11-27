using System.Text;

namespace PocketAdmin;

internal sealed class AboutPage : ContentPage
{
    private readonly Label notices = new() { FontSize = 14, TextColor = Color.FromArgb("#B8C7D9") };

    internal AboutPage()
    {
        Title = UiText.Get("О программе");
        SafeAreaEdges = SafeAreaEdges.Container;
        var close = new Button { Text = UiText.Get("Назад") };
        close.Clicked += async (_, _) => await Navigation.PopModalAsync();
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 20, Spacing = 14,
                Children =
                {
                    close,
                    Heading("PocketAdmin"),
                    new Label { Text = $"{UiText.Get("Версия")} {AppInfo.Current.VersionString} ({AppInfo.Current.BuildString})" },
                    new Label { Text = UiText.Get("Администрирование Linux-серверов с Android через SSH.") },
                    new Label { Text = UiText.Get("Профили серверов, терминал, SFTP, мониторинг и systemd.") },
                    Heading(UiText.Get("Сторонние компоненты")),
                    notices
                }
            }
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            await using var input = await FileSystem.OpenAppPackageFileAsync("third_party_notices.md");
            using var reader = new StreamReader(input, Encoding.UTF8);
            notices.Text = await reader.ReadToEndAsync();
        }
        catch (IOException)
        {
            notices.Text = "THIRD_PARTY_NOTICES.md";
        }
    }

    private static Label Heading(string title) => new()
    {
        Text = title, FontSize = 22, TextColor = Color.FromArgb("#F1F5F9"), FontAttributes = FontAttributes.Bold
    };
}
