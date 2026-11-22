using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tor.Adapters.Windows;
using Tor.Core;

namespace Tor.Application;

public sealed record PortableBuild(string Path, string Target, string Version, string Profile, string Sha256, string Status)
{
    public string Display => $"{Version} · {Target} · {Profile} · {Status}";
    public bool CanRun => Status == "Approved for this computer";
}

public sealed class PortableBuilds(string root, string approvals)
{
    public const string Windows = "windows-x64", Linux = "linux-x64";
    public static string LocalTarget => OperatingSystem.IsWindows() ? Windows : Linux;
    private const int MaximumBytes = 128 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex Digest = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Dll = new(@"\A[a-z0-9][a-z0-9_.-]{0,95}\.dll\z", RegexOptions.CultureInvariant);
    private const DllCharacteristics RequiredPeFlags = DllCharacteristics.DynamicBase |
        DllCharacteristics.NxCompatible | DllCharacteristics.HighEntropyVirtualAddressSpace;
    private sealed record Approval(string Machine, string Target, string Version, string Profile, VerifiedFile[] Files, bool LocallyTested);
    private sealed record Package(string Target, IReadOnlyDictionary<string, byte[]> Files, string? Version);

    public static string ProductDirectory(string applicationDirectory) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(applicationDirectory)) == "app" &&
        File.Exists(Path.Combine(applicationDirectory, "..", "tor-manager.layout"))
            ? Path.GetFullPath(Path.Combine(applicationDirectory, "..")) : Path.GetFullPath(applicationDirectory);

    public static PortableBuilds ForApplication(string applicationDirectory)
    {
        string settings;
        if (OperatingSystem.IsWindows())
            settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TorManagerRuntimeSelection");
        else
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
            settings = Path.Combine(Path.IsPathFullyQualified(xdg ?? "") ? xdg! :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state"),
                "tor-manager", "runtime-selection");
        }
        return new(Path.Combine(ProductDirectory(applicationDirectory), "builds"), Path.Combine(settings, "catalogue"));
    }

    public string DirectoryPath => root;

    public IReadOnlyList<PortableBuild> List(CancellationToken token = default)
    {
        var result = new List<PortableBuild>();
        foreach (var target in new[] { Windows, Linux })
        {
            var folder = Path.Combine(root, target);
            if (!Directory.Exists(folder)) continue;
            var files = new VerifiedFileStore(folder);
            foreach (var path in Directory.EnumerateFiles(folder, "*" + Extension(target)).Order(StringComparer.Ordinal).Take(256))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var hash = HashArchive(files.Resolve(Path.GetFileName(path)));
                    var approval = ReadApproval(hash);
                    bool trusted = approval is not null && approval.Target == target;
                    result.Add(new(path, target, trusted ? approval!.Version : Path.GetFileName(path),
                        trusted ? approval!.Profile : "Unreviewed", hash,
                        trusted && target == LocalTarget && approval!.LocallyTested ? "Approved for this computer" :
                        trusted ? "Verified for transfer" : target == LocalTarget ? "Needs approval" : "For another platform · needs approval"));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
                { result.Add(new(path, target, Path.GetFileName(path), "Unavailable", "", "Unreadable or invalid")); }
            }
        }
        return result;
    }

    public async Task<PortableBuild> ImportAsync(string archive, string expected, CancellationToken token = default) =>
        await AdmitAsync(archive, expected, null, null, token).ConfigureAwait(false);

    // The platform build runner supplies its verified output and separate offline evidence.
    public Task<PortableBuild> PublishAsync(string archive, string expected, string? version, string profile, CancellationToken token) =>
        AdmitAsync(archive, expected, version, profile, token);

    private async Task<PortableBuild> AdmitAsync(string archive, string expected, string? builtVersion, string? profile, CancellationToken token)
    {
        expected = expected.Trim().ToLowerInvariant();
        if (!Digest.IsMatch(expected)) throw new InvalidDataException("Enter the SHA-256 from the original trusted build.");
        archive = Path.GetFullPath(archive);
        var target = archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? Windows :
            archive.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ? Linux :
            throw new InvalidDataException("Choose a Windows ZIP or Linux .tar.gz runtime archive.");
        if (target != LocalTarget && profile is null)
            throw new InvalidDataException("Import this build on its matching operating system to approve it for use.");
        var bytes = ReadArchive(archive);
        if (Hash(bytes) != expected) throw new InvalidDataException("Archive SHA-256 does not match the trusted build.");
        var package = ValidateArchive(bytes, target);
        EnsurePrivateRoot();
        var stage = Path.Combine(approvals, "pending-" + Guid.NewGuid().ToString("N"));
        PrivateStorage.CreateNewDirectory(stage);
        try
        {
            string version = builtVersion ?? package.Version ?? "";
            var pins = package.Files.Select(row => new VerifiedFile(row.Key, Hash(row.Value))).ToArray();
            bool local = target == LocalTarget;
            if (local)
            {
                foreach (var item in package.Files)
                {
                    var destination = Path.Combine(stage, item.Key.Replace('/', Path.DirectorySeparatorChar));
                    var parent = Path.GetDirectoryName(destination)!;
                    if (!Directory.Exists(parent)) PrivateStorage.CreateNewDirectory(parent);
                    using var output = PrivateStorage.OpenPrivateFile(destination, FileMode.CreateNew);
                    output.Write(item.Value);
                    output.Flush(flushToDisk: true);
                }
                version = await RuntimeSmokeAsync(stage, pins, package.Version, token).ConfigureAwait(false);
            }
            if (!System.Version.TryParse(version, out _)) throw new InvalidDataException("The Tor version is missing from the verified build.");
            profile ??= target == Linux ? "native-linux" : pins.Length > 2 ? "optimized-shared" : "optimized-static";
            if (profile is not ("native-linux" or "optimized-static" or "optimized-shared"))
                throw new InvalidDataException("Unknown build profile.");
            var record = new Approval(MachineIdentity(), target, version, profile, pins, local);
            using var lease = PrivateStorage.OpenPrivateFile(Path.Combine(approvals, "catalogue.lock"), FileMode.OpenOrCreate);
            token.ThrowIfCancellationRequested();
            var folder = Path.Combine(root, target);
            Directory.CreateDirectory(folder);
            var store = new VerifiedFileStore(folder);
            var archiveParent = Path.GetDirectoryName(archive);
            var alreadyInCatalogue = string.Equals(archiveParent, Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            var published = store.Resolve(alreadyInCatalogue ? Path.GetFileName(archive) :
                $"tor-{version}-{profile}-{expected[..12]}{Extension(target)}");
            if (!File.Exists(published))
            {
                var pending = store.Resolve("pending-" + Guid.NewGuid().ToString("N") + ".part");
                try
                {
                    using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    { output.Write(bytes); output.Flush(flushToDisk: true); }
                    File.Move(pending, published);
                }
                finally { if (File.Exists(pending)) File.Delete(pending); }
            }
            if (HashArchive(published) != expected)
                throw new InvalidDataException("An existing archive with the same name differs from the approved build.");
            var saved = Path.Combine(approvals, expected);
            if (local)
            {
                if (!Directory.Exists(saved)) Directory.Move(stage, saved);
                VerifyFiles(saved, pins);
            }
            var manifest = Path.Combine(approvals, expected + ".json");
            var receipt = Path.Combine(approvals, "receipt-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var output = PrivateStorage.OpenPrivateFile(receipt, FileMode.CreateNew))
                { JsonSerializer.Serialize(output, record, Json); output.Flush(flushToDisk: true); }
                File.Move(receipt, manifest, overwrite: true);
            }
            finally { if (File.Exists(receipt)) File.Delete(receipt); }
            return new(published, target, version, profile, expected, local ? "Approved for this computer" : "Verified for transfer");
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }

    public OfflineTorService OpenSession(PortableBuild build, string state)
    {
        var approved = RequireApproved(build);
        return CreateSession(Path.Combine(approvals, build.Sha256), state, approved.Files);
    }

    public void VerifySelection(PortableBuild build) => _ = RequireApproved(build);

    private Approval RequireApproved(PortableBuild build)
    {
        if (!Digest.IsMatch(build.Sha256) || build.Target != LocalTarget)
            throw new InvalidDataException("The selected build is missing a compatible approval.");
        var folder = new VerifiedFileStore(Path.Combine(root, build.Target));
        var path = folder.Resolve(Path.GetFileName(build.Path));
        if (!string.Equals(path, Path.GetFullPath(build.Path), OperatingSystem.IsWindows() ?
            StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) || HashArchive(path) != build.Sha256)
            throw new InvalidDataException("The published archive changed after approval.");
        var approved = ReadApproval(build.Sha256);
        if (approved is not { LocallyTested: true } || approved.Target != LocalTarget)
            throw new InvalidDataException("Approve this build on this computer before starting Tor.");
        VerifyFiles(Path.Combine(approvals, build.Sha256), approved.Files);
        return approved;
    }

    private static OfflineTorService CreateSession(string runtime, string state, VerifiedFile[] pins)
    {
        if (OperatingSystem.IsWindows())
            return OfflineTorService.CreateWindows(PinnedWindowsRuntime.FromVerifiedFiles(runtime, pins), state);
        if (OperatingSystem.IsLinux())
            return OfflineTorService.CreateLinux(runtime, state, pins.Single());
        throw new PlatformNotSupportedException("A Windows or Linux x64 runtime is required.");
    }

    private Approval? ReadApproval(string hash)
    {
        if (!Directory.Exists(approvals)) return null;
        PrivateStorage.RequireOwnerOnly(approvals);
        var path = new VerifiedFileStore(approvals).Resolve(hash + ".json");
        if (!File.Exists(path)) return null;
        PrivateStorage.RequireOwnerOnlyFile(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 65_536) throw new InvalidDataException("Build approval is too large.");
        var result = JsonSerializer.Deserialize<Approval>(stream, Json);
        if (result?.Machine != MachineIdentity()) return null;
        if (result.Target is not (Windows or Linux) || !System.Version.TryParse(result.Version, out _) ||
            result.Profile is not ("native-linux" or "optimized-static" or "optimized-shared") ||
            result.Files is not { Length: > 0 and <= 32 } ||
            result.Files.Any(file => file is null || file.Sha256 is null || !Digest.IsMatch(file.Sha256)))
            throw new InvalidDataException("Invalid local build approval.");
        return result;
    }

    private static void VerifyFiles(string folder, IEnumerable<VerifiedFile> files)
    {
        PrivateStorage.RequireOwnerOnly(folder);
        var store = new VerifiedFileStore(folder);
        foreach (var file in files)
        {
            PrivateStorage.RequireOwnerOnlyFile(store.Resolve(file.Ref));
            store.Verify(file);
        }
    }

    private void EnsurePrivateRoot()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(approvals)!);
        if (!Directory.Exists(approvals))
            try { PrivateStorage.CreateNewDirectory(approvals); }
            catch (IOException) when (Directory.Exists(approvals)) { }
        PrivateStorage.RequireOwnerOnly(approvals);
    }

    private static string MachineIdentity()
    {
        var identity = OperatingSystem.IsWindows()
            ? Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography")?.GetValue("MachineGuid") as string
            : File.ReadAllText("/etc/machine-id").Trim();
        return Guid.TryParse(identity, out var parsed) ? Hash(Encoding.ASCII.GetBytes(parsed.ToString("N"))) :
            throw new IOException("A local machine identity is required for runtime approvals.");
    }

    private static string Extension(string target) => target == Windows ? ".zip" : ".tar.gz";
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string HashArchive(string path)
    {
        using var input = OpenArchive(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    private static FileStream OpenArchive(string path)
    {
        var store = new VerifiedFileStore(Path.GetDirectoryName(path)!);
        var stream = new FileStream(store.Resolve(Path.GetFileName(path)), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is > 0 and <= MaximumBytes) return stream;
        stream.Dispose();
        throw new InvalidDataException("Runtime archive is empty or exceeds 128 MiB.");
    }

    private static byte[] ReadArchive(string path)
    {
        using var input = OpenArchive(path);
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new IOException("Archive grew while being read.");
        return bytes;
    }

    private static Package ValidateArchive(byte[] bytes, string target)
    {
        using var source = new MemoryStream(bytes, writable: false);
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        void Add(string name, Stream data, long size)
        {
            Tor.Contracts.ContractReference.Require(name);
            if (size < 0 || (total += size) > MaximumBytes || files.Count >= 128 || files.ContainsKey(name))
                throw new InvalidDataException("Archive contains duplicate or oversized files.");
            var content = new byte[size];
            data.ReadExactly(content);
            if (data.ReadByte() != -1) throw new InvalidDataException("Archive entry differs from its declared size.");
            files.Add(name, content);
        }
        if (target == Windows)
        {
            using var archive = new ZipArchive(source, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                var type = (entry.ExternalAttributes >> 16) & 0xf000;
                if (type is not (0 or 0x8000) || (entry.ExternalAttributes & 0x400) != 0)
                    throw new InvalidDataException("Archive links and special files are unsupported.");
                using var data = entry.Open();
                Add(entry.FullName, data, entry.Length);
            }
            using var report = JsonDocument.Parse(Get(files, "package-report.json"));
            var root = report.RootElement;
            if (root.GetProperty("status").GetString() != "PASS") throw new InvalidDataException("Windows package report is not verified.");
            CheckInventory(files, root.GetProperty("files").EnumerateObject().Select(row => (row.Name, row.Value)), "package-report.json");
            var runtime = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var row in root.GetProperty("pe").EnumerateObject())
            {
                if (row.Name != "tor.exe" && !Dll.IsMatch(row.Name) ||
                    row.Name.StartsWith("msys-", StringComparison.Ordinal) || row.Name.StartsWith("cygwin", StringComparison.Ordinal))
                    throw new InvalidDataException("Unexpected executable in the Windows runtime inventory.");
                var content = Get(files, row.Name);
                using var pe = new PEReader(new MemoryStream(content, writable: false));
                if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.PEHeader?.Magic != PEMagic.PE32Plus ||
                    (pe.PEHeaders.PEHeader.DllCharacteristics & RequiredPeFlags) != RequiredPeFlags ||
                    pe.PEHeaders.CoffHeader.Characteristics.HasFlag(Characteristics.Dll) != (row.Name != "tor.exe"))
                    throw new InvalidDataException("Windows runtime must contain x64 PE executable and DLL files.");
                runtime.Add(row.Name, content);
            }
            if (!runtime.ContainsKey("tor.exe") || files.Keys.Any(name =>
                name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !runtime.ContainsKey(name)))
                throw new InvalidDataException("The Windows runtime executable inventory is incomplete.");
            using var manifest = JsonDocument.Parse(Get(files, "source-manifest.json"));
            var version = manifest.RootElement.GetProperty("sources").EnumerateArray()
                .Single(row => row.GetProperty("name").GetString() == "tor").GetProperty("version").GetString();
            return new(target, runtime, version);
        }

        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
                throw new InvalidDataException("Linux runtime archives must contain regular files only.");
            Add(entry.Name, entry.DataStream, entry.Length);
        }
        using var inventory = JsonDocument.Parse(Get(files, "runtime-inventory.json"));
        var linux = inventory.RootElement;
        if (linux.GetProperty("schemaVersion").GetInt32() != 1 ||
            linux.GetProperty("targetId").GetString() != "linux-x86_64-glibc239-v1")
            throw new InvalidDataException("Expected a Linux x64 glibc runtime inventory.");
        CheckInventory(files, linux.GetProperty("files").EnumerateArray()
            .Select(row => (row.GetProperty("destinationRef").GetString()!, row)), "runtime-inventory.json");
        var binary = Get(files, "bin/tor");
        if (binary.Length < 64 || !binary.AsSpan(0, 7).SequenceEqual(new byte[] { 127, 69, 76, 70, 2, 1, 1 }) ||
            BinaryPrimitives.ReadUInt16LittleEndian(binary.AsSpan(16)) != 3 ||
            BinaryPrimitives.ReadUInt16LittleEndian(binary.AsSpan(18)) != 62)
            throw new InvalidDataException("Linux runtime must contain an x64 ELF PIE executable.");
        if (files.Keys.Any(name => name is not ("runtime-inventory.json" or "bin/tor") &&
            !Regex.IsMatch(name, @"\Alicenses/(tor|openssl|zlib|libevent|libseccomp)-LICENSE\.txt\z")))
            throw new InvalidDataException("Unexpected file in Linux runtime.");
        return new(target, new Dictionary<string, byte[]> { ["bin/tor"] = binary }, null);
    }

    private static byte[] Get(Dictionary<string, byte[]> files, string name) =>
        files.TryGetValue(name, out var bytes) ? bytes : throw new InvalidDataException("Required runtime file is missing.");

    private static void CheckInventory(Dictionary<string, byte[]> files, IEnumerable<(string Name, JsonElement Row)> rows, string manifest)
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { manifest };
        foreach (var (name, row) in rows)
        {
            var content = Get(files, name);
            if (!expected.Add(name) || row.GetProperty("bytes").GetInt64() != content.Length ||
                row.GetProperty("sha256").GetString() != Hash(content))
                throw new InvalidDataException("Archive content differs from the runtime inventory.");
        }
        if (!expected.SetEquals(files.Keys)) throw new InvalidDataException("Archive contains unlisted files.");
    }

    private static async Task<string> RuntimeSmokeAsync(string runtime, VerifiedFile[] pins, string? expected, CancellationToken token)
    {
        var executable = Path.Combine(runtime, LocalTarget == Windows ? "tor.exe" : "bin/tor");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var scratch = Path.Combine(Path.GetDirectoryName(runtime)!, "smoke-" + Guid.NewGuid().ToString("N"));
        PrivateStorage.CreateNewDirectory(scratch);
        var config = Path.Combine(scratch, "torrc");
        var defaults = Path.Combine(scratch, "defaults");
        File.WriteAllText(config, "DisableNetwork 1\nSocksPort 0\nRunAsDaemon 0\n");
        File.WriteAllText(defaults, "# Empty managed defaults\n");
        try
        {
            var version = await ProbeAsync(executable, scratch, ["--version"], token).ConfigureAwait(false);
            var match = Regex.Match(version, @"(?m)^Tor version ([0-9]+(?:\.[0-9]+){2,3})(?:[\.\s]|$)");
            if (!match.Success || expected is not null && match.Groups[1].Value != expected)
                throw new InvalidDataException("Tor reported a different version from the approved build.");
            await ProbeAsync(executable, scratch, ["--defaults-torrc", defaults, "-f", config,
                "--DataDirectory", scratch.Replace('\\', '/'), "--verify-config"], token).ConfigureAwait(false);
            await using var tor = CreateSession(runtime, Path.Combine(scratch, "state"), pins);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                await tor.StartAsync(limit.Token).ConfigureAwait(false);
                await foreach (var snapshot in tor.WatchAsync(limit.Token).ConfigureAwait(false))
                {
                    if (snapshot.SessionStatus == TorSessionStatus.RunningOffline &&
                        snapshot.ControlStatus == TorControlStatus.Authenticated) break;
                    if (snapshot.SessionStatus is TorSessionStatus.Failed or TorSessionStatus.Interrupted ||
                        snapshot.PackageStatus is RuntimePackageStatus.Blocked or RuntimePackageStatus.Invalid)
                        throw new IOException(snapshot.LastError ?? "Tor did not start offline.");
                }
                await tor.StopAsync(limit.Token).ConfigureAwait(false);
                if (tor.Snapshot.ProcessId is not null || tor.Snapshot.CurrentTask?.RawExitCode != 0)
                    throw new IOException("Offline Tor did not confirm exit code 0.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new IOException("Offline Tor did not authenticate and shut down within the time limit."); }
            return match.Groups[1].Value;
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    private static async Task<string> ProbeAsync(string executable, string workingDirectory, string[] args, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows())
        {
            start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            start.Environment["PATH"] = Environment.SystemDirectory;
        }
        else start.Environment["LC_ALL"] = "C";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        Process? started;
        try { started = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception failure) when (OperatingSystem.IsLinux() && failure.NativeErrorCode == 2)
        { throw new IOException("The Linux dynamic loader required by this build is missing.", failure); }
        using var process = started ?? throw new IOException("Could not start offline Tor verification.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new IOException("Tor verification timed out.");
        }
        if (process.ExitCode != 0)
        {
            var raw = (await error.ConfigureAwait(false)).Replace(executable, "<tor executable>", StringComparison.Ordinal);
            var glibc = Regex.Match(raw, @"\b(GLIBC_[0-9.]+)['\x60]? not found");
            var library = Regex.Match(raw, @"error while loading shared libraries: ([a-zA-Z0-9_.+-]+)");
            var summary = glibc.Success ? $"This build was compiled for a newer Linux release. It needs {glibc.Groups[1].Value}." :
                library.Success ? $"Required system library is missing: {library.Groups[1].Value}." :
                $"Offline Tor verification failed (exit {process.ExitCode}).";
            throw new IOException(summary, raw.Length == 0 ? null : new IOException(raw[..Math.Min(raw.Length, 512)].Trim()));
        }
        return await output.ConfigureAwait(false);
    }
}
