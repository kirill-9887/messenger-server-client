using CommunityToolkit.Mvvm.ComponentModel;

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