using CommunityToolkit.Mvvm.ComponentModel;
using Messenger.Client.Services;
using System;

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
        (CurrentView as IDisposable)?.Dispose();
        CurrentView = new AuthViewModel(_apiService, onLoginSuccess: ShowWorkspace);
    }

    private void ShowWorkspace(string username)
    {
        (CurrentView as IDisposable)?.Dispose();
        CurrentView = new WorkspaceViewModel(_apiService, username, onLogout: HandleLogout);
    }

    private void HandleLogout()
    {
        ShowAuth();
    }
}
