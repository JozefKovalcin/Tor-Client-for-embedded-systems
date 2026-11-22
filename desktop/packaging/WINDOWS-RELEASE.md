# Tor Manager for Windows x64

Extract the entire ZIP and run `Start Tor Manager.cmd`. The package includes .NET
and the native Tor client. Verify the ZIP SHA-256 against the accompanying
release evidence before extracting it. `manifest.json` inventories every
payload with its byte count and SHA-256.

1. In **Real Offline**, start Tor and check that the dashboard reports a
   verified runtime and authenticated Control. Select **Stop Tor** when done.
2. For peer communication, select **Real Online**, start Tor and wait for
   bootstrap. On **Peers**, create the local TLS identity and verify the
   other peer's full fingerprint over a trusted channel before pairing.
   Choose that contact under **Paired contact**. The host can create a saved
   onion address and share it with the contact.
3. In **Developer**, choose **Windows x64** for MSYS2 UCRT64 or **Linux x64**
   for Ubuntu 24.04 in WSL2. Use the name shown by `wsl -l -v` under
   **Ubuntu WSL2 distribution**. If the distribution defaults to root,
   enter the regular Linux account under **WSL user**. Expand **Advanced**
   to set the source and workspace paths. Scan the tools, approve compilation, then select
   **Build and verify**. Embedded Yocto is planned.
4. **Builds** lists portable archives in `builds/windows-x64/` and
   `builds/linux-x64/`. To import an archive for use, enter the producer's
   SHA-256. Change Tor on the **Dashboard** while the current session is stopped.

The default writable state is under `%LOCALAPPDATA%\TorManagerOffline`.
For an isolated instance, pass `--state-dir` with an absolute path outside
the extracted directory. Keep that directory private. It can contain Tor
identities, contact pins and encrypted message state.

Runtime approvals live under `%LOCALAPPDATA%\TorManagerRuntimeSelection\catalogue`.
Keep the exact archive bytes when moving the whole folder. An existing approval
still applies under the same Windows account on the same computer. On another
computer, re-import the archive with the producer's SHA-256.

## Build the local candidate

Run from the repository root on Windows x64 with SDK 11.0.100. Verify the
local NuGet feed against the application package inventory and
`windows-runtime-packs.json` before restoring. Supply a previously verified
static Tor package with its original source manifest and license files.

```powershell
dotnet restore desktop/Tor.Desktop/Tor.Desktop.csproj --locked-mode -p:RuntimeIdentifier=win-x64 -p:SelfContained=true --source $feed --packages $cache -p:NuGetAudit=false
python -B -m desktop.packaging.pack_windows_release --build-publish --publish $publish --feed $feed --tor-runtime $tor --objdump $objdump --system32 "$env:SystemRoot\System32" --version $version --out $zip
```

Use a new directory for `$publish`. The command records the source commit
and the published application hashes before packaging. To repackage this
output, omit `--build-publish` and use the same source commit.

The packager checks the reviewed assets, signed archive hashes, framework
runtime list, bundled licenses and native DLL import closure on the local
host. It packages the selected files, then verifies the ZIP entries against
the inventory. Clean-host and public Tor qualification require separate runs.
