using System.Text.Json;
using System.Xml;

namespace BeagleTerm.SessionServer.Checks;

/// <summary>
/// Reads the report files tools write — TRX (dotnet test), JUnit XML (pytest, vitest, jest, go-junit,
/// cargo-nextest…), vitest/jest JSON, eslint JSON — into a check's counts, failed tests and diagnostics.
/// A structured report beats scraped output: it is what the tool meant, not what it printed.
///
/// <para>
/// Untrusted input, read defensively: a file over <see cref="MaxReportBytes"/> is not read; XML is
/// parsed with DTDs prohibited and no resolver (no entity expansion, no external fetch); JSON with a
/// depth limit. Malformed input is "no report", never an exception to the caller. Paths inside a report
/// are display data (<see cref="CheckDiagnostic"/>), never opened here.
/// </para>
/// </summary>
internal static class CheckReportParser
{
    internal const long MaxReportBytes = 16L * 1024 * 1024;

    internal sealed record Parsed(CheckCounts Counts, List<CheckDiagnostic> Diagnostics, List<CheckFailedTest> FailedTests, bool Truncated, string Format);

    /// <summary>Parses the report at <paramref name="path"/>, or null when it is missing, too large or not a report.</summary>
    public static Parsed? TryParseFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxReportBytes) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[info.Length];
            stream.ReadExactly(bytes);
            return TryParse(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ServerLog.Log($"check report not read: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Sniffs the format from the content: XML (TRX or JUnit) or JSON (vitest/jest or eslint).</summary>
    public static Parsed? TryParse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxReportBytes) return null;
        var i = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) i = 3;
        while (i < bytes.Length && bytes[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
        if (i >= bytes.Length) return null;
        try
        {
            return bytes[i] switch
            {
                (byte)'<' => ParseXml(bytes),
                (byte)'{' or (byte)'[' => ParseJson(bytes[i..]),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is XmlException or JsonException or FormatException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    // ---- XML ------------------------------------------------------------------------------------

    private static Parsed? ParseXml(ReadOnlySpan<byte> bytes)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
            MaxCharactersInDocument = MaxReportBytes * 2,
        };
        using var ms = new MemoryStream(bytes.ToArray(), writable: false);
        using var reader = XmlReader.Create(ms, settings);
        var doc = new XmlDocument { XmlResolver = null };
        doc.Load(reader);
        var root = doc.DocumentElement;
        if (root is null) return null;
        return root.LocalName switch
        {
            "TestRun" => ParseTrx(root),
            "testsuites" or "testsuite" => ParseJUnit(root),
            _ => null,
        };
    }

    private static Parsed ParseTrx(XmlElement root)
    {
        var failed = new List<CheckFailedTest>();
        var truncated = false;
        int passed = 0, failedCount = 0, skipped = 0;
        foreach (var result in Elements(root, "UnitTestResult"))
        {
            var outcome = result.GetAttribute("outcome");
            switch (outcome)
            {
                case "Passed": passed++; break;
                case "Failed" or "Error" or "Timeout" or "Aborted":
                    failedCount++;
                    if (failed.Count >= CheckLimits.MaxFailedTests) { truncated = true; break; }
                    var message = Elements(result, "Message").FirstOrDefault()?.InnerText;
                    var stack = Elements(result, "StackTrace").FirstOrDefault()?.InnerText;
                    var (file, line) = FirstFrameLocation(stack);
                    failed.Add(new CheckFailedTest(CheckLimits.Clip(result.GetAttribute("testName"), CheckLimits.MaxNameChars) ?? "(unnamed)",
                        CheckLimits.Clip(message, CheckLimits.MaxMessageChars), CheckLimits.Clip(file, CheckLimits.MaxPathChars), line));
                    break;
                default: skipped++; break;
            }
        }
        // A TRX with results but no per-test elements (rare) still carries ResultSummary/Counters.
        if (passed + failedCount + skipped == 0 && Elements(root, "Counters").FirstOrDefault() is { } counters)
        {
            passed = AttrInt(counters, "passed");
            failedCount = AttrInt(counters, "failed") + AttrInt(counters, "error") + AttrInt(counters, "timeout");
            skipped = AttrInt(counters, "notExecuted");
        }
        return new Parsed(new CheckCounts(0, 0, passed, failedCount, skipped), [], failed, truncated, "trx");
    }

    private static Parsed ParseJUnit(XmlElement root)
    {
        var failed = new List<CheckFailedTest>();
        var truncated = false;
        int passed = 0, failedCount = 0, skipped = 0;
        foreach (var tc in Elements(root, "testcase"))
        {
            var failure = Elements(tc, "failure").FirstOrDefault() ?? Elements(tc, "error").FirstOrDefault();
            if (failure is not null)
            {
                failedCount++;
                if (failed.Count >= CheckLimits.MaxFailedTests) { truncated = true; continue; }
                var cls = tc.GetAttribute("classname");
                var name = tc.GetAttribute("name");
                var full = string.IsNullOrEmpty(cls) ? name : cls + " > " + name;
                var message = failure.GetAttribute("message");
                if (string.IsNullOrEmpty(message)) message = failure.InnerText;
                var file = tc.GetAttribute("file");
                int? line = int.TryParse(tc.GetAttribute("line"), out var l) && l > 0 ? l : null;
                failed.Add(new CheckFailedTest(CheckLimits.Clip(full, CheckLimits.MaxNameChars) ?? "(unnamed)",
                    CheckLimits.Clip(message, CheckLimits.MaxMessageChars), CheckLimits.Clip(file, CheckLimits.MaxPathChars), line));
            }
            else if (Elements(tc, "skipped").Any()) skipped++;
            else passed++;
        }
        return new Parsed(new CheckCounts(0, 0, passed, failedCount, skipped), [], failed, truncated, "junit");
    }

    /// <summary>Descendants by local name, ignoring namespaces (TRX has one, JUnit usually not).</summary>
    private static IEnumerable<XmlElement> Elements(XmlElement root, string localName)
    {
        foreach (XmlNode node in root.GetElementsByTagName("*"))
            if (node is XmlElement e && e.LocalName == localName) yield return e;
    }

    private static int AttrInt(XmlElement e, string name) => int.TryParse(e.GetAttribute(name), out var v) && v > 0 ? v : 0;

    /// <summary>"at X in C:\src\T.cs:line 42" → (path, 42), the first frame that names a file.</summary>
    private static (string? File, int? Line) FirstFrameLocation(string? stack)
    {
        if (string.IsNullOrEmpty(stack)) return (null, null);
        var m = System.Text.RegularExpressions.Regex.Match(stack, @" in (?<file>.+?):line (?<line>\d+)",
            System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(50));
        return m.Success && int.TryParse(m.Groups["line"].Value, out var line) ? (m.Groups["file"].Value, line) : (null, null);
    }

    // ---- JSON -----------------------------------------------------------------------------------

    private static Parsed? ParseJson(ReadOnlySpan<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array) return ParseEslint(root);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("testResults", out var results)
            && results.ValueKind == JsonValueKind.Array)
            return ParseJestLike(root, results);
        return null;
    }

    /// <summary>vitest <c>--reporter=json</c> and jest <c>--json</c> share this shape.</summary>
    private static Parsed ParseJestLike(JsonElement root, JsonElement results)
    {
        var failed = new List<CheckFailedTest>();
        var truncated = false;
        int passed = Num(root, "numPassedTests"), failedCount = Num(root, "numFailedTests"),
            skipped = Num(root, "numPendingTests") + Num(root, "numTodoTests");
        foreach (var file in results.EnumerateArray())
        {
            if (file.ValueKind != JsonValueKind.Object) continue;
            var fileName = Str(file, "name");
            if (!file.TryGetProperty("assertionResults", out var assertions) || assertions.ValueKind != JsonValueKind.Array)
            {
                if (Str(file, "status") == "failed")
                    AddFailed(failed, ref truncated, fileName ?? "(file)", Str(file, "message"), fileName, null);
                continue;
            }
            foreach (var a in assertions.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object || Str(a, "status") != "failed") continue;
                var name = Str(a, "fullName") ?? Str(a, "title") ?? "(unnamed)";
                string? message = null;
                if (a.TryGetProperty("failureMessages", out var msgs) && msgs.ValueKind == JsonValueKind.Array
                    && msgs.GetArrayLength() > 0 && msgs[0].ValueKind == JsonValueKind.String)
                    message = msgs[0].GetString();
                int? line = a.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.Object && Num(loc, "line") is > 0 and var l ? l : null;
                AddFailed(failed, ref truncated, name, message, fileName, line);
            }
        }
        return new Parsed(new CheckCounts(0, 0, passed, failedCount, skipped), [], failed, truncated, "jest-json");
    }

    private static void AddFailed(List<CheckFailedTest> list, ref bool truncated, string name, string? message, string? file, int? line)
    {
        if (list.Count >= CheckLimits.MaxFailedTests) { truncated = true; return; }
        list.Add(new CheckFailedTest(CheckLimits.Clip(name, CheckLimits.MaxNameChars) ?? "(unnamed)",
            CheckLimits.Clip(message, CheckLimits.MaxMessageChars), CheckLimits.Clip(file, CheckLimits.MaxPathChars), line));
    }

    /// <summary>eslint <c>-f json</c>: <c>[{ filePath, messages: [{ line, column, severity: 1|2, ruleId, message }] }]</c>.</summary>
    private static Parsed? ParseEslint(JsonElement root)
    {
        var diagnostics = new List<CheckDiagnostic>();
        var truncated = false;
        int errors = 0, warnings = 0;
        var sawFile = false;
        foreach (var file in root.EnumerateArray())
        {
            if (file.ValueKind != JsonValueKind.Object || Str(file, "filePath") is not { } path) continue;
            sawFile = true;
            if (!file.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array) continue;
            foreach (var m in messages.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var sev = Num(m, "severity") >= 2 ? CheckSeverities.Error : CheckSeverities.Warning;
                if (sev == CheckSeverities.Error) errors++; else warnings++;
                if (diagnostics.Count >= CheckLimits.MaxDiagnostics) { truncated = true; continue; }
                diagnostics.Add(new CheckDiagnostic(CheckLimits.Clip(path, CheckLimits.MaxPathChars),
                    Num(m, "line") is > 0 and var line ? line : null, Num(m, "column") is > 0 and var col ? col : null, sev,
                    CheckLimits.Clip(Str(m, "ruleId"), CheckLimits.MaxCodeChars), CheckLimits.Clip(Str(m, "message"), CheckLimits.MaxMessageChars) ?? ""));
            }
        }
        return sawFile || root.GetArrayLength() == 0
            ? new Parsed(new CheckCounts(errors, warnings, 0, 0, 0), diagnostics, [], truncated, "eslint-json")
            : null;
    }

    private static int Num(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0 ? n : 0;

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
