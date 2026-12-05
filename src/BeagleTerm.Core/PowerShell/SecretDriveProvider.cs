using System.Collections;
using System.Collections.ObjectModel;
using System.Management.Automation;
using System.Management.Automation.Provider;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The <c>secret:</c> drive (docs/design/secrets/SPEC.md §5.3): the secrets this host holds by lease,
/// read by the secret's name or by any of its aliases. <c>$secret:OPENAI_API_KEY</c> and
/// <c>Get-Content secret:OPENAI_API_KEY</c> are the value; <c>Get-ChildItem secret:</c> and
/// <c>Get-Item secret:NAME</c> are the entries, which carry no value. Read-only: a secret is changed in
/// Settings &gt; Secrets, never from a shell.
/// </summary>
/// <remarks>
/// Reads <see cref="SessionSecretSource"/> directly rather than the session's ps-bash registration
/// (<see cref="SessionSecrets"/>), so it works whichever ps-bash is loaded and also reaches an
/// <c>on-request</c> secret — the case it exists for: <c>KEY=$secret:KEY cmd</c> hands one to one
/// command. Output that shows a value is masked by the session server like any other.
/// </remarks>
[CmdletProvider(ProviderName, ProviderCapabilities.None)]
public sealed class SecretDriveProvider : ContainerCmdletProvider, IContentCmdletProvider
{
    public const string ProviderName = "BeagleSecret";
    public const string DriveName = "secret";

    /// <summary>One entry of the drive — never its value.</summary>
    private static PSObject Entry(HeldSessionSecret secret)
    {
        var item = new PSObject();
        item.Properties.Add(new PSNoteProperty("Name", secret.Name));
        item.Properties.Add(new PSNoteProperty("Variables", secret.Variables.ToArray()));
        item.Properties.Add(new PSNoteProperty("Delivery", secret.Auto ? "auto" : "on-request"));
        item.TypeNames.Insert(0, "BeagleTerm.HeldSecret");
        return item;
    }

    private static IEnumerable<HeldSessionSecret> Held() =>
        SessionSecretSource.Read().Held.OrderBy(s => s.Name, StringComparer.Ordinal);

    private static string Trim(string path) => path.Trim('\\', '/');

    protected override Collection<PSDriveInfo> InitializeDefaultDrives() =>
    [
        new PSDriveInfo(DriveName, ProviderInfo, string.Empty,
            "Keys BeagleTerm holds for this host (Settings > Secrets); $secret:NAME is the value", null)
    ];

    protected override bool IsValidPath(string path) => true;

    protected override bool ItemExists(string path) =>
        Trim(path).Length == 0 || SessionSecretSource.Find(Trim(path)) is not null;

    protected override bool HasChildItems(string path) => Trim(path).Length == 0 && Held().Any();

    protected override void GetItem(string path)
    {
        var name = Trim(path);
        if (name.Length == 0)
        {
            WriteItemObject(Held().Select(Entry).ToArray(), path, isContainer: true);
            return;
        }
        if (SessionSecretSource.Find(name) is { } secret)
            WriteItemObject(Entry(secret), secret.Name, isContainer: false);
        else
            WriteError(NotHeld(name));
    }

    protected override void GetChildItems(string path, bool recurse)
    {
        var name = Trim(path);
        if (name.Length == 0)
        {
            foreach (var secret in Held()) WriteItemObject(Entry(secret), secret.Name, isContainer: false);
            return;
        }
        GetItem(path);
    }

    protected override void GetChildNames(string path, ReturnContainers returnContainers)
    {
        if (Trim(path).Length != 0) return;
        foreach (var secret in Held()) WriteItemObject(secret.Name, secret.Name, isContainer: false);
    }

    protected override void SetItem(string path, object value) => ThrowReadOnly();

    protected override void ClearItem(string path) => ThrowReadOnly();

    protected override void RemoveItem(string path, bool recurse) => ThrowReadOnly();

    protected override void NewItem(string path, string itemTypeName, object newItemValue) => ThrowReadOnly();

    private void ThrowReadOnly() =>
        ThrowTerminatingError(new ErrorRecord(
            new PSNotSupportedException("The secret: drive is read-only. Change a secret in BeagleTerm: Settings > Secrets."),
            "BeagleSecretReadOnly", ErrorCategory.PermissionDenied, null));

    private static ErrorRecord NotHeld(string name) =>
        new(new ItemNotFoundException(
                $"Secret '{name}' is not held on this host. Add it, or allow it for this host, in BeagleTerm: Settings > Secrets."),
            "BeagleSecretNotHeld", ErrorCategory.ObjectNotFound, name);

    // ---- content: what `$secret:NAME` reads ------------------------------------------------

    public IContentReader GetContentReader(string path) => new Reader(Trim(path));

    public IContentWriter GetContentWriter(string path)
    {
        ThrowReadOnly();
        return null!;
    }

    public void ClearContent(string path) => ThrowReadOnly();

    public object? GetContentReaderDynamicParameters(string path) => null;

    public object? GetContentWriterDynamicParameters(string path) => null;

    public object? ClearContentDynamicParameters(string path) => null;

    private sealed class Reader(string name) : IContentReader
    {
        private bool _read;

        public IList Read(long readCount)
        {
            if (_read) return null!;
            _read = true;
            if (SessionSecretSource.Find(name) is not { } secret)
                throw new ItemNotFoundException(
                    $"Secret '{name}' is not held on this host. Add it, or allow it for this host, in BeagleTerm: Settings > Secrets.");
            return new[] { secret.Value };
        }

        public void Seek(long offset, SeekOrigin origin) =>
            throw new PSNotSupportedException("Seek is not supported by the secret: drive");

        public void Close() { }

        public void Dispose() { }
    }
}
