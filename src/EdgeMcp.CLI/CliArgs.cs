using EdgeMcp.Core.Decisions;

namespace EdgeMcp.CLI;

/// <summary>Parses <c>--name value</c> options, bare <c>--flags</c> and positionals.</summary>
internal sealed class CliArgs : IDecisionOptions
{
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
    {
        "--visible", "--headless", "--close-tab", "--gone", "--allow-cloud", "--pretty", "--compact", "-q", "--quiet", "--help", "-h",
        "--stop-on-error"
    };

    private readonly Dictionary<string, string> options = new(StringComparer.Ordinal);
    private readonly HashSet<string> flags = new(StringComparer.Ordinal);
    private readonly List<string> positionals = [];

    public CliArgs(IEnumerable<string> args)
    {
        using var e = args.GetEnumerator();
        while (e.MoveNext())
        {
            var arg = e.Current;
            if (Flags.Contains(arg))
            {
                flags.Add(arg);
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = arg.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0)
                {
                    options[arg[..equals]] = arg[(equals + 1)..];
                }
                else if (e.MoveNext())
                {
                    options[arg] = e.Current;
                }
                else
                {
                    throw new ArgumentException($"Option {arg} needs a value.");
                }
            }
            else
            {
                positionals.Add(arg);
            }
        }
    }

    public string? GetOption(string name) => options.TryGetValue(name, out var value) ? value : null;

    public string RequireOption(string name) => GetOption(name) ?? throw new ArgumentException($"Missing required option {name}.");

    public bool TryGetOption(string name, out string value)
    {
        if (options.TryGetValue(name, out var found))
        {
            value = found;
            return true;
        }

        value = string.Empty;
        return false;
    }

    public bool HasFlag(string name) => flags.Contains(name);

    public IReadOnlyList<string> GetPositionals() => positionals;
}
