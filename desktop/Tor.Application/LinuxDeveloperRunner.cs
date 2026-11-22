using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Tor.Application;

public static class LinuxDeveloperRunner
{
    public static async Task<JsonElement> RunAsync(string action, string source, string workspace, string cache,
        string run, string approval, Action<string> log, CancellationToken token, string? wslDistribution = null,
        string? wslUser = null)
    {
        token.ThrowIfCancellationRequested();
        var developer = Path.Combine(AppContext.BaseDirectory, "developer");
        bool wsl = wslDistribution is not null;
        if (wsl)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(wslDistribution) ||
                wslDistribution.Length > 128 || wslDistribution.Any(char.IsControl) || wslDistribution.StartsWith('-') ||
                wslDistribution.IndexOfAny(['/', '\\', ':']) >= 0)
                throw new ArgumentException("Select an installed Ubuntu 24.04 WSL2 distribution.");
            if (!string.IsNullOrEmpty(wslUser) && !System.Text.RegularExpressions.Regex.IsMatch(wslUser, @"\A[a-z_][a-z0-9_-]{0,31}\z"))
                throw new ArgumentException("Enter the name of a regular user in the selected WSL distribution.");
        }
        var start = new ProcessStartInfo(wsl ? Path.Combine(Environment.SystemDirectory, "wsl.exe") : "/usr/bin/python3")
        {
            WorkingDirectory = developer,
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (wsl)
        {
            start.ArgumentList.Add("--distribution");
            start.ArgumentList.Add(wslDistribution!);
            if (!string.IsNullOrEmpty(wslUser))
            {
                start.ArgumentList.Add("--user");
                start.ArgumentList.Add(wslUser);
            }
            foreach (var arg in new[] { "--cd", developer, "--exec",
                "/usr/bin/env", "-i", "PATH=/usr/bin:/bin", "LC_ALL=C.UTF-8", "/usr/bin/python3" })
                start.ArgumentList.Add(arg);
        }
        else
        {
            start.Environment.Clear();
            start.Environment["PATH"] = "/usr/bin:/bin";
            start.Environment["LC_ALL"] = "C.UTF-8";
        }
        var wslGate = wsl ? """
            import platform
            host = platform.freedesktop_os_release()
            release = platform.release().lower()
            if ("wsl2" not in release or
                (host.get("ID"), host.get("VERSION_ID"), platform.machine()) != ("ubuntu", "24.04", "x86_64")):
                sys.exit("Select an Ubuntu 24.04 x64 distribution running in WSL2.")
            if os.geteuid() == 0:
                sys.exit("The selected distribution started as root. Enter an existing regular Linux username in WSL user.")
            """ + "\n" : "";
        foreach (var arg in new[] { "-IB", "-c", "import os, runpy, sys\n" + wslGate + "sys.path.insert(0, os.getcwd()); " +
            "runpy.run_module('scripts.native_linux.manager', run_name='__main__')", action,
            "--source", source, "--workspace", workspace, "--cache", cache, "--run", run, "--approval", approval })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start the Linux Developer adapter.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = ReadLogAsync(process.StandardError, log);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            process.StandardInput.Close();
            if (action == "install")
            {
                // The worker checks cancellation before delegating to the package manager.
                await process.WaitForExitAsync();
            }
            else
            {
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25)); }
                catch (TimeoutException)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
                throw;
            }
        }
        finally { await Task.WhenAll(output, errors); }
        if (process.ExitCode != 0)
        {
            var detail = (await errors).Replace("\0", "").Trim();
            if (detail.Length == 0) detail = (await output).Replace("\0", "").Trim();
            throw new IOException(detail.Length == 0 && wsl
                ? "The selected WSL2 distribution could not start. Check Ubuntu, its default user and Python." : detail);
        }
        using var document = JsonDocument.Parse(await output);
        return document.RootElement.Clone();
    }

    private static async Task<string> ReadLogAsync(StreamReader reader, Action<string> log)
    {
        var buffer = new StringBuilder();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            line = line.Replace("\0", "");
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (buffer.Length < 4096) buffer.AppendLine(line);
            log(line);
        }
        return buffer.ToString();
    }
}
