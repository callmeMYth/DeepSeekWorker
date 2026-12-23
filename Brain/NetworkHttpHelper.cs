using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;

namespace DeepSeekWorker.Brain;

/// <summary>
/// Robust HTTP helper designed for Windows environments with or without Clash/TUN/proxies:
/// 1. Dynamically reads current Windows system proxy on every request (never caches stale proxy state).
/// 2. When proxies are turned off, connects directly with zero proxy overhead.
/// 3. If local Windows DNS fails ("No such host is known") or returns stale Clash Fake-IP (198.18.0.0/15)
///    after turning off TUN/proxy, automatically falls back to AliDNS DoH (https://223.5.5.5/resolve)
///    to resolve the real public IPv4 address while preserving full TLS SNI certificate validation.
/// </summary>
public static class NetworkHttpHelper
{
    private static readonly ConcurrentDictionary<string, (IPAddress[] Addresses, DateTime ExpiresAtUtc)> DohCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static async Task<HttpResponseMessage> SendWithSmartFallbackAsync(
        Func<HttpRequestMessage> requestFactory,
        string? configuredProxyUrl,
        TimeSpan timeout,
        CancellationToken ct)
    {
        string? proxyUrl = ResolveEffectiveProxyUrl(configuredProxyUrl);

        var attempts = new List<string?>();
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            attempts.Add(proxyUrl);
            attempts.Add(null); // direct fallback if proxy port is closed
        }
        else
        {
            attempts.Add(null); // direct connection
        }

        Exception? lastException = null;

        for (int i = 0; i < attempts.Count; i++)
        {
            string? currentProxy = attempts[i];
            try
            {
                using var handler = CreateHandler(currentProxy);
                using var client = new HttpClient(handler) { Timeout = timeout };
                using var req = requestFactory();
                return await client.SendAsync(req, ct);
            }
            catch (HttpRequestException ex) when (i < attempts.Count - 1 && !ct.IsCancellationRequested)
            {
                lastException = ex;
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested && i < attempts.Count - 1)
            {
                lastException = ex;
            }
        }

        throw lastException ?? new HttpRequestException("HTTP request failed after all connection attempts.");
    }

    public static string? ResolveEffectiveProxyUrl(string? configuredProxyUrl)
    {
        if (!string.IsNullOrWhiteSpace(configuredProxyUrl))
        {
            string trimmed = configuredProxyUrl.Trim();
            if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("direct", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return NormalizeProxyUri(trimmed);
        }

        foreach (string envName in new[] { "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "ALL_PROXY" })
        {
            string? val = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(val))
                return NormalizeProxyUri(val.Trim());
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                if (key != null)
                {
                    object? enabledObj = key.GetValue("ProxyEnable");
                    int enabled = enabledObj is int i ? i : 0;
                    string? server = key.GetValue("ProxyServer") as string;

                    if (enabled == 1 && !string.IsNullOrWhiteSpace(server))
                    {
                        string chosen = ExtractHttpProxyServer(server);
                        if (!string.IsNullOrWhiteSpace(chosen))
                            return NormalizeProxyUri(chosen);
                    }
                }
            }
            catch
            {
                // Ignore registry read issues and fall back to direct
            }
        }

        return null;
    }

    private static SocketsHttpHandler CreateHandler(string? proxyUrl)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(proxyUrl)
            {
                BypassProxyOnLocal = true
            };
        }
        else
        {
            handler.UseProxy = false;
            handler.ConnectCallback = ConnectDirectWithDohFallbackAsync;
        }

        return handler;
    }

    private static async ValueTask<Stream> ConnectDirectWithDohFallbackAsync(
        SocketsHttpConnectionContext context,
        CancellationToken ct)
    {
        string host = context.DnsEndPoint.Host;
        int port = context.DnsEndPoint.Port;

        // 1. Try system DNS first
        IPAddress[]? sysAddrs = null;
        try
        {
            sysAddrs = await Dns.GetHostAddressesAsync(host, ct);
        }
        catch
        {
            sysAddrs = null;
        }

        // Attempt connecting via system DNS addresses first
        if (sysAddrs != null && sysAddrs.Length > 0)
        {
            bool looksLikeFakeIp = sysAddrs.All(IsFakeIpRange);
            TimeSpan attemptTimeout = looksLikeFakeIp ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(8);

            Stream? connected = await TryConnectAnyAsync(sysAddrs, port, attemptTimeout, ct);
            if (connected != null)
                return connected;
        }

        // 2. System DNS failed or stale Fake-IP timed out -> resolve real IPv4 via AliDNS DoH (223.5.5.5)
        IPAddress[]? dohAddrs = await ResolveViaAliDohAsync(host, ct);
        if (dohAddrs != null && dohAddrs.Length > 0)
        {
            Stream? connected = await TryConnectAnyAsync(dohAddrs, port, TimeSpan.FromSeconds(8), ct);
            if (connected != null)
                return connected;
        }

        throw new SocketException((int)SocketError.HostNotFound);
    }

    private static async Task<Stream?> TryConnectAnyAsync(
        IPAddress[] addresses,
        int port,
        TimeSpan perAddressTimeout,
        CancellationToken ct)
    {
        foreach (IPAddress ip in addresses)
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(perAddressTimeout);
                await socket.ConnectAsync(new IPEndPoint(ip, port), timeoutCts.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket?.Dispose();
            }
        }

        return null;
    }

    private static async Task<IPAddress[]?> ResolveViaAliDohAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal))
            return new[] { literal };

        if (DohCache.TryGetValue(host, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow)
            return cached.Addresses;

        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(5)
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            string url = $"https://223.5.5.5/resolve?name={Uri.EscapeDataString(host)}&type=A";
            string json = await client.GetStringAsync(url, ct);

            JObject obj = JObject.Parse(json);
            JArray? answers = obj["Answer"] as JArray;
            if (answers == null)
                return null;

            var ips = new List<IPAddress>();
            foreach (JToken ans in answers)
            {
                int type = ans["type"]?.Value<int>() ?? 0;
                string? data = ans["data"]?.ToString();
                if (type == 1 && !string.IsNullOrWhiteSpace(data) && IPAddress.TryParse(data, out IPAddress? ip))
                {
                    ips.Add(ip);
                }
            }

            if (ips.Count > 0)
            {
                IPAddress[] arr = ips.ToArray();
                DohCache[host] = (arr, DateTime.UtcNow.AddMinutes(5));
                return arr;
            }
        }
        catch
        {
            // Ignore DoH errors and let caller report standard HostNotFound
        }

        return null;
    }

    /// <summary>Detects Clash/Mihomo Fake-IP range (198.18.0.0/15).</summary>
    private static bool IsFakeIpRange(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        byte[] b = ip.GetAddressBytes();
        return b[0] == 198 && (b[1] == 18 || b[1] == 19);
    }

    private static string ExtractHttpProxyServer(string rawServer)
    {
        string trimmed = rawServer.Trim();
        if (!trimmed.Contains('='))
            return trimmed;

        string? fallback = null;
        foreach (string part in trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
                continue;

            string scheme = part.Substring(0, eq).Trim().ToLowerInvariant();
            string addr = part.Substring(eq + 1).Trim();
            if (scheme == "https")
                return addr;
            if (scheme == "http" && fallback == null)
                fallback = addr;
        }

        return fallback ?? string.Empty;
    }

    private static string NormalizeProxyUri(string addr)
    {
        if (addr.Contains("://", StringComparison.Ordinal))
            return addr;
        return "http://" + addr;
    }
}
