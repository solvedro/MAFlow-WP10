using MAFlow.Services;
using MAFlow.Views;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace MAFlow
{
    sealed partial class App : Application
    {
        public static event System.Action AppResumed;

        private static readonly Color[] AccentPalette =
        {
            Color.FromArgb(255, 89, 191, 255),  // Cyan
            Color.FromArgb(255, 222, 156, 120), // Coral
            Color.FromArgb(255, 0, 120, 215)    // Metro blue
        };

        private static readonly string[] AccentBrushKeys =
        {
            "AccentBrush", "SystemControlHighlightAccentBrush", "SystemControlForegroundAccentBrush",
            "SystemControlHighlightListAccentLowBrush", "SystemControlHighlightListAccentMediumBrush",
            "SystemControlHighlightListAccentHighBrush"
        };

        public static int AccentIndex { get; private set; }
        public static Color Accent => AccentPalette[AccentIndex];

        /// <summary>Selects and persists the accent, recolouring the shared brushes in App.xaml.</summary>
        public static void SetAccent(int index)
        {
            AccentIndex = ((index % AccentPalette.Length) + AccentPalette.Length) % AccentPalette.Length;
            Windows.Storage.ApplicationData.Current.LocalSettings.Values["accent_idx"] = AccentIndex;
            foreach (var key in AccentBrushKeys)
                ((SolidColorBrush)Current.Resources[key]).Color = Accent;
        }

        public App()
        {
            this.InitializeComponent();
            this.Suspending += OnSuspending;
            this.Resuming += OnResuming;
            this.UnhandledException += App_UnhandledException;
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                LogCrash("UnobservedTask", e.Exception);
                e.SetObserved();
            };
        }

        private void App_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            LogCrash("Unhandled", e.Exception);
        }

        public static void LogCrash(string tag, System.Exception ex)
        {
            try
            {
                string msg = $"[{tag}] {ex?.GetType().Name}: {ex?.Message}\n{ex?.StackTrace}";
                Windows.Storage.ApplicationData.Current.LocalSettings.Values["last_crash"] = msg;
            }
            catch { }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            // Application resources are not reachable from the constructor, so the saved accent is applied here.
            try { SetAccent(Windows.Storage.ApplicationData.Current.LocalSettings.Values["accent_idx"] as int? ?? 0); }
            catch (System.Exception ex) { LogCrash("SetAccent", ex); }

            try
            {
                var view = ApplicationView.GetForCurrentView();
                view.SetDesiredBoundsMode(ApplicationViewBoundsMode.UseVisible);
                view.TitleBar.BackgroundColor = Color.FromArgb(255, 10, 11, 14);
                view.TitleBar.ForegroundColor = Colors.White;
                view.TitleBar.ButtonBackgroundColor = Color.FromArgb(255, 10, 11, 14);
                view.TitleBar.ButtonForegroundColor = Colors.White;
            }
            catch { }

            Frame rootFrame = Window.Current.Content as Frame;
            if (rootFrame == null)
            {
                rootFrame = new Frame();
                Window.Current.Content = rootFrame;
            }

            if (!e.PrelaunchActivated && rootFrame.Content == null)
            {
                // Initialize client and SlimPlayer identity early
                var _ = MusicAssistantClient.Instance;
                var __ = SlimPlayer.Instance;
                rootFrame.Navigate(typeof(LoginPage), e.Arguments);
            }
            Window.Current.Activate();
        }

        private void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            deferral.Complete();
        }

        private void OnResuming(object sender, object e)
        {
            _ = MusicAssistantClient.DispatchUiAsync(() => AppResumed?.Invoke());
        }
    }
}
