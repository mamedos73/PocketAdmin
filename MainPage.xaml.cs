namespace PocketAdmin;

public partial class MainPage : ContentPage
{
    public MainPage()
    {
        InitializeComponent();
        // Страница получает данные и команды через привязки к модели представления.
        BindingContext = new DashboardViewModel();
    }
}
