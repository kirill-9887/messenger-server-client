using CommunityToolkit.Mvvm.ComponentModel;
using Messenger.Client.Services;

namespace Messenger.Client.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly MessengerApiService _apiService;

    [ObservableProperty]
    private ViewModelBase? _currentView;

    public MainWindowViewModel(MessengerApiService apiService)
    {
        _apiService = apiService;
        ShowAuth();
    }

    private void ShowAuth()
    {
        CurrentView = new AuthViewModel(_apiService, onLoginSuccess: ShowWorkspace);
    }

    private void ShowWorkspace(string username)
    {
        CurrentView = new WorkspaceViewModel(_apiService, username, onLogout: HandleLogoutAsync);
    }

    private async void HandleLogoutAsync()
    {
        await _apiService.LogoutAsync();
        ShowAuth();
    }
}
