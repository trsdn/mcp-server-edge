using System.Text;

namespace EdgeMcp.CLI;

/// <summary>
/// Pipe name and wire format shared by edgecli, its background service and the native edgecli-fast client.
/// One request per connection: a line of UTF-8 JSON {"args":[...],"cwd":"...","env":{...}}, answered by
/// {"exit":n,"output":"..."}; exit -2 means the client must run the command itself.
/// </summary>
internal static class DaemonProtocol
{
    public const int Declined = -2;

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
