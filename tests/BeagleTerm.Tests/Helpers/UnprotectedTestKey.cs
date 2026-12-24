using BeagleTerm.Secrets;

namespace BeagleTerm.Tests.Helpers;

/// <summary>Says it is the operating system's protection and keeps the key as it is: for tests on a system without one.</summary>
internal sealed class UnprotectedTestKey : ISecretKeyProtector
{
    public string Kind => "test";
    public bool IsOsProtected { get; init; } = true;
    public bool Fails { get; set; }

    public byte[] LoadOrCreateKey(string directory)
    {
        if (Fails) throw new System.Security.Cryptography.CryptographicException("no key");
        var path = Path.Combine(directory, "test.key");
        if (!File.Exists(path)) File.WriteAllBytes(path, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        return File.ReadAllBytes(path);
    }
}
