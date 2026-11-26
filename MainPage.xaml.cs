namespace PocketAdmin;

public partial class MainPage : ContentPage
{
    public MainPage(DashboardViewModel viewModel)
    {
        InitializeComponent();
        // Страница получает данные и команды через привязки к модели представления.
        BindingContext = viewModel;
    }
}
