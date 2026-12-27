using Shouldly;
using Xunit;

namespace Messenger.IntegrationTests;

public sealed class AuthTests(IntegrationTestFixture fixture) : IClassFixture<IntegrationTestFixture>
{
    private const string ValidPassword = "ValidPassword123!";

    private static string NewLogin() => $"user_{Guid.NewGuid():N}"[..20];

    [Fact]
    public async Task Register_WithValidCredentials_Succeeds()
    {
        using var client = fixture.CreateMessengerClient();

        var result = await client.RegisterAsync(NewLogin(), ValidPassword);

        result.Success.ShouldBeTrue(result.Message);
    }

    [Fact]
    public async Task Register_WithDuplicateLogin_NotSucceed()
    {
        using var client = fixture.CreateMessengerClient();
        var login = NewLogin();

        (await client.RegisterAsync(login, ValidPassword)).Success.ShouldBeTrue();

        var duplicate = await client.RegisterAsync(login.ToUpperInvariant(), ValidPassword);

        duplicate.Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("invalid-char")]
    [InlineData("user@mail")]
    [InlineData("space space")]
    [InlineData("1234567890_1234567890_1234567890_12")]
    public async Task Register_WithInvalidLogin_NotSucceed(string wrongLogin)
    {
        using var client = fixture.CreateMessengerClient();

        var result = await client.RegisterAsync(wrongLogin, ValidPassword);

        result.Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Register_WithEmptyOrWhitespacePassword_NotSucceed(string wrongPassword)
    {
        using var client = fixture.CreateMessengerClient();

        var result = await client.RegisterAsync(NewLogin(), wrongPassword);

        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task Register_WithTooLongPassword_NotSucceed()
    {
        using var client = fixture.CreateMessengerClient();
        var wrongPassword = new string('a', 129);

        var result = await client.RegisterAsync(NewLogin(), wrongPassword);

        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task Login_WithValidCredentials_ReturnsTokensAndAccountId()
    {
        using var client = fixture.CreateMessengerClient();
        var login = NewLogin();

        await client.RegisterAsync(login, ValidPassword);

        var result = await client.LoginAsync($"  {login.ToUpperInvariant()}  ", ValidPassword);

        result.Success.ShouldBeTrue(result.Message);
        result.AccessToken.ShouldNotBeNullOrWhiteSpace();
        result.RefreshToken.ShouldNotBeNullOrWhiteSpace();
        Guid.TryParse(result.AccountId, out var accountId).ShouldBeTrue();
        accountId.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task Login_WithWrongPassword_NotSucceed()
    {
        using var client = fixture.CreateMessengerClient();
        var login = NewLogin();

        await client.RegisterAsync(login, ValidPassword);

        var result = await client.LoginAsync(login, "WrongPassword");

        result.Success.ShouldBeFalse();
        result.AccessToken.ShouldBeNullOrEmpty();
        result.RefreshToken.ShouldBeNullOrEmpty();
        result.AccountId.ShouldBeNullOrEmpty();
    }

    [Fact]
    public async Task Login_WithNonExistentUser_NotSucceed()
    {
        using var client = fixture.CreateMessengerClient();

        var result = await client.LoginAsync(NewLogin(), ValidPassword);

        result.Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData("", "password")]
    [InlineData("bad!login", "password")]
    [InlineData("valid_login", "")]
    public async Task Login_WithMalformedInput_NotSucceed(string login, string password)
    {
        using var client = fixture.CreateMessengerClient();

        var result = await client.LoginAsync(login, password);

        result.Success.ShouldBeFalse();
    }
}