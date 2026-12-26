using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MAFlow.Models;
using MAFlow.Services.WireGuard;
using Windows.ApplicationModel.Core;
using Windows.Data.Json;
using Windows.Networking.Sockets;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.Core;

namespace MAFlow.Services
{
    public class MusicAssistantClient
    {
        public static MusicAssistantClient Instance { get; } = new MusicAssistantClient();

        private MessageWebSocket _ws;
        private DataWriter _wsWriter;
        private WgWebSocketClient _wgWs;
        private CancellationTokenSource _wgRxCts;
        private long _msgSeq = 100;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<CommandResult>> _pendingRequests
            = new ConcurrentDictionary<string, TaskCompletionSource<CommandResult>>();
        private TaskCompletionSource<AuthResult> _greetingTcs;
        private CancellationTokenSource _reconnectCts;
        private readonly object _wsLock = new object();
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _reconnectLock = new SemaphoreSlim(1, 1);
        private long _connectionGeneration = 0;
        private DateTime _lastResumeRefreshUtc = DateTime.MinValue;
        private DateTime _optimisticPlayGuardUntil = DateTime.MinValue;
        private DateTime _pendingSkipResetUntil = DateTime.MinValue;
        private long _playbackCmdSeq = 0;
        public DateTime LastTrackChangeUtc { get; private set; } = DateTime.MinValue;

        public bool IsConnected { get; private set; }
        public bool IsAuthenticated { get; private set; }
        public bool IsConnecting { get; private set; }

        public string ServerHost { get; private set; } = "";
        public int ServerPort { get; private set; } = 8095;
        public string Username { get; private set; } = "";
        public string AuthToken { get; private set; } = "";
        public string PreferredCodec { get; set; } = "flac";
        public bool EnableLocalPlayer { get; set; } = true;
        public bool EnableLockScreenArt { get; set; } = true;

        public string ActivePlayerId { get; private set; }
        public Player ActivePlayer { get; private set; }
        public ConcurrentDictionary<string, Player> AllPlayers { get; } = new ConcurrentDictionary<string, Player>();

        public string HttpBaseUrl => $"http://{ServerHost}:{ServerPort}";
        public string WsUrl => $"ws://{ServerHost}:{ServerPort}/ws";
        public bool IsLoggedIn => !string.IsNullOrEmpty(AuthToken);

        public event Action<bool, string> ConnectionStateChanged;
        public event Action<Player> PlayerUpdated;
        public event Action<List<Player>> PlayersListUpdated;
        public event Action<string> StatusMessageChanged;

        private MusicAssistantClient()
        {
            LoadPreferences();
        }

        public void LoadPreferences()
        {
            var vals = ApplicationData.Current.LocalSettings.Values;
            if (vals.TryGetValue("server_host", out var h) && h is string hs && !string.IsNullOrWhiteSpace(hs))
                ServerHost = hs;
            if (vals.TryGetValue("server_port", out var p) && p is int pi && pi > 0)
                ServerPort = pi;
            if (vals.TryGetValue("username", out var u) && u is string us)
                Username = us;
            if (vals.TryGetValue("token", out var t) && t is string ts)
                AuthToken = ts;
            if (vals.TryGetValue("output_codec", out var c) && c is string cs && !string.IsNullOrWhiteSpace(cs))
                PreferredCodec = cs;
            // FLAC became the default (lossless, so hi-res reaches the device). Move an MP3 saved under the old
            // default over once; anything chosen after this is kept.
            if (!vals.ContainsKey("codec_default_flac"))
            {
                if (PreferredCodec == "mp3") { PreferredCodec = "flac"; vals["output_codec"] = PreferredCodec; }
                vals["codec_default_flac"] = true;
            }
            if (vals.TryGetValue("enable_local_player", out var e) && e is bool eb)
                EnableLocalPlayer = eb;
            if (vals.TryGetValue("enable_lockscreen_art", out var ls) && ls is bool lsb)
                EnableLockScreenArt = lsb;
        }

        public void SaveCredentials(string host, int port, string user, string token)
        {
            ServerHost = host;
            ServerPort = port;
            Username = user ?? "";
            AuthToken = token ?? "";
            var vals = ApplicationData.Current.LocalSettings.Values;
            vals["server_host"] = ServerHost;
            vals["server_port"] = ServerPort;
            vals["username"] = Username;
            vals["token"] = AuthToken;
            vals["output_codec"] = PreferredCodec;
            vals["enable_local_player"] = EnableLocalPlayer;
            vals["enable_lockscreen_art"] = EnableLockScreenArt;
        }

        public void SavePlayerSettings(string codec, bool enableLocal, bool enableLockScreenArt = true)
        {
            PreferredCodec = string.IsNullOrWhiteSpace(codec) ? "flac" : codec;
            EnableLocalPlayer = enableLocal;
            EnableLockScreenArt = enableLockScreenArt;
            var vals = ApplicationData.Current.LocalSettings.Values;
            vals["output_codec"] = PreferredCodec;
            vals["enable_local_player"] = EnableLocalPlayer;
            vals["enable_lockscreen_art"] = EnableLockScreenArt;

            try
            {
                if (enableLocal && IsAuthenticated)
                {
                    SlimPlayer.Instance.Start(ServerHost, SlimPlayer.DefaultSlimprotoPort);
                    _ = ConfigurePlayerCodecAsync(SlimPlayer.Instance.PlayerId);
                }
                else if (!enableLocal)
                {
                    SlimPlayer.Instance.Stop();
                }

                if (enableLockScreenArt)
                    SlimPlayer.Instance.RefreshLockScreenWallpaperIfCached();
            }
            catch { }
        }

        public void ClearCredentials()
        {
            AuthToken = "";
            IsAuthenticated = false;
            ApplicationData.Current.LocalSettings.Values.Remove("token");
        }

        public static ServerAddress ParseServerAddress(string raw, int defaultPort = 8095)
        {
            var info = SlimProtocol.ParseServerAddress(raw, defaultPort);
            return new ServerAddress
            {
                Host = info.Host,
                Port = info.Port
            };
        }

        public async Task<AuthResult> LoginAsync(string rawHost, string user, string pass)
        {
            var addr = ParseServerAddress(rawHost, 8095);
            ServerHost = addr.Host;
            ServerPort = addr.Port;
            Username = (user ?? "").Trim();

            Disconnect(stopAutoReconnect: true);

            StatusMessageChanged?.Invoke("Connecting WebSocket...");
            var conn = await ConnectInternalAsync();
            if (!conn.Success)
                return new AuthResult(false, conn.Error ?? $"Could not connect to {addr.Host}:{addr.Port}");

            StatusMessageChanged?.Invoke("Signing in...");
            var args = new JsonObject
            {
                ["username"] = JsonValue.CreateStringValue(Username),
                ["password"] = JsonValue.CreateStringValue(pass ?? ""),
                ["device_name"] = JsonValue.CreateStringValue("MAFlow Lumia 950 XL")
            };

            var cmdRes = await SendCommandAsync("auth/login", args);
            if (!string.IsNullOrEmpty(cmdRes.Error))
                return new AuthResult(false, cmdRes.Error);

            var result = JsonHelper.GetObject(cmdRes.Result, "result");
            if (result == null)
                return new AuthResult(false, "Invalid response from server");

            if (result.ContainsKey("success") && !JsonHelper.GetBool(result, "success", true))
                return new AuthResult(false, JsonHelper.GetString(result, "error", "Invalid username or password"));

            var token = JsonHelper.GetString(result, "token");
            if (string.IsNullOrEmpty(token)) token = JsonHelper.GetString(result, "access_token");
            if (string.IsNullOrEmpty(token))
                return new AuthResult(false, "No auth token returned from server");

            StatusMessageChanged?.Invoke("Validating session...");
            var authRes = await SendAuthTokenAsync(token);
            if (!authRes.Success)
                return new AuthResult(false, authRes.Error ?? "Failed to validate auth token");

            SaveCredentials(ServerHost, ServerPort, Username, token);
            _ = SubscribeEventsAsync();
            _ = FetchPlayersAsync();
            return new AuthResult(true);
        }

        public async Task<AuthResult> ConnectWithTokenAsync(string rawHost, string token)
        {
            var addr = ParseServerAddress(rawHost, 8095);
            ServerHost = addr.Host;
            ServerPort = addr.Port;
            AuthToken = (token ?? "").Trim();

            Disconnect(stopAutoReconnect: true);
            StatusMessageChanged?.Invoke("Connecting WebSocket...");
            var conn = await ConnectInternalAsync();
            if (!conn.Success)
                return new AuthResult(false, conn.Error ?? $"Could not connect to {addr.Host}:{addr.Port}");

            StatusMessageChanged?.Invoke("Authenticating token...");
            var authRes = await SendAuthTokenAsync(AuthToken);
            if (!authRes.Success)
                return new AuthResult(false, authRes.Error ?? "Token rejected by server");

            SaveCredentials(ServerHost, ServerPort, Username, AuthToken);
            _ = SubscribeEventsAsync();
            _ = FetchPlayersAsync();
            return new AuthResult(true);
        }

        // The last connection events, shown by the self-test in settings: on the phone this is the
        // only way to see why a connection dropped.
        private readonly Queue<string> _connLog = new Queue<string>();

        private void LogConn(string text)
        {
            lock (_connLog)
            {
                _connLog.Enqueue($"{DateTime.Now:HH:mm:ss} {text}");
                while (_connLog.Count > 30) _connLog.Dequeue();
            }
        }

        // A live connection of either kind: the native socket, or the one inside the WireGuard tunnel.
        private bool HasSocket => _wgWs != null || (_ws != null && _wsWriter != null);

        public Task<AuthResult> ConnectWithSavedSessionAsync() => EnsureConnectedAsync(forceReconnect: true);

        public async Task<AuthResult> EnsureConnectedAsync(bool forceReconnect = false, long staleGeneration = -1)
        {
            if (string.IsNullOrEmpty(AuthToken))
                return new AuthResult(false, "No saved session");

            if (!forceReconnect && IsConnected && IsAuthenticated && HasSocket)
                return new AuthResult(true);

            await _reconnectLock.WaitAsync();
            try
            {
                bool alreadyReplaced = staleGeneration >= 0 && Interlocked.Read(ref _connectionGeneration) != staleGeneration;
                if ((!forceReconnect || alreadyReplaced) && IsConnected && IsAuthenticated && HasSocket)
                    return new AuthResult(true);

                LogConn($"reconnect (force={forceReconnect}, connected={IsConnected}, auth={IsAuthenticated}, socket={HasSocket})");
                Disconnect(stopAutoReconnect: true);
                Interlocked.Increment(ref _connectionGeneration);

                StatusMessageChanged?.Invoke("Reconnecting WebSocket...");
                var conn = await ConnectInternalAsync();
                if (!conn.Success)
                    return new AuthResult(false, conn.Error ?? $"Could not connect to {ServerHost}:{ServerPort}");

                StatusMessageChanged?.Invoke("Verifying saved token...");
                var authRes = await SendAuthTokenAsync(AuthToken);
                if (!authRes.Success)
                {
                    if ((authRes.Error ?? "").IndexOf("rejected", StringComparison.OrdinalIgnoreCase) >= 0)
                        ClearCredentials();
                    return new AuthResult(false, authRes.Error ?? "Session expired. Please log in again.");
                }

                _ = SubscribeEventsAsync();
                _ = FetchPlayersAsync();
                return new AuthResult(true);
            }
            finally
            {
                _reconnectLock.Release();
            }
        }

        public async Task RefreshOnAppResumeAsync()
        {
            if ((DateTime.UtcNow - _lastResumeRefreshUtc).TotalSeconds < 2.0)
                return;
            _lastResumeRefreshUtc = DateTime.UtcNow;

            if (IsConnected && IsAuthenticated)
            {
                await FetchPlayersAsync();
            }
            else if (IsLoggedIn)
            {
                await EnsureConnectedAsync(forceReconnect: false);
            }
        }

        private static void SyncLocalStreamOffset(Player player, bool allowElapsedReset)
        {
            if (player != null && player.IsThisDevice && !allowElapsedReset)
            {
                SlimPlayer.Instance.SyncOffsetFromServerElapsed(player.GetEstimatedElapsed(false, 0), false);
            }
        }

        private async Task<AuthResult> SendAuthTokenAsync(string token)
        {
            var args = new JsonObject
            {
                ["token"] = JsonValue.CreateStringValue(token)
            };
            var cmdRes = await SendCommandAsync("auth", args);
            if (!string.IsNullOrEmpty(cmdRes.Error))
                return new AuthResult(false, cmdRes.Error);

            var result = JsonHelper.GetObject(cmdRes.Result, "result");
            bool authed = JsonHelper.GetBool(result, "authenticated", false);
            if (!authed)
                return new AuthResult(false, "Authentication rejected by server");

            IsAuthenticated = true;
            if (EnableLocalPlayer)
            {
                SlimPlayer.Instance.Start(ServerHost, SlimPlayer.DefaultSlimprotoPort);
            }
            return new AuthResult(true);
        }

        private async Task<AuthResult> ConnectInternalAsync()
        {
            IsConnecting = true;
            var greetingTcs = new TaskCompletionSource<AuthResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _greetingTcs = greetingTcs;

            try
            {
                await WireGuardManager.Instance.ResolveHostAsync(ServerHost);
                if (WireGuardManager.Instance.ShouldTunnel(ServerHost))
                {
                    using (var timeoutCts = new CancellationTokenSource(12000))
                    {
                        timeoutCts.Token.Register(() => greetingTcs.TrySetResult(new AuthResult(false, "WireGuard WS greeting timeout")));
                        var tcp = await WireGuardManager.Instance.ConnectTcpAsync(ServerHost, ServerPort, 10000, timeoutCts.Token);
                        var wgWs = new WgWebSocketClient(tcp);
                        await wgWs.HandshakeAsync($"{ServerHost}:{ServerPort}", "/ws", timeoutCts.Token);

                        var rxCts = new CancellationTokenSource();
                        lock (_wsLock)
                        {
                            _wgWs = wgWs;
                            _wgRxCts = rxCts;
                            IsConnected = true;
                            IsConnecting = false;
                        }

                        LogConn("tunnel socket open");
                        _ = Task.Run(() => ReceiveWgWsLoopAsync(wgWs, rxCts.Token), rxCts.Token);
                        NotifyConnectionChanged(true, null);
                        return await greetingTcs.Task;
                    }
                }

                var ws = new MessageWebSocket();
                ws.Control.MessageType = SocketMessageType.Utf8;
                ws.Control.MaxMessageSize = 16 * 1024 * 1024; // 16 MB for large Music Assistant library queries
                ws.MessageReceived += Ws_MessageReceived;
                ws.Closed += Ws_Closed;

                lock (_wsLock)
                {
                    _ws = ws;
                }

                using (var timeoutCts = new CancellationTokenSource(8000))
                {
                    timeoutCts.Token.Register(() => greetingTcs.TrySetResult(new AuthResult(false, "Server greeting timeout")));
                    var connectTask = ws.ConnectAsync(new Uri(WsUrl)).AsTask(timeoutCts.Token);
                    await connectTask;

                    lock (_wsLock)
                    {
                        _wsWriter = new DataWriter(ws.OutputStream) { UnicodeEncoding = Windows.Storage.Streams.UnicodeEncoding.Utf8 };
                        IsConnected = true;
                        IsConnecting = false;
                    }

                    NotifyConnectionChanged(true, null);
                    return await greetingTcs.Task;
                }
            }
            catch (Exception ex)
            {
                IsConnecting = false;
                IsConnected = false;
                // WinRT socket errors carry boilerplate lines; name the target instead.
                string error = $"Could not reach {ServerHost}:{ServerPort}";
                Debug.WriteLine($"[MA] Connect failed: {ex.Message}");
                LogConn($"connect failed: {ex.GetType().Name}: {ex.Message}");
                greetingTcs.TrySetResult(new AuthResult(false, error));
                NotifyConnectionChanged(false, error);
                return new AuthResult(false, error);
            }
        }

        private async Task ReceiveWgWsLoopAsync(WgWebSocketClient wgWs, CancellationToken ct)
        {
            string reason = "WireGuard WebSocket closed";
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string text = await wgWs.ReceiveTextAsync(ct);
                    if (text == null) break;
                    HandleIncomingMessage(text);
                }
            }
            catch (Exception ex)
            {
                reason = ex.Message;
            }
            LogConn($"tunnel socket ended: {reason} (cancelled={ct.IsCancellationRequested})");
            if (!ct.IsCancellationRequested)
                OnDisconnected(reason);
        }

        private void Ws_MessageReceived(MessageWebSocket sender, MessageWebSocketMessageReceivedEventArgs args)
        {
            try
            {
                using (var reader = args.GetDataReader())
                {
                    uint len = reader.UnconsumedBufferLength;
                    if (len == 0) return;
                    byte[] bytes = new byte[len];
                    reader.ReadBytes(bytes);
                    string text = System.Text.Encoding.UTF8.GetString(bytes);
                    HandleIncomingMessage(text);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MA] Ws_MessageReceived error: {ex}");
            }
        }

        private void Ws_Closed(IWebSocket sender, WebSocketClosedEventArgs args)
        {
            OnDisconnected(args?.Reason ?? "Connection closed");
        }

        private void OnDisconnected(string reason)
        {
            bool wasConnected = IsConnected;
            IsConnected = false;
            IsConnecting = false;
            IsAuthenticated = false;

            lock (_wsLock)
            {
                try { _wgRxCts?.Cancel(); } catch { }
                try { _wgWs?.Dispose(); } catch { }
                _wgRxCts = null;
                _wgWs = null;
                try { _wsWriter?.DetachStream(); _wsWriter?.Dispose(); } catch { }
                try { _ws?.Dispose(); } catch { }
                _wsWriter = null;
                _ws = null;
            }

            foreach (var kv in _pendingRequests)
            {
                if (_pendingRequests.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetResult(new CommandResult(null, reason ?? "Disconnected"));
            }

            if (wasConnected)
                NotifyConnectionChanged(false, reason);

            if (IsLoggedIn)
            {
                _reconnectCts?.Cancel();
                _reconnectCts = new CancellationTokenSource();
                var token = _reconnectCts.Token;
                Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(5000, token);
                        if (!token.IsCancellationRequested && !IsConnected && !IsConnecting && IsLoggedIn)
                            await ConnectWithSavedSessionAsync();
                    }
                    catch { }
                });
            }
        }

        public void Disconnect(bool stopAutoReconnect = false)
        {
            if (stopAutoReconnect)
            {
                try { _reconnectCts?.Cancel(); } catch { }
            }

            IsConnected = false;
            IsConnecting = false;
            IsAuthenticated = false;

            lock (_wsLock)
            {
                try { _wgRxCts?.Cancel(); } catch { }
                try { _wgWs?.Dispose(); } catch { }
                _wgRxCts = null;
                _wgWs = null;
                try { _wsWriter?.DetachStream(); _wsWriter?.Dispose(); } catch { }
                try { _ws?.Close(1000, "Normal closure"); } catch { }
                try { _ws?.Dispose(); } catch { }
                _wsWriter = null;
                _ws = null;
            }

            SlimPlayer.Instance.Stop();
        }

        public void Logout()
        {
            SlimPlayer.Instance.ClearNowPlayingNotification();
            ClearCredentials();
            Disconnect(stopAutoReconnect: true);
            AllPlayers.Clear();
            ActivePlayerId = null;
            ActivePlayer = null;
        }

        private void HandleIncomingMessage(string text)
        {
            try
            {
                if (!JsonObject.TryParse(text, out var json)) return;

                // 1. Greeting
                if (json.ContainsKey("server_id") || json.ContainsKey("server_version"))
                {
                    var g = _greetingTcs;
                    _greetingTcs = null;
                    g?.TrySetResult(new AuthResult(true));
                    return;
                }

                // 2. Command Response
                var msgId = JsonHelper.GetString(json, "message_id");
                if (!string.IsNullOrEmpty(msgId))
                {
                    var err = JsonHelper.GetString(json, "error");
                    if (string.IsNullOrEmpty(err)) err = JsonHelper.GetString(json, "details");
                    int errCode = JsonHelper.GetInt(json, "error_code", 0);

                    if (_pendingRequests.TryRemove(msgId, out var tcs))
                    {
                        if (errCode != 0 || !string.IsNullOrEmpty(err))
                        {
                            tcs.TrySetResult(new CommandResult(null, !string.IsNullOrEmpty(err) ? err : $"Server error ({errCode})"));
                        }
                        else
                        {
                            var resObj = JsonHelper.GetObject(json, "result");
                            if (resObj != null && resObj.ContainsKey("success") && !JsonHelper.GetBool(resObj, "success", true))
                                tcs.TrySetResult(new CommandResult(null, JsonHelper.GetString(resObj, "error", "Command failed")));
                            else
                                tcs.TrySetResult(new CommandResult(json));
                        }
                    }
                    return;
                }

                // 3. Server Event Push
                var evt = JsonHelper.GetString(json, "event");
                bool allowElapsedReset = DateTime.UtcNow < _pendingSkipResetUntil;
                bool optimisticGuardActive = DateTime.UtcNow < _optimisticPlayGuardUntil;
                string mySlimId = SlimPlayer.Instance.PlayerId ?? "";
                string mySlimName = SlimPlayer.Instance.PlayerName ?? "";

                if (evt == "player_updated" || evt == "player_state_changed" || evt == "player_added")
                {
                    var data = JsonHelper.GetObject(json, "data");
                    if (data != null)
                    {
                        var pId = JsonHelper.GetString(data, "player_id");
                        if (string.IsNullOrEmpty(pId)) pId = JsonHelper.GetString(data, "id");
                        bool hadExisting = AllPlayers.TryGetValue(pId, out var existing);
                        var player = hadExisting
                            ? existing.MergePlayerState(data, allowElapsedReset, mySlimId, mySlimName)
                            : Player.FromJson(data, mySlimId, mySlimName);

                        if (optimisticGuardActive && hadExisting)
                        {
                            player.IsPlaying = existing.IsPlaying;
                            player.State = existing.State;
                        }

                        if (allowElapsedReset && player.ElapsedTime == 0.0)
                            LastTrackChangeUtc = DateTime.UtcNow;

                        AllPlayers[player.Id] = player;
                        if (player.IsThisDevice) _ = ConfigurePlayerCodecAsync(player.Id);

                        if (ActivePlayerId == null || ActivePlayerId == player.Id ||
                            (player.IsThisDevice && ActivePlayer?.IsThisDevice == false && AllPlayers.Count <= 2))
                        {
                            ActivePlayerId = player.Id;
                            ActivePlayer = player;
                            SyncLocalStreamOffset(player, allowElapsedReset);
                        }

                        NotifyPlayerUpdated(player);
                        NotifyPlayersListUpdated(AllPlayers.Values.ToList());
                    }
                }
                else if (evt == "queue_updated" || evt == "player_queue_updated")
                {
                    var data = JsonHelper.GetObject(json, "data");
                    if (data != null)
                    {
                        var qId = JsonHelper.GetString(data, "queue_id");
                        if (string.IsNullOrEmpty(qId)) qId = JsonHelper.GetString(data, "player_id");
                        if (string.IsNullOrEmpty(qId)) qId = JsonHelper.GetString(json, "object_id");

                        Player p = null;
                        if (!string.IsNullOrEmpty(qId)) AllPlayers.TryGetValue(qId, out p);
                        if (p == null && (ActivePlayerId == qId || ActivePlayer?.Id == qId)) p = ActivePlayer;

                        if (p != null)
                        {
                            var merged = p.MergeQueueData(data, allowElapsedReset);
                            if (optimisticGuardActive)
                            {
                                merged.IsPlaying = p.IsPlaying;
                                merged.State = p.State;
                            }
                            if (allowElapsedReset && merged.ElapsedTime == 0.0)
                                LastTrackChangeUtc = DateTime.UtcNow;

                            if (!string.IsNullOrEmpty(qId)) AllPlayers[qId] = merged;
                            if (ActivePlayerId == qId || ActivePlayer?.Id == qId || ActivePlayer == null)
                            {
                                ActivePlayer = merged;
                                if (ActivePlayerId == null && !string.IsNullOrEmpty(qId)) ActivePlayerId = qId;
                                SyncLocalStreamOffset(merged, allowElapsedReset);
                            }
                            NotifyPlayerUpdated(merged);
                        }
                        else if (!string.IsNullOrEmpty(qId))
                        {
                            _ = FetchPlayersAsync();
                        }
                    }
                }
                else if (evt == "queue_time_updated")
                {
                    var queueId = JsonHelper.GetString(json, "object_id");
                    double elapsed = JsonHelper.GetDouble(json, "data", 0.0);
                    if (!string.IsNullOrEmpty(queueId) && AllPlayers.TryGetValue(queueId, out var p))
                    {
                        // Ignore stale high elapsed ticks from previous track immediately after a skip
                        if (allowElapsedReset && elapsed > 2.0 && p.ElapsedTime == 0.0)
                            return;

                        double safeElapsed = (!allowElapsedReset && p.IsPlaying && elapsed == 0.0 && p.ElapsedTime > 0.0)
                            ? p.ElapsedTime
                            : elapsed;
                        var updated = p.CloneWith();
                        updated.ElapsedTime = safeElapsed;
                        updated.ElapsedTimeLastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                        AllPlayers[queueId] = updated;
                        if (ActivePlayerId == queueId)
                        {
                            ActivePlayer = updated;
                            SyncLocalStreamOffset(updated, allowElapsedReset);
                            NotifyPlayerUpdated(updated);
                        }
                    }
                }
                else if (evt == "players_updated" || evt == "player_removed")
                {
                    _ = FetchPlayersAsync();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MA] HandleIncomingMessage error: {ex.Message}");
            }
        }

        public string LastError { get; private set; }

        public async Task<CommandResult> SendCommandAsync(string command, JsonObject args = null, int timeoutMs = 15000)
        {
            if ((command.StartsWith("player_queues/") || command.StartsWith("players/cmd/")) &&
                !command.EndsWith("/all") && !command.EndsWith("/items") && !command.EndsWith("volume_set"))
                SlimPlayer.Instance.LogPlay("app: " + command);
            bool isAuthOrInfo = command == "auth" || command == "auth/login";
            if (!isAuthOrInfo && (!IsConnected || !IsAuthenticated || (_ws == null && _wgWs == null)) && IsLoggedIn)
            {
                await EnsureConnectedAsync(forceReconnect: false);
            }

            long gen = Interlocked.Read(ref _connectionGeneration);
            var res = await SendCommandOnceAsync(command, args, timeoutMs);
            if (!string.IsNullOrEmpty(res.Error)) LogConn($"{command}: {res.Error}");
            if (!isAuthOrInfo && IsLoggedIn && SlimProtocol.IsTransientConnectionError(res.Error))
            {
                bool forceReconnect = Interlocked.Read(ref _connectionGeneration) == gen;
                var reconnected = await EnsureConnectedAsync(forceReconnect: forceReconnect, staleGeneration: gen);
                if (reconnected.Success)
                    res = await SendCommandOnceAsync(command, args, timeoutMs);
                LogConn($"{command} retry: reconnect={(reconnected.Success ? "ok" : reconnected.Error)}, result={(string.IsNullOrEmpty(res.Error) ? "ok" : res.Error)}");
            }
            return res;
        }

        private async Task<CommandResult> SendCommandOnceAsync(string command, JsonObject args = null, int timeoutMs = 15000)
        {
            if ((_ws == null && _wgWs == null) || !IsConnected)
                return new CommandResult(null, "Not connected to server");

            string msgId = $"cmd_{Interlocked.Increment(ref _msgSeq)}";
            var payload = new JsonObject
            {
                ["message_id"] = JsonValue.CreateStringValue(msgId),
                ["command"] = JsonValue.CreateStringValue(command),
                ["args"] = args ?? new JsonObject()
            };

            var tcs = new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingRequests[msgId] = tcs;

            try
            {
                string jsonText = payload.Stringify();
                await _writeLock.WaitAsync();
                try
                {
                    WgWebSocketClient wgWs;
                    DataWriter writer;
                    lock (_wsLock)
                    {
                        wgWs = _wgWs;
                        writer = _wsWriter;
                    }
                    if (wgWs != null)
                    {
                        await wgWs.SendTextAsync(jsonText);
                    }
                    else
                    {
                        if (writer == null)
                        {
                            _pendingRequests.TryRemove(msgId, out _);
                            return new CommandResult(null, "Not connected");
                        }
                        writer.WriteString(jsonText);
                        await writer.StoreAsync();
                    }
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            catch (Exception ex)
            {
                _pendingRequests.TryRemove(msgId, out _);
                return new CommandResult(null, ex.Message);
            }

            using (var cts = new CancellationTokenSource(timeoutMs))
            {
                cts.Token.Register(() =>
                {
                    if (_pendingRequests.TryRemove(msgId, out var removed))
                        removed.TrySetResult(new CommandResult(null, "Request timed out"));
                });
                return await tcs.Task;
            }
        }

        public Task SubscribeEventsAsync()
        {
            return SendCommandAsync("events/subscribe", new JsonObject { ["event"] = JsonValue.CreateStringValue("*") });
        }

        public Task ConfigurePlayerCodecAsync(string playerId)
        {
            if (string.IsNullOrEmpty(playerId) || !IsConnected) return Task.CompletedTask;
            var args = new JsonObject
            {
                ["player_id"] = JsonValue.CreateStringValue(playerId),
                ["values"] = new JsonObject
                {
                    ["output_codec"] = JsonValue.CreateStringValue(PreferredCodec)
                }
            };
            return SendCommandAsync("config/players/save", args);
        }

        public async Task<List<Player>> FetchPlayersAsync()
        {
            var cmdRes = await SendCommandAsync("players/all");
            if (cmdRes.Result == null) return AllPlayers.Values.ToList();

            var arr = ExtractJsonArray(cmdRes.Result);
            var list = new List<Player>();
            Player myPlayer = null;
            string mySlimId = SlimPlayer.Instance.PlayerId ?? "";
            string mySlimName = SlimPlayer.Instance.PlayerName ?? "";
            bool allowElapsedReset = DateTime.UtcNow < _pendingSkipResetUntil;
            bool optimisticGuardActive = DateTime.UtcNow < _optimisticPlayGuardUntil;

            if (arr != null)
            {
                foreach (var val in arr)
                {
                    if (val.ValueType != JsonValueType.Object) continue;
                    var pJson = val.GetObject();
                    var pId = JsonHelper.GetString(pJson, "player_id");
                    if (string.IsNullOrEmpty(pId)) pId = JsonHelper.GetString(pJson, "id");

                    bool hadExisting = AllPlayers.TryGetValue(pId, out var existing);
                    var p = hadExisting
                        ? existing.MergePlayerState(pJson, allowElapsedReset, mySlimId, mySlimName)
                        : Player.FromJson(pJson, mySlimId, mySlimName);

                    if (optimisticGuardActive && hadExisting)
                    {
                        p.IsPlaying = existing.IsPlaying;
                        p.State = existing.State;
                    }

                    AllPlayers[p.Id] = p;
                    list.Add(p);
                    if (!string.IsNullOrEmpty(mySlimId) && p.Id.Equals(mySlimId, StringComparison.OrdinalIgnoreCase))
                        myPlayer = p;
                }
            }

            if (myPlayer != null && EnableLocalPlayer)
                _ = ConfigurePlayerCodecAsync(myPlayer.Id);

            bool activeExists = ActivePlayerId != null && AllPlayers.ContainsKey(ActivePlayerId);
            if (!activeExists)
            {
                if (myPlayer != null)
                {
                    ActivePlayerId = myPlayer.Id;
                    ActivePlayer = myPlayer;
                }
                else if (list.Count > 0)
                {
                    ActivePlayerId = list[0].Id;
                    ActivePlayer = list[0];
                }
            }
            else
            {
                ActivePlayer = AllPlayers[ActivePlayerId];
            }

            if (ActivePlayer != null) NotifyPlayerUpdated(ActivePlayer);
            NotifyPlayersListUpdated(list);
            await FetchPlayerQueuesAsync();
            return list;
        }

        public async Task FetchPlayerQueuesAsync()
        {
            var cmdRes = await SendCommandAsync("player_queues/all");
            var arr = ExtractJsonArray(cmdRes.Result);
            if (arr == null) return;

            bool updatedActive = false;
            bool allowElapsedReset = DateTime.UtcNow < _pendingSkipResetUntil;
            bool optimisticGuardActive = DateTime.UtcNow < _optimisticPlayGuardUntil;

            foreach (var val in arr)
            {
                if (val.ValueType != JsonValueType.Object) continue;
                var qJson = val.GetObject();
                var qId = JsonHelper.GetString(qJson, "queue_id");
                if (AllPlayers.TryGetValue(qId, out var p))
                {
                    var merged = p.MergeQueueData(qJson, allowElapsedReset);
                    if (optimisticGuardActive)
                    {
                        merged.IsPlaying = p.IsPlaying;
                        merged.State = p.State;
                    }
                    AllPlayers[qId] = merged;
                    if (ActivePlayerId == qId)
                    {
                        ActivePlayer = merged;
                        updatedActive = true;
                    }
                }
            }
            if (updatedActive && ActivePlayer != null)
            {
                SyncLocalStreamOffset(ActivePlayer, allowElapsedReset);
                NotifyPlayerUpdated(ActivePlayer);
            }
        }

        public void SelectActivePlayer(string playerId)
        {
            ActivePlayerId = playerId;
            if (AllPlayers.TryGetValue(playerId, out var p))
            {
                ActivePlayer = p;
                NotifyPlayerUpdated(p);
            }
        }

        private string ResolveTargetPlayerId(string playerId)
        {
            if (!string.IsNullOrEmpty(playerId)) return playerId;
            if (!string.IsNullOrEmpty(ActivePlayerId)) return ActivePlayerId;
            return SlimPlayer.Instance.PlayerId ?? "";
        }

        private string ResolveTargetQueueId(string playerId)
        {
            var pId = ResolveTargetPlayerId(playerId);
            if (string.IsNullOrEmpty(pId)) return "";
            if (AllPlayers.TryGetValue(pId, out var p) && !string.IsNullOrEmpty(p.ControlQueueId))
                return p.ControlQueueId;
            return pId;
        }

        public async void PlayPause(string playerId = null) => await PlayPauseAsync(playerId);

        /// <summary>
        /// A play or a pause asked for by the system (lock screen, headset, an audio interruption).
        /// Unlike the button in the app it names the state it wants, so it must not toggle: a
        /// "play" that arrives while the music is already playing would otherwise pause it.
        /// </summary>
        public void RequestPlaying(bool want, string source)
        {
            var player = ActivePlayer;
            bool already = player != null && player.IsPlaying == want;
            SlimPlayer.Instance.LogPlay(source + (already ? " (ignored, already so)" : ""));
            if (!already) PlayPause();
        }

        public async Task PlayPauseAsync(string playerId = null)
        {
            var target = ResolveTargetPlayerId(playerId);
            var queueId = ResolveTargetQueueId(target);
            if (string.IsNullOrEmpty(target)) return;

            var cmdSeq = Interlocked.Increment(ref _playbackCmdSeq);
            var current = AllPlayers.TryGetValue(target, out var cur) ? cur : ActivePlayer;
            bool isLocal = target.Equals(SlimPlayer.Instance.PlayerId, StringComparison.OrdinalIgnoreCase) || current?.IsThisDevice == true;
            bool localEnded = isLocal && SlimPlayer.Instance.HasReachedTrackEnd;

            if (current != null && current.ShouldRestartOnPlay(localEnded))
            {
                await RestartEndedTrackAsync(target, queueId, current, cmdSeq);
                return;
            }

            _optimisticPlayGuardUntil = DateTime.UtcNow.AddMilliseconds(1200);
            bool intendedPlaying = current == null || !current.IsPlaying;

            if (current != null)
            {
                var updated = current.CloneWith();
                updated.IsPlaying = !current.IsPlaying;
                updated.State = updated.IsPlaying ? "playing" : "paused";
                if (!updated.IsPlaying)
                {
                    updated.ElapsedTime = current.GetEstimatedElapsed(SlimPlayer.Instance.IsPlaying, SlimPlayer.Instance.CurrentPositionMs);
                    updated.ElapsedTimeLastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                }
                AllPlayers[target] = updated;
                if (ActivePlayerId == target || ActivePlayerId == null) ActivePlayer = updated;
                NotifyPlayerUpdated(updated);
            }

            var cmdRes = await SendCommandAsync("player_queues/play_pause", new JsonObject { ["queue_id"] = JsonValue.CreateStringValue(queueId) });
            if (!string.IsNullOrEmpty(cmdRes.Error))
                await SendCommandAsync("players/cmd/play_pause", new JsonObject { ["player_id"] = JsonValue.CreateStringValue(target) });

            await Task.Delay(450);
            if (Volatile.Read(ref _playbackCmdSeq) == cmdSeq)
            {
                await FetchPlayerQueuesAsync();
                // If user pressed Play while idle/at-end and server still stayed non-playing, replay track cleanly
                if (intendedPlaying && ActivePlayer != null && !ActivePlayer.IsPlaying && ActivePlayer.ShouldRestartOnPlay(localEnded))
                {
                    await RestartEndedTrackAsync(target, queueId, ActivePlayer, cmdSeq);
                }
            }
        }

        private async Task RestartEndedTrackAsync(string target, string queueId, Player current, long cmdSeq)
        {
            if (target == SlimPlayer.Instance.PlayerId || current?.IsThisDevice == true)
                SlimPlayer.Instance.SetExplicitSeekOffset(0);

            _pendingSkipResetUntil = DateTime.UtcNow.AddMilliseconds(2500);
            _optimisticPlayGuardUntil = DateTime.UtcNow.AddMilliseconds(1500);
            LastTrackChangeUtc = DateTime.UtcNow;

            if (current != null)
            {
                var updated = current.CloneWith();
                updated.ElapsedTime = 0;
                updated.ElapsedTimeLastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                updated.IsPlaying = true;
                updated.State = "playing";
                AllPlayers[target] = updated;
                if (ActivePlayerId == target || ActivePlayerId == null) ActivePlayer = updated;
                NotifyPlayerUpdated(updated);
            }

            bool sentReplay = false;
            if (current != null && !string.IsNullOrEmpty(current.CurrentQueueItemId))
            {
                var res = await SendCommandAsync("player_queues/play_index", new JsonObject
                {
                    ["queue_id"] = JsonValue.CreateStringValue(queueId),
                    ["index"] = JsonValue.CreateStringValue(current.CurrentQueueItemId)
                });
                sentReplay = string.IsNullOrEmpty(res.Error);
            }
            else if (current != null && current.CurrentIndex >= 0)
            {
                var res = await SendCommandAsync("player_queues/play_index", new JsonObject
                {
                    ["queue_id"] = JsonValue.CreateStringValue(queueId),
                    ["index"] = JsonValue.CreateNumberValue(current.CurrentIndex)
                });
                sentReplay = string.IsNullOrEmpty(res.Error);
            }

            if (!sentReplay)
            {
                await SendCommandAsync("player_queues/seek", new JsonObject
                {
                    ["queue_id"] = JsonValue.CreateStringValue(queueId),
                    ["position"] = JsonValue.CreateNumberValue(0)
                });
                var pp = await SendCommandAsync("player_queues/play_pause", new JsonObject
                {
                    ["queue_id"] = JsonValue.CreateStringValue(queueId)
                });
                if (!string.IsNullOrEmpty(pp.Error))
                {
                    pp = await SendCommandAsync("players/cmd/play", new JsonObject
                    {
                        ["player_id"] = JsonValue.CreateStringValue(target)
                    });
                }
                sentReplay = string.IsNullOrEmpty(pp.Error);
            }

            await Task.Delay(450);
            if (Volatile.Read(ref _playbackCmdSeq) != cmdSeq) return;
            await FetchPlayerQueuesAsync();

            if (ActivePlayer != null && !ActivePlayer.IsPlaying && !string.IsNullOrEmpty(current?.Uri))
            {
                await SendCommandAsync("player_queues/play_media", new JsonObject
                {
                    ["queue_id"] = JsonValue.CreateStringValue(queueId),
                    ["media"] = JsonValue.CreateStringValue(current.Uri),
                    ["option"] = JsonValue.CreateStringValue("replace")
                });
                await Task.Delay(450);
                if (Volatile.Read(ref _playbackCmdSeq) == cmdSeq)
                    await FetchPlayerQueuesAsync();
            }
        }

        public async void Next(string playerId = null) => await NextAsync(playerId);

        public Task NextAsync(string playerId = null) => SkipTrackAsync(true, playerId);

        public async void Previous(string playerId = null) => await PreviousAsync(playerId);

        public Task PreviousAsync(string playerId = null) => SkipTrackAsync(false, playerId);

        private async Task SkipTrackAsync(bool isNext, string playerId)
        {
            var target = ResolveTargetPlayerId(playerId);
            var queueId = ResolveTargetQueueId(target);
            if (string.IsNullOrEmpty(target)) return;

            if (target == SlimPlayer.Instance.PlayerId || ActivePlayer?.IsThisDevice == true)
                SlimPlayer.Instance.StreamOffsetSec = 0;

            var cmdSeq = Interlocked.Increment(ref _playbackCmdSeq);
            _pendingSkipResetUntil = DateTime.UtcNow.AddMilliseconds(2500);
            _optimisticPlayGuardUntil = DateTime.UtcNow.AddMilliseconds(1200);
            LastTrackChangeUtc = DateTime.UtcNow;

            var current = AllPlayers.TryGetValue(target, out var cur) ? cur : ActivePlayer;
            if (current != null)
            {
                var updated = current.CloneWith();
                updated.ElapsedTime = 0;
                updated.ElapsedTimeLastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                updated.IsPlaying = true;
                updated.State = "playing";
                AllPlayers[target] = updated;
                if (ActivePlayerId == target || ActivePlayerId == null) ActivePlayer = updated;
                NotifyPlayerUpdated(updated);
            }

            string queueCmd = isNext ? "player_queues/next" : "player_queues/previous";
            string playerCmd = isNext ? "players/cmd/next" : "players/cmd/previous";

            var cmdRes = await SendCommandAsync(queueCmd, new JsonObject { ["queue_id"] = JsonValue.CreateStringValue(queueId) });
            if (!string.IsNullOrEmpty(cmdRes.Error))
                await SendCommandAsync(playerCmd, new JsonObject { ["player_id"] = JsonValue.CreateStringValue(target) });

            await Task.Delay(350);
            if (Volatile.Read(ref _playbackCmdSeq) == cmdSeq)
                await FetchPlayerQueuesAsync();
            await Task.Delay(700);
            if (Volatile.Read(ref _playbackCmdSeq) == cmdSeq)
                await FetchPlayersAsync();
        }

        public async void Stop(string playerId = null)
        {
            var target = ResolveTargetPlayerId(playerId);
            if (string.IsNullOrEmpty(target)) return;

            var cmdRes = await SendCommandAsync("player_queues/stop", new JsonObject { ["queue_id"] = JsonValue.CreateStringValue(target) });
            if (!string.IsNullOrEmpty(cmdRes.Error))
                await SendCommandAsync("players/cmd/stop", new JsonObject { ["player_id"] = JsonValue.CreateStringValue(target) });

            await Task.Delay(350);
            await FetchPlayerQueuesAsync();
        }

        public void SetVolume(int volume, string playerId = null)
        {
            var target = ResolveTargetPlayerId(playerId);
            if (string.IsNullOrEmpty(target)) return;
            int clamped = Math.Max(0, Math.Min(100, volume));
            if (AllPlayers.TryGetValue(target, out var p)) p.Volume = clamped;

            var args = new JsonObject
            {
                ["player_id"] = JsonValue.CreateStringValue(target),
                ["volume_level"] = JsonValue.CreateNumberValue(clamped)
            };
            _ = SendCommandAsync("players/cmd/volume_set", args);
        }

        public async void Seek(int positionSec, string playerId = null)
        {
            var target = ResolveTargetPlayerId(playerId);
            var queueId = ResolveTargetQueueId(target);
            if (string.IsNullOrEmpty(target)) return;
            if (target == SlimPlayer.Instance.PlayerId || ActivePlayer?.IsThisDevice == true)
                SlimPlayer.Instance.SetExplicitSeekOffset(positionSec);

            var args = new JsonObject
            {
                ["queue_id"] = JsonValue.CreateStringValue(queueId),
                ["position"] = JsonValue.CreateNumberValue(positionSec)
            };
            var cmdRes = await SendCommandAsync("player_queues/seek", args);
            if (!string.IsNullOrEmpty(cmdRes.Error))
            {
                var pArgs = new JsonObject
                {
                    ["player_id"] = JsonValue.CreateStringValue(target),
                    ["position"] = JsonValue.CreateNumberValue(positionSec)
                };
                await SendCommandAsync("players/cmd/seek", pArgs);
            }
        }

        public async void Repeat(string mode, string playerId = null)
        {
            var target = ResolveTargetPlayerId(playerId);
            if (string.IsNullOrEmpty(target)) return;

            var args = new JsonObject
            {
                ["queue_id"] = JsonValue.CreateStringValue(target),
                ["repeat_mode"] = JsonValue.CreateStringValue(mode)
            };
            var cmdRes = await SendCommandAsync("player_queues/repeat", args);
            if (!string.IsNullOrEmpty(cmdRes.Error))
            {
                await SendCommandAsync("players/cmd/repeat", new JsonObject
                {
                    ["player_id"] = JsonValue.CreateStringValue(target),
                    ["repeat_mode"] = JsonValue.CreateStringValue(mode)
                });
            }
        }

        public async void Shuffle(bool enabled, string playerId = null)
        {
            var target = ResolveTargetPlayerId(playerId);
            if (string.IsNullOrEmpty(target)) return;

            var args = new JsonObject
            {
                ["queue_id"] = JsonValue.CreateStringValue(target),
                ["shuffle_enabled"] = JsonValue.CreateBooleanValue(enabled)
            };
            var cmdRes = await SendCommandAsync("player_queues/shuffle", args);
            if (!string.IsNullOrEmpty(cmdRes.Error))
            {
                await SendCommandAsync("players/cmd/shuffle", new JsonObject
                {
                    ["player_id"] = JsonValue.CreateStringValue(target),
                    ["shuffle_enabled"] = JsonValue.CreateBooleanValue(enabled)
                });
            }
        }

        public async Task PlayMediaAsync(string uri, string option = "replace", string playerId = null)
        {
            var target = ResolveTargetPlayerId(playerId);
            var queueId = ResolveTargetQueueId(target);
            if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(uri)) return;
            if (option == "replace")
            {
                if (target == SlimPlayer.Instance.PlayerId || ActivePlayer?.IsThisDevice == true)
                    SlimPlayer.Instance.StreamOffsetSec = 0;

                _pendingSkipResetUntil = DateTime.UtcNow.AddMilliseconds(2500);
                _optimisticPlayGuardUntil = DateTime.UtcNow.AddMilliseconds(1200);
                LastTrackChangeUtc = DateTime.UtcNow;

                var current = AllPlayers.TryGetValue(target, out var cur) ? cur : ActivePlayer;
                if (current != null)
                {
                    var updated = current.CloneWith();
                    updated.ElapsedTime = 0;
                    updated.ElapsedTimeLastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                    updated.IsPlaying = true;
                    updated.State = "playing";
                    AllPlayers[target] = updated;
                    if (ActivePlayerId == target || ActivePlayerId == null) ActivePlayer = updated;
                    NotifyPlayerUpdated(updated);
                }
            }

            var args = new JsonObject
            {
                ["queue_id"] = JsonValue.CreateStringValue(queueId),
                ["media"] = JsonValue.CreateStringValue(uri),
                ["option"] = JsonValue.CreateStringValue(option)
            };
            var cmdRes = await SendCommandAsync("player_queues/play_media", args);
            if (!string.IsNullOrEmpty(cmdRes.Error))
            {
                var arrArgs = new JsonObject
                {
                    ["queue_id"] = JsonValue.CreateStringValue(queueId),
                    ["media"] = new JsonArray { JsonValue.CreateStringValue(uri) },
                    ["option"] = JsonValue.CreateStringValue(option)
                };
                var cmdRes2 = await SendCommandAsync("player_queues/play_media", arrArgs);
                if (!string.IsNullOrEmpty(cmdRes2.Error))
                {
                    await SendCommandAsync("players/cmd/play_media", new JsonObject
                    {
                        ["player_id"] = JsonValue.CreateStringValue(target),
                        ["media"] = JsonValue.CreateStringValue(uri)
                    });
                }
            }
            await Task.Delay(350);
            await FetchPlayerQueuesAsync();
        }

        public async Task<List<MediaListItem>> FetchQueueItemsAsync(string playerId = null)
        {
            await ProviderIcons.EnsureLoadedAsync();
            var target = ResolveTargetPlayerId(playerId);
            var list = new List<MediaListItem>();
            if (string.IsNullOrEmpty(target)) return list;

            var args = new JsonObject
            {
                ["queue_id"] = JsonValue.CreateStringValue(target),
                ["limit"] = JsonValue.CreateNumberValue(100),
                ["offset"] = JsonValue.CreateNumberValue(0)
            };
            var cmdRes = await SendCommandAsync("player_queues/items", args);
            var arr = ExtractJsonArray(cmdRes.Result);
            if (arr == null) return list;

            int idx = 1;
            foreach (var v in arr)
            {
                if (v.ValueType != JsonValueType.Object) continue;
                var obj = v.GetObject();
                var qItemId = JsonHelper.GetString(obj, "queue_item_id");
                var name = JsonHelper.GetString(obj, "name");
                var dur = JsonHelper.GetInt(obj, "duration", 0);
                var uri = JsonHelper.GetString(obj, "uri");
                var img = JsonHelper.ExtractImageFromMedia(obj);
                string artist = "";
                var mi = JsonHelper.GetObject(obj, "media_item");
                if (mi != null)
                {
                    // The queue item's own name is "Artist - Title"; the artist has its own line.
                    var trackName = JsonHelper.GetString(mi, "name");
                    if (!string.IsNullOrEmpty(trackName)) name = trackName;
                    if (string.IsNullOrEmpty(uri)) uri = JsonHelper.GetString(mi, "uri");
                    if (dur <= 0) dur = JsonHelper.GetInt(mi, "duration", 0);
                    if (string.IsNullOrEmpty(img)) img = JsonHelper.ExtractImageFromMedia(mi);
                    var arts = JsonHelper.GetArray(mi, "artists");
                    if (arts != null && arts.Count > 0 && arts[0].ValueType == JsonValueType.Object)
                        artist = JsonHelper.GetString(arts[0].GetObject(), "name");
                }
                list.Add(new MediaListItem
                {
                    Id = qItemId,
                    QueueItemId = qItemId,
                    Kind = "queue",
                    Title = string.IsNullOrEmpty(name) ? $"Track {idx}" : name,
                    Subtitle = artist,
                    Duration = dur,
                    Detail = dur > 0 ? $"{dur / 60}:{dur % 60:D2}" : "",
                    TrackNumber = idx++,
                    ImageUrl = img,
                    ResolvedImageUrl = ResolveImageUrl(img),
                    ProviderIcons = ExtractProviderIcons(mi),
                    Uri = uri
                });
            }
            return list;
        }

        public async Task JumpToQueueItemAsync(string queueItemId, string playerId = null)
        {
            var target = ResolveTargetPlayerId(playerId);
            var queueId = ResolveTargetQueueId(target);
            if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(queueItemId)) return;

            if (target == SlimPlayer.Instance.PlayerId || ActivePlayer?.IsThisDevice == true)
                SlimPlayer.Instance.StreamOffsetSec = 0;

            _pendingSkipResetUntil = DateTime.UtcNow.AddMilliseconds(2500);
            _optimisticPlayGuardUntil = DateTime.UtcNow.AddMilliseconds(1200);
            LastTrackChangeUtc = DateTime.UtcNow;

            var current = AllPlayers.TryGetValue(target, out var cur) ? cur : ActivePlayer;
            if (current != null)
            {
                var updated = current.CloneWith();
                updated.ElapsedTime = 0;
                updated.ElapsedTimeLastUpdated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                updated.IsPlaying = true;
                updated.State = "playing";
                AllPlayers[target] = updated;
                if (ActivePlayerId == target || ActivePlayerId == null) ActivePlayer = updated;
                NotifyPlayerUpdated(updated);
            }

            await SendCommandAsync("player_queues/play_index", new JsonObject
            {
                ["queue_id"] = JsonValue.CreateStringValue(queueId),
                ["index"] = JsonValue.CreateStringValue(queueItemId)
            });
            await Task.Delay(350);
            await FetchPlayerQueuesAsync();
        }

        public async Task<string> RunLiveDiagnosticsAsync()
        {
            var sb = new System.Text.StringBuilder();
            var sw = Stopwatch.StartNew();

            sb.AppendLine($"WS: {(IsConnected ? "OK" : "DOWN")} ({WsUrl})");
            sb.AppendLine($"Auth: {(IsAuthenticated ? "OK" : "NO")}");
            sb.AppendLine($"Slimproto: {(SlimPlayer.Instance.IsConnected ? "Connected" : "Disconnected")} (ID {SlimPlayer.Instance.PlayerId})");
            sb.AppendLine(WireGuardManager.Instance.StatusSummary);
            string[] events;
            lock (_connLog) events = _connLog.ToArray();
            sb.AppendLine($"Connection log ({events.Length}):");
            foreach (string line in events) sb.AppendLine(line);

            if (IsConnected)
            {
                var pCmd = await SendCommandAsync("players/all", null, 5000);
                var pArr = ExtractJsonArray(pCmd.Result);
                sb.AppendLine($"players/all: {(string.IsNullOrEmpty(pCmd.Error) ? $"OK ({pArr?.Count ?? 0} players)" : "ERR " + pCmd.Error)}");

                var qCmd = await SendCommandAsync("player_queues/all", null, 5000);
                var qArr = ExtractJsonArray(qCmd.Result);
                sb.AppendLine($"player_queues/all: {(string.IsNullOrEmpty(qCmd.Error) ? $"OK ({qArr?.Count ?? 0} queues)" : "ERR " + qCmd.Error)}");
            }

            if (ActivePlayer != null)
            {
                double est = ActivePlayer.GetEstimatedElapsed(SlimPlayer.Instance.IsPlaying, SlimPlayer.Instance.CurrentPositionMs);
                sb.AppendLine($"Active: {ActivePlayer.Name} [{ActivePlayer.State}] {SlimProtocol.FormatTime((int)est)}/{SlimProtocol.FormatTime((int)ActivePlayer.Duration)}");
                if (!string.IsNullOrEmpty(ActivePlayer.SyncedTo))
                    sb.AppendLine($"Group Master: {ActivePlayer.SyncedTo}");
            }
            if (!string.IsNullOrEmpty(SlimPlayer.Instance.LastStreamDebug))
                sb.AppendLine($"Stream: {SlimPlayer.Instance.LastStreamDebug}");
            if (!string.IsNullOrEmpty(SlimPlayer.Instance.LastStreamError))
                sb.AppendLine($"Stream error: {SlimPlayer.Instance.LastStreamError}");
            if (!string.IsNullOrEmpty(HttpBufferedRandomAccessStream.LastFetch))
                sb.AppendLine($"Fetch: {HttpBufferedRandomAccessStream.LastFetch} ({HttpBufferedRandomAccessStream.BytesReceived / 1024} KB so far)");
            var playLog = SlimPlayer.Instance.PlayLog;
            sb.AppendLine($"Player log ({playLog.Length}):");
            foreach (string line in playLog) sb.AppendLine(line);
            if (!string.IsNullOrEmpty(SlimPlayer.Instance.LastArtDebug))
                sb.AppendLine($"Artwork: {SlimPlayer.Instance.LastArtDebug}");
            sb.AppendLine(WireGuardManager.Instance.StatusSummary);

            sw.Stop();
            sb.Append($"Elapsed check: {sw.ElapsedMilliseconds}ms");
            return sb.ToString();
        }

        public async Task ClearQueueAsync(string playerId = null)
        {
            var target = ResolveTargetPlayerId(playerId);
            if (string.IsNullOrEmpty(target)) return;
            await SendCommandAsync("player_queues/clear", new JsonObject
            {
                ["queue_id"] = JsonValue.CreateStringValue(target)
            });
            await FetchPlayerQueuesAsync();
        }

        public async Task<List<MediaListItem>> FetchAlbumsAsync(string search = null, int limit = 100, Action<List<MediaListItem>> onFastLocalResults = null)
        {
            await ProviderIcons.EnsureLoadedAsync();
            LastError = null;
            var trimmed = (search ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                return await SearchLibraryAndGlobalAsync(
                    trimmed,
                    "music/albums/library_items",
                    "album",
                    "albums",
                    limit,
                    ParseAlbum,
                    onFastLocalResults);
            }

            var args = new JsonObject
            {
                ["limit"] = JsonValue.CreateNumberValue(limit),
                ["order_by"] = JsonValue.CreateStringValue("name")
            };
            var cmd = await SendCommandAsync("music/albums/library_items", args);
            if (!string.IsNullOrEmpty(cmd.Error)) LastError = cmd.Error;
            var arr = ExtractJsonArray(cmd.Result);
            return ParseList(arr, ParseAlbum);
        }

        public async Task<List<MediaListItem>> FetchArtistsAsync(string search = null, int limit = 100, Action<List<MediaListItem>> onFastLocalResults = null)
        {
            await ProviderIcons.EnsureLoadedAsync();
            LastError = null;
            var trimmed = (search ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                return await SearchLibraryAndGlobalAsync(
                    trimmed,
                    "music/artists/library_items",
                    "artist",
                    "artists",
                    limit,
                    ParseArtist,
                    onFastLocalResults);
            }

            var args = new JsonObject
            {
                ["limit"] = JsonValue.CreateNumberValue(limit),
                ["order_by"] = JsonValue.CreateStringValue("name")
            };
            var cmd = await SendCommandAsync("music/artists/library_items", args);
            if (!string.IsNullOrEmpty(cmd.Error)) LastError = cmd.Error;
            var arr = ExtractJsonArray(cmd.Result);
            return ParseList(arr, ParseArtist);
        }

        public async Task<List<MediaListItem>> FetchTracksAsync(string search = null, int limit = 100, Action<List<MediaListItem>> onFastLocalResults = null)
        {
            await ProviderIcons.EnsureLoadedAsync();
            LastError = null;
            var trimmed = (search ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                return await SearchLibraryAndGlobalAsync(
                    trimmed,
                    "music/tracks/library_items",
                    "track",
                    "tracks",
                    limit,
                    ParseTrack,
                    onFastLocalResults);
            }

            var args = new JsonObject
            {
                ["limit"] = JsonValue.CreateNumberValue(limit),
                ["order_by"] = JsonValue.CreateStringValue("name")
            };
            var cmd = await SendCommandAsync("music/tracks/library_items", args);
            if (!string.IsNullOrEmpty(cmd.Error)) LastError = cmd.Error;
            var arr = ExtractJsonArray(cmd.Result);
            return ParseList(arr, ParseTrack);
        }

        public async Task<List<MediaListItem>> FetchPlaylistsAsync(string search = null, int limit = 100, Action<List<MediaListItem>> onFastLocalResults = null)
        {
            await ProviderIcons.EnsureLoadedAsync();
            LastError = null;
            var trimmed = (search ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                return await SearchLibraryAndGlobalAsync(
                    trimmed,
                    "music/playlists/library_items",
                    "playlist",
                    "playlists",
                    limit,
                    ParsePlaylist,
                    onFastLocalResults);
            }

            var args = new JsonObject
            {
                ["limit"] = JsonValue.CreateNumberValue(limit),
                ["order_by"] = JsonValue.CreateStringValue("name")
            };
            var cmd = await SendCommandAsync("music/playlists/library_items", args);
            if (!string.IsNullOrEmpty(cmd.Error)) LastError = cmd.Error;
            var arr = ExtractJsonArray(cmd.Result);
            return ParseList(arr, ParsePlaylist);
        }

        private async Task<List<MediaListItem>> SearchLibraryAndGlobalAsync(
            string query,
            string libraryCommand,
            string mediaType,
            string resultKey,
            int limit,
            Func<JsonObject, MediaListItem> parser,
            Action<List<MediaListItem>> onFastLocalResults)
        {
            // 1. Start fast local library search + full global search concurrently
            var libArgs = new JsonObject
            {
                ["limit"] = JsonValue.CreateNumberValue(limit),
                ["search"] = JsonValue.CreateStringValue(query)
            };
            int globalLimit = Math.Min(limit, 40);
            var globalArgs = new JsonObject
            {
                ["search_query"] = JsonValue.CreateStringValue(query),
                ["media_types"] = new JsonArray { JsonValue.CreateStringValue(mediaType) },
                ["limit"] = JsonValue.CreateNumberValue(globalLimit),
                ["library_only"] = JsonValue.CreateBooleanValue(false)
            };

            var libTask = SendCommandAsync(libraryCommand, libArgs, 12000);
            var globalTask = SendCommandAsync("music/search", globalArgs, 25000);

            var libRes = await libTask;
            var localList = ParseList(ExtractJsonArray(libRes.Result), parser);
            if (localList.Count > 0)
                onFastLocalResults?.Invoke(localList);

            var globalRes = await globalTask;
            if (!string.IsNullOrEmpty(globalRes.Error))
                LastError = globalRes.Error;

            var r = JsonHelper.GetObject(globalRes.Result, "result") ?? globalRes.Result;
            var globalArr = JsonHelper.GetArray(r, resultKey) ?? ExtractJsonArray(globalRes.Result);
            var globalList = ParseList(globalArr, parser);

            if (globalList.Count == 0 && localList.Count == 0 && !string.IsNullOrEmpty(globalRes.Error))
            {
                // Retry global search without media_types filter in case server schema rejects single media_types
                var fallbackArgs = new JsonObject
                {
                    ["search_query"] = JsonValue.CreateStringValue(query),
                    ["limit"] = JsonValue.CreateNumberValue(globalLimit),
                    ["library_only"] = JsonValue.CreateBooleanValue(false)
                };
                var fbRes = await SendCommandAsync("music/search", fallbackArgs, 20000);
                var fbR = JsonHelper.GetObject(fbRes.Result, "result") ?? fbRes.Result;
                globalList = ParseList(JsonHelper.GetArray(fbR, resultKey) ?? ExtractJsonArray(fbRes.Result), parser);
                if (globalList.Count > 0) LastError = null;
            }

            // Merge deduplicated items (local hits first, then global hits)
            var merged = new List<MediaListItem>(localList);
            var seen = new HashSet<string>(localList.Select(x => !string.IsNullOrEmpty(x.Uri) ? x.Uri : x.Title), StringComparer.OrdinalIgnoreCase);
            foreach (var item in globalList)
            {
                string key = !string.IsNullOrEmpty(item.Uri) ? item.Uri : item.Title;
                if (seen.Add(key))
                    merged.Add(item);
            }
            return merged;
        }

        private List<MediaListItem> ParseList(JsonArray arr, Func<JsonObject, MediaListItem> parser)
        {
            var list = new List<MediaListItem>();
            if (arr == null) return list;
            foreach (var v in arr)
            {
                if (v.ValueType == JsonValueType.Object)
                    list.Add(parser(v.GetObject()));
            }
            return list;
        }

        private MediaListItem ParseArtist(JsonObject obj)
        {
            var id = JsonHelper.GetString(obj, "item_id");
            if (string.IsNullOrEmpty(id)) id = JsonHelper.GetString(obj, "id");
            var name = JsonHelper.GetString(obj, "name", "Unknown Artist");
            var prov = ExtractProvider(obj);
            var uri = JsonHelper.GetString(obj, "uri");
            if (string.IsNullOrEmpty(uri) && !string.IsNullOrEmpty(id)) uri = $"{prov}://artist/{id}";
            var img = JsonHelper.ExtractImageFromMedia(obj);
            int albumsCount = JsonHelper.GetInt(obj, "albums_count", 0);

            return new MediaListItem
            {
                Id = id,
                Kind = "artist",
                Title = name,
                Subtitle = "Artist",
                Detail = albumsCount > 0 ? $"{albumsCount} albums" : "",
                Provider = prov,
                ProviderIcons = ExtractProviderIcons(obj),
                Uri = uri,
                ImageUrl = img,
                ResolvedImageUrl = ResolveImageUrl(img)
            };
        }

        private MediaListItem ParsePlaylist(JsonObject obj)
        {
            var id = JsonHelper.GetString(obj, "item_id");
            if (string.IsNullOrEmpty(id)) id = JsonHelper.GetString(obj, "id");
            var name = JsonHelper.GetString(obj, "name", "Unknown Playlist");
            var prov = ExtractProvider(obj);
            var uri = JsonHelper.GetString(obj, "uri");
            if (string.IsNullOrEmpty(uri) && !string.IsNullOrEmpty(id)) uri = $"{prov}://playlist/{id}";
            var img = JsonHelper.ExtractImageFromMedia(obj);
            int count = JsonHelper.GetInt(obj, "tracks_count", 0);

            return new MediaListItem
            {
                Id = id,
                Kind = "playlist",
                Title = name,
                Subtitle = "Playlist",
                Detail = count > 0 ? $"{count} tracks" : "",
                Provider = prov,
                ProviderIcons = ExtractProviderIcons(obj),
                Uri = uri,
                ImageUrl = img,
                ResolvedImageUrl = ResolveImageUrl(img)
            };
        }

        public async Task<List<MediaListItem>> FetchAlbumTracksAsync(string albumId, string provider = "library")
        {
            await ProviderIcons.EnsureLoadedAsync();
            var prov = string.IsNullOrEmpty(provider) ? "library" : provider;
            var res = (await SendCommandAsync("music/albums/album_tracks", new JsonObject
            {
                ["item_id"] = JsonValue.CreateStringValue(albumId),
                ["provider_instance_id_or_domain"] = JsonValue.CreateStringValue(prov)
            })).Result;
            var arr = ExtractJsonArray(res);
            if ((arr == null || arr.Count == 0) && prov != "library")
            {
                res = (await SendCommandAsync("music/albums/album_tracks", new JsonObject
                {
                    ["item_id"] = JsonValue.CreateStringValue(albumId),
                    ["provider_instance_id_or_domain"] = JsonValue.CreateStringValue("library")
                })).Result;
                arr = ExtractJsonArray(res);
            }
            var list = new List<MediaListItem>();
            if (arr != null)
            {
                foreach (var v in arr)
                {
                    if (v.ValueType == JsonValueType.Object)
                        list.Add(ParseTrack(v.GetObject()));
                }
            }
            return list;
        }

        public async Task<List<MediaListItem>> FetchPlaylistTracksAsync(string playlistId, string provider = "library")
        {
            await ProviderIcons.EnsureLoadedAsync();
            var prov = string.IsNullOrEmpty(provider) ? "library" : provider;
            var res = (await SendCommandAsync("music/playlists/playlist_tracks", new JsonObject
            {
                ["item_id"] = JsonValue.CreateStringValue(playlistId),
                ["provider_instance_id_or_domain"] = JsonValue.CreateStringValue(prov)
            })).Result;
            var arr = ExtractJsonArray(res);
            if ((arr == null || arr.Count == 0) && prov != "library")
            {
                res = (await SendCommandAsync("music/playlists/playlist_tracks", new JsonObject
                {
                    ["item_id"] = JsonValue.CreateStringValue(playlistId),
                    ["provider_instance_id_or_domain"] = JsonValue.CreateStringValue("library")
                })).Result;
                arr = ExtractJsonArray(res);
            }
            var list = new List<MediaListItem>();
            int idx = 1;
            if (arr != null)
            {
                foreach (var v in arr)
                {
                    if (v.ValueType == JsonValueType.Object)
                    {
                        var t = ParseTrack(v.GetObject());
                        if (t.TrackNumber <= 0) t.TrackNumber = idx;
                        idx++;
                        list.Add(t);
                    }
                }
            }
            return list;
        }

        public async Task<List<MediaListItem>> FetchArtistAlbumsAsync(string artistId, string provider = "library")
        {
            await ProviderIcons.EnsureLoadedAsync();
            var prov = string.IsNullOrEmpty(provider) ? "library" : provider;
            var res = (await SendCommandAsync("music/artists/artist_albums", new JsonObject
            {
                ["item_id"] = JsonValue.CreateStringValue(artistId),
                ["provider_instance_id_or_domain"] = JsonValue.CreateStringValue(prov)
            })).Result;
            var arr = ExtractJsonArray(res);
            var list = new List<MediaListItem>();
            if (arr != null)
            {
                foreach (var v in arr)
                {
                    if (v.ValueType == JsonValueType.Object)
                        list.Add(ParseAlbum(v.GetObject()));
                }
            }
            return list;
        }

        private MediaListItem ParseAlbum(JsonObject obj)
        {
            var id = JsonHelper.GetString(obj, "item_id");
            if (string.IsNullOrEmpty(id)) id = JsonHelper.GetString(obj, "id");
            var name = JsonHelper.GetString(obj, "name", "Unknown Album");
            string artist = "";
            var arts = JsonHelper.GetArray(obj, "artists");
            if (arts != null && arts.Count > 0 && arts[0].ValueType == JsonValueType.Object)
                artist = JsonHelper.GetString(arts[0].GetObject(), "name");
            if (string.IsNullOrEmpty(artist))
                artist = JsonHelper.GetString(JsonHelper.GetObject(obj, "artist"), "name");

            int year = JsonHelper.GetInt(obj, "year", 0);
            var prov = ExtractProvider(obj);
            var uri = JsonHelper.GetString(obj, "uri");
            if (string.IsNullOrEmpty(uri) && !string.IsNullOrEmpty(id))
                uri = $"{prov}://album/{id}";
            var img = JsonHelper.ExtractImageFromMedia(obj);

            return new MediaListItem
            {
                Id = id,
                Kind = "album",
                Title = name,
                Subtitle = artist,
                Detail = year > 0 ? year.ToString() : "",
                Year = year,
                Provider = prov,
                ProviderIcons = ExtractProviderIcons(obj),
                Uri = uri,
                ImageUrl = img,
                ResolvedImageUrl = ResolveImageUrl(img)
            };
        }

        private MediaListItem ParseTrack(JsonObject obj)
        {
            var id = JsonHelper.GetString(obj, "item_id");
            if (string.IsNullOrEmpty(id)) id = JsonHelper.GetString(obj, "id");
            var name = JsonHelper.GetString(obj, "name", "Unknown Track");
            string artist = "";
            var arts = JsonHelper.GetArray(obj, "artists");
            if (arts != null && arts.Count > 0 && arts[0].ValueType == JsonValueType.Object)
                artist = JsonHelper.GetString(arts[0].GetObject(), "name");
            var alb = JsonHelper.GetString(JsonHelper.GetObject(obj, "album"), "name");
            int dur = JsonHelper.GetInt(obj, "duration", 0);
            int tn = JsonHelper.GetInt(obj, "track_number", 1);
            var prov = ExtractProvider(obj);
            var uri = JsonHelper.GetString(obj, "uri");
            if (string.IsNullOrEmpty(uri) && !string.IsNullOrEmpty(id))
                uri = $"{prov}://track/{id}";
            var img = JsonHelper.ExtractImageFromMedia(obj);

            return new MediaListItem
            {
                Id = id,
                Kind = "track",
                Title = name,
                Subtitle = !string.IsNullOrEmpty(artist) ? artist : alb,
                Duration = dur,
                Detail = dur > 0 ? $"{dur / 60}:{dur % 60:D2}" : "--:--",
                TrackNumber = tn,
                Provider = prov,
                ProviderIcons = ExtractProviderIcons(obj),
                Uri = uri,
                ImageUrl = img,
                ResolvedImageUrl = ResolveImageUrl(img)
            };
        }

        private ProviderIconStore _providerIcons;
        private ProviderIconStore ProviderIcons => _providerIcons ?? (_providerIcons = new ProviderIconStore(SendCommandAsync));

        /// <summary>Logos for every provider the item maps to; they fill in as they are downloaded.</summary>
        private IList<Uri> ExtractProviderIcons(JsonObject obj)
        {
            var icons = new System.Collections.ObjectModel.ObservableCollection<Uri>();
            if (obj == null) return icons;

            var domains = new List<string>();
            var mappings = JsonHelper.GetArray(obj, "provider_mappings");
            if (mappings != null)
            {
                foreach (var m in mappings)
                    if (m.ValueType == JsonValueType.Object) domains.Add(JsonHelper.GetString(m.GetObject(), "provider_domain"));
            }
            if (domains.Count == 0) domains.Add(JsonHelper.GetString(obj, "provider"));
            ProviderIcons.Attach(icons, domains);
            return icons;
        }

        private string ExtractProvider(JsonObject obj)
        {
            var prov = JsonHelper.GetString(obj, "provider_instance_id_or_domain");
            if (string.IsNullOrEmpty(prov)) prov = JsonHelper.GetString(obj, "provider");
            if (string.IsNullOrEmpty(prov)) prov = JsonHelper.GetString(obj, "provider_domain");
            if (string.IsNullOrEmpty(prov))
            {
                var mappings = JsonHelper.GetArray(obj, "provider_mappings");
                if (mappings != null && mappings.Count > 0 && mappings[0].ValueType == JsonValueType.Object)
                {
                    var m = mappings[0].GetObject();
                    prov = JsonHelper.GetString(m, "provider_instance");
                    if (string.IsNullOrEmpty(prov)) prov = JsonHelper.GetString(m, "provider_domain");
                }
            }
            return string.IsNullOrEmpty(prov) ? "library" : prov;
        }

        private JsonArray ExtractJsonArray(JsonObject res)
        {
            if (res == null) return null;
            if (res.ContainsKey("result"))
            {
                var r = res["result"];
                if (r.ValueType == JsonValueType.Array) return r.GetArray();
                if (r.ValueType == JsonValueType.Object)
                {
                    var ro = r.GetObject();
                    return JsonHelper.GetArray(ro, "items") ?? JsonHelper.GetArray(ro, "data");
                }
            }
            return JsonHelper.GetArray(res, "items") ?? JsonHelper.GetArray(res, "data");
        }

        public string ResolveImageUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            string fullUrl = (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                ? url
                : HttpBaseUrl + (url.StartsWith("/") ? url : "/" + url);

            if (fullUrl.Contains("/imageproxy/") && fullUrl.Contains("?"))
            {
                int qIdx = fullUrl.IndexOf('?');
                fullUrl = fullUrl.Substring(0, qIdx);
            }
            if (WireGuardManager.Instance.ShouldTunnel(ServerHost) && WireGuardManager.Instance.ImageProxyPort > 0)
            {
                return $"http://127.0.0.1:{WireGuardManager.Instance.ImageProxyPort}/wgimg?u={Uri.EscapeDataString(fullUrl)}";
            }
            return fullUrl;
        }

        private void NotifyConnectionChanged(bool connected, string err)
        {
            _ = DispatchUiAsync(() => ConnectionStateChanged?.Invoke(connected, err));
        }

        private void NotifyPlayerUpdated(Player p)
        {
            if (p != null && (ActivePlayerId == null || ActivePlayerId == p.Id))
            {
                double est = p.GetEstimatedElapsed(p.IsThisDevice && SlimPlayer.Instance.IsPlaying, SlimPlayer.Instance.CurrentPositionMs);
                SlimPlayer.Instance.UpdateLockScreenMetadata(p.Title, p.Artist, p.Album, ResolveImageUrl(p.ImageUrl), p.IsPlaying, p.Duration, est);
            }
            _ = DispatchUiAsync(() => PlayerUpdated?.Invoke(p));
        }

        private void NotifyPlayersListUpdated(List<Player> list)
        {
            _ = DispatchUiAsync(() => PlayersListUpdated?.Invoke(list));
        }

        public static async Task DispatchUiAsync(Action action)
        {
            try
            {
                var dispatcher = CoreApplication.MainView?.CoreWindow?.Dispatcher;
                if (dispatcher == null)
                {
                    action();
                    return;
                }
                if (dispatcher.HasThreadAccess)
                    action();
                else
                    await dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
            }
            catch { }
        }
    }
}
