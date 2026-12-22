using CommunityToolkit.Mvvm.ComponentModel;
using Messenger.Client.Entities;
using Messenger.Core.Cryptography.Enums;
using System;

namespace Messenger.Client.Models;

public enum ContactStatus { Active, Incoming, Outgoing, InRejected, OutRejected }

public partial class ContactItem : ObservableObject
{
    public string Login { get; set; } = string.Empty;

    public bool IsActive => Status == ContactStatus.Active;
    public bool IsIncoming => Status == ContactStatus.Incoming;
    public bool IsOutgoing => Status == ContactStatus.Outgoing;
    public bool IsInRejected => Status == ContactStatus.InRejected;
    public bool IsOutRejected => Status == ContactStatus.OutRejected;
    public bool IsNotOutRejected => Status != ContactStatus.OutRejected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsIncoming))]
    [NotifyPropertyChangedFor(nameof(IsOutgoing))]
    [NotifyPropertyChangedFor(nameof(IsInRejected))]
    [NotifyPropertyChangedFor(nameof(IsOutRejected))]
    [NotifyPropertyChangedFor(nameof(IsNotOutRejected))]
    private ContactStatus _status;
}

public partial class LocalRoomItem : ObservableObject
{
    public Guid Id { get; set; }
    public string Login { get; set; } = string.Empty;

    public CipherAlgorithm CipherAlgorithm { get; set; }
    public int KeySize { get; set; }
    public CryptMode CryptMode { get; set; }
    public PaddMode PaddingMode { get; set; }

    public bool IsActive => Status == LocalRoomStatus.Ready;
    public bool IsOutgoing => Status == LocalRoomStatus.Pending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsOutgoing))]
    private LocalRoomStatus _status;

    public string RoomConfig => $"{CipherAlgorithm} | {KeySize * 8} | {CryptMode} | {PaddingMode}";

    [ObservableProperty]
    private bool _isConnected;
}