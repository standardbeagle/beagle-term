namespace BeagleTerm.SessionServer;

/// <summary>
/// Answers "is there room to keep writing here?" for the daemon's continuous writers (the
/// transcript store, the server log), so a filling disk costs those writes instead of the disk.
///
/// <para>
/// The daemon writes on every PTY chunk and every agent delta. On a host whose filesystem is
/// filling, it would keep writing until the filesystem is full, and a full home filesystem
/// breaks everything else on that host too: the user's shells, editors, git, and the next
/// deploy. Below <see cref="FloorBytes"/> of free space the writer skips its writes, and
/// <see cref="HasRoom"/> hands back ONE message on the way down and one on the way back up, so
/// the caller logs the transition rather than a line per skipped write.
/// </para>
/// <para>
/// The free-space probe is cached for <see cref="RecheckInterval"/>: it is a <c>statvfs</c>, cheap
/// but not free, and the hot paths ask on every write. A probe that fails (a path that is not
/// there yet, a filesystem that will not say) is UNKNOWN, and unknown never stops a write: the
/// guard exists to avoid filling a disk, not to silence a daemon on a host it cannot measure.
/// <c>BEAGLE_MIN_FREE_DISK_MB=0</c> switches it off.
/// </para>
/// </summary>
internal sealed class DiskSpaceGuard
{
    /// <summary>Free-space floor in MB below which continuous writes are skipped.</summary>
    internal const string FloorEnvVar = "BEAGLE_MIN_FREE_DISK_MB";

    internal const long DefaultFloorBytes = 256L * 1024 * 1024;

    internal static readonly TimeSpan DefaultRecheckInterval = TimeSpan.FromSeconds(5);

    private readonly string _path;
    private readonly Func<string, long?> _freeBytes;
    private readonly string _what;
    private readonly object _gate = new();
    private long _nextCheckTicks;
    private bool _low;

    /// <param name="path">A file or directory on the filesystem to watch; need not exist yet.</param>
    /// <param name="floorBytes">Free bytes below which <see cref="HasRoom"/> says no. 0 or less: never.</param>
    /// <param name="what">What is being skipped, for the transition message ("transcript writes").</param>
    /// <param name="freeBytes">The probe; defaults to <see cref="QueryFreeBytes"/>. Test seam.</param>
    /// <param name="recheck">How long one probe's answer is reused.</param>
    public DiskSpaceGuard(string path, long floorBytes, string what,
        Func<string, long?>? freeBytes = null, TimeSpan? recheck = null)
    {
        _path = path;
        FloorBytes = floorBytes;
        _what = what;
        _freeBytes = freeBytes ?? QueryFreeBytes;
        RecheckInterval = recheck ?? DefaultRecheckInterval;
    }

    public long FloorBytes { get; }

    public TimeSpan RecheckInterval { get; }

    /// <summary>True while the last probe found less than the floor.</summary>
    public bool IsLow { get { lock (_gate) return _low; } }

    /// <summary>The floor from <see cref="FloorEnvVar"/> (MB), else <see cref="DefaultFloorBytes"/>.</summary>
    internal static long FloorFromEnvironment() => ParseFloor(Environment.GetEnvironmentVariable(FloorEnvVar));

    /// <summary>Parses a floor in MB: 0 switches the guard off, garbage or a negative falls back to the default.</summary>
    internal static long ParseFloor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultFloorBytes;
        return long.TryParse(raw.Trim(), out var mb) && mb >= 0 ? mb * 1024 * 1024 : DefaultFloorBytes;
    }

    /// <summary>
    /// Whether a write may proceed. <paramref name="transition"/> is non-null exactly when the
    /// answer changed since the previous probe — the one line the caller should log.
    /// </summary>
    public bool HasRoom(out string? transition)
    {
        transition = null;
        if (FloorBytes <= 0) return true;

        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (now < _nextCheckTicks) return !_low;
            _nextCheckTicks = now + (long)RecheckInterval.TotalMilliseconds;
        }

        long? free;
        try { free = _freeBytes(_path); }
        catch { free = null; }

        lock (_gate)
        {
            var low = free is { } f && f < FloorBytes;
            if (low != _low)
            {
                _low = low;
                transition = low
                    ? $"Free disk space at {_path} is {free / (1024 * 1024)} MB, below the {FloorBytes / (1024 * 1024)} MB floor " +
                      $"({FloorEnvVar}); skipping {_what} until there is room"
                    : $"Free disk space at {_path} is back above the {FloorBytes / (1024 * 1024)} MB floor; resuming {_what}";
            }
            return !_low;
        }
    }

    /// <summary>
    /// Free bytes available to this user on the filesystem holding <paramref name="path"/>, or null
    /// when that cannot be told. Walks up to the nearest existing ancestor, so a directory that is
    /// about to be created is measured on the filesystem it will be created on.
    /// </summary>
    internal static long? QueryFreeBytes(string path)
    {
        try
        {
            var dir = Path.GetFullPath(path);
            while (!Directory.Exists(dir))
            {
                var parent = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(parent) || parent == dir) return null;
                dir = parent;
            }
            // On Unix DriveInfo takes any path and statvfs()es it; on Windows it takes the root.
            return new DriveInfo(dir).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }
}
