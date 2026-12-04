# CursorTravel

Use one mouse and keyboard on your Windows PC, your Windows laptop and your Android phone.
Push the pointer against the edge of the screen and carry on typing on the next device.

## [Download CursorTravel.zip](https://github.com/Aladdin-Ghribi/CursorTravel/releases/latest/download/CursorTravel.zip)

Unzip and run `CursorTravel.exe`. There is nothing else to install: Windows 10 and 11 already
include what the program needs, and the Android helpers are inside the zip.

## Features

- Works over your own Wi-Fi. No Bluetooth, account or cloud service.
- Choose where each device sits: left, right, above or below.
- Laptop traffic is encrypted and authenticated with a pairing key.
- Android is controlled as a real mouse and keyboard through Wireless debugging (Android 11+).
- `Ctrl+Alt+Esc` brings control back to the main PC.

## Setup

Step-by-step instructions for each device, settings and limits are in [SETUP.txt](SETUP.txt).

## Build from source

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This compiles with the C# compiler included in Windows, runs the tests and writes
`dist\CursorTravel.zip`. The first build downloads the Android helpers from the official scrcpy
release and verifies their checksum.

Pushing a tag such as `v1.0.1` builds and publishes a new release.

## Credits

Android support uses `adb` and `scrcpy-server` from [scrcpy](https://github.com/Genymobile/scrcpy)
(Apache License 2.0). Their license is included in the download.
