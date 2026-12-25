using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace MAFlow.Services.WireGuard
{
    /// <summary>
    /// Singleton coordinator for the built-in in-app WireGuard VPN tunnel.
    /// Routes WebSocket, Slimproto, HTTP audio, and artwork cleanly through UserspaceTcpStack
    /// when enabled and the target IP matches AllowedIPs—no OS kernel driver required.
    /// </summary>
    public sealed class WireGuardManager
    {
        public static WireGuardManager Instance { get; } = new WireGuardManager();

        public bool IsEnabled { get; private set; }
        public string RawConfigText { get; private set; } = "";
        public WireGuardConfig ParsedConfig { get; private set; }
        public string LastError { get; private set; } = "";
        public long TxBytes { get; private set; }
        public long RxBytes { get; private set; }
        public int ImageProxyPort { get; private set; }
        public DateTime LastRxUtc => _lastRxUtc;

        public bool IsTunnelUp => _session != null && _session.HasActiveSession && _tcpStack != null;

        private readonly SemaphoreSlim _startLock = new SemaphoreSlim(1, 1);
        private CancellationTokenSource _tunnelCts;
        private UdpClient _udp;
        private IPEndPoint _endpoint;
        private WireGuardSession _session;
        private UserspaceTcpStack _tcpStack;
        private TcpListener _imgListener;
        private DateTime _lastTxUtc = DateTime.MinValue;
        private DateTime _lastRxUtc = DateTime.MinValue;
        // Host names and the IPv4 address each one last resolved to; see ResolveHostAsync.
        private readonly ConcurrentDictionary<string, uint> _resolved = new ConcurrentDictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

        private WireGuardManager()
        {
            LoadSettings();
        }

        public void LoadSettings()
        {
            try
            {
                var vals = ApplicationData.Current.LocalSettings.Values;
                if (vals.TryGetValue("wg_enabled", out var en) && en is bool b) IsEnabled = b;
                if (vals.TryGetValue("wg_conf", out var cfg) && cfg is string s)
                {
                    RawConfigText = s;
                    ParsedConfig = string.IsNullOrWhiteSpace(s) ? null : WireGuardConfig.Parse(s);
                }
            }
            catch { }
        }

        public void SaveSettings(bool enabled, string configText)
        {
            IsEnabled = enabled;
            RawConfigText = configText ?? "";
            ParsedConfig = string.IsNullOrWhiteSpace(RawConfigText) ? null : WireGuardConfig.Parse(RawConfigText);

            try
            {
                var vals = ApplicationData.Current.LocalSettings.Values;
                vals["wg_enabled"] = IsEnabled;
                vals["wg_conf"] = RawConfigText;
            }
            catch { }

            if (!IsEnabled)
                StopTunnel();
        }

        public bool ShouldTunnel(string host)
        {
            if (!IsEnabled || ParsedConfig == null || !ParsedConfig.IsValid) return false;
            if (host != null && _resolved.TryGetValue(host, out uint ip)) return ParsedConfig.MatchesAllowedIp(ip);
            return ParsedConfig.MatchesAllowedIp(host);
        }

        /// <summary>
        /// Looks a host name up so that ShouldTunnel can decide by its address: a name that resolves
        /// outside AllowedIPs goes direct, like an address would. Call it before each connection,
        /// because the same name can resolve differently at home and away.
        /// </summary>
        public async Task ResolveHostAsync(string host)
        {
            if (!IsEnabled || string.IsNullOrWhiteSpace(host) || IPAddress.TryParse(host.Trim('[', ']'), out _)) return;
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host);
                var v4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (v4 != null && WireGuardConfig.TryParseIpv4(v4.ToString(), out uint ip))
                {
                    _resolved[host] = ip;
                    return;
                }
            }
            catch { }
            _resolved.TryRemove(host, out _);
        }

        public string StatusSummary
        {
            get
            {
                if (!IsEnabled) return "WireGuard: Disabled";
                if (ParsedConfig == null) return "WireGuard: No config";
                if (!ParsedConfig.IsValid) return $"WireGuard Config Error: {ParsedConfig.ValidationError}";
                if (IsTunnelUp)
                {
                    int age = Math.Max(0, (int)(DateTime.UtcNow - _session.LastHandshakeUtc).TotalSeconds);
                    return $"WireGuard: Connected ({ParsedConfig.LocalIpString} -> {ParsedConfig.EndpointHost}:{ParsedConfig.EndpointPort}, hs {age}s, TX {TxBytes / 1024}KB / RX {RxBytes / 1024}KB)";
                }
                if (!string.IsNullOrEmpty(LastError)) return $"WireGuard Error: {LastError}";
                return "WireGuard: Handshaking...";
            }
        }

        public async Task<bool> EnsureTunnelUpAsync(int timeoutMs = 9000)
        {
            if (!IsEnabled) return false;
            if (ParsedConfig == null || !ParsedConfig.IsValid)
            {
                LastError = ParsedConfig?.ValidationError ?? "Invalid WireGuard config";
                return false;
            }
            if (IsTunnelUp) return true;

            await _startLock.WaitAsync();
            try
            {
                if (IsTunnelUp) return true;
                StopTunnelInternal();
                LastError = "";

                IPAddress epAddr;
                if (!IPAddress.TryParse(ParsedConfig.EndpointHost, out epAddr))
                {
                    var addrs = await Dns.GetHostAddressesAsync(ParsedConfig.EndpointHost);
                    epAddr = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
                }
                if (epAddr == null)
                {
                    LastError = $"Cannot resolve endpoint {ParsedConfig.EndpointHost}";
                    return false;
                }

                _endpoint = new IPEndPoint(epAddr, ParsedConfig.EndpointPort);
                _udp = new UdpClient(0, epAddr.AddressFamily);
                // Audio arrives in bursts; with the small default buffer the excess is dropped and
                // every drop stalls the stream until the server retransmits.
                try { _udp.Client.ReceiveBufferSize = 1024 * 1024; } catch { }

                _session = new WireGuardSession(ParsedConfig.PrivateKey, ParsedConfig.PeerPublicKey, ParsedConfig.PresharedKey);
                _tunnelCts = new CancellationTokenSource();
                var ct = _tunnelCts.Token;

                _tcpStack = new UserspaceTcpStack(ParsedConfig.LocalIpHostOrder, ParsedConfig.Mtu, ipPkt =>
                {
                    var sess = _session;
                    var udp = _udp;
                    var ep = _endpoint;
                    if (sess == null || udp == null || ep == null || !sess.HasActiveSession) return;
                    byte[] enc = sess.EncryptDataPacket(ipPkt);
                    if (enc != null)
                    {
                        TxBytes += enc.Length;
                        _lastTxUtc = DateTime.UtcNow;
                        _ = SendUdpSafeAsync(udp, enc, ep);
                    }
                });

                _ = Task.Run(() => ReceiveLoopAsync(ct), ct);
                _ = Task.Run(() => KeepaliveAndRekeyLoopAsync(ct), ct);

                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
                {
                    byte[] initPkt = _session.CreateInitiationPacket();
                    await _udp.SendAsync(initPkt, initPkt.Length, _endpoint);
                    TxBytes += initPkt.Length;
                    _lastTxUtc = DateTime.UtcNow;

                    for (int i = 0; i < 12 && DateTime.UtcNow < deadline; i++)
                    {
                        if (_session.HasActiveSession)
                        {
                            StartImageProxy(ct);
                            return true;
                        }
                        await Task.Delay(100, ct);
                    }
                }

                LastError = "WireGuard handshake timed out (check endpoint/keys/firewall).";
                return false;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return false;
            }
            finally
            {
                _startLock.Release();
            }
        }

        public async Task<UserspaceTcpStream> ConnectTcpAsync(string host, int port, int timeoutMs = 10000, CancellationToken ct = default)
        {
            if (!await EnsureTunnelUpAsync())
                throw new IOException(string.IsNullOrEmpty(LastError) ? "WireGuard tunnel unavailable." : LastError);

            if (!WireGuardConfig.TryParseIpv4(host, out uint dstIp) && !_resolved.TryGetValue(host, out dstIp))
            {
                var addrs = await Dns.GetHostAddressesAsync(host);
                var v4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (v4 == null) throw new IOException($"Cannot resolve IPv4 target {host}");
                var b = v4.GetAddressBytes();
                dstIp = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
            }

            return await _tcpStack.ConnectAsync(dstIp, (ushort)port, timeoutMs, ct);
        }

        public async Task<WgHttpResponse> OpenHttpStreamAsync(string url, string authHeader = null, string rangeHeader = null, CancellationToken ct = default)
        {
            var uri = new Uri(url);
            int port = uri.Port > 0 ? uri.Port : (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
            string hostHdr = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{port}";
            var tcp = await ConnectTcpAsync(uri.Host, port, 12000, ct);
            try
            {
                return await WgHttpClient.SendGetAsync(tcp, hostHdr, uri.PathAndQuery, authHeader, rangeHeader, ct);
            }
            catch
            {
                tcp.Dispose();
                throw;
            }
        }

        public async Task<byte[]> HttpGetBytesAsync(string url, string authHeader = null, CancellationToken ct = default)
        {
            using (var resp = await OpenHttpStreamAsync(url, authHeader, null, ct))
            {
                if (resp.StatusCode < 200 || resp.StatusCode >= 300)
                    throw new IOException($"HTTP {resp.StatusCode}");
                return await WgHttpClient.ReadAllBytesAsync(resp, ct);
            }
        }

        public static string UnwrapProxyUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return url;
            int idx = url.IndexOf("/wgimg?u=", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                return Uri.UnescapeDataString(url.Substring(idx + 9));
            return url;
        }

        private void StartImageProxy(CancellationToken ct)
        {
            try
            {
                if (_imgListener != null) return;
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                _imgListener = listener;
                ImageProxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;

                _ = Task.Run(async () =>
                {
                    while (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            var client = await listener.AcceptTcpClientAsync();
                            _ = HandleImageProxyClientAsync(client, ct);
                        }
                        catch { break; }
                    }
                }, ct);
            }
            catch { }
        }

        private async Task HandleImageProxyClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            using (var ns = client.GetStream())
            {
                try
                {
                    byte[] reqBuf = new byte[4096];
                    int r = await ns.ReadAsync(reqBuf, 0, reqBuf.Length, ct);
                    if (r <= 0) return;
                    string firstLine = Encoding.ASCII.GetString(reqBuf, 0, r).Split('\n')[0].Trim();
                    var parts = firstLine.Split(' ');
                    if (parts.Length < 2) return;

                    string targetUrl = UnwrapProxyUrl(parts[1]);
                    if (!targetUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                        return;

                    string auth = !string.IsNullOrEmpty(MusicAssistantClient.Instance.AuthToken)
                        ? $"Bearer {MusicAssistantClient.Instance.AuthToken}"
                        : null;
                    using (var wgResp = await OpenHttpStreamAsync(targetUrl, auth, null, ct))
                    {
                        byte[] body = await WgHttpClient.ReadAllBytesAsync(wgResp, ct);
                        string ctHdr = string.IsNullOrEmpty(wgResp.ContentType) ? "image/jpeg" : wgResp.ContentType;
                        byte[] hdr = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 {wgResp.StatusCode} OK\r\nContent-Type: {ctHdr}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await ns.WriteAsync(hdr, 0, hdr.Length, ct);
                        if (body.Length > 0) await ns.WriteAsync(body, 0, body.Length, ct);
                    }
                }
                catch { }
            }
        }

        public void StopTunnel()
        {
            _startLock.Wait();
            try { StopTunnelInternal(); }
            finally { _startLock.Release(); }
        }

        private void StopTunnelInternal()
        {
            try { _tunnelCts?.Cancel(); } catch { }
            _tunnelCts = null;
            try { _imgListener?.Stop(); } catch { }
            _imgListener = null;
            ImageProxyPort = 0;
            try { _tcpStack?.Dispose(); } catch { }
            _tcpStack = null;
            try { _udp?.Dispose(); } catch { }
            _udp = null;
            _session = null;
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var udp = _udp;
                    if (udp == null) break;
                    var res = await udp.ReceiveAsync();
                    var pkt = res.Buffer;
                    if (pkt == null || pkt.Length == 0) continue;

                    RxBytes += pkt.Length;
                    _lastRxUtc = DateTime.UtcNow;

                    var sess = _session;
                    if (sess == null) continue;

                    byte type = pkt[0];
                    if (type == 0x02)
                    {
                        sess.ProcessHandshakeResponse(pkt);
                    }
                    else if (type == 0x03)
                    {
                        sess.ProcessCookieReply(pkt);
                    }
                    else if (type == 0x04)
                    {
                        if (sess.DecryptDataPacket(pkt, out byte[] ipPkt) && ipPkt != null && ipPkt.Length >= 20)
                            _tcpStack?.OnIncomingIpPacket(ipPkt);
                    }
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                    await Task.Delay(100, ct).ContinueWith(_ => { });
                }
            }
        }

        private static async Task SendUdpSafeAsync(UdpClient udp, byte[] data, IPEndPoint ep)
        {
            try { await udp.SendAsync(data, data.Length, ep); }
            catch { }
        }

        private async Task KeepaliveAndRekeyLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(5000, ct);
                    var sess = _session;
                    var udp = _udp;
                    var ep = _endpoint;
                    var cfg = ParsedConfig;
                    if (sess == null || udp == null || ep == null || cfg == null) continue;

                    if (sess.HasActiveSession)
                    {
                        int ka = cfg.PersistentKeepaliveSec;
                        if (ka > 0 && (DateTime.UtcNow - _lastTxUtc).TotalSeconds >= ka)
                        {
                            byte[] kaPkt = sess.EncryptDataPacket(Array.Empty<byte>());
                            if (kaPkt != null)
                            {
                                await udp.SendAsync(kaPkt, kaPkt.Length, ep);
                                TxBytes += kaPkt.Length;
                                _lastTxUtc = DateTime.UtcNow;
                            }
                        }

                        if ((DateTime.UtcNow - sess.LastHandshakeUtc).TotalSeconds >= 120)
                        {
                            byte[] rekey = sess.CreateInitiationPacket();
                            await udp.SendAsync(rekey, rekey.Length, ep);
                            TxBytes += rekey.Length;
                            _lastTxUtc = DateTime.UtcNow;
                        }
                    }
                }
                catch { break; }
            }
        }
    }
}
