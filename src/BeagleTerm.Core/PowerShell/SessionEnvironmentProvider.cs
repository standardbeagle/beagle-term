using System.Collections;
using System.Collections.ObjectModel;
using System.Management.Automation;
using System.Management.Automation.Provider;
using System.Runtime.CompilerServices;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The <c>Env:</c> drive of a session runspace, backed by that session's
/// <see cref="SessionEnvironment"/> instead of the process environment. It replaces PowerShell's
/// built-in <c>Environment</c> provider under the same name and drive, so <c>$env:X</c>,
/// <c>Get-ChildItem Env:</c>, <c>Set-Item</c> / <c>Remove-Item Env:X</c> and everything that
/// transpiles to them (ps-bash <c>export</c>, <c>VAR=v cmd</c>) read and write the session.
/// </summary>
/// <remarks>
/// <para>
/// Mirrors <c>Microsoft.PowerShell.Commands.SessionStateProviderBase</c> +
/// <c>EnvironmentProvider</c>, which cannot be subclassed from outside SMA (their storage members
/// are internal abstract). Items are <see cref="DictionaryEntry"/> values, as the built-in
/// provider's are, so scripts that read <c>.Name</c> / <c>.Value</c> see what they always saw.
/// </para>
/// <para>
/// PowerShell creates a provider instance per operation, so the store is found through the
/// runspace's <see cref="ProviderInfo"/>, which is one object for the runspace's life. A runspace
/// whose provider was never bound (a host built without a session environment cannot reach this
/// type, but a bind can be late) reads and writes the process environment, exactly as the
/// built-in provider does.
/// </para>
/// </remarks>
[CmdletProvider(ProviderName, ProviderCapabilities.ShouldProcess)]
public sealed class SessionEnvironmentProvider : ContainerCmdletProvider, IContentCmdletProvider
{
    public const string ProviderName = "Environment";

    private static readonly ConditionalWeakTable<ProviderInfo, SessionEnvironment> Stores = new();

    internal static void Bind(ProviderInfo provider, SessionEnvironment environment)
        => Stores.AddOrUpdate(provider, environment);

    private SessionEnvironment? Store =>
        ProviderInfo is { } info && Stores.TryGetValue(info, out var store) ? store : null;

    // The session's secrets (SPEC §5.4): read here, listed masked, assigned in place — never stored in
    // the session environment or the process environment. Absent without a ps-bash that has them.
    private static readonly ConditionalWeakTable<ProviderInfo, SessionSecrets> SecretStores = new();

    internal static void BindSecrets(ProviderInfo provider, SessionSecrets secrets)
        => SecretStores.AddOrUpdate(provider, secrets);

    private SessionSecrets? Secrets =>
        ProviderInfo is { } info && SecretStores.TryGetValue(info, out var secrets) ? secrets : null;

    // ---- storage ---------------------------------------------------------------------------

    private object? GetEntry(string name)
    {
        if (Secrets is { } secrets && secrets.TryGet(name, out var secret))
            return new DictionaryEntry(name, secret);
        var value = Store is { } store ? store.Get(name) : System.Environment.GetEnvironmentVariable(name);
        return value is null ? null : new DictionaryEntry(name, value);
    }

    private void SetEntry(string name, object? value, bool writeItem)
    {
        if (value is null)
        {
            RemoveEntry(name);
            return;
        }
        if (value is DictionaryEntry entry) value = entry.Value;
        var text = value as string ?? PSObject.AsPSObject(value).ToString();

        if (Secrets is { } secrets && secrets.TryAssign(name, text))
        {
            if (writeItem) WriteItemObject(new DictionaryEntry(name, SessionSecrets.Mask), name, isContainer: false);
            return;
        }
        if (Store is { } store) store.Set(name, text);
        else System.Environment.SetEnvironmentVariable(name, text);

        if (writeItem)
            WriteItemObject(new DictionaryEntry(name, text), name, isContainer: false);
    }

    private void RemoveEntry(string name)
    {
        if (Secrets is { } secrets && secrets.TryAssign(name, null)) return;
        if (Store is { } store) store.Remove(name);
        else System.Environment.SetEnvironmentVariable(name, null);
    }

    private IDictionary GetTable()
    {
        var table = new Dictionary<string, DictionaryEntry>(SessionEnvironment.NameComparer);
        IEnumerable<KeyValuePair<string, string>> variables = Store is { } store
            ? store.Snapshot()
            : System.Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                .Where(e => e.Key is string && e.Value is string)
                .Select(e => new KeyValuePair<string, string>((string)e.Key, (string)e.Value!));
        foreach (var (name, value) in variables)
            table[name] = new DictionaryEntry(name, value);
        // A listing shows a secret's name, never its value (`Get-ChildItem Env:`, `dir env: | ...`).
        if (Secrets is { } secrets)
            foreach (var name in secrets.Names)
                table[name] = new DictionaryEntry(name, SessionSecrets.Mask);
        return table;
    }

    private static object? ValueOf(object? item) => item is DictionaryEntry entry ? entry.Value : item;

    private void WriteFailure(Exception ex, string errorId, ErrorCategory category, object? target)
        => WriteError(ex is IContainsErrorRecord { ErrorRecord: { } record }
            ? new ErrorRecord(record, ex)
            : new ErrorRecord(ex, errorId, category, target));

    // ---- drive -----------------------------------------------------------------------------

    protected override Collection<PSDriveInfo> InitializeDefaultDrives() =>
    [
        new PSDriveInfo("Env", ProviderInfo, string.Empty,
            "Drive containing this session's environment variables", null)
    ];

    // ---- item operations (SessionStateProviderBase's, over the session store) --------------

    protected override bool IsValidPath(string path) => !string.IsNullOrEmpty(path);

    protected override void GetItem(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            WriteItemObject(GetTable().Values, name, isContainer: true);
            return;
        }
        if (GetEntry(name) is { } entry)
            WriteItemObject(entry, name, isContainer: false);
    }

    protected override void SetItem(string name, object value)
    {
        if (string.IsNullOrEmpty(name))
        {
            WriteError(new ErrorRecord(new ArgumentNullException(nameof(name)), "SetItemNullName",
                ErrorCategory.InvalidArgument, name));
            return;
        }
        try
        {
            if (ShouldProcess($"Item: {name} Value: {value}", "Set Item"))
                SetEntry(name, value, writeItem: true);
        }
        catch (ArgumentException ex)
        {
            WriteFailure(ex, "SetItemInvalidName", ErrorCategory.InvalidArgument, name);
        }
    }

    protected override void ClearItem(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            WriteError(new ErrorRecord(new ArgumentNullException(nameof(path)), "ClearItemNullPath",
                ErrorCategory.InvalidArgument, path));
            return;
        }
        try
        {
            if (ShouldProcess($"Item: {path}", "Clear Item"))
                SetEntry(path, null, writeItem: false);
        }
        catch (ArgumentException ex)
        {
            WriteFailure(ex, "ClearItemInvalidName", ErrorCategory.InvalidArgument, path);
        }
    }

    protected override void GetChildItems(string path, bool recurse)
    {
        if (string.IsNullOrEmpty(path))
        {
            var entries = GetTable().Values.Cast<DictionaryEntry>().ToList();
            entries.Sort((left, right) => StringComparer.CurrentCultureIgnoreCase
                .Compare((string)left.Key, (string)right.Key));
            foreach (var entry in entries)
                WriteItemObject(entry, (string)entry.Key, isContainer: false);
            return;
        }
        if (GetEntry(path) is { } item)
            WriteItemObject(item, path, isContainer: false);
    }

    protected override void GetChildNames(string path, ReturnContainers returnContainers)
    {
        if (string.IsNullOrEmpty(path))
        {
            foreach (DictionaryEntry entry in GetTable().Values)
                WriteItemObject(entry.Key, (string)entry.Key, isContainer: false);
            return;
        }
        if (GetEntry(path) is not null)
            WriteItemObject(path, path, isContainer: false);
    }

    protected override bool HasChildItems(string path)
        => string.IsNullOrEmpty(path) && GetTable().Count > 0;

    protected override bool ItemExists(string path)
        => string.IsNullOrEmpty(path) || GetEntry(path) is not null;

    protected override void RemoveItem(string path, bool recurse)
    {
        if (string.IsNullOrEmpty(path))
        {
            WriteError(new ErrorRecord(new ArgumentException(nameof(path)), "RemoveItemNullPath",
                ErrorCategory.InvalidArgument, path));
            return;
        }
        if (!ShouldProcess($"Item: {path}", "Remove Item")) return;
        try
        {
            RemoveEntry(path);
        }
        catch (ArgumentException ex)
        {
            WriteFailure(ex, "RemoveItemInvalidName", ErrorCategory.InvalidArgument, path);
        }
    }

    protected override void NewItem(string path, string itemTypeName, object newItemValue)
    {
        if (string.IsNullOrEmpty(path))
        {
            WriteError(new ErrorRecord(new ArgumentException(nameof(path)), "NewItemNullPath",
                ErrorCategory.InvalidArgument, path));
            return;
        }
        if (newItemValue is null)
        {
            WriteError(new ErrorRecord(new ArgumentNullException("value"), "NewItemValueNotSpecified",
                ErrorCategory.InvalidArgument, path));
            return;
        }
        if (ItemExists(path) && !Force)
        {
            WriteError(new ErrorRecord(
                new ArgumentException($"An item with the specified name {path} already exists."),
                "NewItemAlreadyExists", ErrorCategory.ResourceExists, path));
            return;
        }
        if (ShouldProcess($"Item: {path} Value: {newItemValue}", "New Item"))
            SetItem(path, newItemValue);
    }

    protected override void CopyItem(string path, string copyPath, bool recurse)
    {
        if (string.IsNullOrEmpty(path))
        {
            WriteError(new ErrorRecord(new ArgumentException(nameof(path)), "CopyItemNullPath",
                ErrorCategory.InvalidArgument, path));
            return;
        }
        if (string.IsNullOrEmpty(copyPath))
        {
            GetItem(path);
            return;
        }
        if (GetEntry(path) is not { } item)
        {
            WriteError(new ErrorRecord(new ArgumentException($"Cannot copy {path} because it does not exist."),
                "CopyItemDoesntExist", ErrorCategory.ObjectNotFound, path));
            return;
        }
        if (!ShouldProcess($"Item: {path} Destination: {copyPath}", "Copy Item")) return;
        try
        {
            SetEntry(copyPath, ValueOf(item), writeItem: true);
        }
        catch (ArgumentException ex)
        {
            WriteFailure(ex, "CopyItemInvalidName", ErrorCategory.InvalidArgument, copyPath);
        }
    }

    protected override void RenameItem(string name, string newName)
    {
        if (string.IsNullOrEmpty(name))
        {
            WriteError(new ErrorRecord(new ArgumentException(nameof(name)), "RenameItemNullPath",
                ErrorCategory.InvalidArgument, name));
            return;
        }
        if (GetEntry(name) is not { } item)
        {
            WriteError(new ErrorRecord(new ArgumentException($"Cannot rename {name} because it does not exist."),
                "RenameItemDoesntExist", ErrorCategory.ObjectNotFound, name));
            return;
        }
        if (ItemExists(newName) && !Force)
        {
            WriteError(new ErrorRecord(
                new ArgumentException($"An item with the specified name {newName} already exists."),
                "NewItemAlreadyExists", ErrorCategory.ResourceExists, newName));
            return;
        }
        if (!ShouldProcess($"Item: {name} Destination: {newName}", "Rename Item")) return;
        if (string.Equals(name, newName, StringComparison.OrdinalIgnoreCase))
        {
            GetItem(newName);
            return;
        }
        try
        {
            SetEntry(newName, item, writeItem: true);
            RemoveEntry(name);
        }
        catch (ArgumentException ex)
        {
            WriteFailure(ex, "RenameItemInvalidName", ErrorCategory.InvalidArgument, newName);
        }
    }

    // ---- content: what `$env:X` reads and assigns -----------------------------------------

    public IContentReader GetContentReader(string path) => new Content(path, this);

    public IContentWriter GetContentWriter(string path) => new Content(path, this);

    public void ClearContent(string path)
        => throw new PSNotSupportedException("Clear-Content is not supported by the Environment provider");

    public object? GetContentReaderDynamicParameters(string path) => null;

    public object? GetContentWriterDynamicParameters(string path) => null;

    public object? ClearContentDynamicParameters(string path) => null;

    /// <summary>SessionStateProviderBaseContentReaderWriter, over the session store.</summary>
    private sealed class Content(string path, SessionEnvironmentProvider provider) : IContentReader, IContentWriter
    {
        private bool _read;

        // null = no more content, as IContentReader defines it.
        public IList Read(long readCount)
        {
            if (_read) return null!;
            if (provider.GetEntry(path) is not { } item) return null!;
            _read = true;
            return ValueOf(item) is { } value ? value as IList ?? new[] { value } : null!;
        }

        public IList Write(IList content)
        {
            ArgumentNullException.ThrowIfNull(content);
            provider.SetEntry(path, content.Count == 1 ? content[0] : content, writeItem: false);
            return content;
        }

        public void Seek(long offset, SeekOrigin origin)
            => throw new PSNotSupportedException("Seek is not supported by the Environment provider");

        public void Close() { }

        public void Dispose() { }
    }
}
