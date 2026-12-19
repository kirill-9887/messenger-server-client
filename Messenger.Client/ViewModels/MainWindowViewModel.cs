using CommunityToolkit.Mvvm.ComponentModel;
using Messenger.Client.Services;
using System;

namespace Messenger.Client.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly MessengerApiService _apiService;
    private readonly FilePickerService _filePicker;

    [ObservableProperty]
    private ViewModelBase? _currentView;

    public MainWindowViewModel(MessengerApiService apiService, FilePickerService filePicker)
    {
        _apiService = apiService;
        _filePicker = filePicker;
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
        CurrentView = new WorkspaceViewModel(_apiService, _filePicker, username, onLogout: HandleLogout);
    }

    private void HandleLogout()
    {
        ShowAuth();
    }
}
