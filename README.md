![CursorTravel: one mouse and keyboard, three devices. Just push the edge.](assets/banner.jpg)

# CursorTravel

Use one mouse and keyboard on your Windows PC, your Windows laptop and your Android phone.
Push the pointer against the edge of the screen and carry on typing on the next device.

## [Download CursorTravel.zip](https://github.com/Aladdin-Ghribi/CursorTravel/releases/latest/download/CursorTravel.zip)

Unzip and run `CursorTravel.exe`. There is nothing else to install: Windows 10 and 11 already
include what the program needs, and the Android helpers are inside the zip.

## Features

- Works over your own Wi-Fi. No Bluetooth, account or cloud service.
- Drag each device on the desk map to where it sits: left, right, above or below.
- Copy and paste follows the pointer between the PC and the laptop.
- Hear the laptop in the headset on your main PC, as if it were plugged into the laptop.
- Laptop traffic is encrypted and authenticated with a pairing key.
- Android is controlled as a real mouse and keyboard through Wireless debugging (Android 11+).
- `Ctrl+Alt+arrow` jumps straight to the device on that side, even while a game holds the pointer.
- `Ctrl+Alt+Esc` brings control back to the main PC.

## Copy and paste

Copy on one computer, push the pointer across, and paste on the other.

- Plain and formatted text, images, files and folders, up to 100 MB (adjustable in the settings file).
- Entries that password managers mark as private are not sent.
- Works between the two Windows computers, not the phone. Switch it off in the window at any time.

## Laptop sound

Whatever plays on the laptop is heard on the main PC, mixed with the PC's own sound, and the
laptop's speakers stay quiet meanwhile. It travels over your Wi-Fi, encrypted with the pairing key,
and arrives a few hundredths of a second behind the picture. Set the volume on the PC.
`Ctrl+Alt+S` turns it on or off at any time.

## Updating

Quit CursorTravel from its icon near the clock, then replace `CursorTravel.exe` with the new one
on both computers. Your `cursortravel.ini` keeps the settings.

## Setup

Step-by-step instructions for each device, settings and limits are in [SETUP.txt](SETUP.txt).

## Build from source

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This compiles with the C# compiler included in Windows, runs the tests and writes
`dist\CursorTravel.zip`. The first build downloads the Android helpers from the official scrcpy
release and verifies their checksum.

Pushing a tag such as `v1.2.1` builds and publishes a new release.

## Credits

Android support uses `adb` and `scrcpy-server` from [scrcpy](https://github.com/Genymobile/scrcpy)
(Apache License 2.0). Their license is included in the download.
