using System;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace SkreetOs
{
    // Why the hub couldn't be reached, in words the person can act on (docs/phone-hub-setup.md has the matching steps).
    // Built only from the kind of failure and the hub's host name, never from an exception's own text, so no request, header or
    // token can end up on screen or in a log.
    internal static class SyncReach
    {
        internal const string NoName = "NoName", Refused = "Refused", Silent = "Silent", NoNetwork = "NoNetwork", Dropped = "Dropped", Other = "Other";

        // address: host:port as stored with the pairing. wasConnected: the session had started, so this is a drop rather than a failed try.
        public static string Why(Exception ex, string address, bool wasConnected = false) => Sentence(Kind(ex, wasConnected), Host(address));

        internal static string Kind(Exception ex, bool wasConnected = false)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                switch (e)
                {
                    case SocketException s:
                        switch (s.SocketErrorCode)
                        {
                            case SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain: return NoName;
                            case SocketError.ConnectionRefused: return Refused;
                            case SocketError.TimedOut or SocketError.HostUnreachable or SocketError.HostDown: return Silent;
                            case SocketError.NetworkDown or SocketError.NetworkUnreachable: return NoNetwork;
                            case SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown: return wasConnected ? Dropped : Silent;
                        }
                        break;
                    case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }: return NoName;
                    case TimeoutException: return wasConnected ? Dropped : Silent;
                    case WebSocketException { WebSocketErrorCode: WebSocketError.ConnectionClosedPrematurely }: return wasConnected ? Dropped : Silent;
                }
            }
            return wasConnected ? Dropped : Other;
        }

        internal static string Sentence(string kind, string host) => kind switch
        {
            NoName => $"This PC can't find {host}. Check that Tailscale is on and signed in here, and that the hub's name hasn't changed.",
            Refused => $"{host} answered, but SkreetOs isn't running there. Check the hub's SkreetOs service on the Steam Machine.",
            Silent => $"{host} didn't answer. It may be asleep or switched off, or Tailscale may be off on this PC or on the hub.",
            NoNetwork => "This PC has no network connection right now.",
            Dropped => $"The connection to {host} dropped.",
            _ => "The hub can't be reached right now."
        };

        // The host name alone: the port says nothing useful, and an address that doesn't parse is shown as "the hub".
        internal static string Host(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) return "the hub";
            var host = address.Trim();
            if (host.StartsWith('[') && host.IndexOf(']') is int close and > 0) return host[1..close];
            int colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon) host = host[..colon];
            return host.Length is > 0 and <= 253 && !host.Contains('@') && !host.Contains('/') ? host : "the hub";
        }
    }
}
