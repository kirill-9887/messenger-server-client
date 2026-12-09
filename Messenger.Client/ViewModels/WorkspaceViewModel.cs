using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using Messenger.Client.Entities;
using Messenger.Client.Models;
using Messenger.Client.Services;
using Messenger.Core.Cryptography.Enums;
using Messenger.ServiceContracts;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Messenger.Client.ViewModels;

public partial class WorkspaceViewModel : ViewModelBase, IDisposable
{
    private readonly MessengerApiService _apiService;

    private readonly Action _onLogout;

    private readonly CancellationTokenSource _streamCts = new();

    public string CurrentLogin { get; }

    [ObservableProperty]
    private string _newContactLogin = string.Empty;

    [ObservableProperty]
    private string _messageText = string.Empty;

    [ObservableProperty]
    private string _notifyText = string.Empty;

    public ObservableCollection<ContactItem> Contacts { get; } = new();

    public ObservableCollection<LocalRoomItem> Rooms { get; } = new();

    [ObservableProperty]
    private LocalRoomItem? _selectedRoom;


    [ObservableProperty]
    private bool _isNewRoomOpen;

    [ObservableProperty]
    private string _targetRoomLogin = string.Empty;

    [ObservableProperty]
    private CipherAlgorithm _selectedCipher = CipherAlgorithm.RC5;

    [ObservableProperty]
    private CryptMode _selectedMode = CryptMode.CBC;

    [ObservableProperty]
    private PaddingMode _selectedPadding = PaddingMode.Pkcs7;

    public CipherAlgorithm[] AvailableCiphers { get; } = Enum.GetValues<CipherAlgorithm>();
    public CryptMode[] AvailableModes { get; } = Enum.GetValues<CryptMode>();
    public PaddingMode[] AvailablePaddings { get; } = Enum.GetValues<PaddingMode>();


    public WorkspaceViewModel(MessengerApiService apiService, string username, Action onLogout)
    {
        _apiService = apiService;
        CurrentLogin = username;
        _onLogout = onLogout;

        _ = UpdateMessagesList();
        _ = InitializeAndListenAsync(_streamCts.Token);
    }

    private void ShowNotification(string message)
    {
        NotifyText = message;
    }

    private async Task UpdateMessagesList()
    {
        await _apiService.GetAcceptedRoomsAsync();

        var rooms = await _apiService.GetLocalRoomsAsync();

        foreach (var room in rooms)
        {
            Rooms.Add(new LocalRoomItem
            {
                Id = room.Id,
                Login = room.Login,
                CipherAlgorithm = room.CipherAlgorithm,
                CryptMode = room.CryptMode,
                PaddingMode = room.PaddingMode,
                Status = room.Status,
            });
        }
    }

    private async Task InitializeAndListenAsync(CancellationToken ct)
    {
        await LoadContactsAsync();
        try
        {
            await foreach (var contactEvent in _apiService.SubscribeOnContactEventsAsync(ct))
            {
                await HandleContactEvent(contactEvent);
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            await LogoutAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowNotification($"Failed to listen contact events: {ex.Message}");
        }
    }

    private async Task LoadContactsAsync()
    {
        try
        {
            var response = await _apiService.GetContactsAsync();

            Contacts.Clear();

            foreach (var contact in response.Contacts_)
            {
                Contacts.Add(new ContactItem
                {
                    Login = contact.Login,
                    Status = (ContactStatus)contact.Status
                });
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            await LogoutAsync();
        }
        catch (RpcException ex)
        {
            ShowNotification($"Failed to connect to the server (error {ex.StatusCode})");
        }
        catch (Exception ex)
        {
            ShowNotification($"Unexpected error: {ex.Message}");
        }
    }

    private async Task HandleContactEvent(ContactEvent ev)
    {
        switch (ev.EventCase)
        {
            case ContactEvent.EventOneofCase.Request:
                var incomingLogin = ev.Request.Login;
                var incomeContact = Contacts.FirstOrDefault(c => c.Login == incomingLogin);

                if (incomeContact is not null)
                {
                    incomeContact.Status = ContactStatus.Incoming;
                }
                else
                {
                    Contacts.Add(new ContactItem
                    {
                        Login = incomingLogin,
                        Status = ContactStatus.Incoming
                    });
                }
                break;

            case ContactEvent.EventOneofCase.Accept:
                var responderLogin = ev.Accept.Login;
                var targetContact = Contacts.FirstOrDefault(c => c.Login == responderLogin);

                if (ev.Accept.Accept)
                {
                    if (targetContact is not null)
                    {
                        targetContact.Status = ContactStatus.Active;
                    }
                    else
                    {
                        Contacts.Add(new ContactItem
                        {
                            Login = responderLogin,
                            Status = ContactStatus.Active
                        });
                    }
                }
                else
                {
                    if (targetContact is not null)
                    {
                        targetContact.Status = ContactStatus.OutRejected;
                    }
                    else
                    {
                        Contacts.Add(new ContactItem
                        {
                            Login = responderLogin,
                            Status = ContactStatus.OutRejected
                        });
                    }
                }
                break;

            case ContactEvent.EventOneofCase.Deleted:
                var deletedLogin = ev.Deleted.Login;
                var deletedContact = Contacts.FirstOrDefault(c => c.Login == deletedLogin);
                if (deletedContact is not null)
                {
                    if (deletedContact.Status == ContactStatus.Active)
                    {
                        ShowNotification($"{deletedLogin} delete your contact");
                    }
                    Contacts.Remove(deletedContact);
                }
                break;

            case ContactEvent.EventOneofCase.NewRoomRequest:
                {
                    var request = ev.NewRoomRequest;

                    try
                    {
                        var response = await _apiService.SendRoomAcceptRequestAsync(request);

                        if (!response.Success)
                        {
                            ShowNotification(response.Message);
                            return;
                        }

                        Rooms.Add(new LocalRoomItem
                        {
                            Id = Guid.Parse(request.RoomId),
                            Login = request.Login,
                            CipherAlgorithm = (CipherAlgorithm)request.CipherAlgo,
                            CryptMode = (CryptMode)request.CipherMode,
                            PaddingMode = (PaddingMode)request.PaddingMode,
                            Status = LocalRoomStatus.Ready,
                        });
                    }
                    catch (RpcException ex)
                    {
                        ShowNotification($"Failed to connect to the server (error {ex.StatusCode})");
                    }
                    catch (Exception ex)
                    {
                        ShowNotification($"Unexpected error: {ex.Message}");
                    }
                }
                break;

            case ContactEvent.EventOneofCase.NewRoomAccept:
                try
                {
                    var handled = await _apiService.HandleRoomAcceptAsync(ev.NewRoomAccept);
                    if (handled && Guid.TryParse(ev.NewRoomAccept.RoomId, out var acceptedRoomId))
                    {
                        var room = Rooms.FirstOrDefault(r => r.Id == acceptedRoomId);
                        if (room is not null)
                        {
                            room.Status = LocalRoomStatus.Ready;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ShowNotification($"Unexpected error: {ex.Message}");
                }
                break;
        }
    }

    [RelayCommand]
    private async Task AddContactAsync()
    {
        if (string.IsNullOrWhiteSpace(NewContactLogin)) return;
        var userlogin = NewContactLogin.Trim();
        try
        {
            var response = await _apiService.SendContactRequestAsync(userlogin);
            if (response.Success)
            {
                Contacts.Add(new ContactItem { Login = userlogin, Status = ContactStatus.Outgoing });
                NewContactLogin = string.Empty;
            }
            else
            {
                ShowNotification(response.Message);
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            await LogoutAsync();
        }
        catch (RpcException ex)
        {
            ShowNotification($"Failed to connect to the server (error {ex.StatusCode})");
        }
        catch (Exception ex)
        {
            ShowNotification($"Unexpected error: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task AcceptContact(ContactItem contact)
    {
        try
        {
            var response = await _apiService.SendContactAcceptAsync(contact.Login, true);
            if (response.Success)
            {
                contact.Status = ContactStatus.Active;
            }
            else
            {
                Contacts.Remove(contact);
                ShowNotification("The contact likely canceled the request.");
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            await LogoutAsync();
        }
        catch (RpcException ex)
        {
            ShowNotification($"Failed to connect to the server (error {ex.StatusCode})");
        }
        catch (Exception ex)
        {
            ShowNotification($"Unexpected error: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task RejectOrRemoveContact(ContactItem contact)
    {
        try
        {
            if (contact.IsIncoming)
            {
                var response = await _apiService.SendContactAcceptAsync(contact.Login, false);
                if (response.Success)
                {
                    contact.Status = ContactStatus.InRejected;
                }
            }
            else if (contact.IsActive || contact.IsOutgoing || contact.IsInRejected)
            {
                var response = await _apiService.SendContactDeleteAsync(contact.Login);
                if (response.Success)
                {
                    Contacts.Remove(contact);
                }
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            await LogoutAsync();
        }
        catch (RpcException ex)
        {
            ShowNotification($"Failed to connect to the server (error {ex.StatusCode})");
        }
        catch (Exception ex)
        {
            ShowNotification($"Unexpected error: {ex.Message}");
        }
    }


    [RelayCommand]
    private void OpenNewRoom(ContactItem contact)
    {
        TargetRoomLogin = contact.Login;
        IsNewRoomOpen = true;
    }

    [RelayCommand]
    private void CloseNewRoom()
    {
        IsNewRoomOpen = false;
    }

    [RelayCommand]
    private async Task NewRoomAsync()
    {
        if (string.IsNullOrWhiteSpace(TargetRoomLogin)) return;

        try
        {
            var newRoom = await _apiService.SendNewRoomRequestAsync(
                TargetRoomLogin,
                SelectedCipher,
                SelectedMode,
                SelectedPadding);

            Rooms.Add(new LocalRoomItem
            {
                Id = newRoom.Id,
                Login = newRoom.Login,
                CipherAlgorithm = newRoom.CipherAlgorithm,
                CryptMode = newRoom.CryptMode,
                PaddingMode = newRoom.PaddingMode,
                Status = newRoom.Status
            });

            IsNewRoomOpen = false;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
        {
            await LogoutAsync();
        }
        catch (RpcException ex)
        {
            ShowNotification($"Server error: {ex.StatusCode}");
        }
        catch (Exception ex)
        {
            ShowNotification($"Failed to add new room: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task LogoutAsync()
    {
        Dispose();
        await _apiService.LogoutAsync();
        _onLogout();
    }

    public void Dispose()
    {
        if (!_streamCts.IsCancellationRequested)
        {
            _streamCts.Cancel();
            _streamCts.Dispose();
        }
    }
}