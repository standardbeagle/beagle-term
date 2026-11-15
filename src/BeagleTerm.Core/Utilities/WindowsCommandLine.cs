using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// An argv as one Windows command line. A Windows process receives a single string, and the
/// program (through the C runtime's <c>CommandLineToArgvW</c> rules) splits it back into words, so
/// every argument has to be written for those rules: quoted when it has a space, a tab or a quote
/// (or is empty), a quote escaped as <c>\"</c>, and the backslashes in front of a quote — an
/// escaped one or the closing one — doubled. Everywhere else a backslash is literal, which is
/// why <c>C:\Users\me</c> needs nothing.
/// </summary>
public static class WindowsCommandLine
{
    /// <summary>One argument, written so <c>CommandLineToArgvW</c> reads it back unchanged.</summary>
    public static string QuoteArgument(string argument)
    {
        var builder = new StringBuilder(argument.Length + 2);
        AppendArgument(builder, argument);
        return builder.ToString();
    }

    /// <summary><see cref="QuoteArgument"/> into a builder.</summary>
    public static void AppendArgument(StringBuilder builder, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"']) < 0)
        {
            builder.Append(argument);
            return;
        }

        builder.Append('"');
        for (var i = 0; i < argument.Length; i++)
        {
            var backslashes = 0;
            while (i < argument.Length && argument[i] == '\\')
            {
                backslashes++;
                i++;
            }

            if (i == argument.Length)
            {
                // Trailing backslashes precede the closing quote, so they must be doubled.
                builder.Append('\\', backslashes * 2);
                break;
            }

            if (argument[i] == '"')
                builder.Append('\\', backslashes * 2 + 1).Append('"');
            else
                builder.Append('\\', backslashes).Append(argument[i]);
        }
        builder.Append('"');
    }

    /// <summary>
    /// The <c>CommandLine</c> / <c>VerbatimCommandLine</c> pair to give Porta.Pty for an argv.
    /// <para>
    /// Porta.Pty's Windows spawn joins <c>CommandLine</c> itself and gets it wrong: it wraps an
    /// argument with a space in quotes and stops there, so <c>C:\My Files\</c> escaped its own
    /// closing quote and swallowed the next argument, <c>say "hi"</c> split in two, and an empty
    /// argument vanished — in every local Windows terminal. With <c>VerbatimCommandLine</c> it
    /// joins the words as given, so each is quoted here by the real rules. Unix spawns hand the
    /// argv to <c>execvp</c> as a list and are left alone.
    /// </para>
    /// </summary>
    public static (string[] CommandLine, bool Verbatim) ForPortaPty(IReadOnlyList<string>? args, bool isWindows)
    {
        var argv = args ?? [];
        if (!isWindows) return ([.. argv], false);
        return ([.. argv.Select(QuoteArgument)], true);
    }
}
