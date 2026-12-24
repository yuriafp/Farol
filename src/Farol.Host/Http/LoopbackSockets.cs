using System.Net;
using System.Net.Sockets;

namespace Farol.Host.Http;

/// <summary>
/// The two loopback addresses at one port, bound before the server is built: a port in use stops Farol before it loads
/// anything, and port 0 becomes one free port on both (spec 006, AC-143, AC-145, AC-147).
/// </summary>
internal sealed class LoopbackSockets
{
    private const int Attempts = 20;
    private readonly Dictionary<IPAddress, Socket> _sockets;

    private LoopbackSockets(int port, Dictionary<IPAddress, Socket> sockets)
    {
        Port = port;
        _sockets = sockets;
    }

    public int Port { get; }

    public IReadOnlyCollection<IPAddress> Addresses => _sockets.Keys;

    public Socket this[EndPoint endpoint] => _sockets[((IPEndPoint)endpoint).Address];

    public static LoopbackSockets Bind(int port)
    {
        for (var attempt = 1; ; attempt++)
        {
            var first = Bind(IPAddress.Loopback, port);
            var chosen = ((IPEndPoint)first.LocalEndPoint!).Port;
            var sockets = new Dictionary<IPAddress, Socket> { [IPAddress.Loopback] = first };
            try
            {
                if (TryBindIPv6(chosen) is { } second)
                {
                    sockets[IPAddress.IPv6Loopback] = second;
                }

                return new LoopbackSockets(chosen, sockets);
            }
            catch (StartupException) when (port == 0 && attempt < Attempts)
            {
                first.Dispose(); // Free on one address only: another one.
            }
            catch
            {
                first.Dispose();
                throw;
            }
        }
    }

    /// <summary>Null on a machine without IPv6, where 127.0.0.1 alone serves.</summary>
    private static Socket? TryBindIPv6(int port)
    {
        if (!Socket.OSSupportsIPv6)
        {
            return null;
        }

        try
        {
            return Bind(IPAddress.IPv6Loopback, port);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported)
        {
            return null;
        }
    }

    private static Socket Bind(IPAddress address, int port)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Without it, another process could bind the same port over this one and be sent the token.
                socket.ExclusiveAddressUse = true;
            }

            var endpoint = new IPEndPoint(address, port);
            socket.Bind(endpoint);

            // Listening at once: Linux lets two sockets that only bound share a port, and a second server would fail later.
            socket.Listen();
            return socket;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            socket.Dispose();
            throw new StartupException(ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"Port {port} is in use on {address}. Give another one with --http-port, or 0 for any free port."
                : $"This machine does not let Farol listen on port {port} of {address}: it is reserved, or another program holds it alone. Give another one with --http-port, or 0 for any free port.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
