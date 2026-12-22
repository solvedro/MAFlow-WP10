using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MAFlow.Models;
using Windows.Data.Json;
using Windows.Storage;

namespace MAFlow.Services
{
    /// <summary>
    /// Music provider logos (Spotify, Apple Music, ...) keyed by provider domain.
    /// They come from the user's own Music Assistant server (`providers/icon`, schema 2.10+)
    /// and are cached on disk as SVG, so no third-party logos ship with the app.
    /// </summary>
    public sealed class ProviderIconStore
    {
        private const string FolderName = "provider-icons";
        private const string SvgDataPrefix = "data:image/svg+xml";

        private readonly Func<string, JsonObject, int, Task<CommandResult>> _sendCommand;
        // Domain -> icon variant the server offers for it ("dark" preferred: the app is always dark).
        private readonly ConcurrentDictionary<string, string> _variants = new ConcurrentDictionary<string, string>();
        // Domain -> pending or finished icon lookup; a null result means "no icon".
        private readonly ConcurrentDictionary<string, Task<Uri>> _icons = new ConcurrentDictionary<string, Task<Uri>>();
        private readonly object _gate = new object();
        private Task _loadTask;

        public ProviderIconStore(Func<string, JsonObject, int, Task<CommandResult>> sendCommand)
        {
            _sendCommand = sendCommand;
        }

        /// <summary>Learns which providers have icons. Never waits longer than a few seconds.</summary>
        public async Task EnsureLoadedAsync()
        {
            Task load;
            lock (_gate)
            {
                if (_loadTask == null || (_loadTask.IsCompleted && _variants.IsEmpty)) _loadTask = LoadManifestsAsync();
                load = _loadTask;
            }
            await Task.WhenAny(load, Task.Delay(4000));
        }

        /// <summary>
        /// Adds the logos of the given provider domains to <paramref name="target"/>: at once when
        /// already cached, otherwise on the UI thread when the download finishes.
        /// </summary>
        public void Attach(IList<Uri> target, IEnumerable<string> domains)
        {
            foreach (var domain in domains.Select(Normalize).Where(d => d.Length > 0 && d != "library").Distinct().Take(3))
            {
                if (!_variants.TryGetValue(domain, out var variant)) continue;
                var lookup = _icons.GetOrAdd(domain, d => ResolveAsync(d, variant));
                if (lookup.Status == TaskStatus.RanToCompletion)
                {
                    if (lookup.Result != null) target.Add(lookup.Result);
                }
                else
                {
                    _ = AddWhenReadyAsync(target, lookup);
                }
            }
        }

        private static async Task AddWhenReadyAsync(IList<Uri> target, Task<Uri> lookup)
        {
            var uri = await lookup;
            if (uri != null) await MusicAssistantClient.DispatchUiAsync(() => target.Add(uri));
        }

        private async Task LoadManifestsAsync()
        {
            try
            {
                var res = await _sendCommand("providers/manifests", null, 20000);
                var manifests = JsonHelper.GetArray(res?.Result, "result");
                if (manifests == null) return;
                foreach (var value in manifests)
                {
                    if (value.ValueType != JsonValueType.Object) continue;
                    var manifest = value.GetObject();
                    var domain = Normalize(JsonHelper.GetString(manifest, "domain"));
                    var images = JsonHelper.GetArray(manifest, "icon_images");
                    if (domain.Length == 0 || images == null) continue;
                    var offered = images.Where(i => i.ValueType == JsonValueType.String).Select(i => i.GetString()).ToList();
                    if (offered.Contains("dark")) _variants[domain] = "dark";
                    else if (offered.Contains("default")) _variants[domain] = "default";
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ProviderIcons] Manifest load failed: {ex.Message}");
            }
        }

        private async Task<Uri> ResolveAsync(string domain, string variant)
        {
            try
            {
                var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
                string fileName = domain + ".svg";
                var uri = new Uri($"ms-appdata:///local/{FolderName}/{fileName}");
                if (await folder.TryGetItemAsync(fileName) != null) return uri;

                var args = new JsonObject
                {
                    ["provider"] = JsonValue.CreateStringValue(domain),
                    ["variant"] = JsonValue.CreateStringValue(variant)
                };
                var res = await _sendCommand("providers/icon", args, 15000);
                var svg = DecodeSvgDataUri(JsonHelper.GetString(res?.Result, "result"));
                if (svg == null) return null;

                var file = await folder.CreateFileAsync(fileName, CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBytesAsync(file, svg);
                return uri;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ProviderIcons] {domain}: {ex.Message}");
                return null;
            }
        }

        /// <summary>Bytes of an SVG data URI (base64 or percent-encoded); null for anything else.</summary>
        private static byte[] DecodeSvgDataUri(string dataUri)
        {
            if (string.IsNullOrEmpty(dataUri) || !dataUri.StartsWith(SvgDataPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            int comma = dataUri.IndexOf(',');
            if (comma < 0) return null;
            string header = dataUri.Substring(0, comma);
            string payload = dataUri.Substring(comma + 1);
            return header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                ? Convert.FromBase64String(payload)
                : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
        }

        /// <summary>Reduces an instance id such as "spotify--a1b2" to its domain and to file-name-safe characters.</summary>
        private static string Normalize(string domain)
        {
            if (string.IsNullOrEmpty(domain)) return "";
            int sep = domain.IndexOf("--", StringComparison.Ordinal);
            if (sep > 0) domain = domain.Substring(0, sep);
            return new string(domain.ToLowerInvariant().Where(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-').ToArray());
        }
    }
}
