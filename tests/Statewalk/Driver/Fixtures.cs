using System.Reflection;

namespace BeagleTerm.Statewalk;

/// <summary>
/// The scenario drivers of this assembly, by the fixture each one names in its own <c>const string Fixture</c>. They are
/// found, not listed: a list here was one place that every branch adding a model edited, so no two of them could merge
/// alone. A driver takes its scenario's own directory (not made yet), or nothing. One that names no fixture, or one that
/// another names too, ends this program with its name (exit 3), and with it the tier; StatewalkModelsTests (fast gate) holds models to drivers.
/// </summary>
static class Fixtures
{
    private static Dictionary<string, ConstructorInfo> s_drivers = [];

    /// <summary>A new driver for a fixture, or null when no driver names it.</summary>
    public static IScenarioDriver? Make(string? fixture, string scratch)
    {
        if (fixture is null || !s_drivers.TryGetValue(fixture, out var make)) return null;
        object[] args = make.GetParameters().Length == 0 ? [] : [Path.Combine(scratch, "s" + Guid.NewGuid().ToString("N")[..8])];
        return (IScenarioDriver)make.Invoke(BindingFlags.DoNotWrapExceptions, null, args, null);
    }

    /// <summary>Finds the drivers. Called before the first request, so that a driver that cannot be found ends the program with its name.</summary>
    public static void Find()
    {
        var found = new Dictionary<string, ConstructorInfo>(StringComparer.Ordinal);
        foreach (var type in typeof(Fixtures).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(IScenarioDriver))))
        {
            var fixture = type.GetField("Fixture", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)?.GetRawConstantValue() as string
                ?? throw new InvalidOperationException($"{type.Name} drives no model: it needs `public const string Fixture`, the fixture its model names.");
            var make = type.GetConstructor([typeof(string)]) ?? type.GetConstructor([])
                ?? throw new InvalidOperationException($"{type.Name} needs a public constructor that takes its scenario's directory, or nothing.");
            if (!found.TryAdd(fixture, make))
                throw new InvalidOperationException($"{type.Name} and {found[fixture].DeclaringType!.Name} both name the fixture '{fixture}'.");
        }
        s_drivers = found;
    }
}
