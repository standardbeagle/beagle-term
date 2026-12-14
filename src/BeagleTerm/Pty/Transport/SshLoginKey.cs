using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// "Set up key login": this computer's SSH key, <c>~/.ssh/id_ed25519</c>, and the one line that
/// puts its public half in a host's <c>~/.ssh/authorized_keys</c>.
/// <para>
/// Nothing here runs unasked. The Connection Doctor offers each step as its own button, and each
/// button says what it writes: creating the key writes two NEW files in <c>~/.ssh</c> and never
/// replaces one; adding it appends one line to the host's <c>authorized_keys</c> (after a password
/// login the person answers) and never rewrites the file or changes what is already there.
/// </para>
/// </summary>
internal static partial class SshLoginKey
{
    /// <summary>
    /// Test only, like <c>BEAGLETERM_SSH_CONFIG</c>: the key's path, so E2E runs against
    /// <c>tests/playwright/.ssh-test-state</c> and never the user's own <c>~/.ssh</c>. When set, a
    /// login that names no key of its own offers this one (<see cref="SshSettingsBuilder"/>).
    /// </summary>
    internal const string TestKeyEnvironmentVariable = "BEAGLETERM_SSH_LOGIN_KEY";

    public static string PrivateKeyPath =>
        Environment.GetEnvironmentVariable(TestKeyEnvironmentVariable) is { Length: > 0 } test
            ? Path.GetFullPath(test)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "id_ed25519");

    public static string PublicKeyPath => PrivateKeyPath + ".pub";

    /// <summary>The path as a person reads it: <c>~/.ssh/id_ed25519</c> under the home directory.</summary>
    public static string Display(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? "~/" + path[(home.Length + 1)..].Replace(Path.DirectorySeparatorChar, '/')
            : path;
    }

    /// <summary>Either half exists: a key is there, and creating one would replace it — never done.</summary>
    public static bool AnyExists(string privatePath) => File.Exists(privatePath) || File.Exists(privatePath + ".pub");

    [GeneratedRegex(@"^ssh-ed25519 [A-Za-z0-9+/]+={0,2}( [A-Za-z0-9@._-]{1,128})?\z")]
    private static partial Regex Ed25519PublicLine();

    /// <summary>The public key line, if <paramref name="privatePath"/>'s <c>.pub</c> is an ed25519 key this can put in a script.</summary>
    public static string? ReadPublicKey(string privatePath)
    {
        try
        {
            var pub = privatePath + ".pub";
            if (!File.Exists(pub) || new FileInfo(pub).Length > 4096) return null;
            var line = File.ReadAllText(pub).Trim();
            return Ed25519PublicLine().IsMatch(line) ? line : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>OpenSSH's fingerprint of a public key line: <c>SHA256:…</c>, unpadded base64.</summary>
    public static string Fingerprint(string publicKeyLine)
    {
        var blob = Convert.FromBase64String(publicKeyLine.Split(' ')[1]);
        return "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
    }

    /// <summary>The comment a new key carries: <c>user@machine</c>, folded to what the line allows.</summary>
    public static string DefaultComment()
    {
        var raw = $"{Environment.UserName}@{Environment.MachineName}".ToLowerInvariant();
        var safe = new string(raw.Select(c => char.IsAsciiLetterOrDigit(c) || c is '@' or '.' or '_' or '-' ? c : '-').ToArray());
        return safe.Length > 128 ? safe[..128] : safe;
    }

    /// <summary>
    /// Creates an ed25519 key with no passphrase at <paramref name="privatePath"/> (and <c>.pub</c>),
    /// readable only by this user. Refuses when either file exists — an existing key is the person's,
    /// and replacing it could lock them out of every host it opens. Both files are written beside
    /// their final names and moved into place only once complete; a failure leaves neither.
    /// Returns the public key line.
    /// </summary>
    public static string Create(string privatePath, string comment)
    {
        if (AnyExists(privatePath))
            throw new InvalidOperationException("A key already exists there; it was left as it is.");

        var dir = Path.GetDirectoryName(privatePath)!;
        if (!Directory.Exists(dir))
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
            else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        var publicKey = ((Ed25519PublicKeyParameters)pair.Public).GetEncoded();
        var seed = ((Ed25519PrivateKeyParameters)pair.Private).GetEncoded();
        try
        {
            var publicLine = PublicKeyLine(publicKey, comment);
            var privateText = OpenSshPrivateKey(publicKey, seed, comment);

            var stamp = Guid.NewGuid().ToString("N")[..8];
            var privateTemp = $"{privatePath}.{stamp}.tmp";
            var publicTemp = $"{privatePath}.pub.{stamp}.tmp";
            try
            {
                WriteOwnerOnly(privateTemp, privateText);
                WriteOwnerOnly(publicTemp, publicLine + "\n");
                File.Move(privateTemp, privatePath, overwrite: false);
                try
                {
                    File.Move(publicTemp, privatePath + ".pub", overwrite: false);
                }
                catch
                {
                    File.Delete(privatePath);
                    throw;
                }
            }
            finally
            {
                TryDelete(privateTemp);
                TryDelete(publicTemp);
            }
            return publicLine;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    private static void WriteOwnerOnly(string path, string text)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        var bytes = Encoding.ASCII.GetBytes(text);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal static string PublicKeyLine(byte[] publicKey, string comment)
    {
        var blob = new SshWriter();
        blob.String("ssh-ed25519"u8);
        blob.String(publicKey);
        return $"ssh-ed25519 {Convert.ToBase64String(blob.ToArray())} {comment}";
    }

    /// <summary>The <c>openssh-key-v1</c> format, unencrypted (PROTOCOL.key in OpenSSH).</summary>
    internal static string OpenSshPrivateKey(byte[] publicKey, byte[] seed, string comment)
    {
        var publicBlob = new SshWriter();
        publicBlob.String("ssh-ed25519"u8);
        publicBlob.String(publicKey);

        var check = RandomNumberGenerator.GetInt32(int.MaxValue);
        var secret = new byte[64];
        seed.CopyTo(secret, 0);
        publicKey.CopyTo(secret, 32);
        var block = new SshWriter();
        block.UInt32((uint)check);
        block.UInt32((uint)check);
        block.String("ssh-ed25519"u8);
        block.String(publicKey);
        block.String(secret);
        block.String(Encoding.UTF8.GetBytes(comment));
        for (byte pad = 1; block.Length % 8 != 0; pad++) block.Byte(pad);
        CryptographicOperations.ZeroMemory(secret);

        var file = new SshWriter();
        file.Raw("openssh-key-v1\0"u8);
        file.String("none"u8);
        file.String("none"u8);
        file.String([]);
        file.UInt32(1);
        file.String(publicBlob.ToArray());
        var blockBytes = block.ToArray();
        file.String(blockBytes);
        CryptographicOperations.ZeroMemory(blockBytes);

        var bytes = file.ToArray();
        var b64 = Convert.ToBase64String(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        var text = new StringBuilder("-----BEGIN OPENSSH PRIVATE KEY-----\n");
        for (var i = 0; i < b64.Length; i += 70) text.Append(b64.AsSpan(i, Math.Min(70, b64.Length - i))).Append('\n');
        text.Append("-----END OPENSSH PRIVATE KEY-----\n");
        return text.ToString();
    }

    /// <summary>
    /// The host side: append <paramref name="publicKeyLine"/> to <c>~/.ssh/authorized_keys</c>
    /// unless that exact line is there. Creates <c>~/.ssh</c> (700) and the file (600) only when
    /// missing; an existing directory or file keeps its permissions and every line it had. Echoes
    /// ADDED or PRESENT.
    /// </summary>
    public static string InstallScript(string publicKeyLine)
    {
        if (!Ed25519PublicLine().IsMatch(publicKeyLine))
            throw new ArgumentException("not an ed25519 public key line", nameof(publicKeyLine));
        // The line is base64 and [A-Za-z0-9@._-] only (the regex), so single quotes hold it as is.
        return "set -e; umask 077; cd \"$HOME\"; " +
               "[ -d .ssh ] || mkdir .ssh; " +
               "[ -f .ssh/authorized_keys ] || : > .ssh/authorized_keys; " +
               $"if grep -qxF '{publicKeyLine}' .ssh/authorized_keys; then echo PRESENT; else " +
               "if [ -s .ssh/authorized_keys ] && [ -n \"$(tail -c1 .ssh/authorized_keys)\" ]; then echo >> .ssh/authorized_keys; fi; " +
               $"printf '%s\\n' '{publicKeyLine}' >> .ssh/authorized_keys; echo ADDED; fi";
    }

    private sealed class SshWriter
    {
        private readonly MemoryStream _stream = new();
        public long Length => _stream.Length;
        public void Raw(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);
        public void Byte(byte b) => _stream.WriteByte(b);

        public void UInt32(uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
            _stream.Write(buffer);
        }

        public void String(ReadOnlySpan<byte> bytes)
        {
            UInt32((uint)bytes.Length);
            _stream.Write(bytes);
        }

        public byte[] ToArray() => _stream.ToArray();
    }
}
