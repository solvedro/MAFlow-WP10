# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

MAFlow is a UWP (C#/XAML) client for a [Music Assistant](https://music-assistant.io) server, targeting Windows 10 Mobile (Lumia 950 XL, ARM, build 15063–15254). It is both a remote control for MA players and a local Squeezebox-style player (Slimproto), with an optional built-in userspace WireGuard tunnel.

## Commands

The app is a legacy (non-SDK-style) UWP project and must be built with full MSBuild, not `dotnet build`. The scripts hard-code the VS 2022 BuildTools MSBuild path and the 10.0.15063 Windows SDK.

```cmd
build.cmd            :: Restore + Release|ARM (.NET Native) -> AppPackages\MAFlow_<ver>_ARM_Test\
build_x64.cmd        :: Restore + Debug|x64, quick compile check on the desktop
deploy.cmd           :: In-place update (keeps app settings; falls back to install) over USB (127.0.0.1) via WinAppDeployCmd
deploy.cmd <ip> [pin]:: Same, over the network
powershell -File release.ps1 [-Ref <tag>] [-ArmOnly] :: Release zips built from a clean worktree, so nothing git ignores (LDAC engine, firmware) ships
```

Unit tests are a separate SDK-style net9.0 xUnit project and do run with the `dotnet` CLI:

```cmd
dotnet test Tests\MAFlow.Tests.csproj
dotnet test Tests\MAFlow.Tests.csproj --filter "FullyQualifiedName~WireGuardTests"
dotnet test Tests\MAFlow.Tests.csproj --filter "FullyQualifiedName~SlimProtocolTests.<MethodName>"
```

`python scripts\test_device.py` is an on-hardware smoke check: phone attached over USB, package installed, and the MA server reachable on WebSocket (8095) and Slimproto (3483). Server address comes from `MA_HOST` / `MA_WS_PORT` / `MA_SLIM_PORT`.

### Version bumps

The version lives in `Package.appxmanifest` (`Identity Version`) and is repeated in the hard-coded appx paths in `deploy.cmd`. Change both together or deploy will install a stale package. `WinAppDeployCmd update` only works when the package version is higher than the installed one; with an equal version `deploy.cmd` falls back to `install` over the existing app. `WinAppDeployCmd` exits 0 even on failure, so the script detects errors from `0x8…` codes in its output.

## Architecture

There is no MVVM layer. Views are large code-behind pages (`Views/MainPage.xaml.cs` holds almost all UI logic) that talk directly to three singletons, created at launch in `App.OnLaunched`:

- **`MusicAssistantClient.Instance`** — the MA WebSocket JSON API (`ws://host:8095/ws`): login/token auth, request/response correlation by message id (`_pendingRequests`), server event handling, player state (`AllPlayers`, `ActivePlayer`), library browsing and parsing into `MediaListItem`, reconnect with a connection-generation counter. Raises events (`PlayerUpdated`, `ConnectionStateChanged`, …) that the pages subscribe to; use `DispatchUiAsync` to get onto the UI thread.
- **`SlimPlayer.Instance`** — makes the phone itself an MA player by speaking Slimproto (TCP 3483) to the server. On a `strm` start it picks one of three playback paths into `MediaPlayer`: a `MediaStreamSource` fed by `PcmHttpStreamer` for PCM, `HttpBufferedRandomAccessStream` for FLAC / authenticated / tunnelled streams, or a plain URI. It also owns SMTC, lock-screen artwork and the now-playing toast.
- **`WireGuardManager.Instance`** — optional in-app VPN with no OS driver. Callers ask `ShouldTunnel(host)` (enabled + host inside `AllowedIPs`) and, if true, get a `UserspaceTcpStream` from `ConnectTcpAsync` instead of opening a WinRT socket.

### The dual transport rule

Every network path exists twice: a native WinRT one (`MessageWebSocket`, `StreamSocket`, `HttpClient`) and a tunnelled one built on `System.IO.Stream` (`WgWebSocketClient`, `WgHttpClient` in `WgTransport.cs`). New network code must branch on `WireGuardManager.Instance.ShouldTunnel(host)` the same way. XAML `Image` controls cannot use the tunnel, so artwork URLs are rewritten to a loopback proxy (`http://127.0.0.1:<ImageProxyPort>/wgimg?u=…`) that `WireGuardManager` serves.

WireGuard stack layering, bottom up: `WireGuardCrypto` (BLAKE2s, X25519, ChaCha20-Poly1305, all hand-written) → `WireGuardSession` (Noise_IKpsk2 state machine, socket-free) → `WireGuardManager` (UDP socket, handshake/keepalive loop) → `UserspaceTcpStack` (minimal IPv4+TCP over the tunnel) → `WgTransport` (WebSocket and HTTP/1.1 over a stream).

### Testability split

The test project does not reference the app; it **links individual production source files** (see `Tests/MAFlow.Tests.csproj`) and compiles them for net9.0. Consequences:

- Linked files (`Models.cs`, `SlimProtocol.cs`, and everything under `Services/WireGuard/` except `WireGuardManager.cs`) must stay free of WinRT APIs. The only exceptions are `Windows.Data.Json` and `BitmapImage`/`ImageSource`, which `Tests/WinRtJsonShim.cs` re-implements — extend the shim if a linked file needs more of that surface.
- Put pure logic (protocol framing, offset maths, parsing) in the linked files and keep WinRT-bound code in `MusicAssistantClient`, `SlimPlayer`, `WireGuardManager` and the views, which are not unit-tested.
- A new source file must be added by hand to `MAFlow.csproj` (`<Compile Include>`; XAML also needs a `<Page Include>`), and to the test project if it should be tested.

### UI conventions

- Pages are plain code-behind with hard-coded colours from one neutral ramp: `#000000` page, `#111111` / `#161616` / `#1F1F1F` surfaces, `#2A2A2A` hairlines, and text `#F2F2F2` / `#A0A0A0` / `#6E6E6E`. Corners are square, spacing is on a 4px grid, font sizes are 12 / 13 / 15 / 18 plus titles, weight is normal or SemiBold.
- There is one accent, used only for the primary action, the active tab, progress and selection. It lives in `App.xaml` as `AccentBrush` plus overrides of the stock `SystemControl…Accent…` brushes, and `App.SetAccent` recolours those brush instances in place. Use `{StaticResource AccentBrush}` in XAML and `App.Accent` in code; do not hard-code the cyan.
- `App.SetAccent` must not run in the `App` constructor: application resources are not reachable there and the app dies on startup before the crash logger is attached. It runs at the top of `OnLaunched`.
- Icons are Segoe MDL2 Assets glyphs (16 / 20 / 24); no emoji in labels.
- Music provider logos on list rows are not bundled. `ProviderIconStore` asks the server which providers have icons (`providers/manifests` → `icon_images`), downloads each one on first use (`providers/icon`, an SVG data URI; Music Assistant 2.10+) and caches it under `LocalState\provider-icons`. Older servers simply show no logos.
- The now-playing artwork in portrait is sized in `LayoutNowPlaying` from the height left after `NpControlsStack`, so adding rows there shrinks the cover rather than pushing the volume slider off screen.
- A startup crash reproduces on the PC: run `build_x64.cmd`, then `Add-AppxPackage -Register bin\x64\Debug\AppxManifest.xml` and launch MAFlow from the Start menu; the Application event log names the fault.

### Platform constraints

- Target and minimum are both 10.0.15063 with `Microsoft.NETCore.UniversalWindowsPlatform` 6.0.8 (.NET Standard 2.0 era); avoid newer BCL and WinRT APIs. JSON is `Windows.Data.Json` via `JsonHelper` in `Models.cs`, not `System.Text.Json` or Newtonsoft.
- Release builds use the .NET Native toolchain, so reflection-heavy code can work in Debug and fail on the device; `Properties/Default.rd.xml` holds the runtime directives.
- Settings, credentials and the WireGuard config persist in `ApplicationData.Current.LocalSettings`. Unhandled exceptions are stored there under `last_crash`, which is the main post-mortem source on the phone.
