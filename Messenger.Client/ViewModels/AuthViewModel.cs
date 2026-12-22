using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using Messenger.Client.Services;
using System;
using System.Threading.Tasks;

namespace Messenger.Client.ViewModels;

public partial class AuthViewModel : ViewModelBase
{
    private readonly MessengerApiService _apiService;

    private readonly Action<string> _onLoginSuccess;

    [ObservableProperty]
    private string _login = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public AuthViewModel(MessengerApiService apiService, Action<string> onLoginSuccess)
    {
        _apiService = apiService;
        _onLoginSuccess = onLoginSuccess;
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        ErrorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(Login) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorMessage = "Input login and password.";
            return;
        }

        IsBusy = true;
        try
        {
            var response = await _apiService.LoginAsync(Login, Password);

            if (response.Success)
            {
                _onLoginSuccess(Login);
            }
            else
            {
                ErrorMessage = string.IsNullOrWhiteSpace(response.Message)
                    ? "Authorization error."
                    : response.Message;
            }
        }
        catch (RpcException ex)
        {
            ErrorMessage = $"Failed to connect to the server (error {ex.StatusCode})";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Unexpected error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RegisterAsync()
    {
        ErrorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(Login) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorMessage = "To register, fill in both fields.";
            return;
        }

        IsBusy = true;
        try
        {
            var response = await _apiService.RegisterAsync(Login, Password);

            if (response.Success)
            {
                await SignInAsync();
            }
            else
            {
                ErrorMessage = string.IsNullOrWhiteSpace(response.Message)
                    ? "Registration error."
                    : response.Message;
            }
        }
        catch (RpcException ex)
        {
            ErrorMessage = $"Failed to connect to the server (error {ex.StatusCode})";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Unexpected error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
