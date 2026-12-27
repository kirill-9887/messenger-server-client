using Messenger.Core.Cryptography.Implementations.RC5;
using Messenger.Core.Cryptography.Implementations.Serpent;
using Messenger.Core.Cryptography.Interfaces;

Console.OutputEncoding = System.Text.Encoding.UTF8;

using (var serpent128 = new Serpent())
{
    RunTest(
        name: "1) Serpent-128 (NESSIE Vector #0)",
        cipher: serpent128,
        key: Convert.FromHexString("80000000000000000000000000000000"),
        plaintext: Convert.FromHexString("00000000000000000000000000000000"),
        expectedCiphertext: Convert.FromHexString("264E5481EFF42A4606ABDA06C0BFDA3D")
    );
}

using (var serpent256 = new Serpent())
{
    RunTest(
        name: "2) Serpent-256 (NESSIE Vector #0)",
        cipher: serpent256,
        key: Convert.FromHexString("8000000000000000000000000000000000000000000000000000000000000000"),
        plaintext: Convert.FromHexString("00000000000000000000000000000000"),
        expectedCiphertext: Convert.FromHexString("A223AA1288463C0E2BE38EBD825616C0")
    );
}

using (var rc5Zero = new RC5(wordSize: 32, rounds: 12))
{
    RunTest(
        name: "3) RC5-32/12/16 (RFC 2040 — Zero Vector)",
        cipher: rc5Zero,
        key: Convert.FromHexString("00000000000000000000000000000000"),
        plaintext: Convert.FromHexString("0000000000000000"),
        expectedCiphertext: Convert.FromHexString("21A5DBEE154B8F6D")
    );
}

using (var rc5Standard = new RC5(wordSize: 32, rounds: 12))
{
    RunTest(
        name: "4) RC5-32/12/16 (RFC 2040 — Standard Vector)",
        cipher: rc5Standard,
        key: Convert.FromHexString("915F4619BE41B2516355A50110A9CE91"),
        plaintext: Convert.FromHexString("21A5DBEE154B8F6D"),
        expectedCiphertext: Convert.FromHexString("F7C013AC5B2B8952")
    );
}


static void RunTest(
    string name,
    ICipher cipher,
    byte[] key,
    byte[] plaintext,
    byte[] expectedCiphertext)
{
    Console.WriteLine($"{name}");

    cipher.GenerateRoundKeys(key);

    var actualCiphertext = new byte[cipher.BlockBytes];
    var decryptedPlaintext = new byte[cipher.BlockBytes];

    cipher.EncryptBlock(plaintext, actualCiphertext);
    cipher.DecryptBlock(actualCiphertext, decryptedPlaintext);

    bool encryptMatch = actualCiphertext.AsSpan().SequenceEqual(expectedCiphertext);
    bool decryptMatch = decryptedPlaintext.AsSpan().SequenceEqual(plaintext);

    Console.WriteLine($"Ключ (Hex):        {Convert.ToHexString(key)}");
    Console.WriteLine($"Открытый текст:    {Convert.ToHexString(plaintext)}");
    Console.WriteLine($"Ожидаемый шифр:    {Convert.ToHexString(expectedCiphertext)}");
    Console.WriteLine($"Полученный шифр:   {Convert.ToHexString(actualCiphertext)}");
    Console.WriteLine($"Расшифровка:       {Convert.ToHexString(decryptedPlaintext)}");
    Console.WriteLine($"Результат:         {(encryptMatch && decryptMatch ? "УСПЕХ (совпадает с эталоном)" : "ОШИБКА")}\n");
}