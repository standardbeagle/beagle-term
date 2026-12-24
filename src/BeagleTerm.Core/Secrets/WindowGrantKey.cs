using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.Secrets;

/// <summary>
/// The key only the user's own window signs with: proof to a machine that a request came from a click in it, and not from
/// a terminal or an agent that says it is the user. The private half is sealed under a key the platform's store keeps
/// (<see cref="SecretKeyProtectors"/>) and never leaves this process; the public half lies beside it as
/// <see cref="PublicFileName"/>, for the setup that installs it on the machines that check it.
/// <para>
/// A key that cannot be opened is an error and is never replaced: the machines know the old public half, so a silent new
/// one would have every click refused with nothing to say why.
/// </para>
/// </summary>
internal sealed class WindowGrantKey : IDisposable
{
    internal const string KeyFileName = "window-grant.key.enc";
    internal const string PublicFileName = "window-grant.pub";
    private const string LockFileName = "window-grant.lock";

    /// <summary>What the checker prepends before it verifies, so a signature made for anything else is not a grant.</summary>
    internal const string Domain = "tman-window-grant-v1\n";

    /// <summary>How long a grant can be used; the checker accepts at most a minute ahead.</summary>
    internal static readonly TimeSpan Life = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(25);   // the holder may ask its key store twice, 10 s each
    private static readonly byte[] AssociatedData = "beagleterm-window-grant-v1"u8.ToArray();

    private readonly string _directory;
    private readonly ISecretKeyProtector _protector;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private ECDsa? _key;

    public WindowGrantKey(string directory, ISecretKeyProtector protector, TimeProvider? clock = null)
    {
        _directory = directory;
        _protector = protector;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The public half: a base64 SubjectPublicKeyInfo, one line. Makes and publishes the key the first time.</summary>
    public string PublicKey()
    {
        lock (_gate)
        {
            var key = Open();
            Publish(key);
            return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        }
    }

    /// <summary>
    /// A grant for one <paramref name="verb"/> on one run of one machine, usable once and for <see cref="Life"/>:
    /// <c>base64url(payload) "." base64url(signature)</c>, ECDSA P-256 over SHA-256. A secret while it lives: never logged.
    /// </summary>
    public string Sign(string verb, string run, string host)
    {
        var payload = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(payload))
        {
            w.WriteStartObject();
            w.WriteString("verb", verb);
            w.WriteString("run", run);
            w.WriteString("host", host);
            w.WriteNumber("exp", (_clock.GetUtcNow() + Life).ToUnixTimeSeconds());
            w.WriteString("nonce", Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(18)));
            w.WriteEndObject();
        }
        byte[] covered = [.. Encoding.ASCII.GetBytes(Domain), .. payload.WrittenSpan];
        lock (_gate)
            return Base64Url.EncodeToString(payload.WrittenSpan) + "." + Base64Url.EncodeToString(Open().SignData(covered, HashAlgorithmName.SHA256));
    }

    public void Dispose()
    {
        lock (_gate) { _key?.Dispose(); _key = null; }
    }

    private ECDsa Open()
    {
        if (_key is not null) return _key;
        BeagleTerm.Utilities.PrivateDirectory.Ensure(_directory);
        // Two windows starting at once would each make a key, and the later write would leave the other signing with one no
        // machine ever gets.
        using var only = HoldLock();
        var wrap = _protector.LoadOrCreateKey(_directory);
        try
        {
            var path = Path.Combine(_directory, KeyFileName);
            ECDsa key;
            if (File.Exists(path))
                key = Unseal(File.ReadAllBytes(path), wrap)
                    ?? throw new CryptographicException("the window's signing key could not be opened");
            else
            {
                key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                SecretKeyProtectors.WriteAtomically(path, Seal(key, wrap));
            }
            // Signing needs no public file; PublicKey, which hands it out, writes it again and says when it cannot.
            try { Publish(key); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return _key = key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrap);
        }
    }

    private void Publish(ECDsa key)
    {
        var path = Path.Combine(_directory, PublicFileName);
        var line = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) + "\n";
        if (!File.Exists(path) || File.ReadAllText(path) != line)
            SecretKeyProtectors.WriteAtomically(path, Encoding.ASCII.GetBytes(line));
    }

    private FileStream HoldLock()
    {
        var path = Path.Combine(_directory, LockFileName);
        var until = Environment.TickCount64 + (long)LockWait.TotalMilliseconds;
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (Environment.TickCount64 < until) { Thread.Sleep(50); }
        }
    }

    private static byte[] Seal(ECDsa key, byte[] wrap)
    {
        var raw = key.ExportPkcs8PrivateKey();
        try
        {
            var sealedBytes = new byte[12 + 16 + raw.Length];
            RandomNumberGenerator.Fill(sealedBytes.AsSpan(0, 12));
            using var gcm = new AesGcm(wrap, 16);
            gcm.Encrypt(sealedBytes.AsSpan(0, 12), raw, sealedBytes.AsSpan(28), sealedBytes.AsSpan(12, 16), AssociatedData);
            return sealedBytes;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    private static ECDsa? Unseal(byte[] sealedBytes, byte[] wrap)
    {
        if (sealedBytes.Length is <= 28 or > 1024) return null;
        var raw = new byte[sealedBytes.Length - 28];
        var key = ECDsa.Create();
        try
        {
            using var gcm = new AesGcm(wrap, 16);
            gcm.Decrypt(sealedBytes.AsSpan(0, 12), sealedBytes.AsSpan(28), sealedBytes.AsSpan(12, 16), raw, AssociatedData);
            key.ImportPkcs8PrivateKey(raw, out _);
            return key;
        }
        // Windows refuses a point that is not on the curve with PlatformNotSupportedException.
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            key.Dispose();
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }
}
