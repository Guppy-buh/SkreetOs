using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // This PC on its tailnet. DnsName and ServeUrl come from the tailscale CLI and are null when it can't tell.
    public sealed record TailscaleInfo(IReadOnlyList<IPAddress> Addresses, string DnsName, string ServeUrl, bool Funnel)
    {
        public static readonly TailscaleInfo None = new(Array.Empty<IPAddress>(), null, null, false);
    }

    // Which addresses the phone server listens on, and which callers and Host names it accepts.
    public static class RemoteNetwork
    {
        public const int DefaultPort = 8377;
        // tailscale: the tailnet addresses plus 127.0.0.1 (where `tailscale serve` connects). local: 127.0.0.1 only.
        // all: every interface, still refusing callers from public addresses.
        public static readonly string[] Modes = { "tailscale", "local", "all" };
        public static string Mode(string saved) => Modes.Contains(saved) ? saved : "tailscale";
        public static int Port(int saved) => saved is >= 1024 and <= 65535 ? saved : DefaultPort;

        static readonly IPNetwork[] Tailnet = { IPNetwork.Parse("100.64.0.0/10"), IPNetwork.Parse("fd7a:115c:a1e0::/48") };
        static readonly IPNetwork[] Private =
        {
            IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("169.254.0.0/16"),
            IPNetwork.Parse("fc00::/7"), IPNetwork.Parse("fe80::/10")
        };

        static IPAddress Plain(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
        public static bool IsTailnet(IPAddress a) => Tailnet.Any(n => n.Contains(Plain(a)));
        public static bool IsPrivate(IPAddress a) => Private.Any(n => n.Contains(Plain(a)));

        public static bool CallerAllowed(IPAddress caller, string mode)
        {
            if (caller == null) return false;
            if (IPAddress.IsLoopback(Plain(caller))) return true;
            return mode switch { "local" => false, "all" => IsTailnet(caller) || IsPrivate(caller), _ => IsTailnet(caller) };
        }

        // DNS rebinding guard: a web page's own domain pointed at this PC isn't a name SkreetOs goes by.
        public static bool HostAllowed(string host, TailscaleInfo tailscale, string machine)
        {
            if (string.IsNullOrEmpty(host)) return false;
            host = host.Trim('[', ']').TrimEnd('.');
            if (IPAddress.TryParse(host, out var ip)) return IPAddress.IsLoopback(ip) || IsTailnet(ip) || IsPrivate(ip);
            bool Is(string name) => !string.IsNullOrEmpty(name) && host.Equals(name, StringComparison.OrdinalIgnoreCase);
            if (Is("localhost") || Is(machine) || Is(machine + ".local")) return true;
            return tailscale?.DnsName is string dns ? Is(dns) || Is(dns.Split('.')[0]) : host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase);
        }

        // Null = every interface.
        public static IReadOnlyList<IPAddress> ListenOn(string mode, IReadOnlyList<IPAddress> tailnet) => mode switch
        {
            "all" => null,
            "local" => new[] { IPAddress.Loopback },
            _ => tailnet.Prepend(IPAddress.Loopback).ToList()
        };

        // ---------------- finding Tailscale ----------------
        // Only addresses on Tailscale's own adapter: some internet providers use 100.64.0.0/10 too.
        public static IReadOnlyList<IPAddress> TailscaleAddresses()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && (n.Name + " " + n.Description).Contains("Tailscale", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address).Where(IsTailnet)
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ToList();
            }
            catch (NetworkInformationException) { return Array.Empty<IPAddress>(); }
        }

        public static string LanAddress()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().GatewayAddresses.Count > 0)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && IsPrivate(a))?.ToString();
            }
            catch (NetworkInformationException) { return null; }
        }

        static string Cli()
        {
            if (!OperatingSystem.IsWindows()) return CliLauncher.Find("tailscale");
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
            return File.Exists(exe) ? exe : null;
        }
        public static bool Installed => Cli() != null;

        // Addresses, the MagicDNS name and whether `tailscale serve` already gives this port an HTTPS address.
        public static async Task<TailscaleInfo> Find(int port)
        {
            var addresses = await Task.Run(TailscaleAddresses);
            if (addresses.Count == 0) return TailscaleInfo.None;
            var dns = DnsNameFrom(await Run("status", "--json", "--peers=false"));
            var (url, funnel) = ServeFrom(await Run("serve", "status", "--json"), port);
            return new TailscaleInfo(addresses, dns, url, funnel);
        }

        // Tailscale can have its address before it can say its name (at startup, say). Asks again while the name is missing,
        // and keeps what's known until there's an answer for the same addresses.
        internal static async Task<TailscaleInfo> WithName(TailscaleInfo known, Func<Task<TailscaleInfo>> find)
        {
            if (known.DnsName != null || known.Addresses.Count == 0) return known;
            var found = await find();
            return found.DnsName != null && found.Addresses.SequenceEqual(known.Addresses) ? found : known;
        }

        static async Task<string> Run(params string[] args)
        {
            if (Cli() is not string exe) return null;
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Process p = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                p = Process.Start(psi);
                var text = await p.StandardOutput.ReadToEndAsync(cts.Token);
                await p.WaitForExitAsync(cts.Token);
                return text;
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                try { p?.Kill(); } catch { }
                return null;
            }
            finally { p?.Dispose(); }
        }

        // `tailscale status --json`: Self.DNSName, "my-pc.tail1234.ts.net."
        internal static string DnsNameFrom(string json)
        {
            try
            {
                using var d = JsonDocument.Parse(json ?? "");
                var name = Util.Has(d.RootElement, "Self", out var self) ? Util.Str(self, "DNSName")?.TrimEnd('.') : null;
                return string.IsNullOrEmpty(name) ? null : name;
            }
            catch (JsonException) { return null; }
        }

        // `tailscale serve status --json`: the HTTPS address whose "/" goes to our port, and whether Funnel makes it public.
        internal static (string Url, bool Funnel) ServeFrom(string json, int port)
        {
            try
            {
                using var d = JsonDocument.Parse(json ?? "");
                if (!Util.Has(d.RootElement, "Web", out var web) || web.ValueKind != JsonValueKind.Object) return (null, false);
                foreach (var site in web.EnumerateObject())   // "my-pc.tail1234.ts.net:443"
                {
                    if (!Util.Has(site.Value, "Handlers", out var handlers) || !Util.Has(handlers, "/", out var root)) continue;
                    if (!Uri.TryCreate(Util.Str(root, "Proxy"), UriKind.Absolute, out var to) || to.Port != port || !to.IsLoopback) continue;
                    var number = site.Name.Substring(site.Name.LastIndexOf(':') + 1);
                    if (!Util.Has(d.RootElement, "TCP", out var tcp) || !Util.Has(tcp, number, out var on) || !Util.Bool(on, "HTTPS")) continue;
                    bool funnel = Util.Has(d.RootElement, "AllowFunnel", out var allow) && Util.Bool(allow, site.Name);
                    return ("https://" + (number == "443" ? site.Name.Substring(0, site.Name.Length - 4) : site.Name), funnel);
                }
            }
            catch (JsonException) { }
            return (null, false);
        }
    }
}
