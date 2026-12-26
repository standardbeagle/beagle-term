using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// What differs between the two lists of long-running programs one supervisor (<see cref="AddonSupervisor"/>) keeps running:
/// the add-ons of <c>addons.kdl</c> and the services of <c>services.kdl</c> (docs/features/services.md). Each list has a
/// supervisor of its own over its own file and its own tag, so a service and an add-on of one name never meet.
/// </summary>
/// <param name="Node">Its node in the file, and the word its tman run name starts with.</param>
/// <param name="TagPrefix">The prefix of the tag the daemon puts on its process.</param>
/// <param name="Name">What it is called in a sentence.</param>
/// <param name="Title">The same, where a sentence starts.</param>
/// <param name="FileName">The file its entries are in.</param>
/// <param name="Restart">Where the user starts one again, for a notice; the name follows.</param>
/// <param name="Off">Where the user turns one off or removes it, for a notice.</param>
/// <param name="Max">How many one host may declare.</param>
internal sealed record SupervisedKind(string Node, string TagPrefix, string Name, string Title, string FileName,
    Func<string, string> Restart, string Off, int Max)
{
    public static readonly SupervisedKind Addon = new("addon", ProcessRpcHandler.AddonTagPrefix, "add-on", "Add-on",
        BeagleTerm.Utilities.BeagleTermPaths.AddonsFileName, n => $"Settings > Add-ons, or `bctl addon restart {n}`",
        "in Settings > Add-ons", AddonEntry.MaxAddons);

    public static readonly SupervisedKind Service = new("service", ProcessRpcHandler.ServiceTagPrefix, "service", "Service",
        BeagleTerm.Utilities.BeagleTermPaths.ServicesFileName, n => $"`service.restart` with the name `{n}`",
        "with `service.stop` or `service.remove`", 64);

    private static readonly Regex ServiceName = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,39}\z", RegexOptions.CultureInvariant);

    /// <summary>Its entries have a folder, a restart rule and may be restarted by somebody else; an add-on's have none of these.</summary>
    public bool HasRules => this == Service;

    /// <summary>The booking's node inside an entry (an add-on's has always been called <c>service</c>).</summary>
    public string BookingNode => HasRules ? "booking" : "service";

    /// <summary>A service's name is shorter: its tman run name (<c>service-</c> and the name) must fit <c>LaunchBooking.Service</c>'s.</summary>
    public bool IsValidName(string? name) => HasRules ? name is not null && ServiceName.IsMatch(name) : AddonEntry.IsValidName(name);

    public string NameRule => $"1-{(HasRules ? 40 : 48)} letters, digits, '.', '_' or '-'";

    /// <summary>Before its name, in a sentence: "an add-on", "a service".</summary>
    public string One => HasRules ? "a service" : "an add-on";

    /// <summary>The start of its lines in the server's log.</summary>
    public string Log => Node + "s";

    /// <summary>The tag the daemon puts on its process: how the next server finds it still running.</summary>
    public string Tag(string name) => TagPrefix + AddonRules.Key(name);

    /// <summary>
    /// The tag of a terminal an outside supervisor runs the service in (<see cref="AddonEntry.Outside"/>). Another one on
    /// purpose: nothing carrying it is ever taken back or ended by this supervisor, whatever becomes of the entry.
    /// </summary>
    public static string OutsideTag(string name) => ProcessRpcHandler.OutsideServiceTagPrefix + AddonRules.Key(name);
}

/// <summary>When a service that ended is started again.</summary>
internal static class RestartRules
{
    /// <summary>However it ended, as an add-on.</summary>
    public const string Always = "always";
    /// <summary>Unless it ended by itself with exit code 0. An end nobody saw the code of counts as a failure.</summary>
    public const string OnFailure = "on-failure";
    /// <summary>Never by itself: it runs once each time the user starts it, also when a server or the computer went away under it.</summary>
    public const string Never = "never";

    public static bool IsValid(string? rule) => rule is Always or OnFailure or Never;

    public static bool StartsAgain(string rule, int? exitCode) => rule switch
    {
        Never => false,
        OnFailure => exitCode != 0,
        _ => true,
    };
}
