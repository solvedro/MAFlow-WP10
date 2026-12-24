using System;
using System.Collections.Generic;
using System.Net;

namespace MAFlow.Services.WireGuard
{
    public sealed class CidrRange
    {
        public uint Network { get; }
        public uint Mask { get; }

        public CidrRange(uint addressHostOrder, int prefixLength)
        {
            prefixLength = Math.Max(0, Math.Min(32, prefixLength));
            Mask = prefixLength == 0 ? 0u : (0xFFFFFFFFu << (32 - prefixLength));
            Network = addressHostOrder & Mask;
        }

        public bool Contains(uint addressHostOrder) => (addressHostOrder & Mask) == Network;

        public static bool TryParse(string text, out CidrRange range)
        {
            range = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var parts = text.Trim().Split('/');
            if (!IPAddress.TryParse(parts[0].Trim(), out var ip)) return false;
            var bytes = ip.GetAddressBytes();
            if (bytes.Length != 4) return false;
            int prefix = 32;
            if (parts.Length > 1 && (!int.TryParse(parts[1].Trim(), out prefix) || prefix < 0 || prefix > 32))
                return false;
            uint addr = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
            range = new CidrRange(addr, prefix);
            return true;
        }
    }

    public sealed class WireGuardConfig
    {
        public byte[] PrivateKey { get; set; }
        public uint LocalIpHostOrder { get; set; }
        public int LocalPrefixLength { get; set; } = 24;
        public string LocalIpString { get; set; } = "";
        public int Mtu { get; set; } = 1420;
        public string Dns { get; set; } = "";

        public byte[] PeerPublicKey { get; set; }
        public byte[] PresharedKey { get; set; }
        public string EndpointHost { get; set; } = "";
        public int EndpointPort { get; set; } = 51820;
        public int PersistentKeepaliveSec { get; set; } = 25;
        public List<CidrRange> AllowedIps { get; } = new List<CidrRange>();

        public string ValidationError { get; private set; } = "";
        public bool IsValid => string.IsNullOrEmpty(ValidationError) && PrivateKey != null && PeerPublicKey != null && LocalIpHostOrder != 0 && !string.IsNullOrEmpty(EndpointHost);

        public static WireGuardConfig Parse(string confText)
        {
            var cfg = new WireGuardConfig();
            if (string.IsNullOrWhiteSpace(confText))
            {
                cfg.ValidationError = "Empty WireGuard configuration.";
                return cfg;
            }

            string section = "";
            // UWP TextBox.Text returns bare '\r' line breaks, so split on either character.
            var lines = confText.Split('\r', '\n');
            foreach (var rawLine in lines)
            {
                int hashIdx = rawLine.IndexOf('#');
                string line = (hashIdx >= 0 ? rawLine.Substring(0, hashIdx) : rawLine).Trim();
                if (string.IsNullOrEmpty(line)) continue;

                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();
                    continue;
                }

                int eqIdx = line.IndexOf('=');
                if (eqIdx <= 0) continue;
                string key = line.Substring(0, eqIdx).Trim().ToLowerInvariant();
                string val = line.Substring(eqIdx + 1).Trim();

                if (section == "interface")
                {
                    if (key == "privatekey")
                    {
                        try
                        {
                            var k = Convert.FromBase64String(val);
                            if (k.Length == 32) cfg.PrivateKey = k;
                        }
                        catch { }
                    }
                    else if (key == "address")
                    {
                        foreach (var item in val.Split(','))
                        {
                            if (CidrRange.TryParse(item, out var addrRange))
                            {
                                var addrOnly = item.Trim().Split('/')[0].Trim();
                                if (TryParseIpv4(addrOnly, out uint ipVal))
                                {
                                    cfg.LocalIpHostOrder = ipVal;
                                    cfg.LocalIpString = addrOnly;
                                    int slash = item.IndexOf('/');
                                    if (slash > 0 && int.TryParse(item.Substring(slash + 1).Trim(), out int p))
                                        cfg.LocalPrefixLength = Math.Max(0, Math.Min(32, p));
                                    break;
                                }
                            }
                        }
                    }
                    else if (key == "mtu" && int.TryParse(val, out int mtu) && mtu >= 576 && mtu <= 1500)
                    {
                        cfg.Mtu = mtu;
                    }
                    else if (key == "dns")
                    {
                        cfg.Dns = val.Split(',')[0].Trim();
                    }
                }
                else if (section == "peer")
                {
                    if (key == "publickey")
                    {
                        try
                        {
                            var k = Convert.FromBase64String(val);
                            if (k.Length == 32) cfg.PeerPublicKey = k;
                        }
                        catch { }
                    }
                    else if (key == "presharedkey")
                    {
                        try
                        {
                            var k = Convert.FromBase64String(val);
                            if (k.Length == 32) cfg.PresharedKey = k;
                        }
                        catch { }
                    }
                    else if (key == "endpoint")
                    {
                        ParseEndpoint(val, out string host, out int port);
                        cfg.EndpointHost = host;
                        cfg.EndpointPort = port;
                    }
                    else if (key == "allowedips")
                    {
                        foreach (var item in val.Split(','))
                        {
                            if (CidrRange.TryParse(item, out var cidr))
                                cfg.AllowedIps.Add(cidr);
                        }
                    }
                    else if (key == "persistentkeepalive" && int.TryParse(val, out int ka) && ka >= 0)
                    {
                        cfg.PersistentKeepaliveSec = ka;
                    }
                }
            }

            if (cfg.PrivateKey == null) cfg.ValidationError = "Missing valid [Interface] PrivateKey (32-byte Base64).";
            else if (cfg.LocalIpHostOrder == 0) cfg.ValidationError = "Missing valid IPv4 [Interface] Address.";
            else if (cfg.PeerPublicKey == null) cfg.ValidationError = "Missing valid [Peer] PublicKey (32-byte Base64).";
            else if (string.IsNullOrEmpty(cfg.EndpointHost)) cfg.ValidationError = "Missing valid [Peer] Endpoint (host:port).";

            return cfg;
        }

        /// <summary>
        /// Whether traffic to this host belongs in the tunnel. A host name is assumed to; resolve it
        /// first and ask with the address for a definite answer.
        /// </summary>
        public bool MatchesAllowedIp(string targetHost)
        {
            if (!TryParseIpv4(targetHost, out uint ip))
            {
                // The tunnel carries IPv4 only, so an IPv6 address always goes direct.
                return !IPAddress.TryParse((targetHost ?? "").Trim().Trim('[', ']'), out _);
            }
            return MatchesAllowedIp(ip);
        }

        public bool MatchesAllowedIp(uint ip)
        {
            if (AllowedIps.Count == 0) return true;
            foreach (var range in AllowedIps)
            {
                if (range.Contains(ip)) return true;
            }
            return false;
        }

        public static bool TryParseIpv4(string text, out uint hostOrder)
        {
            hostOrder = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (!IPAddress.TryParse(text.Trim(), out var ip)) return false;
            var bytes = ip.GetAddressBytes();
            if (bytes.Length != 4) return false;
            hostOrder = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
            return true;
        }

        public static string FormatIpv4(uint hostOrder)
        {
            return $"{(hostOrder >> 24) & 0xFF}.{(hostOrder >> 16) & 0xFF}.{(hostOrder >> 8) & 0xFF}.{hostOrder & 0xFF}";
        }

        private static void ParseEndpoint(string raw, out string host, out int port)
        {
            host = "";
            port = 51820;
            raw = (raw ?? "").Trim();
            if (string.IsNullOrEmpty(raw)) return;

            if (raw.StartsWith("["))
            {
                int close = raw.IndexOf(']');
                if (close > 1)
                {
                    host = raw.Substring(1, close - 1);
                    if (close + 1 < raw.Length && raw[close + 1] == ':' && int.TryParse(raw.Substring(close + 2), out int p) && p > 0 && p <= 65535)
                        port = p;
                    return;
                }
            }

            int colon = raw.LastIndexOf(':');
            if (colon > 0)
            {
                host = raw.Substring(0, colon).Trim();
                if (int.TryParse(raw.Substring(colon + 1).Trim(), out int p) && p > 0 && p <= 65535)
                    port = p;
            }
            else
            {
                host = raw;
            }
        }
    }
}
