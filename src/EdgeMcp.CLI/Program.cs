using EdgeMcp.CLI;

if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
{
    // `edgecli help run` prints the same usage as `edgecli run --help`.
    if (args is ["help", var topic, ..] && CliApp.CommandUsage(topic.ToLowerInvariant(), new CliArgs(args.Skip(2))) is { } usage)
        Console.WriteLine(usage);
    else
        CliApp.WriteHelp(Console.Out);
    return 0;
}

if (args[0] is "version" or "--version" or "-v")
{
    Console.WriteLine(Daemon.Version);
    return 0;
}

if (args[0] == "serve") return await Daemon.ServeAsync();

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};

// The service has no console, so a batch's piped commands travel with the request; read once, used either way.
var piped = DaemonProtocol.ReadsStandardInput(args, Console.IsInputRedirected) ? DaemonProtocol.ReadStandardInput() : null;
if (Daemon.ShouldForward(args) && await Daemon.TryForwardAsync(args, piped, cancel.Token) is { } forwarded)
{
    Console.Write(forwarded.Output);
    return forwarded.ExitCode;
}

return await CliApp.RunAsync(args, Console.Out, piped is null ? null : new StringReader(piped), cancel.Token);
