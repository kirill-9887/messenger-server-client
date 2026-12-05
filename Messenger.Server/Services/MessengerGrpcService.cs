using Messenger.Server.Data;
using Messenger.ServiceContracts;

namespace Messenger.Server.Services;

public class MessengerGrpcService(AppDbContext db) : MessengerService.MessengerServiceBase
{
}