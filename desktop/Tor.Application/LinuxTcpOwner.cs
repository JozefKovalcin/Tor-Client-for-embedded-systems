using System.Buffers.Binary;
using System.Globalization;
using System.Net;

namespace Tor.Application;

internal static class LinuxTcpOwner
{
    internal static bool OwnsListener(int pid, int port) => Owns(pid, port, null);

    internal static bool OwnsPeer(int pid, int port, IPEndPoint remote) =>
        remote.Address.Equals(IPAddress.Loopback) && Owns(pid, port, remote);

    private static string ProcEndpoint(IPEndPoint endpoint) =>
        BinaryPrimitives.ReadUInt32LittleEndian(endpoint.Address.GetAddressBytes()).ToString("X8", CultureInfo.InvariantCulture) +
        ":" + endpoint.Port.ToString("X4", CultureInfo.InvariantCulture);

    private static bool Owns(int pid, int port, IPEndPoint? remote)
    {
        var path = "/proc/" + pid.ToString(CultureInfo.InvariantCulture);
        var local = ProcEndpoint(new(IPAddress.Loopback, port));
        var peer = remote is null ? "00000000:0000" : ProcEndpoint(remote);
        var socketState = remote is null ? "0A" : "01";
        try
        {
            var sockets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var descriptor in Directory.EnumerateFileSystemEntries(path + "/fd"))
                if (new FileInfo(descriptor).LinkTarget is { } target && target.StartsWith("socket:[", StringComparison.Ordinal))
                    sockets.Add(target);
            foreach (var line in File.ReadLines(path + "/net/tcp"))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length >= 10 && fields[1] == local && fields[2] == peer && fields[3] == socketState &&
                    sockets.Contains("socket:[" + fields[9] + "]")) return true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return false;
    }
}
