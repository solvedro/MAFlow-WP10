using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MAFlow.Services.Audio;
using MAFlow.Services.WireGuard;
using Windows.Data.Xml.Dom;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Security.ExchangeActiveSyncProvisioning;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System.UserProfile;
using Windows.UI.Notifications;

namespace MAFlow.Services
{
    public class SlimPlayer
    {
        public static SlimPlayer Instance { get; } = new SlimPlayer();
        public const int DefaultSlimprotoPort = 3483;

        public string PlayerId { get; private set; } = "";
        public string PlayerName { get; private set; } = "Windows phone";
        private byte[] _macBytes = new byte[6];

        public volatile bool IsConnected;
        public volatile bool IsPlaying;
        public volatile bool HasReachedTrackEnd;
        public float Volume { get; private set; } = 1.0f;
        public double StreamOffsetSec { get; set; } = 0.0;
        public string LastStreamDebug { get; private set; } = "No stream yet";
        /// <summary>The last playback failure; LastStreamDebug loses it on the next state change.</summary>
        public string LastStreamError { get; private set; } = "";

        // What the player did and was told to do, newest last, for the self-test in settings.
        private readonly System.Collections.Generic.Queue<string> _playLog = new System.Collections.Generic.Queue<string>();
        // False only between the server's pause and its resume; a newly opened stream otherwise plays.
        private volatile bool _wantPlaying = true;

        public void LogPlay(string text)
        {
            lock (_playLog)
            {
                _playLog.Enqueue($"{DateTime.Now:HH:mm:ss.f} {text}");
                while (_playLog.Count > 24) _playLog.Dequeue();
            }
        }
        public string[] PlayLog { get { lock (_playLog) return _playLog.ToArray(); } }
        public string LastArtDebug { get; private set; } = "No art yet";

        public int CurrentPositionMs =>
            (int)Math.Max(0, Math.Round((StreamOffsetSec + LocalSessionPositionSec) * 1000.0));

        // Exclusive output (PCs) or LDAC (LdacCast on a PC, the USB adapter on the phone): FLAC is decoded here,
        // bypassing MediaPlayer and the Windows mixer.
        private ExclusiveOutput _engine;
        private static readonly HttpClient StreamHttp = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

        /// <summary>What exclusive output is sending to the device, e.g. "24-bit / 96 kHz"; empty otherwise.</summary>
        public string ExclusiveFormat => _engine?.FormatText ?? "";
        /// <summary>True when the exclusive output goes to LDAC headphones rather than a sound device.</summary>
        public bool ExclusiveToLdac => _engine?.ViaLdacCast ?? false;
        /// <summary>LDAC only: what the headphones get, e.g. "LDAC · 24-bit / 96 kHz · 660 kbps"; empty until known.</summary>
        public string ExclusiveLink => _engine?.LinkText ?? "";

        /// <summary>
        /// The FLAC stream this device is playing, as received so far, and where playback is in it
        /// (seconds from the start of that stream); null when the stream is not FLAC.
        /// </summary>
        public IByteSource ReceivedFlac(out double atSec)
        {
            atSec = LocalSessionPositionSec;
            if (StreamCodec != "FLAC") return null;
            var engine = _engine;
            if (engine != null) return engine.Received;
            return (_activeCustomStream as HttpBufferedRandomAccessStream)?.Received;
        }
        public bool IsExclusive => _engine != null;
        /// <summary>Raised, on any thread, when exclusive playback starts or stops.</summary>
        public event Action ExclusiveChanged;

        /// <summary>The current stream's own sample rate and bit depth; 0 until known.</summary>
        public int StreamRate { get; private set; }
        public int StreamBits { get; private set; }
        public bool StreamLossless { get; private set; }
        /// <summary>The codec Music Assistant sends this phone: "FLAC", "PCM", "MP3", "AAC"; empty before a stream.</summary>
        public string StreamCodec { get; private set; } = "";
        /// <summary>Raised, on any thread, once the current stream's format is known.</summary>
        public event Action StreamFormatKnown;

        private string _serverHost = "";
        private int _serverPort = DefaultSlimprotoPort;

        private StreamSocket _socket;
        private DataWriter _writer;
        private UserspaceTcpStream _wgTcp;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private CancellationTokenSource _workerCts;
        private CancellationTokenSource _statCts;
        private CancellationTokenSource _streamCts;

        private MediaPlayer _mediaPlayer;
        private MediaPlaybackItem _activePlaybackItem;
        private SystemMediaTransportControls _smtc;
        private bool _wiredCommandManager;
        private uint _lastServerHeartbeat;
        private string _lastArtUrl = "";
        private StorageFile _cachedArtFile;
        private string _cachedArtUri = "";
        private string _lastLockWallpaperFile = "";
        private DateTime _lastLockWallpaperUtc = DateTime.MinValue;
        private string _lastToastKey = "";
        private string _lastSmtcKey = "";
        private string _lastMetaTitle = "";
        private string _lastMetaArtist = "";
        private string _lastMetaAlbum = "";
        private bool _lastMetaIsPlaying;
        private readonly HttpClient _artHttp = new HttpClient();
        private IRandomAccessStream _activeCustomStream;
        private DateTime _lastStartTime = DateTime.MinValue;
        private DateTime _lastExplicitSeekUtc = DateTime.MinValue;
        private int _consecutiveFailures = 0;

        public void SetExplicitSeekOffset(double offsetSec)
        {
            StreamOffsetSec = Math.Max(0.0, offsetSec);
            _lastExplicitSeekUtc = DateTime.UtcNow;
        }

        private double LocalSessionPositionSec
        {
            get
            {
                try
                {
                    var engine = _engine;
                    if (engine != null) return engine.PositionSec;
                    if (_mediaPlayer != null && _mediaPlayer.PlaybackSession != null)
                        return Math.Max(0.0, _mediaPlayer.PlaybackSession.Position.TotalSeconds);
                }
                catch { }
                return 0.0;
            }
        }

        public void SyncOffsetFromServerElapsed(double serverElapsedSec, bool recentTrackSkip = false)
        {
            bool recentExplicitSeek = (DateTime.UtcNow - _lastExplicitSeekUtc).TotalSeconds < 4.0;
            StreamOffsetSec = SlimProtocol.ComputeStreamOffsetSeconds(
                StreamOffsetSec,
                LocalSessionPositionSec,
                serverElapsedSec,
                recentExplicitSeek,
                recentTrackSkip);
        }

        private SlimPlayer()
        {
            InitIdentity();
            InitMediaPlayer();
        }

        private void InitIdentity()
        {
            var vals = ApplicationData.Current.LocalSettings.Values;
            string savedMac = vals.TryGetValue("slim_device_mac", out var m) ? (m as string) : null;

            if (string.IsNullOrEmpty(savedMac) || savedMac.Length != 17)
            {
                byte[] b = new byte[6];
                using (var rng = RandomNumberGenerator.Create())
                {
                    rng.GetBytes(b);
                }
                b[0] = 0x02;
                savedMac = $"{b[0]:x2}:{b[1]:x2}:{b[2]:x2}:{b[3]:x2}:{b[4]:x2}:{b[5]:x2}";
                vals["slim_device_mac"] = savedMac;
            }

            PlayerId = savedMac;
            var parts = savedMac.Split(':');
            for (int i = 0; i < 6 && i < parts.Length; i++)
                _macBytes[i] = Convert.ToByte(parts[i], 16);

            try
            {
                var info = new EasClientDeviceInformation();
                string friendly = info.FriendlyName?.Trim() ?? "";
                if (!string.IsNullOrEmpty(friendly) && !friendly.Equals("Windows", StringComparison.OrdinalIgnoreCase))
                    PlayerName = friendly;
                else
                    PlayerName = "Windows phone";
            }
            catch
            {
                PlayerName = "Windows phone";
            }
        }

        private void InitMediaPlayer()
        {
            try
            {
                _mediaPlayer = new MediaPlayer
                {
                    AudioCategory = MediaPlayerAudioCategory.Media,
                    AutoPlay = true,
                    Volume = Volume
                };

                _mediaPlayer.MediaOpened += (s, e) =>
                {
                    IsPlaying = true;
                    HasReachedTrackEnd = false;
                    _consecutiveFailures = 0;
                    LastStreamDebug += " | Opened OK";
                    LogPlay("opened");
                    // The player sometimes stays paused after opening a stream that replaced a
                    // paused one, although Play was already asked for; ask again.
                    _ = EnsureStartedAsync(_activePlaybackItem);
                    AnnounceStarted();
                    if (StreamRate == 0 && _activeCustomStream is HttpBufferedRandomAccessStream buffered
                        && buffered.TryReadFlacFormat(out int flacRate, out int flacBits))
                    {
                        StreamRate = flacRate;
                        StreamBits = flacBits;
                    }
                    if (StreamRate > 0) StreamFormatKnown?.Invoke();
                    _ = MusicAssistantClient.DispatchUiAsync(() => ApplyItemDisplayProperties(_activePlaybackItem));
                };

                try
                {
                    if (_mediaPlayer.PlaybackSession != null)
                    {
                        _mediaPlayer.PlaybackSession.PlaybackStateChanged += (s, e) =>
                        {
                            try { LastStreamDebug = $"{LastStreamDebug.Split('|')[0].Trim()} | State={s.PlaybackState} Vol={(int)(Volume * 100)}"; } catch { }
                            try { LogPlay($"state {s.PlaybackState}, {HttpBufferedRandomAccessStream.BytesReceived / 1024} KB in"); } catch { }
                        };
                    }
                }
                catch { }

                _mediaPlayer.MediaEnded += (s, e) =>
                {
                    IsPlaying = false;
                    HasReachedTrackEnd = true;
                    StopPeriodicStat();
                    LogPlay($"ended at {CurrentPositionMs / 1000.0:0.0}s");
                    _ = SendStatEventAsync("STMu", _lastServerHeartbeat);
                };

                _mediaPlayer.MediaFailed += (s, e) =>
                {
                    IsPlaying = false;
                    StopPeriodicStat();
                    _consecutiveFailures++;
                    LastStreamDebug += $" | Failed: {e.Error} ({e.ErrorMessage})";
                    LastStreamError = $"{DateTime.Now:HH:mm:ss} {e.Error} ({e.ErrorMessage}) 0x{(e.ExtendedErrorCode?.HResult ?? 0):X8}";
                    LogPlay($"failed {e.Error}");
                    Debug.WriteLine($"[SlimPlayer] MediaFailed: {e.Error} - {e.ErrorMessage}");

                    // Guard against tight infinite restart loops on unsupported/broken streams
                    if (_consecutiveFailures <= 1 && (DateTime.UtcNow - _lastStartTime).TotalSeconds > 2.0)
                        _ = SendStatEventAsync("STMn", _lastServerHeartbeat);
                    else
                        _ = SendStatEventAsync("STMp", _lastServerHeartbeat);
                };

                _smtc = _mediaPlayer.SystemMediaTransportControls;
                _wiredCommandManager = false;
                try
                {
                    var cm = _mediaPlayer.CommandManager;
                    cm.IsEnabled = true;
                    cm.PlayBehavior.EnablingRule = MediaCommandEnablingRule.Always;
                    cm.PauseBehavior.EnablingRule = MediaCommandEnablingRule.Always;
                    cm.NextBehavior.EnablingRule = MediaCommandEnablingRule.Always;
                    cm.PreviousBehavior.EnablingRule = MediaCommandEnablingRule.Always;
                    cm.PlayReceived += (s, args) => { args.Handled = true; MusicAssistantClient.Instance.RequestPlaying(true, "system play"); };
                    cm.PauseReceived += (s, args) => { args.Handled = true; MusicAssistantClient.Instance.RequestPlaying(false, "system pause"); };
                    cm.NextReceived += (s, args) => { args.Handled = true; MusicAssistantClient.Instance.Next(); };
                    cm.PreviousReceived += (s, args) => { args.Handled = true; MusicAssistantClient.Instance.Previous(); };
                    _wiredCommandManager = true;
                }
                catch { }

                if (!_wiredCommandManager && _smtc != null)
                {
                    _smtc.IsPlayEnabled = true;
                    _smtc.IsPauseEnabled = true;
                    _smtc.IsNextEnabled = true;
                    _smtc.IsPreviousEnabled = true;
                    _smtc.IsStopEnabled = true;
                    _smtc.ButtonPressed += Smtc_ButtonPressed;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SlimPlayer] InitMediaPlayer error: {ex.Message}");
            }
        }

        private void Smtc_ButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
        {
            switch (args.Button)
            {
                case SystemMediaTransportControlsButton.Play:
                    MusicAssistantClient.Instance.RequestPlaying(true, "media key play");
                    break;
                case SystemMediaTransportControlsButton.Pause:
                    MusicAssistantClient.Instance.RequestPlaying(false, "media key pause");
                    break;
                case SystemMediaTransportControlsButton.Next:
                    MusicAssistantClient.Instance.Next();
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    MusicAssistantClient.Instance.Previous();
                    break;
                case SystemMediaTransportControlsButton.Stop:
                    MusicAssistantClient.Instance.Stop();
                    break;
            }
        }

        public void UpdateLockScreenMetadata(string title, string artist, string album, string resolvedArtUrl, bool isPlaying, double durationSec = 0, double elapsedSec = 0)
        {
            string cleanTitle = string.IsNullOrEmpty(title) ? "MAFlow" : title;
            string cleanArtist = artist ?? "";
            string cleanAlbum = album ?? "";

            _lastMetaTitle = cleanTitle;
            _lastMetaArtist = cleanArtist;
            _lastMetaAlbum = cleanAlbum;
            _lastMetaIsPlaying = isPlaying;

            ApplySmtcState(cleanTitle, cleanArtist, cleanAlbum, resolvedArtUrl, isPlaying, durationSec, elapsedSec);

            if (!string.IsNullOrEmpty(resolvedArtUrl) && resolvedArtUrl != _lastArtUrl)
            {
                _lastArtUrl = resolvedArtUrl;
                _cachedArtFile = null;
                _cachedArtUri = "";
                _ = CacheArtworkAndRefreshAsync(resolvedArtUrl);
            }
            else if (string.IsNullOrEmpty(resolvedArtUrl))
            {
                _lastArtUrl = "";
                _cachedArtFile = null;
                _cachedArtUri = "";
            }

            UpdateActionCenterNotification(cleanTitle, cleanArtist, cleanAlbum, isPlaying);
        }

        private void ApplyItemDisplayProperties(MediaPlaybackItem item)
        {
            if (item == null) return;
            try
            {
                var props = item.GetDisplayProperties();
                props.Type = MediaPlaybackType.Music;
                props.MusicProperties.Title = string.IsNullOrEmpty(_lastMetaTitle) ? "MAFlow" : _lastMetaTitle;
                props.MusicProperties.Artist = _lastMetaArtist ?? "";
                props.MusicProperties.AlbumArtist = _lastMetaArtist ?? "";
                props.MusicProperties.AlbumTitle = _lastMetaAlbum ?? "";
                if (_cachedArtFile != null)
                    props.Thumbnail = RandomAccessStreamReference.CreateFromFile(_cachedArtFile);
                item.ApplyDisplayProperties(props);
            }
            catch { }
        }

        private void ApplySmtcState(string title, string artist, string album, string resolvedArtUrl, bool isPlaying, double durationSec, double elapsedSec)
        {
            string smtcKey = $"{title}|{artist}|{album}|{isPlaying}|{_cachedArtFile?.Name}";
            if (smtcKey == _lastSmtcKey) return;
            _lastSmtcKey = smtcKey;

            if (_wiredCommandManager && _activePlaybackItem != null)
            {
                _ = MusicAssistantClient.DispatchUiAsync(() => ApplyItemDisplayProperties(_activePlaybackItem));
                return;
            }

            if (_smtc == null) return;
            try
            {
                _smtc.PlaybackStatus = isPlaying ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;

                var updater = _smtc.DisplayUpdater;
                updater.Type = MediaPlaybackType.Music;
                updater.MusicProperties.Title = title;
                updater.MusicProperties.Artist = artist;
                updater.MusicProperties.AlbumArtist = artist;
                updater.MusicProperties.AlbumTitle = album;

                if (_cachedArtFile != null && !string.IsNullOrEmpty(resolvedArtUrl) && resolvedArtUrl == _lastArtUrl)
                    updater.Thumbnail = RandomAccessStreamReference.CreateFromFile(_cachedArtFile);
                else if (string.IsNullOrEmpty(resolvedArtUrl))
                    updater.Thumbnail = null;

                updater.Update();
            }
            catch { }
        }

        private async Task CacheArtworkAndRefreshAsync(string artUrl)
        {
            try
            {
                string fetchUrl = WireGuardManager.UnwrapProxyUrl(artUrl);
                string token = MusicAssistantClient.Instance.AuthToken;
                string baseUrl = MusicAssistantClient.Instance.HttpBaseUrl;
                string authHdr = (!string.IsNullOrEmpty(token) && fetchUrl.StartsWith(baseUrl, StringComparison.OrdinalIgnoreCase))
                    ? $"Bearer {token}"
                    : null;

                byte[] bytes;
                var uri = new Uri(fetchUrl);
                if (WireGuardManager.Instance.ShouldTunnel(uri.Host))
                {
                    bytes = await WireGuardManager.Instance.HttpGetBytesAsync(fetchUrl, authHdr);
                }
                else
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Get, fetchUrl))
                    {
                        if (!string.IsNullOrEmpty(authHdr))
                            req.Headers.TryAddWithoutValidation("Authorization", authHdr);

                        using (var resp = await _artHttp.SendAsync(req))
                        {
                            if (!resp.IsSuccessStatusCode)
                            {
                                LastArtDebug = $"Art HTTP {(int)resp.StatusCode}";
                                return;
                            }
                            bytes = await resp.Content.ReadAsByteArrayAsync();
                        }
                    }
                }

                if (bytes == null || bytes.Length == 0 || artUrl != _lastArtUrl)
                {
                    LastArtDebug = "Art empty";
                    return;
                }

                string fileName = $"maflow_art_{SlimProtocol.ComputeStableHash(fetchUrl)}.jpg";
                var file = await ApplicationData.Current.LocalFolder.CreateFileAsync(fileName, CreationCollisionOption.ReplaceExisting);
                bool transcoded = await SaveNormalizedJpegAsync(bytes, file);
                if (!transcoded)
                    await FileIO.WriteBytesAsync(file, bytes);

                if (artUrl != _lastArtUrl) return;
                _cachedArtFile = file;
                _cachedArtUri = $"ms-appdata:///local/{file.Name}";
                _lastSmtcKey = "";
                LastArtDebug = $"Art OK {bytes.Length}b -> {file.Name} (jpg={transcoded})";

                await MusicAssistantClient.DispatchUiAsync(() =>
                {
                    ApplySmtcState(_lastMetaTitle, _lastMetaArtist, _lastMetaAlbum, _lastArtUrl, _lastMetaIsPlaying, 0, 0);
                    UpdateActionCenterNotification(_lastMetaTitle, _lastMetaArtist, _lastMetaAlbum, _lastMetaIsPlaying, forceUpdate: true);
                });

                await ApplyLockScreenWallpaperAsync(file);
            }
            catch (Exception ex)
            {
                LastArtDebug = $"Art Err: {ex.Message}";
                Debug.WriteLine($"[SlimPlayer] Artwork cache error: {ex.Message}");
            }
        }

        public void RefreshLockScreenWallpaperIfCached()
        {
            var file = _cachedArtFile;
            if (file != null)
            {
                _lastLockWallpaperFile = "";
                _ = ApplyLockScreenWallpaperAsync(file);
            }
        }

        private async Task ApplyLockScreenWallpaperAsync(StorageFile file)
        {
            if (file == null || !MusicAssistantClient.Instance.EnableLockScreenArt) return;
            try
            {
                if (!UserProfilePersonalizationSettings.IsSupported())
                {
                    LastArtDebug += " | LockUnsupported";
                    return;
                }
                if (file.Name == _lastLockWallpaperFile && (DateTime.UtcNow - _lastLockWallpaperUtc).TotalSeconds < 60.0)
                    return;

                bool ok = await UserProfilePersonalizationSettings.Current.TrySetLockScreenImageAsync(file);
                _lastLockWallpaperFile = file.Name;
                _lastLockWallpaperUtc = DateTime.UtcNow;
                LastArtDebug += $" | Lock={ok}";
            }
            catch (Exception ex)
            {
                LastArtDebug += $" | LockErr={ex.Message}";
            }
        }

        private static async Task<bool> SaveNormalizedJpegAsync(byte[] rawBytes, StorageFile targetFile)
        {
            try
            {
                using (var inStream = new InMemoryRandomAccessStream())
                {
                    await inStream.WriteAsync(rawBytes.AsBuffer());
                    inStream.Seek(0);

                    var decoder = await BitmapDecoder.CreateAsync(inStream);
                    uint w = decoder.PixelWidth;
                    uint h = decoder.PixelHeight;
                    const uint maxDim = 1024;
                    uint outW = w;
                    uint outH = h;
                    if (w > maxDim || h > maxDim)
                    {
                        if (w >= h)
                        {
                            outW = maxDim;
                            outH = Math.Max(1u, (uint)Math.Round(h * (double)maxDim / w));
                        }
                        else
                        {
                            outH = maxDim;
                            outW = Math.Max(1u, (uint)Math.Round(w * (double)maxDim / h));
                        }
                    }

                    var transform = new BitmapTransform { ScaledWidth = outW, ScaledHeight = outH, InterpolationMode = BitmapInterpolationMode.Linear };
                    var pixelData = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Ignore,
                        transform,
                        ExifOrientationMode.RespectExifOrientation,
                        ColorManagementMode.DoNotColorManage);

                    using (var outStream = await targetFile.OpenAsync(FileAccessMode.ReadWrite))
                    {
                        outStream.Size = 0;
                        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outStream);
                        encoder.SetPixelData(
                            BitmapPixelFormat.Bgra8,
                            BitmapAlphaMode.Ignore,
                            outW,
                            outH,
                            96.0,
                            96.0,
                            pixelData.DetachPixelData());
                        await encoder.FlushAsync();
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public void ClearNowPlayingNotification()
        {
            _lastToastKey = "";
            try
            {
                ToastNotificationManager.History.Remove("maflow_nowplaying", "maflow");
            }
            catch { }
        }

        private void UpdateActionCenterNotification(string title, string artist, string album, bool isPlaying, bool forceUpdate = false)
        {
            try
            {
                if (string.IsNullOrEmpty(title) || title == "Nothing playing")
                {
                    ClearNowPlayingNotification();
                    return;
                }

                string stateWord = isPlaying ? "Playing" : "Paused";
                string key = $"{title}|{artist}|{album}|{stateWord}|{_cachedArtUri}";
                if (!forceUpdate && key == _lastToastKey) return;
                _lastToastKey = key;

                string escTitle = SlimProtocol.EscapeXml(title);
                string subRaw = string.IsNullOrEmpty(album) ? artist : (string.IsNullOrEmpty(artist) ? album : $"{artist} — {album}");
                string escSub = SlimProtocol.EscapeXml(subRaw);
                string artXml = !string.IsNullOrEmpty(_cachedArtUri)
                    ? $"<image placement=\"appLogoOverride\" src=\"{SlimProtocol.EscapeXml(_cachedArtUri)}\"/><image placement=\"hero\" src=\"{SlimProtocol.EscapeXml(_cachedArtUri)}\"/>"
                    : "";

                string xml =
                    "<toast launch=\"now_playing\">" +
                      "<visual>" +
                        "<binding template=\"ToastGeneric\">" +
                          $"<text>{escTitle}</text>" +
                          $"<text>{escSub}</text>" +
                          $"<text>{stateWord}</text>" +
                          artXml +
                        "</binding>" +
                      "</visual>" +
                      "<audio silent=\"true\"/>" +
                    "</toast>";

                var doc = new XmlDocument();
                doc.LoadXml(xml);
                var toast = new ToastNotification(doc)
                {
                    Tag = "maflow_nowplaying",
                    Group = "maflow",
                    SuppressPopup = true
                };
                ToastNotificationManager.CreateToastNotifier().Show(toast);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SlimPlayer] Action Center toast error: {ex.Message}");
            }
        }

        public void Start(string host, int port = DefaultSlimprotoPort)
        {
            string cleanHost = (host ?? "").Trim();
            if (string.IsNullOrEmpty(cleanHost)) return;
            if (port <= 0) port = DefaultSlimprotoPort;

            if (_workerCts != null && !_workerCts.IsCancellationRequested && _serverHost == cleanHost && _serverPort == port && IsConnected)
                return;

            Stop();
            _serverHost = cleanHost;
            _serverPort = port;
            _workerCts = new CancellationTokenSource();
            var ct = _workerCts.Token;
            Task.Run(() => WorkerLoopAsync(ct), ct);
        }

        public void Stop()
        {
            try { _workerCts?.Cancel(); } catch { }
            _workerCts = null;
            StopPeriodicStat();
            StopPlayback();

            IsConnected = false;
            try { _wgTcp?.Dispose(); } catch { }
            _wgTcp = null;
            try { _writer?.DetachStream(); _writer?.Dispose(); } catch { }
            try { _socket?.Dispose(); } catch { }
            _writer = null;
            _socket = null;
        }

        private async Task WorkerLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                StreamSocket sock = null;
                DataReader reader = null;
                UserspaceTcpStream wgTcp = null;
                try
                {
                    await WireGuardManager.Instance.ResolveHostAsync(_serverHost);
                    if (WireGuardManager.Instance.ShouldTunnel(_serverHost))
                    {
                        wgTcp = await WireGuardManager.Instance.ConnectTcpAsync(_serverHost, _serverPort, 10000, ct);
                        _wgTcp = wgTcp;
                        IsConnected = true;

                        await SendHeloPacketAsync();
                        await SendSetdDisplayDisabledAsync();
                        await SendSetdPlayerNameAsync();

                        var hdr = new byte[2];
                        while (!ct.IsCancellationRequested)
                        {
                            if (!await ReadExactStreamAsync(wgTcp, hdr, 2, ct)) break;
                            int totalLen = (hdr[0] << 8) | hdr[1];
                            if (totalLen < 4) continue;

                            byte[] frame = new byte[totalLen];
                            if (!await ReadExactStreamAsync(wgTcp, frame, totalLen, ct)) break;

                            string cmd = Encoding.ASCII.GetString(frame, 0, 4);
                            byte[] data = new byte[totalLen - 4];
                            if (totalLen > 4)
                                Array.Copy(frame, 4, data, 0, totalLen - 4);
                            ProcessServerCommand(cmd, data);
                        }
                    }
                    else
                    {
                        sock = new StreamSocket();
                        sock.Control.KeepAlive = true;
                        sock.Control.NoDelay = true;

                        await sock.ConnectAsync(new HostName(_serverHost), _serverPort.ToString()).AsTask(ct);

                        _socket = sock;
                        _writer = new DataWriter(sock.OutputStream) { ByteOrder = ByteOrder.BigEndian };
                        IsConnected = true;

                        await SendHeloPacketAsync();
                        await SendSetdDisplayDisabledAsync();
                        await SendSetdPlayerNameAsync();

                        reader = new DataReader(sock.InputStream) { ByteOrder = ByteOrder.BigEndian };

                        while (!ct.IsCancellationRequested)
                        {
                            uint loaded = await reader.LoadAsync(2).AsTask(ct);
                            if (loaded < 2) break;

                            int totalLen = reader.ReadUInt16();
                            if (totalLen < 4) continue;

                            uint bodyLoaded = await EnsureLoadedAsync(reader, (uint)totalLen, ct);
                            if (bodyLoaded < totalLen) break;

                            byte[] frame = new byte[totalLen];
                            reader.ReadBytes(frame);

                            string cmd = Encoding.ASCII.GetString(frame, 0, 4);
                            byte[] data = new byte[totalLen - 4];
                            if (totalLen > 4)
                                Array.Copy(frame, 4, data, 0, totalLen - 4);

                            ProcessServerCommand(cmd, data);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SlimPlayer] Connection error: {ex.Message}");
                }
                finally
                {
                    IsConnected = false;
                    try { wgTcp?.Dispose(); } catch { }
                    _wgTcp = null;
                    try { reader?.DetachStream(); reader?.Dispose(); } catch { }
                    try { _writer?.DetachStream(); _writer?.Dispose(); } catch { }
                    try { sock?.Dispose(); } catch { }
                    _writer = null;
                    _socket = null;
                }

                if (!ct.IsCancellationRequested)
                {
                    try { await Task.Delay(4000, ct); } catch { break; }
                }
            }
        }

        private static async Task<bool> ReadExactStreamAsync(Stream stream, byte[] buf, int count, CancellationToken ct)
        {
            int off = 0;
            while (off < count)
            {
                int r = await stream.ReadAsync(buf, off, count - off, ct);
                if (r <= 0) return false;
                off += r;
            }
            return true;
        }

        private async Task<uint> EnsureLoadedAsync(DataReader reader, uint required, CancellationToken ct)
        {
            while (reader.UnconsumedBufferLength < required)
            {
                uint need = required - reader.UnconsumedBufferLength;
                uint got = await reader.LoadAsync(need).AsTask(ct);
                if (got == 0) return reader.UnconsumedBufferLength;
            }
            return reader.UnconsumedBufferLength;
        }

        private void ProcessServerCommand(string cmd, byte[] data)
        {
            switch (cmd)
            {
                case "vers":
                    break;
                case "setd":
                    if (data.Length > 0)
                    {
                        if (data[0] == 0xFE) _ = SendSetdDisplayDisabledAsync();
                        else if (data[0] == 0x00) _ = SendSetdPlayerNameAsync();
                    }
                    break;
                case "audg":
                    if (data.Length >= 14)
                    {
                        uint rawGain = (uint)((data[10] << 24) | (data[11] << 16) | (data[12] << 8) | data[13]);
                        float vol = Math.Max(0f, Math.Min(1f, rawGain / 65536.0f));
                        Volume = vol;
                        if (_mediaPlayer != null) _mediaPlayer.Volume = vol;
                        var engine = _engine;
                        if (engine != null) engine.Gain = vol;
                    }
                    break;
                case "strm":
                    HandleStrmCommand(data);
                    break;
            }
        }

        private void HandleStrmCommand(byte[] bytes)
        {
            if (bytes.Length == 0) return;
            char cmd = (char)bytes[0];
            if (cmd != 't') LogPlay($"server: strm {cmd}" + (bytes.Length > 2 ? $" autostart={(char)bytes[1]}" : ""));

            switch (cmd)
            {
                case 't':
                    uint hb = 0;
                    if (bytes.Length >= 18)
                        hb = (uint)((bytes[14] << 24) | (bytes[15] << 16) | (bytes[16] << 8) | bytes[17]);
                    _lastServerHeartbeat = hb;
                    _ = SendStatEventAsync("STMt", hb);
                    break;
                case 'p':
                    PausePlayback();
                    _ = SendStatEventAsync("STMp", _lastServerHeartbeat);
                    break;
                case 'u':
                    ResumePlayback();
                    _ = SendStatEventAsync("STMr", _lastServerHeartbeat);
                    break;
                case 'q':
                    StopPlayback();
                    _ = SendStatEventAsync("STMf", _lastServerHeartbeat);
                    break;
                case 's':
                    int fallbackPort = MusicAssistantClient.Instance.ServerPort > 0
                        ? MusicAssistantClient.Instance.ServerPort
                        : 8095;
                    var info = SlimProtocol.ParseStrmStart(bytes, _serverHost, fallbackPort);
                    if (info != null)
                    {
                        bool recentExplicitSeek = (DateTime.UtcNow - _lastExplicitSeekUtc).TotalSeconds < 4.0;
                        bool recentSkip = (DateTime.UtcNow - MusicAssistantClient.Instance.LastTrackChangeUtc).TotalSeconds < 2.5;
                        var active = MusicAssistantClient.Instance.ActivePlayer;
                        double serverElapsed = (active != null && active.IsThisDevice)
                            ? active.GetEstimatedElapsed(false, 0)
                            : 0.0;
                        StreamOffsetSec = SlimProtocol.ComputeStreamOffsetSeconds(
                            StreamOffsetSec,
                            0.0,
                            serverElapsed,
                            recentExplicitSeek,
                            recentSkip);

                        PlayStreamUrl(
                            info.StreamUrl,
                            info.FormatChar,
                            info.AuthHeader,
                            info.SampleRate,
                            info.Channels,
                            info.BitsPerSample,
                            info.BigEndian);
                    }
                    break;
            }
        }

        private void PlayStreamUrl(string url, char formatChar, string authHeader, int pcmRate, int pcmChannels, int pcmBits, bool pcmBigEndian)
        {
            _lastStartTime = DateTime.UtcNow;
            HasReachedTrackEnd = false;
            LastStreamDebug = $"fmt={formatChar} {pcmRate}/{pcmBits} {url}";
            _ = SendStatEventAsync("STMc", 0);

            try
            {
                StopPlayback();
                _streamCts = new CancellationTokenSource();
                var ct = _streamCts.Token;

                StreamLossless = formatChar == 'f' || formatChar == 'p';
                StreamCodec = formatChar == 'f' ? "FLAC" : formatChar == 'p' ? "PCM" : formatChar == 'm' ? "MP3"
                            : formatChar == 'a' ? "AAC" : formatChar == 'o' ? "OGG" : "";
                StreamRate = formatChar == 'p' ? pcmRate : 0;
                StreamBits = formatChar == 'p' ? pcmBits : 0;

                if (formatChar == 'f' && ExclusiveOutput.Active)
                {
                    StartExclusive(url, authHeader, ct);
                    return;
                }

                if (_mediaPlayer == null) return;
                _mediaPlayer.Volume = Volume;

                if (formatChar == 'p')
                {
                    var props = AudioEncodingProperties.CreatePcm((uint)pcmRate, (uint)pcmChannels, (uint)pcmBits);
                    var desc = new AudioStreamDescriptor(props);
                    var mss = new MediaStreamSource(desc)
                    {
                        BufferTime = TimeSpan.FromMilliseconds(400),
                        CanSeek = false
                    };
                    var streamer = new PcmHttpStreamer(url, authHeader, pcmRate, pcmChannels, pcmBits, pcmBigEndian, ct);
                    mss.Starting += (s, args) =>
                    {
                        args.Request.SetActualStartPosition(TimeSpan.Zero);
                    };
                    mss.SampleRequested += async (s, args) =>
                    {
                        var deferral = args.Request.GetDeferral();
                        try
                        {
                            var sample = await streamer.ReadNextSampleAsync();
                            args.Request.Sample = sample;
                        }
                        catch
                        {
                            args.Request.Sample = null;
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    };
                    SetPlaybackSource(MediaSource.CreateFromMediaStreamSource(mss));
                }
                else if (formatChar == 'f' || !string.IsNullOrEmpty(authHeader) || WireGuardManager.Instance.ShouldTunnel(_serverHost))
                {
                    string mime = formatChar == 'f' ? "audio/flac" : (formatChar == 'a' ? "audio/aac" : "audio/mpeg");
                    var bufferedStream = new HttpBufferedRandomAccessStream(url, authHeader, mime, ct);
                    _activeCustomStream = bufferedStream;
                    SetPlaybackSource(MediaSource.CreateFromStream(bufferedStream, mime));
                }
                else
                {
                    SetPlaybackSource(MediaSource.CreateFromUri(new Uri(url)));
                }
            }
            catch (Exception ex)
            {
                LastStreamDebug += $" | Ex: {ex.Message}";
                LastStreamError = $"{DateTime.Now:HH:mm:ss} {ex.GetType().Name}: {ex.Message}";
                Debug.WriteLine($"[SlimPlayer] PlayStreamUrl error: {ex.Message}");
                IsPlaying = false;
                _ = SendStatEventAsync("STMn", _lastServerHeartbeat);
            }
        }

        private void SetPlaybackSource(MediaSource source)
        {
            var item = new MediaPlaybackItem(source);
            ApplyItemDisplayProperties(item);
            _activePlaybackItem = item;
            _wantPlaying = true;
            _mediaPlayer.Source = item;
            _mediaPlayer.Play();
        }

        /// <summary>
        /// A stream that opens while the player is still settling from the previous one can come up
        /// paused, and a Play issued at that moment is ignored. Asks again until it runs, unless
        /// the server paused it or another stream took over.
        /// </summary>
        private async Task EnsureStartedAsync(MediaPlaybackItem item)
        {
            for (int attempt = 1; attempt <= 12; attempt++)
            {
                await Task.Delay(attempt == 1 ? 150 : 500);
                var player = _mediaPlayer;
                if (player == null || !_wantPlaying || !ReferenceEquals(item, _activePlaybackItem)) return;
                try
                {
                    var state = player.PlaybackSession.PlaybackState;
                    if (state == MediaPlaybackState.Playing || state == MediaPlaybackState.Buffering) return;
                    LogPlay($"still {state}, play again ({attempt})");
                    player.Play();
                }
                catch (Exception ex)
                {
                    LogPlay($"play again failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
                }
            }
        }

        private void PausePlayback()
        {
            StopPeriodicStat();
            _wantPlaying = false;
            LogPlay($"pausing at {CurrentPositionMs / 1000.0:0.0}s");
            try
            {
                _mediaPlayer?.Pause();
                _engine?.Pause();
                IsPlaying = false;
                if (_smtc != null) _smtc.PlaybackStatus = MediaPlaybackStatus.Paused;
            }
            catch { }
        }

        private void ResumePlayback()
        {
            try
            {
                HasReachedTrackEnd = false;
                _wantPlaying = true;
                if (_engine != null) _engine.Resume();
                else _mediaPlayer?.Play();
                IsPlaying = true;
                if (_smtc != null) _smtc.PlaybackStatus = MediaPlaybackStatus.Playing;
                StartPeriodicStat();
            }
            catch { }
        }

        private void StopPlayback()
        {
            StopPeriodicStat();
            HasReachedTrackEnd = false;
            try { _streamCts?.Cancel(); } catch { }
            _streamCts = null;

            try
            {
                _activePlaybackItem = null;
                if (_mediaPlayer != null)
                {
                    // Pausing with nothing loaded is held back and lands on the next stream.
                    if (_mediaPlayer.Source != null) _mediaPlayer.Pause();
                    _mediaPlayer.Source = null;
                }
            }
            catch { }

            try { _activeCustomStream?.Dispose(); } catch { }
            _activeCustomStream = null;

            var engine = _engine;
            _engine = null;
            if (engine != null)
            {
                try { engine.Dispose(); } catch { }
                ExclusiveChanged?.Invoke();
            }
            IsPlaying = false;
        }

        /// <summary>The work shared by every output once a stream is playing: tell the server, keep it posted, update the lock screen.</summary>
        private void AnnounceStarted()
        {
            _ = SendStatEventAsync("STMs", _lastServerHeartbeat);
            StartPeriodicStat();
            var active = MusicAssistantClient.Instance.ActivePlayer;
            if (active != null)
            {
                UpdateLockScreenMetadata(
                    active.Title,
                    active.Artist,
                    active.Album,
                    MusicAssistantClient.Instance.ResolveImageUrl(active.ImageUrl),
                    true,
                    active.Duration,
                    CurrentPositionMs / 1000.0);
            }
            _lastSmtcKey = "";
        }

        private void StartExclusive(string url, string authHeader, CancellationToken ct)
        {
            var engine = new ExclusiveOutput { Gain = Volume };
            _engine = engine;
            _wantPlaying = true;
            LogPlay("exclusive: opening");
            engine.Changed += () =>
            {
                if (!ReferenceEquals(engine, _engine)) return;
                IsPlaying = true;
                HasReachedTrackEnd = false;
                _consecutiveFailures = 0;
                LastStreamDebug += " | Exclusive " + engine.FormatText;
                LogPlay("exclusive: " + engine.FormatText);
                if (engine.SourceRate > 0) { StreamRate = engine.SourceRate; StreamBits = engine.SourceBits; StreamFormatKnown?.Invoke(); }
                if (!_wantPlaying) engine.Pause();
                AnnounceStarted();
                ExclusiveChanged?.Invoke();
            };
            engine.LinkChanged += () =>
            {
                if (ReferenceEquals(engine, _engine)) ExclusiveChanged?.Invoke();
            };
            engine.Finished += outcome =>
            {
                if (!ReferenceEquals(engine, _engine)) return;
                if (outcome == ExclusiveOutput.Outcome.CouldNotStart)
                {
                    // The device would not take the stream exclusively: play it the normal way instead.
                    LogPlay("exclusive could not start (" + engine.Error + "), shared output instead");
                    _engine = null;
                    try { engine.Dispose(); } catch { }
                    ExclusiveChanged?.Invoke();
                    if (ct.IsCancellationRequested || _mediaPlayer == null) return;
                    var buffered = new HttpBufferedRandomAccessStream(url, authHeader, "audio/flac", ct);
                    _activeCustomStream = buffered;
                    SetPlaybackSource(MediaSource.CreateFromStream(buffered, "audio/flac"));
                    return;
                }
                IsPlaying = false;
                StopPeriodicStat();
                if (outcome == ExclusiveOutput.Outcome.Ended)
                {
                    HasReachedTrackEnd = true;
                    LogPlay($"ended at {CurrentPositionMs / 1000.0:0.0}s (exclusive)");
                    _ = SendStatEventAsync("STMu", _lastServerHeartbeat);
                }
                else
                {
                    LastStreamError = $"{DateTime.Now:HH:mm:ss} exclusive: {engine.Error}";
                    LogPlay("exclusive failed: " + engine.Error);
                    _ = SendStatEventAsync("STMn", _lastServerHeartbeat);
                }
            };
            engine.Start(token => OpenStreamAsync(url, authHeader, token));
        }

        /// <summary>Opens a stream from the server, through the WireGuard tunnel when it is in use.</summary>
        private static async Task<Stream> OpenStreamAsync(string url, string authHeader, CancellationToken ct)
        {
            var uri = new Uri(url);
            if (WireGuardManager.Instance.ShouldTunnel(uri.Host))
            {
                var resp = await WireGuardManager.Instance.OpenHttpStreamAsync(url, authHeader, null, ct);
                if (resp.StatusCode < 200 || resp.StatusCode >= 300)
                {
                    resp.Dispose();
                    throw new IOException("HTTP " + resp.StatusCode);
                }
                return resp.BodyStream;
            }
            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrEmpty(authHeader)) request.Headers.TryAddWithoutValidation("Authorization", authHeader);
            var response = await StreamHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStreamAsync();
        }

        /// <summary>
        /// Restarts the current stream after letting the device go idle, so a sound-device format that
        /// was just written takes effect: Windows reads the format again only when the device is reopened.
        /// Returns false when nothing is playing here (the next stream picks the format up anyway).
        /// </summary>
        public async Task<bool> ReapplyFormatAsync(int idleGapMs = 1500)
        {
            if (_engine != null || !IsPlaying || _mediaPlayer?.Source == null) return false;
            int positionSec = (int)Math.Round(CurrentPositionMs / 1000.0);
            StopPlayback();
            await Task.Delay(idleGapMs);
            MusicAssistantClient.Instance.Seek(positionSec, PlayerId);
            return true;
        }

        private void StartPeriodicStat()
        {
            StopPeriodicStat();
            _statCts = new CancellationTokenSource();
            var ct = _statCts.Token;
            Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && IsPlaying)
                {
                    try
                    {
                        await Task.Delay(1000, ct);
                        if (IsPlaying && !ct.IsCancellationRequested)
                            await SendStatEventAsync("STMt", _lastServerHeartbeat);
                    }
                    catch { break; }
                }
            }, ct);
        }

        private void StopPeriodicStat()
        {
            try { _statCts?.Cancel(); } catch { }
            _statCts = null;
        }

        private async Task<bool> SendFrameAsync(string cmd, byte[] data = null)
        {
            await _sendLock.WaitAsync();
            try
            {
                if (!IsConnected) return false;
                byte[] cmdBytes = Encoding.ASCII.GetBytes(cmd);
                int len = data?.Length ?? 0;

                if (_wgTcp != null)
                {
                    var pkt = new byte[8 + len];
                    System.Buffer.BlockCopy(cmdBytes, 0, pkt, 0, 4);
                    pkt[4] = (byte)((len >> 24) & 0xFF);
                    pkt[5] = (byte)((len >> 16) & 0xFF);
                    pkt[6] = (byte)((len >> 8) & 0xFF);
                    pkt[7] = (byte)(len & 0xFF);
                    if (len > 0) System.Buffer.BlockCopy(data, 0, pkt, 8, len);
                    await _wgTcp.WriteAsync(pkt, 0, pkt.Length);
                    return true;
                }

                if (_writer == null) return false;
                _writer.WriteBytes(cmdBytes);
                _writer.WriteUInt32((uint)len);
                if (len > 0) _writer.WriteBytes(data);

                await _writer.StoreAsync();
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private Task SendHeloPacketAsync()
        {
            return SendFrameAsync("HELO", SlimProtocol.BuildHeloPayload(_macBytes, PlayerName));
        }

        private Task SendSetdDisplayDisabledAsync()
        {
            return SendFrameAsync("SETD", new byte[] { 0xFE, 0x00, 0x00, 0x00, 0x00 });
        }

        private Task SendSetdPlayerNameAsync()
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(PlayerName);
            byte[] payload = new byte[nameBytes.Length + 2];
            payload[0] = 0x00;
            Array.Copy(nameBytes, 0, payload, 1, nameBytes.Length);
            payload[payload.Length - 1] = 0x00;
            return SendFrameAsync("SETD", payload);
        }

        private Task SendStatEventAsync(string eventCode, uint heartbeatId)
        {
            uint jiffies = (uint)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() & 0xFFFFFFFFL);
            // Slimproto STAT must report stream-relative decoder position since strm 's'
            // (server already adds stream start/seek offset; sending CurrentPositionMs would double-count!)
            int posMs = (int)Math.Max(0, Math.Round(LocalSessionPositionSec * 1000.0));
            uint totalMs = (uint)posMs;
            return SendFrameAsync("STAT", SlimProtocol.BuildStatPayload(eventCode, jiffies, totalMs, heartbeatId));
        }
    }

    internal sealed class PcmHttpStreamer
    {
        private readonly string _url;
        private readonly string _authHeader;
        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly int _bitsPerSample;
        private readonly bool _bigEndian;
        private readonly CancellationToken _ct;

        private HttpClient _http;
        private WgHttpResponse _wgResp;
        private Stream _netStream;
        private long _samplesDelivered;
        private readonly int _bytesPerFrame;
        private readonly int _chunkBytes;

        public PcmHttpStreamer(string url, string authHeader, int sampleRate, int channels, int bitsPerSample, bool bigEndian, CancellationToken ct)
        {
            _url = url;
            _authHeader = authHeader;
            _sampleRate = sampleRate;
            _channels = channels;
            _bitsPerSample = bitsPerSample;
            _bigEndian = bigEndian;
            _ct = ct;
            _bytesPerFrame = channels * (bitsPerSample / 8);
            _chunkBytes = (_sampleRate / 20) * _bytesPerFrame;
        }

        public async Task<MediaStreamSample> ReadNextSampleAsync()
        {
            if (_ct.IsCancellationRequested) return null;

            if (_netStream == null)
            {
                var uri = new Uri(_url);
                if (WireGuardManager.Instance.ShouldTunnel(uri.Host))
                {
                    _wgResp = await WireGuardManager.Instance.OpenHttpStreamAsync(_url, _authHeader, null, _ct);
                    if (_wgResp.StatusCode < 200 || _wgResp.StatusCode >= 300)
                        throw new IOException($"HTTP {_wgResp.StatusCode}");
                    _netStream = _wgResp.BodyStream;
                }
                else
                {
                    _http = new HttpClient();
                    if (!string.IsNullOrEmpty(_authHeader))
                        _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", _authHeader);
                    var resp = await _http.GetAsync(_url, HttpCompletionOption.ResponseHeadersRead, _ct);
                    resp.EnsureSuccessStatusCode();
                    _netStream = await resp.Content.ReadAsStreamAsync();
                }
            }

            byte[] buf = new byte[_chunkBytes];
            int totalRead = 0;
            while (totalRead < buf.Length && !_ct.IsCancellationRequested)
            {
                int r = await _netStream.ReadAsync(buf, totalRead, buf.Length - totalRead, _ct);
                if (r <= 0) break;
                totalRead += r;
            }

            if (totalRead == 0) return null;

            int usable = (totalRead / _bytesPerFrame) * _bytesPerFrame;
            if (usable == 0) return null;

            if (_bigEndian)
                SlimProtocol.ConvertBigEndianPcmToLittleEndian(buf, usable, _bitsPerSample);

            int frames = usable / _bytesPerFrame;
            var timestamp = TimeSpan.FromSeconds((double)_samplesDelivered / _sampleRate);
            var duration = TimeSpan.FromSeconds((double)frames / _sampleRate);
            _samplesDelivered += frames;

            var winBuf = buf.AsBuffer(0, usable);
            var sample = MediaStreamSample.CreateFromBuffer(winBuf, timestamp);
            sample.Duration = duration;
            return sample;
        }
    }

    internal sealed class HttpBufferedRandomAccessStream : IRandomAccessStreamWithContentType
    {
        /// <summary>
        /// Reads the sample rate and bit depth from the FLAC STREAMINFO block at the start of the
        /// stream, once those first bytes have arrived.
        /// </summary>
        /// <summary>The bytes received so far, for the hi-res check; never waits for more.</summary>
        public IByteSource Received => new ReceivedSoFar(this);

        private sealed class ReceivedSoFar : IByteSource
        {
            private readonly HttpBufferedRandomAccessStream _s;
            public ReceivedSoFar(HttpBufferedRandomAccessStream s) { _s = s; }
            public long Available { get { lock (_s._lock) return _s._buffer.Length; } }
            public int Read(long position, byte[] buffer, int offset, int count)
            {
                lock (_s._lock)
                {
                    if (_s._disposed) return 0;
                    return _s._buffer.Read(position, buffer, offset, count);
                }
            }
        }

        public bool TryReadFlacFormat(out int rate, out int bits)
        {
            rate = 0; bits = 0;
            lock (_lock)
            {
                if (_buffer.Length < 22) return false;
                var b = new byte[22];
                _buffer.Read(0, b, 0, 22);
                if (b[0] != (byte)'f' || b[1] != (byte)'L' || b[2] != (byte)'a' || b[3] != (byte)'C') return false;
                // fLaC, 4-byte block header, then STREAMINFO: block sizes (4), frame sizes (6),
                // 20 bits sample rate, 3 bits channels-1, 5 bits bits-per-sample-1.
                rate = (b[18] << 12) | (b[19] << 4) | (b[20] >> 4);
                bits = (((b[20] & 1) << 4) | (b[21] >> 4)) + 1;
                return rate > 0;
            }
        }

        private readonly string _url;
        private readonly string _auth;
        private readonly CancellationToken _ct;
        private readonly ChunkBuffer _buffer = new ChunkBuffer();
        private readonly SemaphoreSlim _dataSignal = new SemaphoreSlim(0);
        private readonly object _lock = new object();
        private ulong _position;
        private bool _completed;
        private long _contentLength = -1;
        private bool _disposed;

        public string ContentType { get; }
        public bool CanRead => true;
        public bool CanWrite => false;
        public ulong Position => _position;

        // 2 GB, under what a 32-bit reader can hold: about 50 minutes of 24-bit / 192 kHz FLAC.
        private const ulong UnknownLength = int.MaxValue;

        public ulong Size
        {
            get
            {
                lock (_lock)
                {
                    if (_contentLength > 0) return (ulong)_contentLength;
                    if (_completed) return (ulong)_buffer.Length;
                    // Length not known yet (a stream encoded on the fly). The player takes the size it
                    // reads first as the end of the file, so it must be past anything a song can reach:
                    // 64 MB, the old value, is only 95 seconds of 24-bit / 192 kHz FLAC. The real end
                    // comes from the download finishing (reads then return nothing).
                    return UnknownLength;
                }
            }
            set { }
        }

        public HttpBufferedRandomAccessStream(string url, string auth, string contentType, CancellationToken ct)
        {
            _url = url;
            _auth = auth;
            ContentType = contentType;
            _ct = ct;
            Task.Run(DownloadLoopAsync, ct);
        }

        /// <summary>How the last audio download went, for the self-test in settings.</summary>
        public static string LastFetch { get; private set; } = "";
        /// <summary>Bytes of the current download so far.</summary>
        public static long BytesReceived { get; private set; }

        private async Task DownloadLoopAsync()
        {
            string how = "direct";
            string outcome = "ended";
            BytesReceived = 0;
            try
            {
                var uri = new Uri(_url);
                if (WireGuardManager.Instance.ShouldTunnel(uri.Host))
                {
                    how = "tunnel";
                    LastFetch = $"{DateTime.Now:HH:mm:ss} tunnel: connecting to {uri.Host}:{uri.Port}";
                    using (var resp = await WireGuardManager.Instance.OpenHttpStreamAsync(_url, _auth, null, _ct))
                    {
                        outcome = $"HTTP {resp.StatusCode}";
                        LastFetch = $"{DateTime.Now:HH:mm:ss} tunnel: HTTP {resp.StatusCode}, length {resp.ContentLength}";
                        if (resp.StatusCode < 200 || resp.StatusCode >= 300) return;
                        if (resp.ContentLength > 0)
                        {
                            lock (_lock) _contentLength = resp.ContentLength;
                        }
                        byte[] chunk = new byte[16384];
                        while (!_ct.IsCancellationRequested && !_disposed)
                        {
                            await WaitForRoomAsync();
                            int read = await resp.BodyStream.ReadAsync(chunk, 0, chunk.Length, _ct);
                            if (read <= 0) break;
                            lock (_lock)
                            {
                                _buffer.Append(chunk, 0, read);
                                BytesReceived = _buffer.Length;
                            }
                            try { _dataSignal.Release(); } catch { }
                        }
                    }
                    return;
                }

                using (var http = new HttpClient())
                {
                    if (!string.IsNullOrEmpty(_auth))
                        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", _auth);

                    LastFetch = $"{DateTime.Now:HH:mm:ss} direct: connecting to {uri.Host}:{uri.Port}";
                    using (var resp = await http.GetAsync(_url, HttpCompletionOption.ResponseHeadersRead, _ct))
                    {
                        outcome = $"HTTP {(int)resp.StatusCode}";
                        resp.EnsureSuccessStatusCode();
                        if (resp.Content.Headers.ContentLength.HasValue)
                        {
                            lock (_lock) _contentLength = resp.Content.Headers.ContentLength.Value;
                        }

                        using (var net = await resp.Content.ReadAsStreamAsync())
                        {
                            byte[] chunk = new byte[16384];
                            while (!_ct.IsCancellationRequested && !_disposed)
                            {
                                await WaitForRoomAsync();
                                int read = await net.ReadAsync(chunk, 0, chunk.Length, _ct);
                                if (read <= 0) break;
                                lock (_lock)
                                {
                                    _buffer.Append(chunk, 0, read);
                                    BytesReceived = _buffer.Length;
                                }
                                try { _dataSignal.Release(); } catch { }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                outcome += $", {ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                long got;
                lock (_lock) { _completed = true; got = _buffer.Length; }
                LastFetch = $"{DateTime.Now:HH:mm:ss} {how}: {outcome}, {got} bytes received";
                try { _dataSignal.Release(10); } catch { }
            }
        }

        /// <summary>How far the download may run ahead of the player: about 45 s of 24-bit / 192 kHz FLAC.</summary>
        private const long AheadLimit = 32L * 1024 * 1024;

        /// <summary>
        /// Holds the download back while it is far enough ahead of the player. Pulling a whole hi-res
        /// song (200 MB) at full Wi-Fi speed starves the phone's other connections: commands to the
        /// server time out (0x80072EE2) and the screen stalls on them.
        /// </summary>
        private async Task WaitForRoomAsync()
        {
            while (!_ct.IsCancellationRequested && !_disposed)
            {
                long ahead;
                lock (_lock) ahead = _buffer.Length - (long)_position;
                if (ahead < AheadLimit) return;
                await Task.Delay(200, _ct);
            }
        }

        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options)
        {
            return AsyncInfo.Run<IBuffer, uint>(async (token, progress) =>
            {
                if (count == 0 || _disposed) return buffer;

                while (true)
                {
                    if (token.IsCancellationRequested || _ct.IsCancellationRequested || _disposed)
                        return buffer;

                    bool done;
                    long avail;
                    ulong pos = _position;

                    lock (_lock)
                    {
                        avail = _buffer.Length - (long)pos;
                        done = _completed;

                        if (!done && _contentLength <= 0 && (long)pos > _buffer.Length + 2 * 1024 * 1024)
                        {
                            buffer.Length = 0;
                            return buffer;
                        }

                        // The player takes a short read for the end of the audio. Over a slow link the
                        // download is only a little ahead of the player, so wait for the whole amount
                        // unless the caller accepts less or no more is coming.
                        bool enough = avail >= Math.Min(count, buffer.Capacity) || done ||
                                      (options & InputStreamOptions.Partial) != 0;
                        if (avail > 0 && enough)
                        {
                            uint maxCap = Math.Min(count, buffer.Capacity);
                            int toRead = (int)Math.Min(maxCap, (uint)avail);
                            byte[] tmp = new byte[toRead];
                            int actual = _buffer.Read((long)pos, tmp, 0, toRead);
                            _position += (ulong)actual;
                            tmp.CopyTo(0, buffer, 0, actual);
                            buffer.Length = (uint)actual;
                            return buffer;
                        }
                    }

                    if (done)
                    {
                        buffer.Length = 0;
                        return buffer;
                    }

                    await _dataSignal.WaitAsync(250, token);
                }
            });
        }

        public void Seek(ulong position) => _position = position;
        public IRandomAccessStream CloneStream() => this;
        public IInputStream GetInputStreamAt(ulong position) { _position = position; return this; }
        public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();
        public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
        public IAsyncOperation<bool> FlushAsync() => Task.FromResult(true).AsAsyncOperation();

        public void Dispose()
        {
            _disposed = true;
            lock (_lock) _completed = true;
            try { _dataSignal.Release(10); } catch { }
            lock (_lock) _buffer.Clear();
        }
    }
}
