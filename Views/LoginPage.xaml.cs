using System;
using MAFlow.Services;
using MAFlow.Services.WireGuard;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace MAFlow.Views
{
    public sealed partial class LoginPage : Page
    {
        private bool _isBusy;

        public LoginPage()
        {
            this.InitializeComponent();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            var client = MusicAssistantClient.Instance;
            client.StatusMessageChanged += Client_StatusMessageChanged;
            TbServer.Text = string.IsNullOrEmpty(client.ServerHost) ? "" : $"{client.ServerHost}:{client.ServerPort}";
            TbUsername.Text = client.Username ?? "";

            var wg = WireGuardManager.Instance;
            ChkUseWireGuard.IsChecked = wg.IsEnabled;
            TbLoginWgConfig.Text = wg.RawConfigText ?? "";
            PanelWireGuard.Visibility = wg.IsEnabled ? Visibility.Visible : Visibility.Collapsed;

            var vals = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            if (vals.TryGetValue("last_crash", out var crashObj) && crashObj is string crashMsg && !string.IsNullOrEmpty(crashMsg))
            {
                vals.Remove("last_crash");
                SetLoading(false, "Previous error: " + crashMsg, true);
                return;
            }

            if (client.IsLoggedIn)
            {
                _ = AttemptAutoLoginAsync();
            }
        }

        protected override async void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            MusicAssistantClient.Instance.StatusMessageChanged -= Client_StatusMessageChanged;
            await LoginQrScanner.StopAsync();
        }

        private void Client_StatusMessageChanged(string msg)
        {
            _ = MusicAssistantClient.DispatchUiAsync(() =>
            {
                if (_isBusy) TvStatus.Text = msg;
            });
        }

        private async System.Threading.Tasks.Task AttemptAutoLoginAsync()
        {
            try
            {
                SetLoading(true, "Reconnecting saved session...", false);
                var auth = await MusicAssistantClient.Instance.ConnectWithSavedSessionAsync();
                if (!_isBusy) return; // cancelled by user
                if (auth.Success)
                {
                    NavigateToMain();
                }
                else
                {
                    SetLoading(false, auth.Error ?? "Saved session expired. Please sign in.", true);
                }
            }
            catch (Exception ex)
            {
                SetLoading(false, $"Reconnect error: {ex.Message}", true);
            }
        }

        private void ChkUseToken_Changed(object sender, RoutedEventArgs e)
        {
            bool useToken = ChkUseToken.IsChecked == true;
            PanelUserPass.Visibility = useToken ? Visibility.Collapsed : Visibility.Visible;
            PanelToken.Visibility = useToken ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ChkUseWireGuard_Changed(object sender, RoutedEventArgs e)
        {
            PanelWireGuard.Visibility = ChkUseWireGuard.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void ImportLoginWg_Click(object sender, RoutedEventArgs e)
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
                    TbLoginWgConfig.Text = await FileIO.ReadTextAsync(file);
                    ChkUseWireGuard.IsChecked = true;
                }
            }
            catch { }
        }

        private async void ScanLoginQr_Click(object sender, RoutedEventArgs e)
        {
            await LoginQrScanner.StartAsync();
        }

        private void LoginQrScanner_ConfigScanned(string qrConf)
        {
            TbLoginWgConfig.Text = qrConf;
            ChkUseWireGuard.IsChecked = true;
            PanelWireGuard.Visibility = Visibility.Visible;
            SetLoading(false, "WireGuard config read from the QR code", false);
        }

        private void Input_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter && !_isBusy)
            {
                BtnConnect_Click(this, new RoutedEventArgs());
            }
        }

        private async void BtnConnect_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            string rawServer = TbServer.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(rawServer))
            {
                SetLoading(false, "Server address is required.", true);
                return;
            }

            bool useWg = ChkUseWireGuard.IsChecked == true;
            string wgConf = TbLoginWgConfig.Text ?? "";
            WireGuardManager.Instance.SaveSettings(useWg, wgConf);
            if (useWg)
            {
                if (WireGuardManager.Instance.ParsedConfig == null || !WireGuardManager.Instance.ParsedConfig.IsValid)
                {
                    SetLoading(false, WireGuardManager.Instance.ParsedConfig?.ValidationError ?? "Invalid WireGuard config.", true);
                    return;
                }
                SetLoading(true, "Starting WireGuard tunnel...", false);
                bool up = await WireGuardManager.Instance.EnsureTunnelUpAsync();
                if (!up)
                {
                    SetLoading(false, "WireGuard: " + WireGuardManager.Instance.LastError, true);
                    return;
                }
            }

            bool useToken = ChkUseToken.IsChecked == true;
            if (useToken)
            {
                string tok = TbToken.Text?.Trim() ?? "";
                if (string.IsNullOrEmpty(tok))
                {
                    SetLoading(false, "API token is required.", true);
                    return;
                }
                SetLoading(true, "Authenticating with token...", false);
                var auth = await MusicAssistantClient.Instance.ConnectWithTokenAsync(rawServer, tok);
                if (auth.Success) NavigateToMain();
                else SetLoading(false, auth.Error ?? "Token authentication failed.", true);
            }
            else
            {
                string user = TbUsername.Text?.Trim() ?? "";
                string pass = TbPassword.Password ?? "";
                if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
                {
                    SetLoading(false, "Username and password are required.", true);
                    return;
                }
                SetLoading(true, "Connecting to Music Assistant...", false);
                var auth = await MusicAssistantClient.Instance.LoginAsync(rawServer, user, pass);
                if (auth.Success) NavigateToMain();
                else SetLoading(false, auth.Error ?? "Invalid credentials or unreachable server.", true);
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            MusicAssistantClient.Instance.Logout();
            SetLoading(false, "Session cleared. Please sign in.", false);
        }

        private void NavigateToMain()
        {
            Frame.Navigate(typeof(MainPage));
            Frame.BackStack.Clear();
        }

        private void SetLoading(bool loading, string text, bool isError)
        {
            _isBusy = loading;
            BtnConnect.IsEnabled = !loading;
            BtnCancel.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            PbConnecting.IsActive = loading && !isError;
            PbConnecting.Visibility = (loading && !isError) ? Visibility.Visible : Visibility.Collapsed;
            PanelStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            TvStatus.Text = text ?? "";
            TvStatus.Foreground = new SolidColorBrush(isError
                ? Color.FromArgb(255, 229, 72, 77)
                : Color.FromArgb(255, 160, 160, 160));
        }
    }
}
