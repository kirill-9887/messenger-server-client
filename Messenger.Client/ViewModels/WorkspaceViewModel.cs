using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using Messenger.Client.Entities;
using Messenger.Client.Models;
using Messenger.Client.Services;
using Messenger.Core.Cryptography.Enums;
using Messenger.ServiceContracts;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Messenger.Client.ViewModels;

public partial class WorkspaceViewModel : ViewModelBase, IDisposable
{
    private readonly MessengerApiService _apiService;
    private readonly FilePickerService _filePicker;

    private readonly Action _onLogout;

    private readonly CancellationTokenSource _streamCts = new();

    public string CurrentLogin { get; }

    [ObservableProperty]
    private string? _newContactLogin;

    [ObservableProperty]
    private string? _messageText;

    [ObservableProperty]
    private string? _notifyText;

    public ObservableCollection<ContactItem> Contacts { get; } = new();

    public ObservableCollection<LocalRoomItem> Rooms { get; } = new();

    [ObservableProperty]
    private LocalRoomItem? _selectedRoom;

    [ObservableProperty]
    private bool _isNewRoomOpen;

    [ObservableProperty]
    private string _targetRoomLogin = string.Empty;

    [ObservableProperty]
    private CipherAlgorithm _selectedAlgorithm = CipherAlgorithm.RC5_32_12;

    [ObservableProperty]
    private IReadOnlyList<int> _availableKeySizes = CipherAlgorithm.RC5_32_12.GetAvailableKeySizesBits();

    [ObservableProperty]
    private int _selectedKeySizeBits = 128;

    [ObservableProperty]
    private CryptMode _selectedMode = CryptMode.CTR;

    [ObservableProperty]
    private PaddMode _selectedPadding = PaddMode.Pkcs7;

    public CipherAlgorithm[] AvailableCiphers { get; } = Enum.GetValues<CipherAlgorithm>();
    public CryptMode[] AvailableModes { get; } = Enum.GetValues<CryptMode>();
    public PaddMode[] AvailablePaddings { get; } = Enum.GetValues<PaddMode>();

    private CancellationTokenSource? _notifyCts;

    public WorkspaceViewModel(MessengerApiService apiService, FilePickerService filePicker,
        string username, Action onLogout)
    {
        _apiService = apiService;
        _filePicker = filePicker;
        CurrentLogin = username;
        _onLogout = onLogout;

        _ = StartupAsync(_streamCts.Token);
    }

    private async Task StartupAsync(CancellationToken ct)
    {
        await UpdateRoomsListAsync(ct);
        await InitializeAndListenAsync(ct);
    }

    private async void ShowNotification(string message, int durationMs = 10000)
    {
        if (_disposed) return;

        try
        {
            _notifyCts?.Cancel();
            _notifyCts?.Dispose();
            _notifyCts = CancellationTokenSource.CreateLinkedTokenSource(_streamCts.Token);

            var token = _notifyCts.Token;
            NotifyText = message;

            await Task.Delay(durationMs, token);
            NotifyText = null;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    partial void OnSelectedAlgorithmChanged(CipherAlgorithm value)
    {
        AvailableKeySizes = value.GetAvailableKeySizesBits();
        if (!AvailableKeySizes.Contains(SelectedKeySizeBits))
        {
            SelectedKeySizeBits = AvailableKeySizes.Contains(128) ? 128 : AvailableKeySizes[0];
        }
    }

    private async Task UpdateRoomsListAsync(CancellationToken ct)
    {
        try
        {
            await _apiService.GetAcceptedRoomsAsync(ct);

            var rooms = await _apiService.GetLocalRoomsAsync(ct);

            foreach (var room in rooms)
            {
                Rooms.Add(new LocalRoomItem
                {
                    Id = room.Id,
                    Login = room.Login,
                    CipherAlgorithm = room.CipherAlgorithm,
                    KeySize = room.KeySize,
                    CryptMode = room.CryptMode,
                    PaddingMode = room.PaddingMode,
                    Status = room.Status,
                });
            }
        }
        catch (OperationCanceledException) { }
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

    private async Task InitializeAndListenAsync(CancellationToken ct = default)
    {
        await LoadContactsAsync(ct);
        try
        {
            await foreach (var contactEvent in _apiService.SubscribeOnContactEventsAsync(ct))
            {
                await HandleContactEvent(contactEvent, ct);
            }
        }
        catch (OperationCanceledException) { }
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
            ShowNotification($"Failed to listen contact events: {ex.Message}");
        }
    }

    private async Task LoadContactsAsync(CancellationToken ct = default)
    {
        try
        {
            var response = await _apiService.GetContactsAsync(ct);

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
        catch (OperationCanceledException) { }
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

    private async Task HandleContactEvent(ContactEvent ev, CancellationToken ct = default)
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
                        var response = await _apiService.SendRoomAcceptRequestAsync(request, ct);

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
                            KeySize = request.KeySize,
                            CryptMode = (CryptMode)request.CipherMode,
                            PaddingMode = (PaddMode)request.PaddingMode,
                            Status = LocalRoomStatus.Ready,
                        });
                    }
                    catch (OperationCanceledException) { }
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
                break;

            case ContactEvent.EventOneofCase.NewRoomAccept:
                try
                {
                    var handled = await _apiService.HandleRoomAcceptAsync(ev.NewRoomAccept, ct);
                    if (handled && Guid.TryParse(ev.NewRoomAccept.RoomId, out var acceptedRoomId))
                    {
                        var room = Rooms.FirstOrDefault(r => r.Id == acceptedRoomId);
                        room?.Status = LocalRoomStatus.Ready;
                    }
                }
                catch (OperationCanceledException) { }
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
                break;

            case ContactEvent.EventOneofCase.RoomWasClosed:
                try
                {
                    var roomId = Guid.Parse(ev.RoomWasClosed.RoomId);
                    await _apiService.MarkRoomClosedAsync(roomId, clearKey: false, ct);
                    var roomItem = Rooms.FirstOrDefault(r => r.Id == roomId);
                    roomItem?.Status = LocalRoomStatus.Closed;
                }
                catch { }
                break;
        }
    }

    [RelayCommand]
    private async Task AddContactAsync(CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _streamCts.Token);

        if (string.IsNullOrWhiteSpace(NewContactLogin)) return;
        var userlogin = NewContactLogin.Trim();
        try
        {
            var response = await _apiService.SendContactRequestAsync(userlogin, linkedCts.Token);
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
        catch (OperationCanceledException) { }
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
    private async Task AcceptContact(ContactItem contact, CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _streamCts.Token);

        try
        {
            var response = await _apiService.SendContactAcceptAsync(contact.Login, true, linkedCts.Token);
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
        catch (OperationCanceledException) { }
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
    private async Task RejectOrRemoveContact(ContactItem contact, CancellationToken ct = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _streamCts.Token);

        try
        {
            if (contact.IsIncoming)
            {
                var response = await _apiService.SendContactAcceptAsync(contact.Login, false, linkedCts.Token);
                if (response.Success)
                {
                    contact.Status = ContactStatus.InRejected;
                }
            }
            else if (contact.IsActive || contact.IsOutgoing || contact.IsInRejected)
            {
                var response = await _apiService.SendContactDeleteAsync(contact.Login, linkedCts.Token);
                if (response.Success)
                {
                    Contacts.Remove(contact);
                }
            }
        }
        catch (OperationCanceledException) { }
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
        TargetRoomLogin = string.Empty;
        IsNewRoomOpen = false;
    }

    [RelayCommand]
    private async Task NewRoomAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(TargetRoomLogin)) return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _streamCts.Token);

        try
        {
            var newRoom = await _apiService.SendNewRoomRequestAsync(
                TargetRoomLogin,
                SelectedAlgorithm,
                SelectedKeySizeBits / 8,
                SelectedMode,
                SelectedPadding,
                linkedCts.Token);

            Rooms.Add(new LocalRoomItem
            {
                Id = newRoom.Id,
                Login = newRoom.Login,
                CipherAlgorithm = newRoom.CipherAlgorithm,
                KeySize = newRoom.KeySize,
                CryptMode = newRoom.CryptMode,
                PaddingMode = newRoom.PaddingMode,
                Status = newRoom.Status
            });

            IsNewRoomOpen = false;
        }
        catch (OperationCanceledException) { }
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

    private RoomViewModel? _currentRoom;
    public RoomViewModel? CurrentRoom
    {
        get => _currentRoom;
        set
        {
            _currentRoom?.Dispose();
            SetProperty(ref _currentRoom, value);
        }
    }

    partial void OnSelectedRoomChanged(LocalRoomItem? value)
    {
        if (value is null)
        {
            CurrentRoom = null;
            return;
        }

        if (value.Status == LocalRoomStatus.Pending)
        {
            ShowNotification("Waiting for the other user to accept the room");
            CurrentRoom = null;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => SelectedRoom = null);
            return;
        }

        CurrentRoom = new RoomViewModel(
            value,
            _apiService,
             _filePicker,
            ShowNotification,
            disconnectedRoom =>
            {
                if (SelectedRoom == disconnectedRoom)
                    SelectedRoom = null;
            },
            closedRoom =>
            {
                Rooms.Remove(closedRoom);
                if (SelectedRoom == closedRoom)
                    SelectedRoom = null;
            });
    }

    private bool _disposed;

    [RelayCommand]
    private async Task LogoutAsync()
    {
        if (_disposed) return;
        Dispose();
        try
        {
            await _apiService.LogoutAsync();
        }
        catch { }
        _onLogout();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _streamCts.Cancel();
        _streamCts.Dispose();

        _notifyCts?.Cancel();
        _notifyCts?.Dispose();

        CurrentRoom?.Dispose();
    }
}