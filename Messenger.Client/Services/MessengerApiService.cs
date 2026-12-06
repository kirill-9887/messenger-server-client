using Grpc.Net.Client;
using Messenger.ServiceContracts;
using System;
using System.Threading.Tasks;

namespace Messenger.Client.Services;

public class MessengerApiService : IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly MessengerService.MessengerServiceClient _client;

    public string? AccessToken { get; private set; }
    public string? RefreshToken { get; private set; }

    public MessengerApiService(string serverUrl)
    {
        _channel = GrpcChannel.ForAddress(serverUrl);
        _client = new MessengerService.MessengerServiceClient(_channel);
    }

    public async Task<SendStatus> RegisterAsync(string login, string password)
    {
        var request = new AuthRequest { Login = login, Password = password };
        return await _client.RegisterAsync(request);
    }

    public async Task<AuthResponse> LoginAsync(string login, string password)
    {
        var request = new AuthRequest { Login = login, Password = password };
        var response = await _client.LoginAsync(request);

        if (response.Success)
        {
            AccessToken = response.AccessToken;
            RefreshToken = response.RefreshToken;
        }

        return response;
    }

    public async Task LogoutAsync()
    {
        try
        {
            if (!string.IsNullOrEmpty(RefreshToken))
            {
                var request = new Auth { Token = RefreshToken };
                await _client.LogoutAsync(request);
            }
        }
        finally
        {
            ClearTokens();
        }
    }

    public Auth GetAuthHeader() => new Auth { Token = AccessToken ?? string.Empty };

    private void ClearTokens()
    {
        AccessToken = null;
        RefreshToken = null;
    }

    public void Dispose()
    {
        _channel.Dispose();
    }
}