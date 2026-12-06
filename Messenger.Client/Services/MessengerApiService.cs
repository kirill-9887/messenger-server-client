using Grpc.Core;
using Grpc.Net.Client;
using Messenger.ServiceContracts;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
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

    public async Task<AuthResponse> RefreshAsync()
    {
        var request = new Auth { Token = RefreshToken };
        var response = await _client.RefreshAsync(request);

        if (response.Success)
        {
            AccessToken = response.AccessToken;
            if (!string.IsNullOrEmpty(response.RefreshToken))
            {
                RefreshToken = response.RefreshToken;
            }
        }
        else
        {
            ClearTokens();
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

    public async Task<SendStatus> SendContactRequestAsync(string login)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new OutcomeContactRequest { Auth = GetAuthHeader(), Login = login };
            return await _client.SendContactRequestAsync(request);
        });
    }

    public async Task<SendStatus> SendContactAcceptAsync(string login, bool accept)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new OutcomeContactAccept { Auth = GetAuthHeader(), Login = login, Accept = accept };
            return await _client.SendContactAcceptAsync(request);
        });
    }

    public async Task<Contacts> GetContactsAsync()
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = GetAuthHeader();
            return await _client.GetContactsAsync(request);
        });
    }

    public async Task<SendStatus> SendContactDeleteAsync(string login)
    {
        return await ExecuteWithRefreshAsync(async () =>
        {
            var request = new ContactDelete { Auth = GetAuthHeader(), Login = login };
            return await _client.SendContactDeleteAsync(request);
        });
    }

    public async IAsyncEnumerable<ContactEvent> SubscribeOnContactEventsAsync(
    [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var request = GetAuthHeader();
            using var call = _client.SubscribeOnContactEvents(request, cancellationToken: cancellationToken);
            var stream = call.ResponseStream;

            while (true)
            {
                ContactEvent currentEvent;
                try
                {
                    if (!await stream.MoveNext(cancellationToken))
                    {
                        yield break;
                    }
                    currentEvent = stream.Current;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
                {
                    var refreshResult = await RefreshAsync();
                    if (!refreshResult.Success)
                    {
                        throw;
                    }
                    break;
                }
                yield return currentEvent;
            }
        }
    }

    private async Task<T> ExecuteWithRefreshAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            var refreshResult = await RefreshAsync();
            if (!refreshResult.Success)
            {
                throw;
            }
            return await action();
        }
    }

    public void Dispose()
    {
        _channel.Dispose();
    }
}