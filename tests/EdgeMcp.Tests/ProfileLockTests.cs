using System.Diagnostics;
using System.Globalization;
using EdgeMcp.Core.Browser;

namespace EdgeMcp.Tests;

public sealed class ProfileLockTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("edgemcp-lock-").FullName;
    private readonly List<Process> holders = [];

    private string LockFile => Path.Combine(profile, "lockfile");

    public void Dispose()
    {
        foreach (var holder in holders)
        {
            if (!holder.HasExited) holder.Kill(entireProcessTree: true);
            holder.WaitForExit(5000);
            holder.Dispose();
        }

        for (var i = 0; i < 20; i++)
        {
            try
            {
                Directory.Delete(profile, recursive: true);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>A separate process that keeps the lock file open, as a running Edge does.</summary>
    private async Task<(Process Process, ProfileLock.Owner Owner)> HoldAsync()
    {
        var process = StartPowerShell($"$f = [IO.File]::Open('{LockFile}', 'OpenOrCreate', 'ReadWrite', 'ReadWrite'); Start-Sleep 60");
        for (var i = 0; i < 150; i++)
        {
            var owner = (ProfileLock.Owners(profile) ?? []).FirstOrDefault(o => o.Id == process.Id);
            if (owner != default) return (process, owner);
            await Task.Delay(100);
        }

        throw new TimeoutException("The holder did not open the lock file.");
    }

    private Process StartPowerShell(string command, bool readOutput = false)
    {
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = readOutput
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", command })
            info.ArgumentList.Add(argument);

        var process = Process.Start(info)!;
        holders.Add(process);
        return process;
    }

    [Fact]
    public void OwnersNamesTheProcessHoldingTheLockWithItsStartTime()
    {
        using (new FileStream(LockFile, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.DeleteOnClose))
        {
            var owner = Assert.Single(ProfileLock.Owners(profile)!);
            using var self = Process.GetCurrentProcess();
            Assert.Equal(Environment.ProcessId, owner.Id);
            Assert.Equal(self.StartTime.ToUniversalTime(), owner.StartedUtc, TimeSpan.FromSeconds(1));
            Assert.True(ProfileLock.IsHeld(profile));
        }

        Assert.Empty(ProfileLock.Owners(profile)!);
        Assert.False(ProfileLock.IsHeld(profile));
    }

    [Fact]
    public async Task EndRestartsEndsWhatTookTheProfileAfterTheCloseAndThePreviousOwner()
    {
        var (earlier, earlierOwner) = await HoldAsync();
        var closing = DateTime.UtcNow;
        var (restarted, _) = await HoldAsync();

        await OwnBrowser.EndRestartsAsync(profile, [], closing, "powershell.exe", CancellationToken.None);

        Assert.True(restarted.WaitForExit(5000));
        Assert.False(earlier.HasExited);
        Assert.Equal([earlierOwner], ProfileLock.Owners(profile));
        Assert.True(ProfileLock.IsHeld(profile));

        await OwnBrowser.EndRestartsAsync(profile, [earlierOwner], DateTime.UtcNow, "powershell.exe", CancellationToken.None);

        Assert.True(earlier.WaitForExit(5000));
        Assert.False(ProfileLock.IsHeld(profile));
    }

    [Fact]
    public async Task EndRestartsWaitsForTheSuccessorTheClosedProcessStartedAndEndsIt()
    {
        // Like Edge finishing an update: the closing process starts its successor, which takes the profile a bit later.
        var successorCommand = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(
            $"Start-Sleep -Milliseconds 800; $f = [IO.File]::Open('{LockFile}', 'OpenOrCreate', 'ReadWrite', 'ReadWrite'); Start-Sleep 60"));
        var closing = DateTime.UtcNow;
        var closed = StartPowerShell(
            "$p = Start-Process powershell.exe -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile','-NonInteractive','-EncodedCommand','"
            + successorCommand + "'; [Console]::Out.WriteLine($p.Id); [Console]::Out.Flush(); Start-Sleep 60",
            readOutput: true);
        using var successor = Process.GetProcessById(int.Parse((await closed.StandardOutput.ReadLineAsync())!, CultureInfo.InvariantCulture));
        holders.Add(Process.GetProcessById(successor.Id));
        Assert.False(ProfileLock.IsHeld(profile));

        await OwnBrowser.EndRestartsAsync(profile, [new ProfileLock.Owner(closed.Id, closed.StartTime.ToUniversalTime())],
            closing, "powershell.exe", CancellationToken.None);

        Assert.True(successor.HasExited);
        Assert.False(ProfileLock.IsHeld(profile));
    }

    [Fact]
    public async Task IsRunningTellsTheProcessApartFromALaterOneWithTheSameId()
    {
        var (holder, owner) = await HoldAsync();

        Assert.True(ProfileLock.IsRunning(owner));
        Assert.False(ProfileLock.IsRunning(owner with { StartedUtc = owner.StartedUtc.AddMinutes(-5) }));

        holder.Kill();
        Assert.True(holder.WaitForExit(5000));
        Assert.False(ProfileLock.IsRunning(owner));
    }

    [Fact]
    public async Task EndRestartsDoesNotWaitWhenTheClosedProcessStartedNothing()
    {
        var closing = DateTime.UtcNow;
        var closed = StartPowerShell("Start-Sleep 60");
        var unrelated = StartPowerShell("Start-Sleep 60");
        await Task.Delay(300);
        var timer = Stopwatch.StartNew();

        await OwnBrowser.EndRestartsAsync(profile, [new ProfileLock.Owner(closed.Id, closed.StartTime.ToUniversalTime())],
            closing, "powershell.exe", CancellationToken.None);

        Assert.True(timer.ElapsedMilliseconds < 1000, $"took {timer.ElapsedMilliseconds} ms");
        Assert.False(unrelated.HasExited);
    }
}
