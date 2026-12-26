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
- **Play on the phone**: the phone registers as a Squeezebox-style player (Slimproto), with FLAC (the default), uncompressed PCM, MP3 or AAC streams, lock-screen artwork and the system media controls.
- **Hi-res audio**: the player accepts up to 192 kHz, so 24-bit / 96 kHz files arrive at their own rate. The now-playing screen shows each track's real format (from Music Assistant), whether it reaches this device unchanged or converted, and the output device with the format it is receiving.
- **USB DAC format** (interop-unlocked phones): in settings, and optionally as a prompt while a track plays, set a USB DAC's output format to the track's own bit depth and sample rate. The change applies without unplugging the DAC.
- **Exclusive output on a PC**: where Windows allows it, FLAC goes to the sound device untouched at the file's own format, bypassing the system mixer. Windows 10 Mobile does not allow exclusive mode.
- **Library and search** across albums, artists, songs and playlists, with the logo of the provider each item comes from (needs Music Assistant 2.10 or newer).
- **Cover flow** when the phone is held in landscape; on a PC, a button in the albums search bar switches it on and off.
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

### On a Windows PC

1. Download `MAFlow_<version>_x64.zip` from the [releases page](../../releases) and unpack it.
2. Right-click `Add-AppDevPackage.ps1` → **Run with PowerShell** and accept the administrator prompt. It trusts the bundled certificate, installs the dependencies and installs the app.
3. MAFlow appears in the Start menu. To use exclusive output, choose FLAC as the output codec and turn on **Exclusive audio output** in settings.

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

A desktop (x64) release package is built with
`MSBuild MAFlow.csproj /t:Restore;Rebuild /p:Configuration=Release;Platform=x64;AppxPackageDir=AppPackages\`.
The desktop builds are MSIL rather than .NET Native: the .NET Native x64 runtime of this toolchain does not start on current Windows. ARM keeps .NET Native.

The native registry helper behind the USB DAC format feature is built from `native/regshim.c` (see `native/build.cmd`) into `regshim.dll`, which ships only in the ARM package.

`CLAUDE.md` describes the architecture.

## Status

A personal project for a platform that is no longer supported. It works for daily use on the author's phone; other devices and other Music Assistant versions are untested.

Music Assistant is a separate project and is not affiliated with this app.

## Licence

MIT, see [LICENSE](LICENSE).
