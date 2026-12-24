using BeagleTerm.Secrets;

namespace BeagleTerm.Tests.Helpers;

/// <summary>Says it is the operating system's protection and keeps the key as it is: for tests on a system without one.</summary>
internal sealed class UnprotectedTestKey : ISecretKeyProtector
{
    public string Kind => "test";
    public bool IsOsProtected { get; init; } = true;
    public bool Fails { get; set; }
    /// <summary>No key is there yet, and this one is about to write one.</summary>
    public Action? BeforeCreating { get; set; }

    public byte[] LoadOrCreateKey(string directory)
    {
        if (Fails) throw new System.Security.Cryptography.CryptographicException("no key");
        var path = Path.Combine(directory, BeagleTerm.SessionServer.Shutdown.RestartScreens.KeyFileName);
        if (!File.Exists(path))
        {
            BeforeCreating?.Invoke();
            File.WriteAllBytes(path, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        }
        return File.ReadAllBytes(path);
    }
}
