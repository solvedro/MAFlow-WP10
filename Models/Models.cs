using System;
using System.Collections.Generic;
using Windows.Data.Json;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace MAFlow.Models
{
    public enum PlayerDeviceType
    {
        Speaker,
        Display,
        Tablet,
        Phone,
        Group
    }

    public class ServerAddress
    {
        public string Host { get; set; }
        public int Port { get; set; }
    }

    public class AuthResult
    {
        public bool Success { get; set; }
        public string Error { get; set; }
        public AuthResult(bool success, string error = null) { Success = success; Error = error; }
    }

    public class CommandResult
    {
        public JsonObject Result { get; set; }
        public string Error { get; set; }
        public CommandResult(JsonObject result, string error = null) { Result = result; Error = error; }
    }

    public static class JsonHelper
    {
        public static string GetString(JsonObject obj, string key, string fallback = "")
        {
            if (obj == null || !obj.ContainsKey(key)) return fallback;
            var val = obj[key];
            if (val.ValueType == JsonValueType.String) return val.GetString() ?? fallback;
            if (val.ValueType == JsonValueType.Number) return ((long)val.GetNumber()).ToString();
            return fallback;
        }

        public static double GetDouble(JsonObject obj, string key, double fallback = 0.0)
        {
            if (obj == null || !obj.ContainsKey(key)) return fallback;
            var val = obj[key];
            if (val.ValueType == JsonValueType.Number) return val.GetNumber();
            if (val.ValueType == JsonValueType.String && double.TryParse(val.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d))
                return d;
            return fallback;
        }

        public static int GetInt(JsonObject obj, string key, int fallback = 0)
        {
            return (int)Math.Round(GetDouble(obj, key, fallback));
        }

        public static bool GetBool(JsonObject obj, string key, bool fallback = false)
        {
            if (obj == null || !obj.ContainsKey(key)) return fallback;
            var val = obj[key];
            if (val.ValueType == JsonValueType.Boolean) return val.GetBoolean();
            if (val.ValueType == JsonValueType.Number) return Math.Abs(val.GetNumber()) > 0.0001;
            if (val.ValueType == JsonValueType.String && bool.TryParse(val.GetString(), out var b)) return b;
            return fallback;
        }

        public static JsonObject GetObject(JsonObject obj, string key)
        {
            if (obj == null || !obj.ContainsKey(key)) return null;
            var val = obj[key];
            return val.ValueType == JsonValueType.Object ? val.GetObject() : null;
        }

        public static JsonArray GetArray(JsonObject obj, string key)
        {
            if (obj == null || !obj.ContainsKey(key)) return null;
            var val = obj[key];
            return val.ValueType == JsonValueType.Array ? val.GetArray() : null;
        }

        public static string ExtractImageUrl(IJsonValue val)
        {
            if (val == null || val.ValueType == JsonValueType.Null) return "";
            if (val.ValueType == JsonValueType.String)
            {
                var s = val.GetString() ?? "";
                if (string.IsNullOrEmpty(s)) return "";
                if (s.StartsWith("http://") || s.StartsWith("https://")) return s;
                if (s.StartsWith("/imageproxy") || s.StartsWith("/")) return s;
                return "/imageproxy/" + s;
            }
            if (val.ValueType == JsonValueType.Object)
            {
                var obj = val.GetObject();
                var proxyId = GetString(obj, "proxy_id");
                if (!string.IsNullOrEmpty(proxyId)) return "/imageproxy/" + proxyId;

                var path = GetString(obj, "path");
                if (string.IsNullOrEmpty(path)) path = GetString(obj, "url");
                if (!string.IsNullOrEmpty(path))
                {
                    if (path.StartsWith("http://") || path.StartsWith("https://") || path.StartsWith("/imageproxy"))
                        return path;
                    var provider = GetString(obj, "provider");
                    if (!string.IsNullOrEmpty(provider))
                        return "/imageproxy?path=" + Uri.EscapeDataString(path) + "&provider=" + Uri.EscapeDataString(provider);
                    return path;
                }
            }
            return "";
        }

        public static string ExtractImageFromMedia(JsonObject obj)
        {
            if (obj == null) return "";
            if (obj.ContainsKey("image"))
            {
                var u = ExtractImageUrl(obj["image"]);
                if (!string.IsNullOrEmpty(u)) return u;
            }
            if (obj.ContainsKey("image_url"))
            {
                var u = ExtractImageUrl(obj["image_url"]);
                if (!string.IsNullOrEmpty(u)) return u;
            }
            var meta = GetObject(obj, "metadata");
            var images = GetArray(meta, "images");
            if (images != null)
            {
                foreach (var item in images)
                {
                    var u = ExtractImageUrl(item);
                    if (!string.IsNullOrEmpty(u)) return u;
                }
            }
            return "";
        }
    }

    public class Player
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string State { get; set; } = "idle";
        public bool IsPlaying { get; set; }
        public int Volume { get; set; } = 50;
        public string Title { get; set; } = "Nothing playing";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public string ImageUrl { get; set; } = "";
        public string Uri { get; set; } = "";
        public double ElapsedTime { get; set; }
        public double ElapsedTimeLastUpdated { get; set; }
        public double Duration { get; set; }
        public PlayerDeviceType DeviceType { get; set; } = PlayerDeviceType.Speaker;
        public bool IsThisDevice { get; set; }
        public string AlbumId { get; set; } = "";
        public string AlbumProvider { get; set; } = "library";
        public string RepeatMode { get; set; } = "off";
        public bool ShuffleEnabled { get; set; }
        public string SyncedTo { get; set; } = "";
        public string CurrentQueueItemId { get; set; } = "";
        public int CurrentIndex { get; set; } = -1;
        /// <summary>The playing track's own file format; null until Music Assistant reports it.</summary>
        public AudioFormatInfo SourceFormat { get; set; }
        public string ControlQueueId => !string.IsNullOrEmpty(SyncedTo) ? SyncedTo : Id;

        public bool ShouldRestartOnPlay(bool localMediaEnded = false)
        {
            if (localMediaEnded) return true;
            if (IsPlaying) return false;

            bool isIdleOrStopped = string.IsNullOrEmpty(State) ||
                State.Equals("idle", StringComparison.OrdinalIgnoreCase) ||
                State.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                State.Equals("stopped", StringComparison.OrdinalIgnoreCase);
            if (isIdleOrStopped) return true;

            return Duration > 5.0 && ElapsedTime >= Duration - 2.0;
        }

        public string StateSummary
        {
            get
            {
                var status = IsPlaying ? "Playing" : (State.Equals("paused", StringComparison.OrdinalIgnoreCase) ? "Paused" : "Idle");
                return $"{status}  •  Vol {Volume}%";
            }
        }

        public string Glyph
        {
            get
            {
                switch (DeviceType)
                {
                    case PlayerDeviceType.Phone: return "\uE8EA";
                    case PlayerDeviceType.Display: return "\uE7F4";
                    case PlayerDeviceType.Tablet: return "\uE70A";
                    case PlayerDeviceType.Group: return "\uE902";
                    default: return "\uE7F5";
                }
            }
        }

        public double GetEstimatedElapsed(bool localIsPlaying = false, int localPositionMs = 0)
        {
            if (IsThisDevice && localIsPlaying && localPositionMs > 0)
            {
                var localSec = localPositionMs / 1000.0;
                return Duration > 0 ? Math.Min(localSec, Duration) : localSec;
            }
            if (!IsPlaying) return ElapsedTime;
            if (ElapsedTimeLastUpdated > 0)
            {
                var nowSec = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                var diff = nowSec - ElapsedTimeLastUpdated;
                if (diff >= 0 && diff <= 600.0)
                {
                    var computed = ElapsedTime + diff;
                    return Duration > 0 ? Math.Min(computed, Duration) : computed;
                }
            }
            return ElapsedTime;
        }

        public static PlayerDeviceType DetectDeviceType(string name)
        {
            var lower = (name ?? "").ToLowerInvariant();
            if (lower.Contains("this device") || lower.Contains("lumia") || lower.Contains("phone") || lower.Contains("pixel") || lower.Contains("galaxy"))
                return PlayerDeviceType.Phone;
            if (lower.Contains("group") || lower.Contains("everywhere") || lower.Contains("all"))
                return PlayerDeviceType.Group;
            if (lower.Contains("show") || lower.Contains("tv") || lower.Contains("screen") || lower.Contains("display"))
                return PlayerDeviceType.Display;
            if (lower.Contains("tablet") || lower.Contains("ipad") || lower.Contains("pad"))
                return PlayerDeviceType.Tablet;
            return PlayerDeviceType.Speaker;
        }

        public static Player FromJson(JsonObject json, string thisDevicePlayerId = "", string thisDevicePlayerName = "")
        {
            var id = JsonHelper.GetString(json, "player_id");
            if (string.IsNullOrEmpty(id)) id = JsonHelper.GetString(json, "id", "unknown");

            var name = JsonHelper.GetString(json, "name");
            if (string.IsNullOrEmpty(name)) name = JsonHelper.GetString(json, "display_name", id);

            bool isThisDevice = !string.IsNullOrEmpty(thisDevicePlayerId) && id.Equals(thisDevicePlayerId, StringComparison.OrdinalIgnoreCase);
            if (isThisDevice && !string.IsNullOrEmpty(thisDevicePlayerName))
            {
                name = $"{thisDevicePlayerName} (This Device)";
            }

            var state = JsonHelper.GetString(json, "state", "idle");
            bool isPlaying = state.Equals("playing", StringComparison.OrdinalIgnoreCase);
            int volume = JsonHelper.GetInt(json, "volume_level", 50);
            double elapsed = JsonHelper.GetDouble(json, "elapsed_time", 0.0);
            double elapsedUpdated = JsonHelper.GetDouble(json, "elapsed_time_last_updated", 0.0);

            string title = "";
            string artist = "";
            string album = "";
            string imageUrl = "";
            string uri = "";
            double duration = 0.0;
            string albumId = "";
            string albumProv = "library";

            var currentMedia = JsonHelper.GetObject(json, "current_media");
            if (currentMedia != null)
            {
                title = JsonHelper.GetString(currentMedia, "title");
                artist = JsonHelper.GetString(currentMedia, "artist");
                album = JsonHelper.GetString(currentMedia, "album");
                imageUrl = JsonHelper.ExtractImageFromMedia(currentMedia);
                uri = JsonHelper.GetString(currentMedia, "uri");
                duration = JsonHelper.GetDouble(currentMedia, "duration");
                albumId = JsonHelper.GetString(currentMedia, "album_id");
                albumProv = JsonHelper.GetString(currentMedia, "provider_instance_id_or_domain");
                if (string.IsNullOrEmpty(albumProv)) albumProv = JsonHelper.GetString(currentMedia, "provider", "library");
            }

            var currentItem = JsonHelper.GetObject(json, "current_item");
            var sourceFormat = AudioFormatInfo.FromQueueItem(currentItem);
            string queueItemId = "";
            int currentIdx = json.ContainsKey("current_index") ? JsonHelper.GetInt(json, "current_index", -1) : -1;
            if (currentItem != null)
            {
                queueItemId = JsonHelper.GetString(currentItem, "queue_item_id");
                if (string.IsNullOrEmpty(title)) title = JsonHelper.GetString(currentItem, "name");
                if (string.IsNullOrEmpty(uri)) uri = JsonHelper.GetString(currentItem, "uri");
                if (duration <= 0) duration = JsonHelper.GetDouble(currentItem, "duration");
                if (string.IsNullOrEmpty(imageUrl)) imageUrl = JsonHelper.ExtractImageFromMedia(currentItem);

                var mediaItem = JsonHelper.GetObject(currentItem, "media_item");
                if (mediaItem != null)
                {
                    if (string.IsNullOrEmpty(title)) title = JsonHelper.GetString(mediaItem, "name");
                    if (duration <= 0) duration = JsonHelper.GetDouble(mediaItem, "duration");
                    if (string.IsNullOrEmpty(uri)) uri = JsonHelper.GetString(mediaItem, "uri");
                    if (string.IsNullOrEmpty(artist))
                    {
                        var artists = JsonHelper.GetArray(mediaItem, "artists");
                        if (artists != null && artists.Count > 0 && artists[0].ValueType == JsonValueType.Object)
                            artist = JsonHelper.GetString(artists[0].GetObject(), "name");
                    }
                    if (string.IsNullOrEmpty(imageUrl)) imageUrl = JsonHelper.ExtractImageFromMedia(mediaItem);

                    var albumObj = JsonHelper.GetObject(mediaItem, "album");
                    if (albumObj != null)
                    {
                        if (string.IsNullOrEmpty(album)) album = JsonHelper.GetString(albumObj, "name");
                        if (string.IsNullOrEmpty(albumId))
                        {
                            albumId = JsonHelper.GetString(albumObj, "item_id");
                            if (string.IsNullOrEmpty(albumId)) albumId = JsonHelper.GetString(albumObj, "id");
                        }
                        var p = JsonHelper.GetString(albumObj, "provider_instance_id_or_domain");
                        if (string.IsNullOrEmpty(p)) p = JsonHelper.GetString(albumObj, "provider");
                        if (!string.IsNullOrEmpty(p)) albumProv = p;
                        if (string.IsNullOrEmpty(imageUrl)) imageUrl = JsonHelper.ExtractImageFromMedia(albumObj);
                    }
                }
            }

            if (string.IsNullOrEmpty(title)) title = isPlaying ? "Playing" : "Nothing playing";
            if (string.IsNullOrEmpty(artist)) artist = name;

            return new Player
            {
                SourceFormat = sourceFormat,
                Id = id,
                Name = name,
                State = state,
                IsPlaying = isPlaying,
                Volume = Math.Max(0, Math.Min(100, volume)),
                Title = title,
                Artist = artist,
                Album = album,
                ImageUrl = imageUrl,
                Uri = uri,
                ElapsedTime = elapsed,
                ElapsedTimeLastUpdated = elapsedUpdated,
                Duration = duration,
                DeviceType = isThisDevice ? PlayerDeviceType.Phone : DetectDeviceType(name),
                IsThisDevice = isThisDevice,
                AlbumId = albumId,
                AlbumProvider = albumProv,
                RepeatMode = JsonHelper.GetString(json, "repeat_mode", "off"),
                ShuffleEnabled = JsonHelper.GetBool(json, "shuffle_enabled", false),
                SyncedTo = JsonHelper.GetString(json, "synced_to"),
                CurrentQueueItemId = queueItemId,
                CurrentIndex = currentIdx
            };
        }

        public Player CloneWith()
        {
            return (Player)MemberwiseClone();
        }

        public Player MergePlayerState(JsonObject data, bool allowElapsedReset = false, string thisDevicePlayerId = "", string thisDevicePlayerName = "")
        {
            var incoming = FromJson(data, thisDevicePlayerId, thisDevicePlayerName);
            var state = data.ContainsKey("state") ? JsonHelper.GetString(data, "state", State) : State;
            bool isPlaying = data.ContainsKey("state")
                ? state.Equals("playing", StringComparison.OrdinalIgnoreCase)
                : (data.ContainsKey("playing") ? JsonHelper.GetBool(data, "playing", IsPlaying) : IsPlaying);
            int vol = data.ContainsKey("volume_level") ? JsonHelper.GetInt(data, "volume_level", Volume) : Volume;
            double elapsed = data.ContainsKey("elapsed_time") ? JsonHelper.GetDouble(data, "elapsed_time", ElapsedTime) : ElapsedTime;
            double elapsedUpdated = data.ContainsKey("elapsed_time_last_updated")
                ? JsonHelper.GetDouble(data, "elapsed_time_last_updated", ElapsedTimeLastUpdated)
                : ElapsedTimeLastUpdated;

            bool hasIncomingMedia = !string.IsNullOrEmpty(incoming.ImageUrl) ||
                (!string.IsNullOrEmpty(incoming.Title) && incoming.Title != "Nothing playing" && incoming.Title != "Playing");
            bool sameTrackOrNoMedia = !hasIncomingMedia ||
                incoming.Title == Title ||
                (!string.IsNullOrEmpty(Uri) && incoming.Uri == Uri);

            double safeElapsed = (!allowElapsedReset && elapsed == 0.0 && ElapsedTime > 0.0 && sameTrackOrNoMedia)
                ? ElapsedTime
                : elapsed;
            double safeElapsedUpdated = (safeElapsed != elapsed && ElapsedTimeLastUpdated > 0)
                ? ElapsedTimeLastUpdated
                : elapsedUpdated;

            if (hasIncomingMedia)
            {
                incoming.State = state;
                incoming.IsPlaying = isPlaying;
                incoming.Volume = Math.Max(0, Math.Min(100, vol));
                incoming.ElapsedTime = (safeElapsed > 0 || allowElapsedReset) ? safeElapsed : incoming.ElapsedTime;
                incoming.ElapsedTimeLastUpdated = safeElapsedUpdated;
                if (incoming.Duration <= 0 && sameTrackOrNoMedia && Duration > 0) incoming.Duration = Duration;
                if (string.IsNullOrEmpty(incoming.Uri) && sameTrackOrNoMedia) incoming.Uri = Uri;
                if (string.IsNullOrEmpty(incoming.ImageUrl)) incoming.ImageUrl = ImageUrl;
                if (string.IsNullOrEmpty(incoming.Album)) incoming.Album = Album;
                if (string.IsNullOrEmpty(incoming.Artist) || incoming.Artist == incoming.Name) incoming.Artist = Artist;
                if (string.IsNullOrEmpty(incoming.SyncedTo)) incoming.SyncedTo = SyncedTo;
                if (!data.ContainsKey("repeat_mode")) incoming.RepeatMode = RepeatMode;
                if (!data.ContainsKey("shuffle_enabled")) incoming.ShuffleEnabled = ShuffleEnabled;
                if (string.IsNullOrEmpty(incoming.AlbumId) && sameTrackOrNoMedia) incoming.AlbumId = AlbumId;
                if (string.IsNullOrEmpty(incoming.CurrentQueueItemId) && sameTrackOrNoMedia) incoming.CurrentQueueItemId = CurrentQueueItemId;
                if (incoming.CurrentIndex < 0 && sameTrackOrNoMedia) incoming.CurrentIndex = CurrentIndex;
                if (incoming.SourceFormat == null && sameTrackOrNoMedia) incoming.SourceFormat = SourceFormat;
                return incoming;
            }
            else
            {
                var copy = CloneWith();
                copy.State = state;
                copy.IsPlaying = isPlaying;
                copy.Volume = Math.Max(0, Math.Min(100, vol));
                copy.ElapsedTime = safeElapsed;
                copy.ElapsedTimeLastUpdated = safeElapsedUpdated;
                if (data.ContainsKey("repeat_mode")) copy.RepeatMode = JsonHelper.GetString(data, "repeat_mode", RepeatMode);
                if (data.ContainsKey("shuffle_enabled")) copy.ShuffleEnabled = JsonHelper.GetBool(data, "shuffle_enabled", ShuffleEnabled);
                if (data.ContainsKey("synced_to")) copy.SyncedTo = JsonHelper.GetString(data, "synced_to");
                return copy;
            }
        }

        public Player MergeQueueData(JsonObject queueJson, bool allowElapsedReset = false)
        {
            var copy = CloneWith();
            var qState = JsonHelper.GetString(queueJson, "state");
            bool newIsPlaying = !string.IsNullOrEmpty(qState)
                ? qState.Equals("playing", StringComparison.OrdinalIgnoreCase)
                : (queueJson.ContainsKey("playing") ? JsonHelper.GetBool(queueJson, "playing", IsPlaying) : IsPlaying);
            string newState = !string.IsNullOrEmpty(qState) ? qState : (newIsPlaying ? "playing" : "paused");

            double newElapsed = queueJson.ContainsKey("elapsed_time") ? JsonHelper.GetDouble(queueJson, "elapsed_time", ElapsedTime) : ElapsedTime;
            double newElapsedUpdated = queueJson.ContainsKey("elapsed_time_last_updated")
                ? JsonHelper.GetDouble(queueJson, "elapsed_time_last_updated", ElapsedTimeLastUpdated)
                : ElapsedTimeLastUpdated;

            string newTitle = Title;
            string newArtist = Artist;
            string newAlbum = Album;
            string newArt = ImageUrl;
            double newDur = Duration;

            string newQueueItemId = CurrentQueueItemId;
            var newFormat = SourceFormat;
            int newCurrentIndex = queueJson.ContainsKey("current_index") ? JsonHelper.GetInt(queueJson, "current_index", CurrentIndex) : CurrentIndex;

            var currentMedia = JsonHelper.GetObject(queueJson, "current_media");
            if (currentMedia != null)
            {
                var t = JsonHelper.GetString(currentMedia, "title");
                if (!string.IsNullOrEmpty(t)) newTitle = t;
                var a = JsonHelper.GetString(currentMedia, "artist");
                if (!string.IsNullOrEmpty(a)) newArtist = a;
                var alb = JsonHelper.GetString(currentMedia, "album");
                if (!string.IsNullOrEmpty(alb)) newAlbum = alb;
                var img = JsonHelper.ExtractImageFromMedia(currentMedia);
                if (!string.IsNullOrEmpty(img)) newArt = img;
                var d = JsonHelper.GetDouble(currentMedia, "duration");
                if (d > 0) newDur = d;
            }

            var currentItem = JsonHelper.GetObject(queueJson, "current_item");
            if (currentItem != null)
            {
                var qid = JsonHelper.GetString(currentItem, "queue_item_id");
                var format = AudioFormatInfo.FromQueueItem(currentItem);
                if (format != null) newFormat = format;
                else if (!string.IsNullOrEmpty(qid) && qid != CurrentQueueItemId) newFormat = null;   // a new track, not reported yet
                if (!string.IsNullOrEmpty(qid)) newQueueItemId = qid;
                var t = JsonHelper.GetString(currentItem, "name");
                if (!string.IsNullOrEmpty(t)) newTitle = t;
                var d = JsonHelper.GetDouble(currentItem, "duration");
                if (d > 0) newDur = d;
                var img = JsonHelper.ExtractImageFromMedia(currentItem);
                if (!string.IsNullOrEmpty(img)) newArt = img;

                var mediaItem = JsonHelper.GetObject(currentItem, "media_item");
                if (mediaItem != null)
                {
                    var mt = JsonHelper.GetString(mediaItem, "name");
                    if (!string.IsNullOrEmpty(mt)) newTitle = mt;
                    if (newDur <= 0)
                    {
                        var md = JsonHelper.GetDouble(mediaItem, "duration");
                        if (md > 0) newDur = md;
                    }
                    var artists = JsonHelper.GetArray(mediaItem, "artists");
                    if (artists != null && artists.Count > 0 && artists[0].ValueType == JsonValueType.Object)
                    {
                        var a = JsonHelper.GetString(artists[0].GetObject(), "name");
                        if (!string.IsNullOrEmpty(a)) newArtist = a;
                    }
                    var albObj = JsonHelper.GetObject(mediaItem, "album");
                    if (albObj != null)
                    {
                        var albName = JsonHelper.GetString(albObj, "name");
                        if (!string.IsNullOrEmpty(albName)) newAlbum = albName;
                        var albImg = JsonHelper.ExtractImageFromMedia(albObj);
                        if (!string.IsNullOrEmpty(albImg)) newArt = albImg;
                    }
                    if (string.IsNullOrEmpty(newArt))
                    {
                        var miImg = JsonHelper.ExtractImageFromMedia(mediaItem);
                        if (!string.IsNullOrEmpty(miImg)) newArt = miImg;
                    }
                }
            }

            if (!allowElapsedReset && newIsPlaying && IsPlaying && newElapsed == 0.0 && ElapsedTime > 0.0 && (string.IsNullOrEmpty(newTitle) || newTitle == Title))
            {
                newElapsed = ElapsedTime;
            }

            copy.State = newState;
            copy.IsPlaying = newIsPlaying;
            copy.Title = newTitle;
            copy.Artist = newArtist;
            copy.Album = newAlbum;
            copy.ImageUrl = newArt;
            copy.Duration = newDur;
            copy.ElapsedTime = newElapsed;
            copy.ElapsedTimeLastUpdated = newElapsedUpdated;
            copy.CurrentQueueItemId = newQueueItemId;
            copy.SourceFormat = newFormat;
            copy.CurrentIndex = newCurrentIndex;
            if (queueJson.ContainsKey("repeat_mode")) copy.RepeatMode = JsonHelper.GetString(queueJson, "repeat_mode", RepeatMode);
            if (queueJson.ContainsKey("shuffle_enabled")) copy.ShuffleEnabled = JsonHelper.GetBool(queueJson, "shuffle_enabled", ShuffleEnabled);
            return copy;
        }
    }

    /// <summary>
    /// The format of the track's own file, as Music Assistant reports it: the stream details of the queue
    /// item once it plays, otherwise the audio format of the library file behind it.
    /// </summary>
    public sealed class AudioFormatInfo
    {
        public string Codec { get; set; } = "";
        public int SampleRate { get; set; }
        public int BitDepth { get; set; }
        public int BitRateKbps { get; set; }

        public bool IsLossy =>
            Codec == "MP3" || Codec == "AAC" || Codec == "OGG" || Codec == "OPUS" || Codec == "VORBIS" || Codec == "WMA";

        /// <summary>"44.1 kHz", "96 kHz".</summary>
        public static string RateText(int hz)
        {
            if (hz <= 0) return "";
            return (hz % 1000 == 0 ? (hz / 1000).ToString() : (hz / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)) + " kHz";
        }

        /// <summary>"FLAC · 24-bit / 96 kHz · 2751 kbps"; lossy formats leave out the bit depth.</summary>
        public string Describe()
        {
            var parts = new List<string>();
            if (Codec.Length > 0) parts.Add(Codec);
            string rate = RateText(SampleRate);
            if (BitDepth > 0 && !IsLossy) parts.Add(rate.Length > 0 ? BitDepth + "-bit / " + rate : BitDepth + "-bit");
            else if (rate.Length > 0) parts.Add(rate);
            if (BitRateKbps > 0) parts.Add(BitRateKbps + " kbps");
            return string.Join(" \u00B7 ", parts);
        }

        public static AudioFormatInfo FromQueueItem(JsonObject queueItem)
        {
            if (queueItem == null) return null;
            var details = JsonHelper.GetObject(queueItem, "streamdetails");
            var found = Parse(details != null ? JsonHelper.GetObject(details, "audio_format") : null);
            if (found != null) return found;

            var mediaItem = JsonHelper.GetObject(queueItem, "media_item");
            var mappings = mediaItem != null ? JsonHelper.GetArray(mediaItem, "provider_mappings") : null;
            if (mappings == null) return null;
            foreach (var mapping in mappings)
            {
                if (mapping.ValueType != JsonValueType.Object) continue;
                found = Parse(JsonHelper.GetObject(mapping.GetObject(), "audio_format"));
                if (found != null) return found;
            }
            return null;
        }

        private static AudioFormatInfo Parse(JsonObject format)
        {
            if (format == null) return null;
            string codec = Name(JsonHelper.GetString(format, "codec_type"));
            if (codec.Length == 0) codec = Name(JsonHelper.GetString(format, "content_type"));
            if (codec.Length == 0) return null;
            return new AudioFormatInfo
            {
                Codec = codec,
                SampleRate = (int)JsonHelper.GetDouble(format, "sample_rate"),
                BitDepth = (int)JsonHelper.GetDouble(format, "bit_depth"),
                BitRateKbps = (int)JsonHelper.GetDouble(format, "bit_rate")
            };
        }

        /// <summary>Music Assistant's content/codec type as a display name; "" when it is unknown.</summary>
        private static string Name(string type)
        {
            type = (type ?? "").Trim().ToLowerInvariant();
            if (type.Length == 0 || type == "?" || type == "unknown") return "";
            if (type.StartsWith("pcm")) return "PCM";
            if (type == "m4a" || type == "mp4") return "";   // a container; the codec type names the real format
            return type.ToUpperInvariant();
        }
    }

    public class MediaListItem
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "track"; // album, artist, track, playlist, queue
        public string Title { get; set; } = "";
        public string Subtitle { get; set; } = "";
        public string Detail { get; set; } = "";
        public string ImageUrl { get; set; } = "";
        public string ResolvedImageUrl { get; set; }
        public string Uri { get; set; } = "";
        public string Provider { get; set; } = "library";
        /// <summary>Logos of the music providers this item is available from (local SVG files).</summary>
        public IList<Uri> ProviderIcons { get; set; } = new List<Uri>();
        public int Year { get; set; }
        public int Duration { get; set; }
        public int TrackNumber { get; set; } = 1;
        public string QueueItemId { get; set; } = "";
        public object RawTag { get; set; }

        public string TrackNumText => TrackNumber > 0 ? TrackNumber.ToString() : "•";
        public string DurationFormatted
        {
            get
            {
                if (Duration <= 0) return "--:--";
                return $"{Duration / 60}:{Duration % 60:D2}";
            }
        }
    }
}
