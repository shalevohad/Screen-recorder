// ==========================================
// File: ITB-SCREEN-RECORDER.Core/Network/Discovery/ServerDiscoveryClient.cs
// ==========================================
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ITB_SCREEN_RECORDER.Core.Contracts.Network;
using ITB_SCREEN_RECORDER.Core.Security.Pki;
using Microsoft.Extensions.Logging;

namespace ITB_SCREEN_RECORDER.Core.Network.Discovery
{
    public class ServerDiscoveryClient
    {
        private readonly ILogger? _logger;
        private readonly int _discoveryPort;
        private readonly string _multicastAddress;
        private readonly string _broadcastAddress;
        private readonly List<string> _dnsSearchHostnames;
        private readonly int _fallbackHttpPort;
        private readonly int _fallbackRtmpPort;
        private readonly string _targetEnvironment;

        public ServerDiscoveryClient(
            ILogger? logger = null,
            int discoveryPort = ServerDiscoveryConstants.DefaultDiscoveryPort,
            string multicastAddress = ServerDiscoveryConstants.DefaultMulticastAddress,
            string broadcastAddress = ServerDiscoveryConstants.DefaultBroadcastAddress,
            IEnumerable<string>? dnsSearchHostnames = null,
            int fallbackHttpPort = 5090,
            int fallbackRtmpPort = 19350,
            string targetEnvironment = "Production")
        {
            _logger = logger;
            _discoveryPort = discoveryPort;
            _multicastAddress = !string.IsNullOrWhiteSpace(multicastAddress) ? multicastAddress.Trim() : ServerDiscoveryConstants.DefaultMulticastAddress;
            _broadcastAddress = !string.IsNullOrWhiteSpace(broadcastAddress) ? broadcastAddress.Trim() : ServerDiscoveryConstants.DefaultBroadcastAddress;
            _dnsSearchHostnames = dnsSearchHostnames != null
                ? dnsSearchHostnames.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string> { "itb-server", "screenrecorder" };
            _fallbackHttpPort = fallbackHttpPort > 0 ? fallbackHttpPort : 5090;
            _fallbackRtmpPort = fallbackRtmpPort > 0 ? fallbackRtmpPort : 19350;
            _targetEnvironment = !string.IsNullOrWhiteSpace(targetEnvironment) ? targetEnvironment : "Production";
        }

        /// <summary>
        /// Sends an autonomous discovery probe across Multicast and Broadcast channels,
        /// collecting all responding ITB Central Servers within the specified timeout.
        /// </summary>
        public async Task<List<ServerDiscoveryResponse>> DiscoverServersAsync(int timeoutMs = 2000, CancellationToken ct = default)
        {
            var discoveredServers = new ConcurrentDictionary<string, ServerDiscoveryResponse>(StringComparer.OrdinalIgnoreCase);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);

            using var udpClient = new UdpClient();
            try
            {
                // Disable Windows Winsock SIO_UDP_CONNRESET so unreachable loopback probes do not trigger WSAECONNRESET (10054).
                if (OperatingSystem.IsWindows())
                {
                    try
                    {
                        const int SIO_UDP_CONNRESET = -1744830452;
                        udpClient.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                    }
                    catch { /* Best-effort on restricted socket stacks */ }
                }

                // Allow broadcasting and set multicast TTL to allow crossing local routers if configured
                udpClient.EnableBroadcast = true;
                try
                {
                    udpClient.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
                    udpClient.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
                }
                catch { /* Non-critical if socket option fails on specific OS stack */ }

                var probe = new ServerDiscoveryProbe
                {
                    ClientMachineName = Environment.MachineName,
                    TimestampUtc = DateTime.UtcNow
                };

                byte[] probeBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(probe));

                // Send initial probe burst
                await SendDiscoveryProbesAsync(udpClient, probeBytes).ConfigureAwait(false);

                // Run background repeater to re-send probes if the server was mid-binding or packets dropped
                using var repeaterCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                var repeaterTask = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(250, repeaterCts.Token).ConfigureAwait(false);
                        while (!repeaterCts.Token.IsCancellationRequested)
                        {
                            await SendDiscoveryProbesAsync(udpClient, probeBytes).ConfigureAwait(false);
                            await Task.Delay(350, repeaterCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch { }
                }, repeaterCts.Token);

                try
                {
                    // Listen for incoming responses until timeout
                    while (!cts.Token.IsCancellationRequested)
                    {
                        try
                        {
                            var receiveTask = udpClient.ReceiveAsync(cts.Token);
                            var result = await receiveTask;

                            string json = Encoding.UTF8.GetString(result.Buffer);
                            var response = JsonSerializer.Deserialize<ServerDiscoveryResponse>(json, new JsonSerializerOptions
                            {
                                PropertyNameCaseInsensitive = true
                            });

                            if (response != null && response.Magic == ServerDiscoveryConstants.ResponseMagic)
                            {
                                // If VirtualIp is present and enabled, ensure ApiBaseUrl and RtmpBaseUrl point directly to the VIP!
                                if (response.EnableVirtualIp && !string.IsNullOrWhiteSpace(response.VirtualIp))
                                {
                                    string vip = response.VirtualIp.Trim();
                                    response.ApiBaseUrl = $"https://{vip}:{response.HttpPort}";
                                    response.RtmpBaseUrl = $"rtmps://{vip}:{response.RtmpPort}/live";
                                }
                                else
                                {
                                    // If ApiBaseUrl is relative or loopback, enrich with the actual remote IP that answered
                                    string respondingIp = result.RemoteEndPoint.Address.ToString();
                                    if (string.IsNullOrWhiteSpace(response.ApiBaseUrl) || response.ApiBaseUrl.Contains("127.0.0.1") || response.ApiBaseUrl.Contains("localhost"))
                                    {
                                        response.ApiBaseUrl = $"https://{respondingIp}:{response.HttpPort}";
                                    }
                                    if (string.IsNullOrWhiteSpace(response.RtmpBaseUrl) || response.RtmpBaseUrl.Contains("127.0.0.1") || response.RtmpBaseUrl.Contains("localhost"))
                                    {
                                        response.RtmpBaseUrl = $"rtmps://{respondingIp}:{response.RtmpPort}/live";
                                    }

                                    if (!response.ServerIps.Contains(respondingIp))
                                    {
                                        response.ServerIps.Insert(0, respondingIp);
                                    }
                                }

                                string key = !string.IsNullOrWhiteSpace(response.ServerId) ? response.ServerId : response.ApiBaseUrl;
                                discoveredServers.TryAdd(key, response);
                                _logger?.LogInformation("[DISCOVERY] Discovered server '{Name}' at {Api} (VIP: {Vip}, Status: accepting={Accepting})",
                                    response.ServerName, response.ApiBaseUrl, response.VirtualIp ?? "None", response.AcceptingNewAgents);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (SocketException sockEx) when (sockEx.SocketErrorCode == SocketError.ConnectionReset)
                        {
                            continue;
                        }
                        catch (Exception ex)
                        {
                            _logger?.LogDebug(ex, "[DISCOVERY] Error receiving UDP packet.");
                        }
                    }
                }
                finally
                {
                    try
                    {
                        repeaterCts.Cancel();
                        await repeaterTask.ConfigureAwait(false);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[DISCOVERY] UDP Discovery process encountered an issue.");
            }

            // Fallback: If no server was found via UDP, attempt Corporate DNS resolution if available
            if (discoveredServers.IsEmpty)
            {
                var dnsServer = await TryDiscoverViaDnsAsync(ct);
                if (dnsServer != null)
                {
                    discoveredServers.TryAdd(dnsServer.ServerId, dnsServer);
                }
            }

            return discoveredServers.Values
                .OrderByDescending(s => s.AcceptingNewAgents)
                .ThenByDescending(s => s.EnableVirtualIp && !string.IsNullOrWhiteSpace(s.VirtualIp))
                .ThenBy(s => s.Priority > 0 ? s.Priority : 100)
                .ThenByDescending(s => s.IsActiveActive || s.IsPrimary)
                .ThenByDescending(s => string.Equals(s.Environment, _targetEnvironment, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        /// <summary>
        /// Discovers the single best candidate server (prioritizing Primary role, Priority level, and target environment).
        /// Returns null if no reachable server is detected.
        /// </summary>
        public async Task<ServerDiscoveryResponse?> DiscoverBestServerAsync(int timeoutMs = 2000, CancellationToken ct = default)
        {
            var servers = await DiscoverServersAsync(timeoutMs, ct);
            return servers.FirstOrDefault();
        }

        private async Task SendDiscoveryProbesAsync(UdpClient udpClient, byte[] probeBytes)
        {
            // 1. Send Multicast Probe
            try
            {
                var multicastEp = new IPEndPoint(IPAddress.Parse(_multicastAddress), _discoveryPort);
                await udpClient.SendAsync(probeBytes, probeBytes.Length, multicastEp).ConfigureAwait(false);
                _logger?.LogDebug("[DISCOVERY] Sent UDP multicast probe to {Address}:{Port}", _multicastAddress, _discoveryPort);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "[DISCOVERY] Failed to send multicast probe. Falling back to subnet broadcast.");
            }

            // 2. Send Broadcast Probe (for flat networks or where multicast is restricted)
            try
            {
                var broadcastEp = new IPEndPoint(IPAddress.Parse(_broadcastAddress), _discoveryPort);
                await udpClient.SendAsync(probeBytes, probeBytes.Length, broadcastEp).ConfigureAwait(false);
                _logger?.LogDebug("[DISCOVERY] Sent UDP broadcast probe to {Address}:{Port}", _broadcastAddress, _discoveryPort);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "[DISCOVERY] Failed to send broadcast probe to {Address}.", _broadcastAddress);
            }

            // 3. Send Loopback Unicast Probe (guarantees discovery when client and server share host/container, or in virtualized CI runners)
            try
            {
                var loopbackEp = new IPEndPoint(IPAddress.Loopback, _discoveryPort);
                await udpClient.SendAsync(probeBytes, probeBytes.Length, loopbackEp).ConfigureAwait(false);
                _logger?.LogDebug("[DISCOVERY] Sent UDP loopback probe to 127.0.0.1:{Port}", _discoveryPort);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "[DISCOVERY] Failed to send loopback probe to 127.0.0.1.");
            }
        }

        /// <summary>
        /// Probes corporate DNS suffixes for configured server hostnames.
        /// </summary>
        private async Task<ServerDiscoveryResponse?> TryDiscoverViaDnsAsync(CancellationToken ct)
        {
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(1000); // Fail fast so DNS delays never stall overall discovery

                string domain = string.Empty;
                try
                {
                    domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
                }
                catch { /* Network properties may not be available on all environments */ }

                var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var host in _dnsSearchHostnames)
                {
                    if (string.IsNullOrWhiteSpace(host)) continue;
                    string trimmed = host.Trim();
                    candidates.Add(trimmed);

                    if (!string.IsNullOrWhiteSpace(domain) && !trimmed.Contains('.'))
                    {
                        candidates.Add($"{trimmed}.{domain.Trim().TrimStart('.')}");
                    }
                }

                foreach (var host in candidates)
                {
                    try
                    {
                        var addresses = await Dns.GetHostAddressesAsync(host, dnsCts.Token);
                        var validIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                        if (validIp != null)
                        {
                            string ipStr = validIp.ToString();
                            _logger?.LogInformation("[DISCOVERY] Found Central Server through DNS: {Host} -> {Ip}", host, ipStr);

                            return new ServerDiscoveryResponse
                            {
                                ServerId = $"DNS-{host}",
                                ServerName = host,
                                Environment = _targetEnvironment,
                                Role = ServerDiscoveryConstants.RoleActiveActive,
                                Priority = 1,
                                ApiBaseUrl = $"https://{ipStr}:{_fallbackHttpPort}",
                                RtmpBaseUrl = $"rtmps://{ipStr}:{_fallbackRtmpPort}/live",
                                HttpPort = _fallbackHttpPort,
                                RtmpPort = _fallbackRtmpPort,
                                ServerIps = new List<string> { ipStr }
                            };
                        }
                    }
                    catch { /* Host resolution failure is expected for unused candidates */ }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "[DISCOVERY] DNS discovery check skipped.");
            }

            return null;
        }

        /// <summary>
        /// Performs a fast HTTPS health probe against an endpoint to confirm reachability.
        /// </summary>
        public static async Task<bool> VerifyServerHealthAsync(string apiBaseUrl, int timeoutMs = 2500, CancellationToken ct = default)
        {
            try
            {
                var handler = new HttpClientHandler();
                AgentCertificateValidator.ConfigureHandler(handler);

                using var client = new HttpClient(handler)
                {
                    Timeout = TimeSpan.FromMilliseconds(timeoutMs)
                };

                string cleanUrl = apiBaseUrl.TrimEnd('/');
                string target = cleanUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? $"{cleanUrl}/api/v1/health"
                    : $"https://{cleanUrl}/api/v1/health";

                using var response = await client.GetAsync(target, ct);
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }
    }
}
