# MAFlow

A [Music Assistant](https://music-assistant.io) client for Windows 10 Mobile. It controls the players on your Music Assistant server and can also turn the phone itself into one of them.

Built and tested on a Lumia 950 XL (ARM, Windows 10 Mobile build 15063–15254).

> [!WARNING]
> **Protect your hearing.** A USB DAC can be much louder than the phone's own headphone output at the same volume setting, and Bluetooth LDAC has its own volume in the app's settings, separate from the phone's volume buttons. Either can be much louder than you expect. Check the volume before you put on headphones or earphones. If you are not sure how loud they will be, the first time you play through them keep them away from your ears: start a song, set a low volume, then put them on and raise it slowly.

<p>
  <img src="docs/screenshots/now-playing.png" width="200" alt="Now playing hi-res FLAC">
  <img src="docs/screenshots/hires-check.png" width="200" alt="Hi-res stream check">
  <img src="docs/screenshots/playlist.png" width="200" alt="Hi-res playlist">
  <img src="docs/screenshots/albums.png" width="200" alt="Album search">
</p>
<p>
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
- **Hi-res check** (optional, in settings): a button on the now-playing screen that analyses the stream and tells whether the song is genuine hi-res or upsampled from CD or 48 kHz audio.
- **USB DAC format** (interop-unlocked phones): in settings, and optionally as a prompt while a track plays, set a USB DAC's output format to the track's own bit depth and sample rate. The change applies without unplugging the DAC.
- **Bluetooth LDAC**: FLAC goes to LDAC headphones at up to 24-bit / 96 kHz, through a USB Bluetooth adapter on the phone (interop-unlocked) or through the LdacCast program on a PC. Search, pairing, connect, unpair and a separate volume are in settings, and playback continues with the screen off. See [LDAC over a USB Bluetooth adapter](#ldac-over-a-usb-bluetooth-adapter).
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

## LDAC over a USB Bluetooth adapter

On an **interop-unlocked phone**, MAFlow streams FLAC as LDAC (44.1, 48 or 96 kHz, up to 24-bit) to Bluetooth headphones through an external USB Bluetooth adapter on a USB-C hub. It does not use the phone's built-in Bluetooth, which is Qualcomm's and has a closed driver and fixed codecs.

1. In settings, turn on **LDAC through a USB Bluetooth adapter** and tap **Use for LDAC**. This switches the adapter from the Bluetooth driver to WinUSB; replug it to apply. **Give back to Bluetooth** switches it back.
2. Put the headphones in pairing mode, tap **Search** and pick them from the list. Paired headphones are listed with **Connect** and **Unpair**.
3. Choose FLAC as the stream codec. Only FLAC takes this path; other codecs play through the phone as before.
4. Set the LDAC volume in the same panel. It is separate from the phone's volume buttons and starts at 50 %.

Two adapters are supported: the ASUS USB-BT500 (Realtek RTL8761BU, needs the Realtek firmware) and the Broadcom BCM20702A0 (runs from its ROM). The now-playing line shows what the headphones receive, e.g. `LDAC · 24-bit / 96 kHz · 660 kbps`. The engine (`ldaccast_phone.dll`, BTstack and libldac, built from the separate LdacCast project) and the Realtek firmware are **not in this repository or in the release packages**: BTstack's licence does not allow it, and the firmware is Realtek's. `native\build.cmd` builds both into the project when LdacCast is checked out next to it; without them the LDAC section does not appear. Adding another adapter is described in the [PlxFlow README](https://github.com/solvedro/PlxFlow-WP10#ldac-over-a-usb-bluetooth-adapter), which uses the same engine.

The headphones keep one pairing per adapter, so after pairing in another app (PlxFlow, or LdacCast on a PC) pair them again here. Only one app can use the adapter at a time.

On a **PC**, the same switch sends FLAC to the LdacCast program at `127.0.0.1:48100`, which drives the adapter there.

## The WireGuard tunnel

The tunnel is a userspace implementation written for this app (Noise handshake, ChaCha20-Poly1305, a minimal TCP/IP stack), because Windows 10 Mobile has no WireGuard client. It carries only MAFlow's own traffic to addresses inside the config's `AllowedIPs`. It has not been audited; treat it as a convenience for a home music server, not as a general-purpose VPN.

## Build

Requirements: Visual Studio 2022 Build Tools with the UWP workload and the Windows 10 SDK 10.0.15063.

The project is signed with `MAFlow_Dev.pfx`, which is not in the repository. Create your own self-signed code-signing certificate with the subject `CN=solvedro` and save it under that name in the project root (in Visual Studio: open `Package.appxmanifest` → Packaging → Choose Certificate → Create).

```cmd
build.cmd                 :: Release|ARM package into AppPackages\
build_x64.cmd             :: Debug|x64, quick compile check on the desktop
deploy.cmd                :: update or install on a phone attached over USB
powershell -File release.ps1  :: release zips (ARM and x64) from a clean copy, without the LDAC engine
dotnet test Tests\MAFlow.Tests.csproj
```

A desktop (x64) release package is built with
`MSBuild MAFlow.csproj /t:Restore;Rebuild /p:Configuration=Release;Platform=x64;AppxPackageDir=AppPackages\`.
The desktop builds are MSIL rather than .NET Native: the .NET Native x64 runtime of this toolchain does not start on current Windows. ARM keeps .NET Native.

`native\build.cmd` builds the native registry helper `regshim.dll` (from `native/regshim.c`; it switches the USB DAC format and the Bluetooth adapter's driver) and, when the LdacCast project is next to this one, the LDAC engine and firmware. They ship only in the ARM package; the engine and firmware are ignored by git.

`CLAUDE.md` describes the architecture.

## Status

A personal project for a platform that is no longer supported. It works for daily use on the author's phone; other devices and other Music Assistant versions are untested.

Music Assistant is a separate project and is not affiliated with this app.

## Licence

MIT, see [LICENSE](LICENSE).
