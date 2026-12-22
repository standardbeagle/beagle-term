using BeagleTerm.Utilities;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// Points this process's temp-fallback socket namespace at a new private temp directory until disposed. Discovery, a
/// stop and a bind then find only what the test made. Changes the environment, so only for a class in a serial
/// collection (test-hygiene R1).
/// </summary>
internal sealed class PrivateTempNamespace : IDisposable
{
    private static readonly string[] Variables =
        ["TMPDIR", "TMP", "UID", "XDG_RUNTIME_DIR", "BEAGLE_RUNTIME_DIR", BeagleTermPaths.InstanceVariable];

    private readonly Dictionary<string, string?> _prior = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    /// <summary>The temp directory: short, because socket paths under it must fit sun_path.</summary>
    public string Temp { get; }

    public PrivateTempNamespace()
    {
        Temp = Path.Combine(Path.GetTempPath(), "bn" + Guid.NewGuid().ToString("N")[..8]);
        if (!PrivateDirectory.TryEnsure(Temp)) throw new IOException($"{Temp} cannot be made private");
        foreach (var v in Variables) Environment.SetEnvironmentVariable(v, null);
        Environment.SetEnvironmentVariable("TMPDIR", Temp);
        Environment.SetEnvironmentVariable("TMP", Temp); // what Windows reads
        if (!SocketPathBuilder.Build("local-server").StartsWith(Temp, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("the socket namespace is not the test's own");
    }

    public void Dispose()
    {
        SocketPathBuilder.ForgetDonorForTests();
        foreach (var (k, v) in _prior) Environment.SetEnvironmentVariable(k, v);
        try { Directory.Delete(Temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
