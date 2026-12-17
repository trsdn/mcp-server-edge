using System.Text;

namespace EdgeMcp.CLI;

/// <summary>
/// Pipe name and wire format shared by edgecli, its background service and the native edgecli-fast client.
/// One request per connection: a line of UTF-8 JSON {"Args":[...],"Cwd":"...","Env":{...},"Input":"..."}, answered
/// by {"Exit":n,"Output":"..."}; exit -2 means the client must run the command itself. Input is the standard input a
/// batch reads, taken by the client because the service has none.
/// </summary>
internal static class DaemonProtocol
{
    public const int Declined = -2;

    /// <summary>
    /// Whether edgecli-fast sends these arguments to the service. serve, help (also `run --help`) and version stay
    /// with the managed edgecli; everything else, decision included, runs in the service exactly as edgecli would run
    /// it (same working directory and EDGEMCP_* settings, and the decision configuration is read from disk per
    /// request). Without a service the managed edgecli answers.
    /// </summary>
    public static bool NativeForwards(string[] args) =>
        args.Length > 0
        && args[0].ToLowerInvariant() is not ("serve" or "help" or "--help" or "-h" or "version" or "--version" or "-v")
        && !AsksForHelp(args);

    /// <summary>A help request for a command (`run --help`), which needs no service.</summary>
    public static bool AsksForHelp(string[] args) => args.Any(arg => arg is "--help" or "-h");

    /// <summary>
    /// Only batch reads standard input, and only without --input &lt;file&gt;: piped, or explicitly with --input -.
    /// Matches CliArgs, where the last --input wins.
    /// </summary>
    public static bool ReadsStandardInput(string[] args, bool inputRedirected)
    {
        if (args.Length == 0 || !args[0].Equals("batch", StringComparison.OrdinalIgnoreCase)) return false;
        string? file = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--input" && i + 1 < args.Length) file = args[++i];
            else if (args[i].StartsWith("--input=", StringComparison.Ordinal)) file = args[i]["--input=".Length..];
        }

        return (string.IsNullOrWhiteSpace(file) || file == "-") && (file is not null || inputRedirected);
    }

    /// <summary>UTF-8 regardless of the console code page, which would garble non-ASCII text in piped JSON.</summary>
    public static string ReadStandardInput()
    {
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>Per user and per build, so a reinstalled CLI never talks to a service running old code.</summary>
    public static string PipeName(string version) =>
        "edgemcp-" + Hash(Environment.UserDomainName + "\\" + Environment.UserName) + "-" + Sanitize(version);

    /// <summary>EDGEMCP_* variables change behaviour, so a service only answers callers with the same ones.</summary>
    public static SortedDictionary<string, string> RelevantEnvironment()
    {
        var env = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = (string)entry.Key;
            if (key.StartsWith("EDGEMCP_", StringComparison.OrdinalIgnoreCase) && !key.Equals("EDGEMCP_DAEMON", StringComparison.OrdinalIgnoreCase))
                env[key.ToUpperInvariant()] = (string?)entry.Value ?? string.Empty;
        }

        return env;
    }

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value) builder.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_');
        return builder.ToString();
    }

    private static string Hash(string value)
    {
        // FNV-1a: stable across processes and runtimes, unlike string.GetHashCode.
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(value.ToUpperInvariant()))
        {
            hash ^= b;
            hash *= 16777619u;
        }

        return hash.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
    }
}
