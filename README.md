# MAFlow

A [Music Assistant](https://music-assistant.io) client for Windows 10 Mobile. It controls the players on your Music Assistant server and can also turn the phone itself into one of them.

Built and tested on a Lumia 950 XL (ARM, Windows 10 Mobile build 15063–15254).

<p>
  <img src="docs/screenshots/now-playing.png" width="200" alt="Now playing">
  <img src="docs/screenshots/albums.png" width="200" alt="Album search">
  <img src="docs/screenshots/queue.png" width="200" alt="Queue">
  <img src="docs/screenshots/settings.png" width="200" alt="Settings">
</p>
<p>
  <img src="docs/screenshots/cover-flow.png" width="410" alt="Cover flow in landscape">
  <img src="docs/screenshots/cover-flow-tracks.png" width="410" alt="Album tracks in cover flow">
</p>

## Features

- **Remote control** for any Music Assistant player: play, pause, seek, volume, shuffle, repeat, queue.
- **Play on the phone**: the phone registers as a Squeezebox-style player (Slimproto), with MP3, AAC, FLAC or uncompressed PCM streams, lock-screen artwork and the system media controls.
- **Library and search** across albums, artists, songs and playlists, with the logo of the provider each item comes from (needs Music Assistant 2.10 or newer).
- **Cover flow** when the phone is held in landscape.
- **Built-in WireGuard tunnel** for reaching a server at home from outside, without any system VPN. Paste a config or scan its QR code.
- Sign in with a username and password or with an API token.

## Install

1. On the phone, turn on **Settings → Update & security → For developers → Developer mode**.
2. Download `MAFlow_<version>_ARM.zip` from the [releases page](../../releases) and unpack it on a PC.
3. Connect the phone over USB, unlock it, and install with `WinAppDeployCmd` from the Windows 10 SDK:

   ```cmd
   WinAppDeployCmd install -file MAFlow_<version>_ARM.appx -ip 127.0.0.1 ^
     -dependency Dependencies\arm\Microsoft.NET.Native.Framework.1.7.appx ^
                 Dependencies\arm\Microsoft.NET.Native.Runtime.1.7.appx ^
                 Dependencies\arm\Microsoft.VCLibs.ARM.14.00.appx
   ```

   To upgrade an existing install and keep its settings, use `update -file MAFlow_<version>_ARM.appx -ip 127.0.0.1` instead.

4. Open MAFlow, enter the server address (`host:8095`) and sign in.

The package is signed with a self-signed development certificate, so it only installs on a phone in developer mode.

## The WireGuard tunnel

The tunnel is a userspace implementation written for this app (Noise handshake, ChaCha20-Poly1305, a minimal TCP/IP stack), because Windows 10 Mobile has no WireGuard client. It carries only MAFlow's own traffic to addresses inside the config's `AllowedIPs`. It has not been audited; treat it as a convenience for a home music server, not as a general-purpose VPN.

## Build

Requirements: Visual Studio 2022 Build Tools with the UWP workload and the Windows 10 SDK 10.0.15063.

The project is signed with `MAFlow_Dev.pfx`, which is not in the repository. Create your own self-signed code-signing certificate with the subject `CN=solvedro` and save it under that name in the project root (in Visual Studio: open `Package.appxmanifest` → Packaging → Choose Certificate → Create).

```cmd
build.cmd                 :: Release|ARM package into AppPackages\
build_x64.cmd             :: Debug|x64, quick compile check on the desktop
deploy.cmd                :: update or install on a phone attached over USB
dotnet test Tests\MAFlow.Tests.csproj
```

`CLAUDE.md` describes the architecture.

## Status

A personal project for a platform that is no longer supported. It works for daily use on the author's phone; other devices and other Music Assistant versions are untested.

Music Assistant is a separate project and is not affiliated with this app.

## Licence

MIT, see [LICENSE](LICENSE).
