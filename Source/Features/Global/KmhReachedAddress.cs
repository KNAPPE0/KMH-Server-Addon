using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading.Tasks;

namespace KMHServerAddon.Features.Global
{
    // Whether the address a player's game reached is this server's, for a v3 ticket Global could not match: one of its own
    // interface addresses on its own port, or one its owner listed in JoinAddresses. A private one counts only for a
    // connection that itself came from a private address, since the same private address exists on every network.
    internal static class KmhReachedAddress
    {
        internal static bool IsMine(string reached, IPAddress remote, int ownPort, IReadOnlyList<string> joinAddresses,
                                    Func<IEnumerable<IPAddress>> interfaces = null, Func<string, IPAddress[]> resolve = null)
        {
            if (!TrySplit(reached, out string host, out int port) || !IPAddress.TryParse(host, out IPAddress ip)) return false;
            if (KmhJoinTicketHandler.IsLocal(ip) && !KmhJoinTicketHandler.IsLocal(remote)) return false;
            if (port == ownPort && (interfaces ?? Interfaces)().Any(a => Same(a, ip))) return true;
            foreach (string entry in joinAddresses ?? (IReadOnlyList<string>)Array.Empty<string>())
            {
                if (!TrySplit(entry, out string h, out int p) || p != port) continue;
                IPAddress[] want = IPAddress.TryParse(h, out IPAddress literal) ? new[] { literal } : (resolve ?? Resolve)(h);
                if (want.Any(a => Same(a, ip))) return true;
            }
            return false;
        }

        // host:port or [v6]:port; a name only in the owner's own list.
        internal static bool TrySplit(string endpoint, out string host, out int port)
        {
            host = ""; port = 0;
            string e = (endpoint ?? "").Trim();
            int colon = e.LastIndexOf(':');
            if (colon <= 0 || colon == e.Length - 1 || e.Length > 200) return false;
            host = e.Substring(0, colon).Trim('[', ']');
            return host.Length > 0 && host.IndexOf('/') < 0
                && int.TryParse(e.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port > 0 && port <= 65535;
        }

        private static bool Same(IPAddress a, IPAddress b) => a != null && b != null && Normal(a).Equals(Normal(b));

        private static IPAddress Normal(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6) return ip.MapToIPv4();
            return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? new IPAddress(ip.GetAddressBytes()) : ip;
        }

        private static readonly object _lock = new object();
        private static IPAddress[] _interfaces = Array.Empty<IPAddress>();
        private static long _interfacesUntil;
        private static readonly Dictionary<string, (IPAddress[] Found, long Until)> _resolved = new Dictionary<string, (IPAddress[], long)>(StringComparer.OrdinalIgnoreCase);

        // Read a minute at a time: a join should not enumerate every adapter.
        private static IEnumerable<IPAddress> Interfaces()
        {
            long now = Environment.TickCount64;
            lock (_lock) if (now < _interfacesUntil) return _interfaces;
            IPAddress[] found;
            try
            {
                found = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(u => u.Address))
                    .ToArray();
            }
            catch (Exception) { found = Array.Empty<IPAddress>(); }
            lock (_lock) { _interfaces = found; _interfacesUntil = now + 60_000; }
            return found;
        }

        // The owner's own names only, cached five minutes and time-bounded so a dead nameserver holds no join long.
        private static IPAddress[] Resolve(string host)
        {
            long now = Environment.TickCount64;
            lock (_lock) if (_resolved.TryGetValue(host, out var hit) && hit.Until > now) return hit.Found;
            IPAddress[] found;
            try
            {
                Task<IPAddress[]> lookup = Dns.GetHostAddressesAsync(host);
                found = lookup.Wait(TimeSpan.FromSeconds(2)) ? lookup.Result : Array.Empty<IPAddress>();
            }
            catch (Exception) { found = Array.Empty<IPAddress>(); }
            lock (_lock)
            {
                if (_resolved.Count >= 64) _resolved.Clear();
                _resolved[host] = (found, now + 300_000);
            }
            return found;
        }
    }
}
