namespace PocketAdmin;

public partial class SettingsPage : ContentPage
{
    public SettingsPage(DashboardViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
