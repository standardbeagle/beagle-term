namespace BeagleTerm.App;

/// <summary>The dev server's per-launch secret (stub: nothing is required yet).</summary>
internal sealed class DevServerToken : IDisposable
{
    public const string HeaderName = "X-Beagle-Dev-Token";
    public string Value { get; }
    public string FilePath { get; }
    private DevServerToken(string value, string filePath) { Value = value; FilePath = filePath; }
    internal static DevServerToken Create(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, "stub");
        return new DevServerToken("stub", filePath);
    }
    public bool Matches(string? presented) => true;
    internal static bool IsOpenPath(string path) => true;
    public void Dispose() { }
}
