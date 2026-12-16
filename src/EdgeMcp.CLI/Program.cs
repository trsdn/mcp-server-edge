using EdgeMcp.CLI;

if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
{
    CliApp.WriteHelp();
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

if (Daemon.ShouldForward(args) && await Daemon.TryForwardAsync(args, cancel.Token) is { } forwarded)
{
    Console.Write(forwarded.Output);
    return forwarded.ExitCode;
}

return await CliApp.RunAsync(args, Console.Out, cancel.Token);
