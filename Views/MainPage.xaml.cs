using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MAFlow.Models;
using MAFlow.Services;
using MAFlow.Services.WireGuard;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Navigation;

namespace MAFlow.Views
{
    public sealed partial class MainPage : Page
    {
        private readonly MusicAssistantClient _client = MusicAssistantClient.Instance;
        private DispatcherTimer _ticker;
        private CancellationTokenSource _searchCts;
        private int _loadGeneration;

        private string _currentTab = "albums";
        private string _lastLibraryTab = "albums";
        private string _detailMode = ""; // album, playlist, artist
        private MediaListItem _detailTarget;

        private bool _isUserSeeking;
        private bool _isUserAdjustingVolume;
        private bool _suppressSliderEvents;
        private int _currentDurationSec;
        private int _currentElapsedSec;
        private string _currentRepeatMode = "off";
        private bool _currentShuffle;
        private string _lastArtUrl = "";
        private string _lastTrackTitle = "";
        private string _lastTrackUri = "";
        private DateTime _lastAppliedTrackResetUtc = DateTime.MinValue;
        private DateTime _lastWindowActivatedSyncUtc = DateTime.MinValue;

        private const int CoverFlowPoolCount = 9;
        private List<MediaListItem> _cfAlbums = new List<MediaListItem>();
        private CoverFlowSlot[] _cfPool;
        private double _cfScrollOffset;
        private double _cfTargetOffset;
        private int _cfSelectedIndex;
        private bool _cfAnimating;
        private bool _cfShowSearch;
        private bool _cfIsImmersive;
        // On a desktop PC cover flow is a manual toggle and never takes over the window; on a phone it
        // follows landscape orientation and goes full-screen, as before.
        private static readonly bool IsDesktop = Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Desktop";
        private bool _coverFlowOn;
        private double _cfFlipProgress;
        private double _cfFlipTarget;
        private bool _cfFlipAnimating;
        private MediaListItem _cfFlippedAlbum;
        private Storyboard _cfActiveFlipSb;

        private sealed class CoverFlowSlot
        {
            public Grid Root;
            public Border ArtBorder;
            public Image MainImg;
            public Image ReflectImg;
            public Border ReflectHost;
            public PlaneProjection Projection;
            public CompositeTransform Transform;
            public int BoundAlbumIndex = -1;
        }

        public MainPage()
        {
            this.InitializeComponent();
            AudioOutput.Changed += () => { var ignored = MusicAssistantClient.DispatchUiAsync(UpdateOutputBadge); };
            AudioOutput.Start();
            var allowed = Services.Audio.ExclusiveOutput.CheckAllowedAsync();
            SlimPlayer.Instance.ExclusiveChanged += () => { var ignored = MusicAssistantClient.DispatchUiAsync(UpdateOutputBadge); };
            SlimPlayer.Instance.StreamFormatKnown += () => { var ignored = MusicAssistantClient.DispatchUiAsync(() => { RefreshCodecLine(); MaybePromptDacFormat(); UpdateHiresButton(_client.ActivePlayer); }); };
            WireSliderGestures();
            NpControlsStack.SizeChanged += (s, e) => LayoutNowPlaying();

            ApplyAccentColor();
        }

        private void WireSliderGestures()
        {
            SliderSeek.AddHandler(PointerPressedEvent, new PointerEventHandler((s, e) => { _isUserSeeking = true; }), true);
            SliderSeek.AddHandler(PointerReleasedEvent, new PointerEventHandler((s, e) => CommitSeek()), true);
            SliderSeek.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((s, e) => CommitSeek()), true);

            SliderVolume.AddHandler(PointerPressedEvent, new PointerEventHandler((s, e) => { _isUserAdjustingVolume = true; }), true);
            SliderVolume.AddHandler(PointerReleasedEvent, new PointerEventHandler((s, e) => CommitVolume()), true);
            SliderVolume.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((s, e) => CommitVolume()), true);
        }

        private void CommitSeek()
        {
            if (!_isUserSeeking) return;
            _isUserSeeking = false;
            int pos = (int)Math.Round(SliderSeek.Value);
            _currentElapsedSec = pos;
            SlimPlayer.Instance.SetExplicitSeekOffset(pos);
            _client.Seek(pos);
        }

        private void CommitVolume()
        {
            if (!_isUserAdjustingVolume) return;
            _isUserAdjustingVolume = false;
            int vol = (int)Math.Round(SliderVolume.Value);
            _client.SetVolume(vol);
        }

        private void SliderSeek_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_suppressSliderEvents) return;
            if (_isUserSeeking)
            {
                int pos = (int)Math.Round(e.NewValue);
                if (TvNpElapsed != null) TvNpElapsed.Text = FormatTime(pos);
                int rem = Math.Max(0, _currentDurationSec - pos);
                if (TvNpRemaining != null) TvNpRemaining.Text = "-" + FormatTime(rem);
            }
        }

        private void SliderVolume_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_suppressSliderEvents) return;
            int vol = (int)Math.Round(e.NewValue);
            if (TvVolPercent != null) TvVolPercent.Text = $"{vol}%";
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            _client.ConnectionStateChanged += Client_ConnectionStateChanged;
            _client.PlayerUpdated += Client_PlayerUpdated;
            _client.PlayersListUpdated += Client_PlayersListUpdated;
            App.AppResumed += App_AppResumed;
            Window.Current.Activated += CurrentWindow_Activated;

            try
            {
                var navMgr = SystemNavigationManager.GetForCurrentView();
                navMgr.BackRequested += OnBackRequested;
            }
            catch { }

            UpdateConnectionDot(_client.IsConnected);

            if (!_client.IsConnected && _client.IsLoggedIn)
                await _client.ConnectWithSavedSessionAsync();
            else if (_client.IsConnected)
                await _client.FetchPlayersAsync();

            if (_client.ActivePlayer != null)
                UpdateNowPlayingUI(_client.ActivePlayer);

            SwitchTab("now_playing");
            _ = LoadTabAsync("albums", "");

            _ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _ticker.Tick += Ticker_Tick;
            _ticker.Start();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _ticker?.Stop();
            _client.ConnectionStateChanged -= Client_ConnectionStateChanged;
            _client.PlayerUpdated -= Client_PlayerUpdated;
            _client.PlayersListUpdated -= Client_PlayersListUpdated;
            App.AppResumed -= App_AppResumed;
            Window.Current.Activated -= CurrentWindow_Activated;
            try
            {
                SystemNavigationManager.GetForCurrentView().BackRequested -= OnBackRequested;
            }
            catch { }
        }

        private void App_AppResumed()
        {
            _ = _client.RefreshOnAppResumeAsync();
        }

        private void CurrentWindow_Activated(object sender, WindowActivatedEventArgs e)
        {
            if (e.WindowActivationState == CoreWindowActivationState.Deactivated) return;
            if ((DateTime.UtcNow - _lastWindowActivatedSyncUtc).TotalSeconds < 2.0) return;
            _lastWindowActivatedSyncUtc = DateTime.UtcNow;
            if (_client.ActivePlayer != null)
                UpdateNowPlayingUI(_client.ActivePlayer);
            _ = _client.RefreshOnAppResumeAsync();
        }

        private void OnBackRequested(object sender, BackRequestedEventArgs e)
        {
            if (SettingsQrScanner.Visibility == Visibility.Visible)
            {
                _ = SettingsQrScanner.StopAsync();
                e.Handled = true;
                return;
            }
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                SettingsOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
                return;
            }
            if (SpeakerPickerOverlay.Visibility == Visibility.Visible)
            {
                SpeakerPickerOverlay.Visibility = Visibility.Collapsed;
                e.Handled = true;
                return;
            }
            if (DetailOverlay.Visibility == Visibility.Visible)
            {
                DetailOverlay.Visibility = Visibility.Collapsed;
                UpdateLibraryPresentationMode();
                e.Handled = true;
                return;
            }
            if (_cfFlipProgress > 0.01 || _cfFlipTarget > 0.01)
            {
                CloseCoverFlowFlip();
                e.Handled = true;
                return;
            }
            if (_currentTab == "now_playing")
            {
                SwitchTab(_lastLibraryTab);
                e.Handled = true;
                return;
            }
            if (_cfShowSearch)
            {
                _cfShowSearch = false;
                UpdateLibraryPresentationMode();
                e.Handled = true;
                return;
            }
            if (_cfIsImmersive)
            {
                SwitchTab("now_playing");
                e.Handled = true;
            }
        }

        private void Ticker_Tick(object sender, object e)
        {
            var player = _client.ActivePlayer;
            if (player == null || !player.IsPlaying || _isUserSeeking) return;

            if (_currentDurationSec <= 0 && player.Duration > 0)
            {
                _currentDurationSec = (int)player.Duration;
                SliderSeek.Maximum = _currentDurationSec;
                PbMini.Maximum = _currentDurationSec;
            }

            int actualElapsed = (player.IsThisDevice && SlimPlayer.Instance.IsPlaying)
                ? SlimPlayer.Instance.CurrentPositionMs / 1000
                : (int)player.GetEstimatedElapsed(player.IsThisDevice && SlimPlayer.Instance.IsPlaying, SlimPlayer.Instance.CurrentPositionMs);

            if (actualElapsed >= 0)
                _currentElapsedSec = _currentDurationSec > 0 ? Math.Min(actualElapsed, _currentDurationSec) : actualElapsed;

            _suppressSliderEvents = true;
            if (_currentDurationSec <= 0 && _currentElapsedSec >= SliderSeek.Maximum)
            {
                int dynMax = Math.Max(300, _currentElapsedSec + 60);
                SliderSeek.Maximum = dynMax;
                PbMini.Maximum = dynMax;
            }
            SliderSeek.Value = Math.Min(_currentElapsedSec, SliderSeek.Maximum);
            PbMini.Value = Math.Min(_currentElapsedSec, PbMini.Maximum);
            _suppressSliderEvents = false;

            TvNpElapsed.Text = FormatTime(_currentElapsedSec);
            TvNpRemaining.Text = _currentDurationSec > 0
                ? "-" + FormatTime(Math.Max(0, _currentDurationSec - _currentElapsedSec))
                : "--:--";
        }

        private void Client_ConnectionStateChanged(bool connected, string err)
        {
            UpdateConnectionDot(connected);
        }

        private void Client_PlayerUpdated(Player player)
        {
            if (_client.ActivePlayerId == null || _client.ActivePlayerId == player.Id)
                UpdateNowPlayingUI(player);

            if (SpeakerPickerOverlay.Visibility == Visibility.Visible)
                RefreshSpeakerPickerList();
        }

        private void Client_PlayersListUpdated(List<Player> list)
        {
            if (_client.ActivePlayer != null)
                UpdateNowPlayingUI(_client.ActivePlayer);

            if (SpeakerPickerOverlay.Visibility == Visibility.Visible)
                RefreshSpeakerPickerList();
        }

        private void UpdateConnectionDot(bool connected)
        {
            StatusDot.Fill = new SolidColorBrush(connected
                ? Color.FromArgb(255, 76, 195, 138)
                : Color.FromArgb(255, 229, 72, 77));
        }

        private bool _showOutput;

        /// <summary>The line under the track details: the output device and its format, when this phone is playing.</summary>
        private void UpdateOutputBadge()
        {
            var slim = SlimPlayer.Instance;
            if (_showOutput && slim.IsExclusive && slim.ExclusiveToLdac && slim.ExclusiveFormat.Length > 0)
            {
                // What the headphones get, as the LDAC engine reports it; until then, what is sent to it.
                string sent = slim.ExclusiveFormat.Replace("LDAC \u00B7 ", "");
                TvOutputBadge.Text = slim.ExclusiveLink.Length > 0
                    ? slim.ExclusiveLink
                    : "LDAC \u00B7 sending " + sent;
                return;
            }
            if (_showOutput && slim.IsExclusive && slim.ExclusiveFormat.Length > 0)
            {
                // Exclusive output bypasses the mixer, so the device runs at the stream's format.
                string device = AudioOutput.Text;
                int cut = device.IndexOf(" \u00B7 ", StringComparison.Ordinal);
                TvOutputBadge.Text = (cut > 0 ? device.Substring(0, cut) : device) + " \u00B7 " + slim.ExclusiveFormat + " \u00B7 exclusive";
                return;
            }
            TvOutputBadge.Text = _showOutput ? AudioOutput.Text : "";
        }

        /// <summary>
        /// The track's own format as Music Assistant reports it, and, when this device plays it, whether it
        /// arrives as it is ("original quality") or converted ("sent as MP3", "sent as FLAC 16-bit / 48 kHz").
        /// </summary>
        private string CodecLine(Player player)
        {
            if (player == null) return "";
            var source = player.SourceFormat;
            if (source == null)
                return (_client.PreferredCodec ?? "flac").ToUpperInvariant() + (player.IsThisDevice ? " · this phone" : " · remote");

            string line = source.Describe();
            if (!player.IsThisDevice) return line + " · remote";

            var slim = SlimPlayer.Instance;
            string sent = slim.StreamCodec;
            if (sent.Length == 0) return line;                              // no stream from the server yet
            if (slim.StreamLossless && slim.StreamRate <= 0) return line;   // lossless, header not read yet

            bool sameCodec = string.Equals(sent, source.Codec, StringComparison.OrdinalIgnoreCase);
            bool sameRate = slim.StreamRate <= 0 || source.SampleRate <= 0 || slim.StreamRate == source.SampleRate;
            bool sameBits = slim.StreamBits <= 0 || source.BitDepth <= 0 || source.IsLossy || slim.StreamBits == source.BitDepth;
            if (sameCodec && sameRate && sameBits) return line + " · original quality";

            string detail = "";
            if (slim.StreamLossless && slim.StreamRate > 0)
                detail = " " + (slim.StreamBits > 0 ? slim.StreamBits + "-bit / " : "") + AudioFormatInfo.RateText(slim.StreamRate);
            return line + " · sent as " + sent + detail;
        }

        private void RefreshCodecLine()
        {
            var active = _client.ActivePlayer;
            if (active != null) TvCodecBadge.Text = CodecLine(active);
        }

        private void UpdateNowPlayingUI(Player player)
        {
            if (player == null) return;

            bool hadPreviousTrack = !string.IsNullOrEmpty(_lastTrackTitle) || !string.IsNullOrEmpty(_lastTrackUri);
            bool isNewTrack = (!string.IsNullOrEmpty(player.Title) && player.Title != _lastTrackTitle) ||
                              (!string.IsNullOrEmpty(player.Uri) && player.Uri != _lastTrackUri);
            bool forcedSkipReset = player.ElapsedTime == 0.0 &&
                                   _client.LastTrackChangeUtc > _lastAppliedTrackResetUtc &&
                                   (DateTime.UtcNow - _client.LastTrackChangeUtc).TotalSeconds < 3.0;

            int incomingDur = (int)Math.Max(0, player.Duration);
            if (incomingDur > 0 || isNewTrack || forcedSkipReset)
                _currentDurationSec = incomingDur;

            if (isNewTrack || forcedSkipReset)
            {
                _lastTrackTitle = player.Title;
                _lastTrackUri = player.Uri;
                if (forcedSkipReset) _lastAppliedTrackResetUtc = _client.LastTrackChangeUtc;

                if (forcedSkipReset || (hadPreviousTrack && player.ElapsedTime <= 3.0))
                    SlimPlayer.Instance.StreamOffsetSec = 0;
                else if (player.IsThisDevice)
                    SlimPlayer.Instance.SyncOffsetFromServerElapsed(player.GetEstimatedElapsed(false, 0), false);
            }
            else if (player.IsThisDevice && player.ElapsedTime > 1.0)
            {
                SlimPlayer.Instance.SyncOffsetFromServerElapsed(player.GetEstimatedElapsed(false, 0), false);
            }

            bool localPlaying = player.IsThisDevice && SlimPlayer.Instance.IsPlaying;
            int localPosMs = SlimPlayer.Instance.CurrentPositionMs;
            double serverElapsed = player.GetEstimatedElapsed(false, 0);

            if (forcedSkipReset)
            {
                _currentElapsedSec = 0;
            }
            else if (isNewTrack)
            {
                _currentElapsedSec = (int)Math.Max(serverElapsed, player.GetEstimatedElapsed(localPlaying, localPosMs));
            }
            else if (localPlaying)
            {
                int local = localPosMs / 1000;
                if (local > 0 || _currentElapsedSec == 0) _currentElapsedSec = local;
            }
            else if (player.IsPlaying)
            {
                int est = (int)player.GetEstimatedElapsed(localPlaying, localPosMs);
                if (est > _currentElapsedSec || Math.Abs(est - _currentElapsedSec) > 2)
                    _currentElapsedSec = est;
            }
            else
            {
                _currentElapsedSec = (int)player.GetEstimatedElapsed(localPlaying, localPosMs);
            }

            if (_currentDurationSec > 0 && _currentElapsedSec > _currentDurationSec)
                _currentElapsedSec = _currentDurationSec;

            _currentRepeatMode = player.RepeatMode ?? "off";
            _currentShuffle = player.ShuffleEnabled;

            string stateStr = player.IsPlaying ? "Playing" : (player.State.Equals("paused", StringComparison.OrdinalIgnoreCase) ? "Paused" : "Idle");
            TvHeaderSpeaker.Text = player.Name;
            TvHeaderState.Text = stateStr;

            TvNpTitle.Text = string.IsNullOrEmpty(player.Title) ? "Nothing playing" : player.Title;
            TvNpArtist.Text = string.IsNullOrEmpty(player.Artist) ? player.Name : player.Artist;
            TvNpAlbum.Text = player.Album ?? "";
            _showOutput = player.IsThisDevice;
            UpdateOutputBadge();
            TvCodecBadge.Text = CodecLine(player);
            UpdateHiresButton(player);

            IconPlayPause.Glyph = player.IsPlaying ? "\uE769" : "\uE768";
            IconMiniPlayPause.Glyph = player.IsPlaying ? "\uE769" : "\uE768";
            if (IconCfPlayPause != null) IconCfPlayPause.Glyph = player.IsPlaying ? "\uE769" : "\uE768";

            TvMiniTitle.Text = string.IsNullOrEmpty(player.Title) ? "Nothing playing" : player.Title;
            TvMiniArtist.Text = string.IsNullOrEmpty(player.Artist) ? player.Name : player.Artist;

            _suppressSliderEvents = true;
            int sliderMax = _currentDurationSec > 0
                ? _currentDurationSec
                : Math.Max(300, _currentElapsedSec + 60);
            SliderSeek.Maximum = sliderMax;
            PbMini.Maximum = sliderMax;
            if (!_isUserSeeking)
            {
                SliderSeek.Value = Math.Min(_currentElapsedSec, SliderSeek.Maximum);
                PbMini.Value = Math.Min(_currentElapsedSec, PbMini.Maximum);
                TvNpElapsed.Text = FormatTime(_currentElapsedSec);
                TvNpRemaining.Text = _currentDurationSec > 0
                    ? "-" + FormatTime(Math.Max(0, _currentDurationSec - _currentElapsedSec))
                    : "--:--";
            }
            if (!_isUserAdjustingVolume)
            {
                SliderVolume.Value = player.Volume;
                TvVolPercent.Text = $"{player.Volume}%";
            }
            _suppressSliderEvents = false;

            ApplyShuffleRepeatColors();

            string resolvedArt = _client.ResolveImageUrl(player.ImageUrl);
            if (!string.IsNullOrEmpty(resolvedArt) && resolvedArt != _lastArtUrl)
            {
                _lastArtUrl = resolvedArt;
                try
                {
                    var bmp = new BitmapImage(new Uri(resolvedArt));
                    ImgNowPlayingArt.Source = bmp;
                    ImgMiniArt.Source = bmp;
                }
                catch { }
            }
            else if (string.IsNullOrEmpty(resolvedArt) && player.State.Equals("idle", StringComparison.OrdinalIgnoreCase))
            {
                _lastArtUrl = "";
                ImgNowPlayingArt.Source = null;
                ImgMiniArt.Source = null;
            }

            SlimPlayer.Instance.UpdateLockScreenMetadata(player.Title, player.Artist, player.Album, resolvedArt, player.IsPlaying, player.Duration, _currentElapsedSec);
        }

        private void ApplyAccentColor()
        {
            UpdateNavHighlights();
            ApplyShuffleRepeatColors();
        }

        private void ApplyShuffleRepeatColors()
        {
            var accent = App.Accent;
            var inactive = Color.FromArgb(255, 160, 160, 160);
            IconShuffle.Foreground = new SolidColorBrush(_currentShuffle ? accent : inactive);
            IconRepeat.Foreground = new SolidColorBrush(_currentRepeatMode != "off" ? accent : inactive);
            IconRepeat.Glyph = _currentRepeatMode == "one" ? "\uE8ED" : "\uE8EE";
        }

        private void ToggleAccent_Click(object sender, RoutedEventArgs e)
        {
            App.SetAccent(App.AccentIndex + 1);
            ApplyAccentColor();
        }

        private void NowPlayingView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            LayoutNowPlaying();
        }

        private void LayoutNowPlaying()
        {
            double w = NowPlayingView.ActualWidth;
            double h = NowPlayingView.ActualHeight;
            if (w <= 0 || h <= 0) return;
            bool isWide = w >= 560;

            if (isWide)
            {
                NpContentGrid.MinHeight = Math.Max(0, h - 4);
                NpContentGrid.MaxWidth = 980;
                NpContentGrid.HorizontalAlignment = HorizontalAlignment.Center;
                NpContentGrid.VerticalAlignment = VerticalAlignment.Stretch;
                NpRow0.Height = new GridLength(1, GridUnitType.Star);
                NpCol0.Width = GridLength.Auto;
                NpCol1.Width = new GridLength(1, GridUnitType.Star);

                Grid.SetRow(ArtworkBorder, 0);
                Grid.SetColumn(ArtworkBorder, 0);
                Grid.SetColumnSpan(ArtworkBorder, 1);
                ArtworkBorder.VerticalAlignment = VerticalAlignment.Center;
                ArtworkBorder.Margin = new Thickness(0, 0, w >= 800 ? 32 : 20, 0);

                double artSize = Math.Min(w >= 800 ? 360 : 280, Math.Max(180, h - 44));
                ArtworkBox.Width = artSize;
                ArtworkBox.Height = artSize;

                Grid.SetRow(NpControlsStack, 0);
                Grid.SetColumn(NpControlsStack, 1);
                Grid.SetColumnSpan(NpControlsStack, 1);
                NpControlsStack.VerticalAlignment = VerticalAlignment.Center;

                TvNpTitle.HorizontalAlignment = HorizontalAlignment.Left;
                TvNpTitle.TextAlignment = TextAlignment.Left;
                TvNpTitle.FontSize = w >= 800 ? 24 : 20;
                TvNpArtist.HorizontalAlignment = HorizontalAlignment.Left;
                TvNpArtist.TextAlignment = TextAlignment.Left;
                TvNpArtist.FontSize = w >= 800 ? 18 : 15;
                TvNpAlbum.HorizontalAlignment = HorizontalAlignment.Left;
                TvNpAlbum.TextAlignment = TextAlignment.Left;
                TvCodecBadge.HorizontalAlignment = HorizontalAlignment.Left;
                TvCodecBadge.TextAlignment = TextAlignment.Left;
            }
            else
            {
                NpContentGrid.MinHeight = 0;
                NpContentGrid.MaxWidth = double.PositiveInfinity;
                NpContentGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
                NpContentGrid.VerticalAlignment = VerticalAlignment.Top;
                NpRow0.Height = GridLength.Auto;
                NpCol0.Width = new GridLength(1, GridUnitType.Star);
                NpCol1.Width = new GridLength(0);

                Grid.SetRow(ArtworkBorder, 0);
                Grid.SetColumn(ArtworkBorder, 0);
                Grid.SetColumnSpan(ArtworkBorder, 2);
                ArtworkBorder.Margin = new Thickness(0, 4, 0, 16);
                // Artwork takes what is left after the controls, so the volume row stays on screen.
                const double chrome = 24 + 20; // NpContentGrid padding + artwork margin
                double controls = NpControlsStack.ActualHeight;
                double artSize = controls > 0
                    ? Math.Max(140, Math.Min(Math.Min(w - 32, 320), h - controls - chrome))
                    : 260;
                ArtworkBox.Width = artSize;
                ArtworkBox.Height = artSize;

                Grid.SetRow(NpControlsStack, 1);
                Grid.SetColumn(NpControlsStack, 0);
                Grid.SetColumnSpan(NpControlsStack, 2);

                TvNpTitle.HorizontalAlignment = HorizontalAlignment.Center;
                TvNpTitle.TextAlignment = TextAlignment.Center;
                TvNpTitle.FontSize = 20;
                TvNpArtist.HorizontalAlignment = HorizontalAlignment.Center;
                TvNpArtist.TextAlignment = TextAlignment.Center;
                TvNpArtist.FontSize = 15;
                TvNpAlbum.HorizontalAlignment = HorizontalAlignment.Center;
                TvNpAlbum.TextAlignment = TextAlignment.Center;
                TvCodecBadge.HorizontalAlignment = HorizontalAlignment.Center;
                TvCodecBadge.TextAlignment = TextAlignment.Center;
            }
        }

        private void NavTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tag)
            {
                DetailOverlay.Visibility = Visibility.Collapsed;
                if (tag == "playing")
                {
                    SwitchTab("now_playing");
                }
                else
                {
                    _lastLibraryTab = tag;
                    SwitchTab(tag);
                    _ = LoadTabAsync(tag, TbSearch.Text?.Trim() ?? "");
                }
            }
        }

        private void SwitchTab(string tab)
        {
            _currentTab = tab;
            bool isNowPlaying = tab == "now_playing";

            NowPlayingView.Visibility = isNowPlaying ? Visibility.Visible : Visibility.Collapsed;
            LibraryView.Visibility = isNowPlaying ? Visibility.Collapsed : Visibility.Visible;
            MiniPlayerBar.Visibility = isNowPlaying ? Visibility.Collapsed : Visibility.Visible;

            bool isQueue = tab == "queue";
            SearchBarBox.Visibility = isQueue ? Visibility.Collapsed : Visibility.Visible;
            QueueHeaderBox.Visibility = isQueue ? Visibility.Visible : Visibility.Collapsed;

            switch (tab)
            {
                case "albums": TbSearch.PlaceholderText = "Search albums"; break;
                case "artists": TbSearch.PlaceholderText = "Search artists"; break;
                case "songs": TbSearch.PlaceholderText = "Search songs"; break;
                case "playlists": TbSearch.PlaceholderText = "Search playlists"; break;
            }

            UpdateNavHighlights();
            if (isNowPlaying && _client.ActivePlayer != null)
                UpdateNowPlayingUI(_client.ActivePlayer);
            UpdateLibraryPresentationMode();
        }

        private void UpdateNavHighlights()
        {
            var activeBrush = new SolidColorBrush(App.Accent);
            var mutedBrush = new SolidColorBrush(Color.FromArgb(255, 160, 160, 160));

            SetNav(NavIconPlaying, NavTxtPlaying, _currentTab == "now_playing", activeBrush, mutedBrush);
            SetNav(NavIconAlbums, NavTxtAlbums, _currentTab == "albums", activeBrush, mutedBrush);
            SetNav(NavIconArtists, NavTxtArtists, _currentTab == "artists", activeBrush, mutedBrush);
            SetNav(NavIconSongs, NavTxtSongs, _currentTab == "songs", activeBrush, mutedBrush);
            SetNav(NavIconPlaylists, NavTxtPlaylists, _currentTab == "playlists", activeBrush, mutedBrush);
            SetNav(NavIconQueue, NavTxtQueue, _currentTab == "queue", activeBrush, mutedBrush);
        }

        private static void SetNav(FontIcon icon, TextBlock txt, bool active, Brush activeBrush, Brush mutedBrush)
        {
            var b = active ? activeBrush : mutedBrush;
            icon.Foreground = b;
            txt.Foreground = b;
        }

        private async Task LoadTabAsync(string tab, string query)
        {
            int gen = ++_loadGeneration;
            PbLibrary.IsActive = true;
            PbLibrary.Visibility = Visibility.Visible;
            TvEmptyLibrary.Visibility = Visibility.Collapsed;

            Action<List<MediaListItem>> onFastLocal = (localItems) =>
            {
                _ = MusicAssistantClient.DispatchUiAsync(() =>
                {
                    if (gen != _loadGeneration) return;
                    LvMedia.ItemsSource = localItems;
                    if (tab == "albums") SetCoverFlowAlbums(localItems);
                    TvEmptyLibrary.Visibility = Visibility.Collapsed;
                });
            };

            List<MediaListItem> items;
            switch (tab)
            {
                case "albums": items = await _client.FetchAlbumsAsync(query, 100, onFastLocal); break;
                case "artists": items = await _client.FetchArtistsAsync(query, 100, onFastLocal); break;
                case "songs": items = await _client.FetchTracksAsync(query, 100, onFastLocal); break;
                case "playlists": items = await _client.FetchPlaylistsAsync(query, 100, onFastLocal); break;
                case "queue": items = await _client.FetchQueueItemsAsync(); break;
                default: items = new List<MediaListItem>(); break;
            }

            if (gen != _loadGeneration) return;

            PbLibrary.IsActive = false;
            PbLibrary.Visibility = Visibility.Collapsed;
            LvMedia.ItemsSource = items;
            if (tab == "albums")
                SetCoverFlowAlbums(items);

            if (items == null || items.Count == 0)
            {
                TvEmptyLibrary.Text = !string.IsNullOrEmpty(_client.LastError)
                    ? $"Search error: {_client.LastError}"
                    : (tab == "queue" ? "The queue is empty" : "Nothing found");
                TvEmptyLibrary.Visibility = Visibility.Visible;
            }
            else
            {
                TvEmptyLibrary.Visibility = Visibility.Collapsed;
            }
            UpdateLibraryPresentationMode();
        }

        private void LibraryView_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateLibraryPresentationMode();
        }

        private void CoverFlowStage_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (CoverFlowHost.Visibility == Visibility.Visible)
                RenderCoverFlow();
        }

        private void ToggleCoverFlow_Click(object sender, RoutedEventArgs e)
        {
            _coverFlowOn = !_coverFlowOn;
            UpdateLibraryPresentationMode();
        }

        private bool ShouldShowCoverFlow =>
            _currentTab == "albums" &&
            _cfAlbums.Count > 0 &&
            RootGrid.ActualWidth >= 520 &&
            (IsDesktop ? _coverFlowOn : RootGrid.ActualWidth > RootGrid.ActualHeight);

        private void UpdateLibraryPresentationMode()
        {
            if (CoverFlowHost == null || LvMedia == null) return;
            bool showCf = ShouldShowCoverFlow;
            bool isNowPlaying = _currentTab == "now_playing";

            CoverFlowHost.Visibility = showCf ? Visibility.Visible : Visibility.Collapsed;
            LvMedia.Visibility = showCf ? Visibility.Collapsed : Visibility.Visible;

            // Desktop keeps its chrome (so the toggle stays reachable) and never goes full-screen.
            bool immersive = showCf && !IsDesktop && DetailOverlay.Visibility != Visibility.Visible;
            if (BtnCoverFlow != null)
                BtnCoverFlow.Visibility = (IsDesktop && _currentTab == "albums" && _cfAlbums.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
            if (TopHeaderBar != null) TopHeaderBar.Visibility = immersive ? Visibility.Collapsed : Visibility.Visible;
            if (BottomNavBar != null) BottomNavBar.Visibility = immersive ? Visibility.Collapsed : Visibility.Visible;
            if (MiniPlayerBar != null) MiniPlayerBar.Visibility = (isNowPlaying || immersive) ? Visibility.Collapsed : Visibility.Visible;
            if (LibrarySearchHeader != null)
            {
                bool showSearchRow = (_currentTab != "queue") && (!immersive || _cfShowSearch);
                LibrarySearchHeader.Visibility = showSearchRow ? Visibility.Visible : Visibility.Collapsed;
            }

            if (immersive != _cfIsImmersive)
            {
                _cfIsImmersive = immersive;
                try
                {
                    var view = ApplicationView.GetForCurrentView();
                    if (immersive) view.TryEnterFullScreenMode();
                    else view.ExitFullScreenMode();
                }
                catch { }
            }

            if (showCf)
            {
                EnsureCoverFlowPool();
                RenderCoverFlow();
            }
        }

        private void SetCoverFlowAlbums(List<MediaListItem> items)
        {
            _cfAlbums = items ?? new List<MediaListItem>();
            if (_cfAlbums.Count == 0)
            {
                _cfSelectedIndex = 0;
                _cfScrollOffset = 0;
                _cfTargetOffset = 0;
            }
            else if (_cfSelectedIndex >= _cfAlbums.Count)
            {
                _cfSelectedIndex = 0;
                _cfScrollOffset = 0;
                _cfTargetOffset = 0;
            }
            if (_cfPool != null)
            {
                foreach (var s in _cfPool) s.BoundAlbumIndex = -1;
            }
            UpdateLibraryPresentationMode();
        }

        private void EnsureCoverFlowPool()
        {
            if (_cfPool != null) return;
            _cfPool = new CoverFlowSlot[CoverFlowPoolCount];
            var reflectBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            reflectBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(165, 0, 0, 0), Offset = 0.0 });
            reflectBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 0, 0, 0), Offset = 0.90 });

            for (int i = 0; i < CoverFlowPoolCount; i++)
            {
                var slot = new CoverFlowSlot();
                slot.Projection = new PlaneProjection { CenterOfRotationX = 0.5, CenterOfRotationY = 0.5 };
                slot.Transform = new CompositeTransform();

                slot.Root = new Grid
                {
                    Projection = slot.Projection,
                    RenderTransform = slot.Transform,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    Visibility = Visibility.Collapsed
                };
                slot.Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                slot.Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var inner = new Grid();
                inner.Children.Add(new FontIcon
                {
                    Glyph = "\uE93C",
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 36,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 58, 58, 58)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
                slot.MainImg = new Image { Stretch = Stretch.UniformToFill };
                inner.Children.Add(slot.MainImg);

                slot.ArtBorder = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 22, 22, 22)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Child = inner
                };
                Grid.SetRow(slot.ArtBorder, 0);
                slot.Root.Children.Add(slot.ArtBorder);

                slot.ReflectImg = new Image
                {
                    Stretch = Stretch.UniformToFill,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform { ScaleY = -1 }
                };
                var reflectGrid = new Grid();
                reflectGrid.Children.Add(slot.ReflectImg);
                reflectGrid.Children.Add(new Windows.UI.Xaml.Shapes.Rectangle { Fill = reflectBrush });

                slot.ReflectHost = new Border
                {
                    Clip = new RectangleGeometry(),
                    Margin = new Thickness(0, 2, 0, 0),
                    Child = reflectGrid
                };
                Grid.SetRow(slot.ReflectHost, 1);
                slot.Root.Children.Add(slot.ReflectHost);

                slot.Root.Tapped += CoverFlowCard_Tapped;
                CoverFlowCanvas.Children.Add(slot.Root);
                _cfPool[i] = slot;
            }
        }

        private void RenderCoverFlow()
        {
            if (_cfPool == null || _cfAlbums.Count == 0) return;
            double stageW = CoverFlowStage.ActualWidth;
            double stageH = CoverFlowStage.ActualHeight;
            if (stageW <= 10 || stageH <= 10) return;

            double cardSize = Math.Max(140.0, Math.Min(stageH * 0.66, stageW * 0.36));
            double reflectH = Math.Round(cardSize * 0.28);
            double centerX = stageW / 2.0;
            double centerY = Math.Max(18.0, (stageH - (cardSize + reflectH * 0.65)) / 2.0 - 12.0);

            int centerIdx = (int)Math.Round(_cfScrollOffset);
            centerIdx = Math.Max(0, Math.Min(_cfAlbums.Count - 1, centerIdx));
            int half = CoverFlowPoolCount / 2;

            for (int slotIdx = 0; slotIdx < CoverFlowPoolCount; slotIdx++)
            {
                var slot = _cfPool[slotIdx];
                int albumIdx = centerIdx + (slotIdx - half);
                if (albumIdx < 0 || albumIdx >= _cfAlbums.Count)
                {
                    slot.Root.Visibility = Visibility.Collapsed;
                    slot.BoundAlbumIndex = -1;
                    continue;
                }

                double rel = albumIdx - _cfScrollOffset;
                var layout = SlimProtocol.ComputeCoverFlowCardLayout(rel, cardSize);
                if (!layout.Visible || (albumIdx == _cfSelectedIndex && _cfFlipProgress > 0.001))
                {
                    slot.Root.Visibility = Visibility.Collapsed;
                    continue;
                }

                var album = _cfAlbums[albumIdx];
                slot.Root.Visibility = Visibility.Visible;
                slot.Root.Tag = albumIdx;
                slot.ArtBorder.Width = cardSize;
                slot.ArtBorder.Height = cardSize;
                slot.ReflectHost.Width = cardSize;
                slot.ReflectHost.Height = reflectH;
                if (slot.ReflectHost.Clip is RectangleGeometry clipRect)
                    clipRect.Rect = new Rect(0, 0, cardSize, reflectH);

                if (slot.BoundAlbumIndex != albumIdx)
                {
                    slot.BoundAlbumIndex = albumIdx;
                    string artUrl = album.ResolvedImageUrl;
                    if (!string.IsNullOrEmpty(artUrl))
                    {
                        var bmp = new BitmapImage(new Uri(artUrl)) { DecodePixelWidth = 480 };
                        slot.MainImg.Source = bmp;
                        slot.ReflectImg.Source = bmp;
                    }
                    else
                    {
                        slot.MainImg.Source = null;
                        slot.ReflectImg.Source = null;
                    }
                }

                Canvas.SetLeft(slot.Root, centerX - cardSize / 2.0);
                Canvas.SetTop(slot.Root, centerY);
                Canvas.SetZIndex(slot.Root, layout.ZIndex);

                slot.Projection.RotationY = layout.RotationY;
                slot.Projection.GlobalOffsetZ = layout.ZOffset;
                slot.Transform.TranslateX = layout.TranslateX;
                slot.Transform.ScaleX = layout.Scale;
                slot.Transform.ScaleY = layout.Scale;
                slot.Root.Opacity = layout.Opacity;
            }

            _cfSelectedIndex = centerIdx;
            var current = _cfAlbums[centerIdx];
            TvCfTitle.Text = current.Title ?? "Album";
            TvCfSubtitle.Text = current.Subtitle ?? "";
            TvCfCounter.Text = $"{centerIdx + 1} / {_cfAlbums.Count}";
        }

        private void AnimateCoverFlowTo(int targetIdx)
        {
            if (_cfAlbums.Count == 0) return;
            targetIdx = Math.Max(0, Math.Min(_cfAlbums.Count - 1, targetIdx));
            _cfTargetOffset = targetIdx;
            if (!_cfAnimating)
            {
                _cfAnimating = true;
                CompositionTarget.Rendering += CoverFlowAnimation_Tick;
            }
        }

        private void CoverFlowAnimation_Tick(object sender, object e)
        {
            double diff = _cfTargetOffset - _cfScrollOffset;
            if (Math.Abs(diff) < 0.006)
            {
                _cfScrollOffset = _cfTargetOffset;
                _cfAnimating = false;
                CompositionTarget.Rendering -= CoverFlowAnimation_Tick;
                RenderCoverFlow();
                return;
            }
            _cfScrollOffset += diff * 0.24;
            RenderCoverFlow();
        }

        private void CoverFlowStage_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            if (_cfAlbums.Count == 0 || _cfFlipProgress > 0.01 || _cfFlipTarget > 0.01) return;
            if (_cfAnimating)
            {
                _cfAnimating = false;
                CompositionTarget.Rendering -= CoverFlowAnimation_Tick;
            }
            double stepPx = Math.Max(75.0, CoverFlowStage.ActualHeight * 0.35);
            _cfScrollOffset = Math.Max(0.0, Math.Min(_cfAlbums.Count - 1, _cfScrollOffset - e.Delta.Translation.X / stepPx));
            RenderCoverFlow();
        }

        private void CoverFlowStage_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            if (_cfAlbums.Count == 0 || _cfFlipProgress > 0.01 || _cfFlipTarget > 0.01) return;
            double vx = e.Velocities.Linear.X;
            int target = (int)Math.Round(_cfScrollOffset);
            if (vx > 0.45) target = (int)Math.Floor(_cfScrollOffset);
            else if (vx < -0.45) target = (int)Math.Ceiling(_cfScrollOffset);
            AnimateCoverFlowTo(target);
        }

        private void CoverFlowStage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            int delta = e.GetCurrentPoint(CoverFlowStage).Properties.MouseWheelDelta;
            if (delta != 0)
            {
                AnimateCoverFlowTo(_cfSelectedIndex + (delta > 0 ? -1 : 1));
                e.Handled = true;
            }
        }

        private async void CoverFlowCard_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (sender is Grid g && g.Tag is int idx && idx >= 0 && idx < _cfAlbums.Count)
            {
                if (idx == _cfSelectedIndex)
                    await OpenCoverFlowFlipAsync(_cfAlbums[idx]);
                else
                    AnimateCoverFlowTo(idx);
            }
        }

        private void CoverFlowExit_Click(object sender, RoutedEventArgs e)
        {
            _cfShowSearch = false;
            CloseCoverFlowFlip();
            SwitchTab("now_playing");
        }

        private void CoverFlowToggleSearch_Click(object sender, RoutedEventArgs e)
        {
            _cfShowSearch = !_cfShowSearch;
            UpdateLibraryPresentationMode();
            if (_cfShowSearch)
                TbSearch.Focus(FocusState.Programmatic);
        }

        private async void CoverFlowPlay_Click(object sender, RoutedEventArgs e)
        {
            if (_cfSelectedIndex >= 0 && _cfSelectedIndex < _cfAlbums.Count)
            {
                var album = _cfAlbums[_cfSelectedIndex];
                if (!string.IsNullOrEmpty(album.Uri))
                    await _client.PlayMediaAsync(album.Uri);
            }
        }

        private async void CoverFlowOpen_Click(object sender, RoutedEventArgs e)
        {
            if (_cfSelectedIndex >= 0 && _cfSelectedIndex < _cfAlbums.Count)
                await OpenCoverFlowFlipAsync(_cfAlbums[_cfSelectedIndex]);
        }

        private async Task OpenCoverFlowFlipAsync(MediaListItem album)
        {
            if (album == null) return;
            double stageW = CoverFlowStage.ActualWidth;
            double stageH = CoverFlowStage.ActualHeight;
            if (stageW <= 10 || stageH <= 10) return;

            _cfFlippedAlbum = album;

            TvCfFlipTitle.Text = album.Title ?? "Album";
            TvCfFlipSubtitle.Text = string.IsNullOrEmpty(album.Detail) ? album.Subtitle : $"{album.Subtitle} • {album.Detail}";
            if (!string.IsNullOrEmpty(album.ResolvedImageUrl))
            {
                var bmp = new BitmapImage(new Uri(album.ResolvedImageUrl)) { DecodePixelWidth = 480 };
                ImgCfFlipFront.Source = bmp;
                ImgCfFlipMini.Source = bmp;
            }
            else
            {
                ImgCfFlipFront.Source = null;
                ImgCfFlipMini.Source = null;
            }

            LvCfTracks.ItemsSource = null;
            PbCfTracks.IsActive = true;
            PbCfTracks.Visibility = Visibility.Visible;

            double cardSize = Math.Max(140.0, Math.Min(stageH * 0.66, stageW * 0.36));
            double reflectH = Math.Round(cardSize * 0.28);
            double centerY = Math.Max(18.0, (stageH - (cardSize + reflectH * 0.65)) / 2.0 - 12.0);
            var endBounds = SlimProtocol.ComputeCoverFlowFlipFrame(1.0, cardSize, stageW, stageH);

            CfFlipCard.Width = endBounds.Width;
            CfFlipCard.Height = endBounds.Height;

            double startScaleX = cardSize / endBounds.Width;
            double startScaleY = cardSize / endBounds.Height;
            double startTransY = (centerY + cardSize / 2.0) - (stageH / 2.0);

            StopFlipStoryboard();
            _cfFlipProgress = 0.01;
            _cfFlipTarget = 1.0;
            _cfFlipAnimating = true;

            CfFlipFront.Visibility = Visibility.Visible;
            CfFlipBack.Visibility = Visibility.Collapsed;
            CfFlipTransform.ScaleX = startScaleX;
            CfFlipTransform.ScaleY = startScaleY;
            CfFlipTransform.TranslateY = startTransY;
            CfFlipProjection.RotationY = 0.0;
            CfFlipBackdropRect.Opacity = 0.0;

            CfFlipOverlay.Visibility = Visibility.Visible;
            if (CfBottomHud != null) CfBottomHud.Visibility = Visibility.Collapsed;
            RenderCoverFlow();

            var tracksTask = _client.FetchAlbumTracksAsync(album.Id, album.Provider);

            // GPU Phase 1: 0 -> 90 deg while zooming halfway & dimming backdrop
            await RunFlipHalfStoryboardAsync(
                fromRotY: 0.0, toRotY: 90.0,
                fromSx: startScaleX, toSx: (startScaleX + 1.0) * 0.5,
                fromSy: startScaleY, toSy: (startScaleY + 1.0) * 0.5,
                fromTy: startTransY, toTy: startTransY * 0.5,
                fromDim: 0.0, toDim: 0.80,
                durationMs: 130,
                easeIn: true);

            if (_cfFlipTarget < 0.5 || _cfFlippedAlbum != album) return;

            CfFlipFront.Visibility = Visibility.Collapsed;
            CfFlipBack.Visibility = Visibility.Visible;
            CfFlipProjection.RotationY = -90.0;

            // GPU Phase 2: -90 -> 0 deg while finishing expansion to target card
            await RunFlipHalfStoryboardAsync(
                fromRotY: -90.0, toRotY: 0.0,
                fromSx: (startScaleX + 1.0) * 0.5, toSx: 1.0,
                fromSy: (startScaleY + 1.0) * 0.5, toSy: 1.0,
                fromTy: startTransY * 0.5, toTy: 0.0,
                fromDim: 0.80, toDim: 0.82,
                durationMs: 170,
                easeIn: false);

            _cfFlipAnimating = false;
            _cfFlipProgress = 1.0;

            var tracks = await tracksTask;
            if (_cfFlippedAlbum == album && _cfFlipTarget > 0.5)
            {
                PbCfTracks.IsActive = false;
                PbCfTracks.Visibility = Visibility.Collapsed;
                LvCfTracks.ItemsSource = tracks;
            }
        }

        private async void CloseCoverFlowFlip()
        {
            if (_cfFlipProgress <= 0.001 && _cfFlipTarget <= 0.001) return;
            _cfFlippedAlbum = null;
            _cfFlipTarget = 0.0;

            double stageW = CoverFlowStage.ActualWidth;
            double stageH = CoverFlowStage.ActualHeight;
            double cardSize = Math.Max(140.0, Math.Min(stageH * 0.66, stageW * 0.36));
            double reflectH = Math.Round(cardSize * 0.28);
            double centerY = Math.Max(18.0, (stageH - (cardSize + reflectH * 0.65)) / 2.0 - 12.0);
            double endW = Math.Max(1.0, CfFlipCard.Width);
            double endH = Math.Max(1.0, CfFlipCard.Height);
            double endScaleX = cardSize / endW;
            double endScaleY = cardSize / endH;
            double endTransY = (centerY + cardSize / 2.0) - (stageH / 2.0);

            StopFlipStoryboard();
            _cfFlipAnimating = true;

            await RunFlipHalfStoryboardAsync(
                fromRotY: CfFlipProjection.RotationY, toRotY: -90.0,
                fromSx: CfFlipTransform.ScaleX, toSx: (endScaleX + 1.0) * 0.5,
                fromSy: CfFlipTransform.ScaleY, toSy: (endScaleY + 1.0) * 0.5,
                fromTy: CfFlipTransform.TranslateY, toTy: endTransY * 0.5,
                fromDim: CfFlipBackdropRect.Opacity, toDim: 0.35,
                durationMs: 125,
                easeIn: true);

            if (_cfFlipTarget > 0.5) return;

            CfFlipBack.Visibility = Visibility.Collapsed;
            CfFlipFront.Visibility = Visibility.Visible;
            CfFlipProjection.RotationY = 90.0;

            await RunFlipHalfStoryboardAsync(
                fromRotY: 90.0, toRotY: 0.0,
                fromSx: (endScaleX + 1.0) * 0.5, toSx: endScaleX,
                fromSy: (endScaleY + 1.0) * 0.5, toSy: endScaleY,
                fromTy: endTransY * 0.5, toTy: endTransY,
                fromDim: 0.35, toDim: 0.0,
                durationMs: 155,
                easeIn: false);

            _cfFlipAnimating = false;
            _cfFlipProgress = 0.0;
            CfFlipOverlay.Visibility = Visibility.Collapsed;
            if (CfBottomHud != null) CfBottomHud.Visibility = Visibility.Visible;
            RenderCoverFlow();
        }

        private void StopFlipStoryboard()
        {
            if (_cfActiveFlipSb != null)
            {
                try { _cfActiveFlipSb.Stop(); } catch { }
                _cfActiveFlipSb = null;
            }
        }

        private Task RunFlipHalfStoryboardAsync(
            double fromRotY, double toRotY,
            double fromSx, double toSx,
            double fromSy, double toSy,
            double fromTy, double toTy,
            double fromDim, double toDim,
            int durationMs,
            bool easeIn)
        {
            var sb = new Storyboard();
            var dur = new Duration(TimeSpan.FromMilliseconds(durationMs));
            EasingFunctionBase easing = easeIn
                ? (EasingFunctionBase)new QuadraticEase { EasingMode = EasingMode.EaseIn }
                : new CubicEase { EasingMode = EasingMode.EaseOut };

            void AddAnim(DependencyObject target, string prop, double from, double to)
            {
                var anim = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = dur,
                    EasingFunction = easing,
                    EnableDependentAnimation = true
                };
                Storyboard.SetTarget(anim, target);
                Storyboard.SetTargetProperty(anim, prop);
                sb.Children.Add(anim);
            }

            AddAnim(CfFlipProjection, "RotationY", fromRotY, toRotY);
            AddAnim(CfFlipTransform, "ScaleX", fromSx, toSx);
            AddAnim(CfFlipTransform, "ScaleY", fromSy, toSy);
            AddAnim(CfFlipTransform, "TranslateY", fromTy, toTy);
            AddAnim(CfFlipBackdropRect, "Opacity", fromDim, toDim);

            var tcs = new TaskCompletionSource<bool>();
            sb.Completed += (s, e) => tcs.TrySetResult(true);
            _cfActiveFlipSb = sb;
            sb.Begin();
            return tcs.Task;
        }

        private void CfFlipBackdrop_Tapped(object sender, TappedRoutedEventArgs e)
        {
            CloseCoverFlowFlip();
        }

        private void CfFlipCard_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
        }

        private void CloseCfFlip_Click(object sender, RoutedEventArgs e)
        {
            CloseCoverFlowFlip();
        }

        private async void CoverFlowFlipShuffle_Click(object sender, RoutedEventArgs e)
        {
            if (_cfFlippedAlbum != null && !string.IsNullOrEmpty(_cfFlippedAlbum.Uri))
            {
                _client.Shuffle(true);
                await _client.PlayMediaAsync(_cfFlippedAlbum.Uri);
            }
        }

        private async void LvCfTracks_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is MediaListItem track && !string.IsNullOrEmpty(track.Uri))
                await _client.PlayMediaAsync(track.Uri);
        }

        private async void TbSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            string query = TbSearch.Text?.Trim() ?? "";
            BtnClearSearch.Visibility = string.IsNullOrEmpty(query) ? Visibility.Collapsed : Visibility.Visible;

            _searchCts?.Cancel();
            _searchCts = new CancellationTokenSource();
            var ct = _searchCts.Token;

            // If cleared, reload immediately after short pause; while typing, wait 1.1s of idle time
            int delayMs = string.IsNullOrEmpty(query) ? 250 : 1100;
            if (!string.IsNullOrEmpty(query) && query.Length < 2)
                return;

            try
            {
                await Task.Delay(delayMs, ct);
                if (!ct.IsCancellationRequested && _currentTab != "now_playing" && _currentTab != "queue")
                    await LoadTabAsync(_currentTab, query);
            }
            catch { }
        }

        private async void TbSearch_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                _searchCts?.Cancel();
                LvMedia.Focus(FocusState.Programmatic);
                if (_currentTab != "now_playing" && _currentTab != "queue")
                    await LoadTabAsync(_currentTab, TbSearch.Text?.Trim() ?? "");
            }
        }

        private async void DoSearch_Click(object sender, RoutedEventArgs e)
        {
            _searchCts?.Cancel();
            LvMedia.Focus(FocusState.Programmatic);
            if (_currentTab != "now_playing" && _currentTab != "queue")
                await LoadTabAsync(_currentTab, TbSearch.Text?.Trim() ?? "");
        }

        private void ClearSearch_Click(object sender, RoutedEventArgs e)
        {
            TbSearch.Text = "";
        }

        private async void LvMedia_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (!(e.ClickedItem is MediaListItem item)) return;

            if (item.Kind == "track")
            {
                await _client.PlayMediaAsync(item.Uri);
            }
            else if (item.Kind == "queue")
            {
                if (!string.IsNullOrEmpty(item.QueueItemId))
                    await _client.JumpToQueueItemAsync(item.QueueItemId);
                else if (!string.IsNullOrEmpty(item.Uri))
                    await _client.PlayMediaAsync(item.Uri);
            }
            else if (item.Kind == "album" || item.Kind == "playlist" || item.Kind == "artist")
            {
                await OpenDetailOverlayAsync(item);
            }
        }

        private async Task OpenDetailOverlayAsync(MediaListItem item)
        {
            _detailTarget = item;
            _detailMode = item.Kind;

            DetailOverlay.Visibility = Visibility.Visible;
            UpdateLibraryPresentationMode();
            TvDetailHeader.Text = item.Kind == "album" ? "Album" : (item.Kind == "playlist" ? "Playlist" : "Artist Discography");
            TvDetailTitle.Text = item.Title;
            TvDetailSubtitle.Text = string.IsNullOrEmpty(item.Detail) ? item.Subtitle : $"{item.Subtitle} • {item.Detail}";

            BtnDetailPlay.Visibility = item.Kind == "artist" ? Visibility.Collapsed : Visibility.Visible;
            BtnDetailShuffle.Visibility = item.Kind == "artist" ? Visibility.Collapsed : Visibility.Visible;

            if (!string.IsNullOrEmpty(item.ResolvedImageUrl))
            {
                try { ImgDetailArt.Source = new BitmapImage(new Uri(item.ResolvedImageUrl)); }
                catch { ImgDetailArt.Source = null; }
            }
            else
            {
                ImgDetailArt.Source = null;
            }

            LvDetailItems.ItemsSource = null;
            PbDetail.IsActive = true;
            PbDetail.Visibility = Visibility.Visible;

            List<MediaListItem> subItems;
            if (item.Kind == "album")
                subItems = await _client.FetchAlbumTracksAsync(item.Id, item.Provider);
            else if (item.Kind == "playlist")
                subItems = await _client.FetchPlaylistTracksAsync(item.Id, item.Provider);
            else
                subItems = await _client.FetchArtistAlbumsAsync(item.Id, item.Provider);

            PbDetail.IsActive = false;
            PbDetail.Visibility = Visibility.Collapsed;
            LvDetailItems.ItemsSource = subItems;
        }

        private void CloseDetail_Click(object sender, RoutedEventArgs e)
        {
            DetailOverlay.Visibility = Visibility.Collapsed;
            UpdateLibraryPresentationMode();
        }

        private async void DetailPlayAll_Click(object sender, RoutedEventArgs e)
        {
            if (_detailTarget != null && !string.IsNullOrEmpty(_detailTarget.Uri))
                await _client.PlayMediaAsync(_detailTarget.Uri);
        }

        private async void DetailShuffle_Click(object sender, RoutedEventArgs e)
        {
            if (_detailTarget != null && !string.IsNullOrEmpty(_detailTarget.Uri))
            {
                _client.Shuffle(true);
                await _client.PlayMediaAsync(_detailTarget.Uri);
            }
        }

        private async void LvDetailItems_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (!(e.ClickedItem is MediaListItem item)) return;
            if (item.Kind == "album")
                await OpenDetailOverlayAsync(item);
            else if (!string.IsNullOrEmpty(item.Uri))
                await _client.PlayMediaAsync(item.Uri);
        }

        private void Artwork_Tapped(object sender, TappedRoutedEventArgs e)
        {
            _lastLibraryTab = "albums";
            SwitchTab("queue");
            _ = LoadTabAsync("queue", "");
        }

        private void MiniPlayer_Tapped(object sender, TappedRoutedEventArgs e)
        {
            SwitchTab("now_playing");
        }

        private void PlayPause_Click(object sender, RoutedEventArgs e) => _client.PlayPause();
        private void Next_Click(object sender, RoutedEventArgs e) => _client.Next();
        private void Prev_Click(object sender, RoutedEventArgs e) => _client.Previous();

        private void Shuffle_Click(object sender, RoutedEventArgs e)
        {
            _currentShuffle = !_currentShuffle;
            _client.Shuffle(_currentShuffle);
            ApplyShuffleRepeatColors();
        }

        private void Repeat_Click(object sender, RoutedEventArgs e)
        {
            _currentRepeatMode = _currentRepeatMode == "off" ? "all" : (_currentRepeatMode == "all" ? "one" : "off");
            _client.Repeat(_currentRepeatMode);
            ApplyShuffleRepeatColors();
        }

        private void RefreshQueue_Click(object sender, RoutedEventArgs e) => _ = LoadTabAsync("queue", "");
        private async void ClearQueue_Click(object sender, RoutedEventArgs e)
        {
            await _client.ClearQueueAsync();
            await LoadTabAsync("queue", "");
        }

        // SPEAKER PICKER
        private async void OpenSpeakerPicker_Click(object sender, RoutedEventArgs e)
        {
            SpeakerPickerOverlay.Visibility = Visibility.Visible;
            RefreshSpeakerPickerList();
            await _client.FetchPlayersAsync();
            RefreshSpeakerPickerList();
        }

        private void RefreshSpeakerPickerList()
        {
            var sorted = _client.AllPlayers.Values
                .OrderByDescending(p => p.IsThisDevice)
                .ThenBy(p => p.Name)
                .ToList();
            LvSpeakers.ItemsSource = sorted;
            TvSpeakerMacInfo.Text = $"This phone's player ID: {SlimPlayer.Instance.PlayerId}";
        }

        private void LvSpeakers_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is Player p)
            {
                _client.SelectActivePlayer(p.Id);
                SpeakerPickerOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private void CloseSpeakerPicker_Click(object sender, RoutedEventArgs e)
        {
            SpeakerPickerOverlay.Visibility = Visibility.Collapsed;
        }

        // SETTINGS
        private void OpenSettings_Click(object sender, RoutedEventArgs e)
        {
            TbSettingsServer.Text = $"{_client.ServerHost}:{_client.ServerPort}";
            ToggleLocalPlayer.IsOn = _client.EnableLocalPlayer;
            ToggleLockScreenArt.IsOn = _client.EnableLockScreenArt;

            var wg = WireGuardManager.Instance;
            ToggleWireGuard.IsOn = wg.IsEnabled;
            TbSettingsWgConfig.Text = wg.RawConfigText ?? "";
            PanelSettingsWg.Visibility = wg.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            SetWgStatus(wg.StatusSummary, wg.IsEnabled && !wg.IsTunnelUp);
            foreach (var item in CbCodec.Items.OfType<ComboBoxItem>())
            {
                if ((item.Tag as string) == _client.PreferredCodec)
                {
                    CbCodec.SelectedItem = item;
                    break;
                }
            }
            if (CbCodec.SelectedItem == null) CbCodec.SelectedIndex = 0;

            TvSettingsDeviceName.Text = $"Device: {SlimPlayer.Instance.PlayerName}";
            TvSettingsMac.Text = $"Player ID (MAC): {SlimPlayer.Instance.PlayerId}";
            TvSettingsSlimState.Text = SlimPlayer.Instance.IsConnected
                ? $"Slimproto: connected ({_client.ServerHost}:{SlimPlayer.DefaultSlimprotoPort})"
                : "Slimproto: not connected";
            TvSettingsStreamDebug.Text = SlimPlayer.Instance.LastStreamDebug;

            // Exclusive output only where Windows lets an app take the device for itself: a PC, not a phone.
            PanelExclusive.Visibility = Services.Audio.ExclusiveOutput.Allowed ? Visibility.Visible : Visibility.Collapsed;
            ToggleExclusive.IsOn = Services.Audio.ExclusiveOutput.Enabled;
            // LDAC: the LdacCast program on a PC, the engine in this app on the phone (ARM package).
            bool desktop = Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Desktop";
            PanelLdacCast.Visibility = desktop || Services.Audio.LdacPhone.Available ? Visibility.Visible : Visibility.Collapsed;
            ToggleLdacCast.IsOn = Services.Audio.ExclusiveOutput.ToLdacCast;
            ShowLdacPhone();
            ToggleHiresCheck.IsOn = HiresCheckOn;
            UpdateDacPanel();

            SettingsOverlay.Visibility = Visibility.Visible;
        }

        private const string HiresCheckSetting = "hires_check";
        private static bool HiresCheckOn
        {
            get => ApplicationData.Current.LocalSettings.Values[HiresCheckSetting] is bool on && on;
            set => ApplicationData.Current.LocalSettings.Values[HiresCheckSetting] = value;
        }
        private bool _hiresChecking;

        /// <summary>Shown while this device is the player and the setting is on; a tap explains when there is nothing to check.</summary>
        private void UpdateHiresButton(Player player)
        {
            bool show = HiresCheckOn && player != null && player.IsThisDevice;
            BtnHiresCheck.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ToggleHiresCheck_Toggled(object sender, RoutedEventArgs e)
        {
            HiresCheckOn = ToggleHiresCheck.IsOn;
            UpdateHiresButton(_client.ActivePlayer);
        }

        private async void HiresCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_hiresChecking) return;
            var player = _client.ActivePlayer;
            var slim = SlimPlayer.Instance;
            string title = player == null || string.IsNullOrEmpty(player.Title) ? "Hi-res check" : player.Title;
            string report;
            var stream = slim.ReceivedFlac(out double atSec);
            if (player == null || !player.IsThisDevice)
                report = "The check reads the stream this device plays. Pick this device as the player first.";
            else if (stream == null)
                report = $"There is no FLAC stream on this device to read (stream: {(slim.StreamCodec.Length > 0 ? slim.StreamCodec : "none")}). " +
                         "Start the song again, or set the player's output codec to FLAC in Music Assistant.";
            else
            {
                var file = player.SourceFormat;
                _hiresChecking = true;
                TvHiresCheck.Text = "Checking…";
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try { report = await Task.Run(() => Services.Audio.HiresCheck.Check(stream, atSec, file)); }
                catch (Exception ex) { report = "The check failed: " + ex.GetType().Name + ": " + ex.Message; }
                finally { _hiresChecking = false; TvHiresCheck.Text = "Check hi-res"; }
                report += $"\nStream: {stream.Available / 1048576.0:0.0} MB received, at {atSec:0} s; took {watch.Elapsed.TotalSeconds:0.0} s.";
            }
            try
            {
                var text = new TextBlock { Text = report, TextWrapping = TextWrapping.Wrap, FontSize = 13, IsTextSelectionEnabled = true };
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = new ScrollViewer { Content = text, MaxHeight = 420 },
                    PrimaryButtonText = "Close"
                };
                await dialog.ShowAsync();
            }
            catch (Exception)
            {
                // Another dialog is open: show the report where the button is instead.
                TvOutputBadge.Text = report.Split('\n')[0];
            }
        }

        private void ToggleExclusive_Toggled(object sender, RoutedEventArgs e)
        {
            Services.Audio.ExclusiveOutput.Enabled = ToggleExclusive.IsOn;
        }

        private void ToggleLdacCast_Toggled(object sender, RoutedEventArgs e)
        {
            if (Services.Audio.ExclusiveOutput.ToLdacCast == ToggleLdacCast.IsOn) return;    // set from the stored value
            Services.Audio.ExclusiveOutput.ToLdacCast = ToggleLdacCast.IsOn;
            if (!Services.Audio.LdacPhone.Available) return;
            // Phone: power the adapter and connect to the headphones now, or switch it off (battery).
            if (ToggleLdacCast.IsOn)
            {
                string error = Services.Audio.LdacPhone.Start();
                if (error != null) TvLdacStatus.Text = error;
            }
            else Services.Audio.LdacPhone.Stop();
            ShowLdacPhone();
        }

        // ---- LDAC on the phone: the USB Bluetooth adapter, pairing, volume ----

        private DispatcherTimer _ldacTimer;

        private void ShowLdacPhone()
        {
            bool phone = Services.Audio.LdacPhone.Available;
            // the adapter, pairing and volume only matter while LDAC is on
            PanelLdacPhone.Visibility = phone && ToggleLdacCast.IsOn ? Visibility.Visible : Visibility.Collapsed;
            if (!phone) return;
            ToggleLdacCast.Header = "LDAC through a USB Bluetooth adapter";
            TvLdacCastNote.Text = "FLAC goes to your headphones as LDAC (up to 24-bit / 96 kHz) through a USB Bluetooth adapter on the hub, "
                + "instead of the phone's own sound. Applies from the next song that starts.";
            if (!ToggleLdacCast.IsOn) return;
            try
            {
                var entries = Services.Audio.BluetoothDongle.Find();
                TvLdacAdapter.Text = entries.Count == 0
                    ? "No adapter seen yet: plug in an ASUS USB-BT500 or a Broadcom BCM20702A0"
                    : string.Join("\n", entries.Select(x => x.Name + ": " + x.DriverText));
                BtnLdacWinUsb.IsEnabled = entries.Any(x => !x.OnWinUsb);
                BtnLdacBluetooth.IsEnabled = entries.Any(x => x.OnWinUsb);
            }
            catch (Exception ex)
            {
                TvLdacAdapter.Text = ex.Message;
                BtnLdacWinUsb.IsEnabled = BtnLdacBluetooth.IsEnabled = false;
            }
            SliderLdacVolume.Value = Services.Audio.LdacPhone.Volume;
            TvLdacVolume.Text = $"Volume {Services.Audio.LdacPhone.Volume}%";
            UpdateLdacStatus();
            if (_ldacTimer == null)
            {
                _ldacTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _ldacTimer.Tick += (s, e) =>
                {
                    if (SettingsOverlay.Visibility == Visibility.Visible) UpdateLdacStatus();
                    else _ldacTimer.Stop();
                };
            }
            _ldacTimer.Start();
        }

        private void UpdateLdacStatus()
        {
            string status = Services.Audio.LdacPhone.Read(out string log);
            TvLdacStatus.Text = status;
            var lines = log.TrimEnd('\n').Split('\n');
            TvLdacLog.Text = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 8)));
            UpdateLdacDevices(status);
            UpdateLdacPaired();
        }

        public sealed class LdacPairedRow
        {
            public string Address { get; set; }
            public string Title { get; set; }
            public string Detail { get; set; }
            public bool CanConnect { get; set; }
        }

        private string _ldacPairedKey = "";

        private void UpdateLdacPaired()
        {
            var paired = Services.Audio.LdacPhone.PairedDevices();
            string key = string.Join("|", paired.Select(p => p.Address + p.Name + p.Current + p.Connected));
            if (key == _ldacPairedKey) return;      // unchanged: keep the buttons steady under the finger
            _ldacPairedKey = key;
            ListLdacPaired.ItemsSource = paired.Select(p => new LdacPairedRow
            {
                Address = p.Address,
                Title = string.IsNullOrEmpty(p.Name) ? p.Address : p.Name,
                Detail = (string.IsNullOrEmpty(p.Name) ? "" : p.Address + " · ")
                    + (p.Connected ? "connected" : p.Current ? "in use, connecting" : "paired"),
                CanConnect = !p.Current,
            }).ToList();
            var visible = paired.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ListLdacPaired.Visibility = TvLdacPairedHeader.Visibility = visible;
        }

        private void LdacPairedConnect_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as Button)?.Tag is string address)) return;
            Services.Audio.LdacPhone.Connect(address);
            TvLdacStatus.Text = "connecting";
        }

        private void LdacPairedForget_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as Button)?.Tag is string address)) return;
            Services.Audio.LdacPhone.Forget(address);
            _ldacPairedKey = "";
        }

        public sealed class LdacDeviceRow
        {
            public string Address { get; set; }
            public string Title { get; set; }
            public string Detail { get; set; }
        }

        private string _ldacDeviceKey = "";

        // While searching, every device the adapter sees, headphones and speakers first.
        private void UpdateLdacDevices(string status)
        {
            bool searching = status.StartsWith("looking for", StringComparison.OrdinalIgnoreCase);
            var devices = searching ? Services.Audio.LdacPhone.Devices() : new List<Services.Audio.LdacPhone.Device>();
            // Paired devices are in the Paired list (with Connect and Unpair); the search list is for new ones.
            var paired = new HashSet<string>(Services.Audio.LdacPhone.PairedDevices().Select(p => p.Address), StringComparer.OrdinalIgnoreCase);
            devices = devices.Where(d => !paired.Contains(d.Address)).ToList();
            string key = string.Join("|", devices.Select(d => d.Address + d.Name));
            if (key == _ldacDeviceKey) return;      // unchanged: keep the list (and the tap) steady
            _ldacDeviceKey = key;
            ListLdacDevices.ItemsSource = devices.Select(d => new LdacDeviceRow
            {
                Address = d.Address,
                Title = string.IsNullOrEmpty(d.Name) ? "(no name)" : d.Name,
                Detail = d.Address + (d.Audio ? " · headphones or speaker" : ""),
            }).ToList();
            ListLdacDevices.Visibility = devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void LdacDevice_Click(object sender, ItemClickEventArgs e)
        {
            if (!(e.ClickedItem is LdacDeviceRow row)) return;
            Services.Audio.LdacPhone.Connect(row.Address, row.Title == "(no name)" ? null : row.Title);
            TvLdacStatus.Text = "connecting to " + row.Title;
            _ldacDeviceKey = "";
            ListLdacDevices.ItemsSource = null;
            ListLdacDevices.Visibility = Visibility.Collapsed;
        }

        private void LdacWinUsb_Click(object sender, RoutedEventArgs e) => SwitchLdacAdapter(true);
        private void LdacBluetooth_Click(object sender, RoutedEventArgs e) => SwitchLdacAdapter(false);

        private void SwitchLdacAdapter(bool toWinUsb)
        {
            try
            {
                if (!toWinUsb) Services.Audio.LdacPhone.Stop();
                string error = null;
                foreach (var entry in Services.Audio.BluetoothDongle.Find())
                    error = error ?? Services.Audio.BluetoothDongle.Switch(entry, toWinUsb);
                ShowLdacPhone();
                TvLdacStatus.Text = error ?? "Done. Unplug the adapter and plug it in again.";
            }
            catch (Exception ex)
            {
                TvLdacStatus.Text = ex.Message;
            }
        }

        private void LdacPair_Click(object sender, RoutedEventArgs e)
        {
            Services.Audio.LdacPhone.Pair();
            UpdateLdacStatus();
        }

        private void SliderLdacVolume_ValueChanged(object sender, Windows.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            int percent = (int)Math.Round(e.NewValue);
            if (percent == Services.Audio.LdacPhone.Volume) return;
            Services.Audio.LdacPhone.Volume = percent;
            if (TvLdacVolume != null) TvLdacVolume.Text = $"Volume {percent}%";
        }

        // ---- Hi-res DAC output format (interop-unlocked phones) ----

        private string _dacKey;
        private bool _dacChecked;
        private bool _dacCanControl;
        private string _dacPromptedTrack = "";
        private bool _dacDialogOpen;

        /// <summary>True once we know this phone lets the app write the output format (interop-unlocked).</summary>
        private bool EnsureDacControl()
        {
            string key = Services.Audio.DacFormat.CurrentOutputKey();
            if (key == null) { _dacCanControl = false; return false; }
            if (!_dacChecked || key != _dacKey)
            {
                _dacKey = key;
                _dacChecked = true;
                try { _dacCanControl = Services.Audio.DacFormat.CanControl(key); }
                catch { _dacCanControl = false; }
            }
            return _dacCanControl;
        }

        private void UpdateDacPanel()
        {
            if (!EnsureDacControl()) { PanelDacFormat.Visibility = Visibility.Collapsed; return; }
            var now = Services.Audio.DacFormat.Current(_dacKey);
            TvDacCurrent.Text = now != null ? "Output is set to " + now.Value + "." : "";
            PanelDacFormat.Visibility = Visibility.Visible;
        }

        private async void BtnDacFormat_Click(object sender, RoutedEventArgs e)
        {
            await ShowDacDialogAsync(null);
            UpdateDacPanel();
        }

        /// <summary>When the stream playing here wants a different DAC setting, offer the change (unless turned off).</summary>
        private async void MaybePromptDacFormat()
        {
            var slim = SlimPlayer.Instance;
            if (_dacDialogOpen || !Services.Audio.DacFormat.PromptEnabled || slim.IsExclusive) return;
            var active = _client.ActivePlayer;
            if (active == null || !active.IsThisDevice) return;
            string trackKey = active.Title + "|" + active.Artist + "|" + active.Album;
            if (trackKey == _dacPromptedTrack) return;
            var ideal = Services.Audio.DacFormat.IdealFor(slim.StreamRate, slim.StreamBits, slim.StreamLossless);
            if (ideal == null) return;                              // lossy, or format not known yet
            _dacPromptedTrack = trackKey;                           // ask once per track
            if (!EnsureDacControl()) return;
            var target = Services.Audio.DacFormat.Match(Services.Audio.DacFormat.Supported(_dacKey), ideal.Value);
            if (target == null) return;                             // DAC can't do this rate
            var current = Services.Audio.DacFormat.Current(_dacKey);
            if (current == null || current.Value.Equals(target.Value)) return;   // already right
            await ShowDacDialogAsync(target);
        }

        private async Task ShowDacDialogAsync(Services.Audio.DacFormat.Fmt? preselect)
        {
            if (_dacDialogOpen) return;
            string key = EnsureDacControl() ? _dacKey : null;
            if (key == null) return;
            var supported = Services.Audio.DacFormat.Supported(key);
            if (supported.Count == 0) return;
            var current = Services.Audio.DacFormat.Current(key);

            var panel = new StackPanel();
            if (preselect != null)
                panel.Children.Add(new TextBlock
                {
                    Text = "This track plays best at " + preselect.Value + ", but the output is set to " +
                           (current?.ToString() ?? "an unknown format") + ".",
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8)
                });

            var group = new List<RadioButton>();
            var choose = preselect ?? current;
            foreach (var f in supported.OrderBy(x => x.Rate).ThenBy(x => x.Bits))
            {
                var rb = new RadioButton
                {
                    Content = f.ToString() + (current != null && current.Value.Equals(f) ? "  (current)" : ""),
                    GroupName = "dacfmt",
                    IsChecked = choose != null && choose.Value.Equals(f),
                    Tag = f
                };
                group.Add(rb);
                panel.Children.Add(rb);
            }
            if (!group.Any(r => r.IsChecked == true) && group.Count > 0) group[0].IsChecked = true;

            var dontAsk = new CheckBox
            {
                Content = "Don't offer this during playback",
                IsChecked = !Services.Audio.DacFormat.PromptEnabled,
                Margin = new Thickness(0, 10, 0, 0)
            };
            panel.Children.Add(dontAsk);

            var dialog = new ContentDialog
            {
                Title = "Output format",
                Content = panel,
                PrimaryButtonText = "Apply",
                CloseButtonText = "Cancel"
            };

            _dacDialogOpen = true;
            try
            {
                var result = await dialog.ShowAsync();
                Services.Audio.DacFormat.PromptEnabled = !(dontAsk.IsChecked == true);
                if (result != ContentDialogResult.Primary) return;
                var pick = group.FirstOrDefault(r => r.IsChecked == true);
                if (pick == null) return;
                var f = (Services.Audio.DacFormat.Fmt)pick.Tag;
                int code = Services.Audio.DacFormat.SetFormat(key, f.Rate, f.Bits);
                string title, message;
                if (code != 0)
                {
                    title = "Could not change the format";
                    message = "The registry write failed (0x" + code.ToString("X8") + ").";
                }
                else
                {
                    AudioOutput.Refresh();
                    UpdateDacPanel();
                    // A fresh stream after the device goes idle re-reads the format, so restart the track.
                    bool restarted = await SlimPlayer.Instance.ReapplyFormatAsync();
                    AudioOutput.Refresh();
                    title = "Output format";
                    message = restarted
                        ? "Set to " + f + ". The track was restarted so the device switched to it."
                        : "Set to " + f + ". It takes effect the next time a track starts.";
                }
                var done = new ContentDialog { Title = title, Content = message, CloseButtonText = "OK" };
                await done.ShowAsync();
            }
            finally { _dacDialogOpen = false; }
        }

        private void CloseSettings_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
        }

        private void ToggleWireGuard_Toggled(object sender, RoutedEventArgs e)
        {
            if (PanelSettingsWg != null)
                PanelSettingsWg.Visibility = ToggleWireGuard.IsOn ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void ImportSettingsWg_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".conf");
                picker.FileTypeFilter.Add(".txt");
                picker.FileTypeFilter.Add("*");
                var file = await picker.PickSingleFileAsync();
                if (file != null)
                {
                    TbSettingsWgConfig.Text = await FileIO.ReadTextAsync(file);
                    ToggleWireGuard.IsOn = true;
                }
            }
            catch { }
        }

        private async void ScanSettingsQr_Click(object sender, RoutedEventArgs e)
        {
            await SettingsQrScanner.StartAsync();
        }

        private void SettingsQrScanner_ConfigScanned(string qrConf)
        {
            TbSettingsWgConfig.Text = qrConf;
            ToggleWireGuard.IsOn = true;
            PanelSettingsWg.Visibility = Visibility.Visible;
            SetWgStatus("QR code read. Save to connect", false);
        }

        private void SetWgStatus(string text, bool isError)
        {
            TvSettingsWgStatus.Text = text ?? "";
            TvSettingsWgStatus.Foreground = new SolidColorBrush(isError
                ? Color.FromArgb(255, 229, 72, 77)
                : Color.FromArgb(255, 160, 160, 160));
        }

        private async void RunSelfTest_Click(object sender, RoutedEventArgs e)
        {
            BtnRunSelfTest.IsEnabled = false;
            TvSettingsStreamDebug.Text = "Running diagnostics...";
            try
            {
                string report = await _client.RunLiveDiagnosticsAsync();
                TvSettingsStreamDebug.Text = report;
                TvSettingsSlimState.Text = SlimPlayer.Instance.IsConnected
                    ? $"Slimproto: connected ({_client.ServerHost}:{SlimPlayer.DefaultSlimprotoPort})"
                    : "Slimproto: not connected";
            }
            catch (Exception ex)
            {
                TvSettingsStreamDebug.Text = $"Diagnostics failed: {ex.Message}";
            }
            finally
            {
                BtnRunSelfTest.IsEnabled = true;
            }
        }

        private async void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            string codec = (CbCodec.SelectedItem as ComboBoxItem)?.Tag as string ?? "flac";
            bool enableLocal = ToggleLocalPlayer.IsOn;
            bool enableLockArt = ToggleLockScreenArt.IsOn;
            _client.SavePlayerSettings(codec, enableLocal, enableLockArt);

            bool prevWg = WireGuardManager.Instance.IsEnabled;
            string prevConf = WireGuardManager.Instance.RawConfigText ?? "";
            bool nextWg = ToggleWireGuard.IsOn;
            string nextConf = TbSettingsWgConfig.Text ?? "";
            bool wgChanged = prevWg != nextWg || !string.Equals(prevConf, nextConf, StringComparison.Ordinal);

            WireGuardManager.Instance.SaveSettings(nextWg, nextConf);
            if (nextWg && wgChanged)
            {
                SetWgStatus("Starting WireGuard tunnel...", false);
                bool up = await WireGuardManager.Instance.EnsureTunnelUpAsync();
                SetWgStatus(WireGuardManager.Instance.StatusSummary, !up);
                if (!up) return;
            }

            string rawSrv = TbSettingsServer.Text?.Trim() ?? "";
            var addr = MusicAssistantClient.ParseServerAddress(rawSrv, 8095);
            if (string.IsNullOrEmpty(addr.Host)) addr = new ServerAddress { Host = _client.ServerHost, Port = _client.ServerPort }; // blank field: keep the current server
            if (addr.Host != _client.ServerHost || addr.Port != _client.ServerPort || wgChanged)
            {
                _client.SaveCredentials(addr.Host, addr.Port, _client.Username, _client.AuthToken);
                if (enableLocal) SlimPlayer.Instance.Stop();
                await _client.ConnectWithSavedSessionAsync();
            }
            SettingsOverlay.Visibility = Visibility.Collapsed;
        }

        private void Logout_Click(object sender, RoutedEventArgs e)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            _client.Logout();
            Frame.Navigate(typeof(LoginPage));
            Frame.BackStack.Clear();
        }

        private static string FormatTime(int seconds)
        {
            if (seconds < 0) seconds = 0;
            return $"{seconds / 60}:{seconds % 60:D2}";
        }
    }
}
