using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Messenger.Client.Services;
using Messenger.Client.ViewModels;
using Messenger.Client.Views;

namespace Messenger.Client;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var dbManager = new UserDatabaseManager();
            var apiService = new MessengerApiService(dbManager, "https://localhost:52028");

            var mainWindow = new MainWindow();
            var filePicker = new FilePickerService(mainWindow);

            mainWindow.DataContext = new MainWindowViewModel(apiService, filePicker);
            desktop.MainWindow = mainWindow;
        }

        base.OnFrameworkInitializationCompleted();
    }
}