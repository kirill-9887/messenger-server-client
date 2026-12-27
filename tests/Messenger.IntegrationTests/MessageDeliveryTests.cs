using Google.Protobuf;
using Messenger.Client.Services;
using Messenger.Core.Cryptography.Enums;
using Messenger.Core.Cryptography.Implementations;
using Messenger.ServiceContracts;
using Shouldly;
using System.Text;
using Xunit;

namespace Messenger.IntegrationTests;

public sealed class MessageDeliveryTests(IntegrationTestFixture fixture)
    : IClassFixture<IntegrationTestFixture>, IAsyncLifetime
{
    private MessengerApiService _clientA = null!;
    private MessengerApiService _clientB = null!;
    private string _loginA = null!;
    private string _loginB = null!;

    public async Task InitializeAsync()
    {
        _clientA = fixture.CreateMessengerClient();
        _clientB = fixture.CreateMessengerClient();
        _loginA = $"user_a_{Guid.NewGuid():N}"[..20];
        _loginB = $"user_b_{Guid.NewGuid():N}"[..20];

        const string password = "test-password";
        (await _clientA.RegisterAsync(_loginA, password)).Success.ShouldBeTrue();
        (await _clientA.LoginAsync(_loginA, password)).Success.ShouldBeTrue();
        (await _clientB.RegisterAsync(_loginB, password)).Success.ShouldBeTrue();
        (await _clientB.LoginAsync(_loginB, password)).Success.ShouldBeTrue();

        (await _clientA.SendContactRequestAsync(_loginB)).Success.ShouldBeTrue();
        (await _clientB.SendContactAcceptAsync(_loginA, true)).Success.ShouldBeTrue();
    }

    public Task DisposeAsync()
    {
        _clientA.Dispose();
        _clientB.Dispose();
        return Task.CompletedTask;
    }

    [Theory(Timeout = 60_000)]
    [InlineData(CipherAlgorithm.RC5_32_16, 16, CryptMode.CBC, PaddMode.Pkcs7)]
    [InlineData(CipherAlgorithm.Serpent, 32, CryptMode.CTR, PaddMode.AnsiX923)]
    public async Task SendMessage_DeliversEncryptedTextToOtherClientInActiveRoom(
        CipherAlgorithm algo, int keySizeBytes, CryptMode mode, PaddMode padding)
    {
        var room = await _clientA.SendNewRoomRequestAsync(_loginB, algo, keySizeBytes, mode, padding);

        await using var events = _clientB.SubscribeOnContactEventsAsync().GetAsyncEnumerator();
        (await events.MoveNextAsync()).ShouldBeTrue();
        (await _clientB.SendRoomAcceptRequestAsync(events.Current.NewRoomRequest)).Success.ShouldBeTrue();

        await _clientA.GetAcceptedRoomsAsync();

        const string originalText = "Test message.";
        var plaintext = Encoding.UTF8.GetBytes(originalText);

        using var cipherA = (await _clientA.LoadCipher(room.Id)).ShouldNotBeNull();
        var encryptor = new SymmetricEncryptor(cipherA, mode, padding, null);
        var ciphertext = encryptor.EncryptBytes(plaintext);

        var sendStatus = await _clientA.SendMessageAsync(new Message
        {
            RoomId = room.Id.ToString(),
            Iv = ByteString.CopyFrom(encryptor.IV ?? []),
            TextMsg = new TextMessage
            {
                Text = ByteString.CopyFrom(ciphertext),
                OriginalSize = plaintext.Length
            }
        });
        sendStatus.Success.ShouldBeTrue(sendStatus.Message);

        await using var messages = _clientB.SubscribeOnMessagesAsync(room.Id, _ => Task.CompletedTask).GetAsyncEnumerator();
        (await messages.MoveNextAsync()).ShouldBeTrue();

        var (received, ackAsync) = messages.Current;
        received.TextMsg.Text.ShouldBe(ByteString.CopyFrom(ciphertext));

        using var cipherB = (await _clientB.LoadCipher(room.Id)).ShouldNotBeNull();
        var decrypted = _clientB.DecryptTextMessage(
            room.Id, cipherB, mode, padding,
            received.Iv.ToByteArray(), received.TextMsg.Text.ToByteArray(), received.TextMsg.OriginalSize);

        Encoding.UTF8.GetString(decrypted).ShouldBe(originalText);
        await ackAsync(received.DeliveryTag);
    }
}