<div align="center">

<img src="docs/images/logo.png" width="96" alt="OmniTether">

# OmniTether

**Use your Android phone as speakers, a microphone, a webcam, a touchpad and a keyboard for a Windows PC.**

Free and open source. No ads, no account.

[Русский](README.md) · **English**

[![Download for Windows](https://img.shields.io/badge/Download_for_Windows-OmniTether.exe-e53935?style=for-the-badge)](https://github.com/lredi1337/OmniTether/releases/latest/download/OmniTether.exe)
&nbsp;
[![Download for Android](https://img.shields.io/badge/Download_for_Android-OmniTether.apk-e53935?style=for-the-badge)](https://github.com/lredi1337/OmniTether/releases/latest/download/OmniTether.apk)

<br>

<img src="docs/images/pc-home.png" width="760" alt="OmniTether on Windows">

</div>

> The interface is in Russian for now.

## Features

- **Speaker.** PC audio plays on the phone or on headphones connected to it, even with the screen off.
- **Microphone.** Works in Discord, OBS, Zoom and games through the free [VB-Cable](https://vb-audio.com/Cable/).
- **Camera.** A webcam up to 1080p that only films while a program on the PC is using it.
- **Mouse and keyboard.** Touchpad gestures, text input, Ctrl/Alt/Win keys, media and slide controls.
- **Any combination** of these at once, over Wi-Fi or USB tethering.
- **Private.** The phone and PC connect directly, with encryption. A new phone needs your approval.

## Getting started

1. Run `OmniTether.exe` on Windows 10 or 11 and allow the firewall rule. There is nothing to install. The program has no paid
   code signature, so Windows may warn you: choose *More info* → *Run anyway*.
2. Install `OmniTether.apk` on Android 8.0 or newer.
3. Open the app on the same Wi-Fi network, tap the PC and compare the code on both screens, or scan the QR code.
4. Tap the tile of the feature you need.

For the microphone, install VB-Cable and select **CABLE Output** in your app. For the camera, select **CamTether**.

## Limitations

- The new Teams, the Windows Camera app and programs running as administrator do not see the camera. Teams works in a browser.
- Audio and video are not synchronised when the camera and microphone are used together.
- The Windows app does not work with screen readers yet.
- There is no iPhone, macOS or Linux version.

## Development

[Build guide](docs/BUILD.md) · [Protocol](protocol/PROTOCOL.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) (in Russian)

Licensed under [GPL-3.0](LICENSE). Third-party libraries are listed in [THIRD-PARTY.md](THIRD-PARTY.md).
