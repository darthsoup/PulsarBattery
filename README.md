<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="PulsarBattery/Assets/LogoDark.png" />
    <img src="PulsarBattery/Assets/LogoLight.png" alt="Pulsar Battery logo" width="96" height="96" />
  </picture>
</p>

<h1 align="center">Pulsar Battery</h1>

Pulsar Battery is a small Windows app that keeps an eye on the battery of your Pulsar wireless mouse. It sits next to the clock, shows the current charge and warns you before the battery runs out. It can also change the settings of many mice, such as DPI and polling rate.

![The Pulsar Battery dashboard with the connected mouse, 62% charge, about 9 days left and the battery level of the last 7 days](screenshot.png)

## Features

- **Battery at a glance**: charge, charging state and estimated time left on the dashboard, and the percentage in the icon next to the clock. Click the icon for a quick look, double-click it for the window. Under **Settings > Battery level on the taskbar** you can add a mouse symbol with the percentage to the taskbar, or turn the percentage off.
- **Low battery warnings**: a Windows notification and an alarm sound, with a second threshold for the moment you lock Windows. Each can be turned off. You can use your own sound and play it on all audio outputs at once.
- **History**: charts of the last weeks and an export of all readings as CSV.
- **Mouse settings**: DPI stages, polling rate and more, read from the mouse and written back to it.
- Light and dark theme, English and German.

## Installation

You need Windows 11 (21H2 or newer) on an x64 PC.

1. Download `PulsarBattery-win-x64.zip` from the [latest release](https://github.com/darthsoup/PulsarBattery/releases/latest) and unpack it.
2. Run `PulsarBattery.exe`. It contains everything it needs; there is no setup program.
3. Windows may show "Windows protected your PC", because the app is not signed. Choose **More info**, then **Run anyway**. To check the download first, compare the output of `Get-FileHash PulsarBattery-win-x64.zip` in PowerShell with `SHA256SUMS.txt` from the release.

### Start with Windows

Turn on **Settings > Start with Windows**. The app then moves to `%LOCALAPPDATA%\Programs\PulsarBattery`, restarts from there, adds itself to the Start menu and runs in the background as soon as you sign in.

To update, run the new version and confirm that it replaces the installed one. If it does not ask, turn on the same switch. Your settings and history stay.

To remove the app, turn the switch off, exit the app (right-click its icon next to the clock, then **Exit**) and delete these files and folders:

- `%LOCALAPPDATA%\Programs\PulsarBattery`: the installed app
- `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Pulsar Battery.lnk`: its entry in the Start menu
- `%LOCALAPPDATA%\PulsarBattery`: your settings, history and other data
- every folder in `%TEMP%\.net` whose name starts with `PulsarBattery`: unpacked program files, about 180 MB per version

<!-- The app links to #supported-devices, so keep this heading. -->
## Supported devices

| Mice | Connection (USB ID) | Battery | Mouse settings |
|---|---|---|---|
| X2, X2A, X2F, X2H, X2N, X3, X4, X5, Xlite, eS FS1 and Feinmann F01 models known to Pulsar cMouse V1.31, including CrazyLight, TenZ, ZywOo, Susanto-X and other editions | `3710`, 50 receiver and cable IDs | Yes | Yes, tested on the X2 CrazyLight only |
| X2 V1 | `25A7:FA7C` receiver, `25A7:FA7B` cable | Yes | Yes, not tested on this mouse |
| X2 V3 eS | `3710:5403` receiver, `3710:3406` cable | Yes | Yes, tested |

- The first row follows the device list of Pulsar cMouse V1.31, so newer models may be missing.
- "Not tested" means that the commands come from Pulsar's own software but nobody has confirmed them on that model. The mouse page tells you so until you close the notice. It reads every change back and tries to restore the old value if something went wrong.
- Many editions share a receiver, so the app asks the mouse for its model instead of trusting the USB ID.
- `3710:5403` is Pulsar's 8K receiver, which is also sold for other mice such as the X3. These may work too.

Your mouse is missing, or a setting does not work? Please [open an issue](https://github.com/darthsoup/PulsarBattery/issues) and name the model and its USB ID.

## Privacy

Pulsar Battery has no account, no telemetry and no update check. Your data stays on your PC in `%LOCALAPPDATA%\PulsarBattery`:

| File or folder | Content |
|---|---|
| `settings.json`, `settings.json.bak` | Your app settings; the second file keeps settings that could not be read |
| `readings.json`, `readings.json.bak` | Battery readings with time, charging state and mouse model |
| `history.json`, `history.json.bak` | The same from version 0.5.4 and older; still read, and removed when you clear the history |
| `readings.json.unread`, `readings.json.bak.unread` | Readings that could not be read, kept instead of being overwritten, with a number if there are several; removed when you clear the history |
| `DeviceBackups` | Mouse settings as they were before the first change, on mice that support it |
| `DeviceImages` | Downloaded mouse pictures |
| `log.txt` | Only written when you start the app with `--verbose` |

The app also unpacks its own program files to `%TEMP%`. None of your data goes there.

The app makes one kind of network request: it downloads the picture of your mouse from Pulsar's shop (`www.pulsar.gg`, served by Shopify) and keeps it. Like any download, this shows the server your IP address and which picture is requested. The app sends its name and version along, nothing else. Without a connection it shows a built-in or generic picture.

## Troubleshooting

- **The mouse is not found**: move it to wake it up, check the receiver or connect the USB cable. Close other software that configures the mouse, such as Pulsar's own.
- **No warning appears**: use **Settings > Test warning**. If you hear the alarm but see nothing, turn off "Do not disturb" in Windows and allow notifications from the app.
- **The tray icon is hidden**: Windows puts new icons behind the arrow next to the clock. Drag it from there to the taskbar.
- **The mouse symbol does not appear in the taskbar**: choose **Mouse and percentage** under **Settings > Battery level on the taskbar**. If it is chosen, the text there says why the symbol is missing: no free space in the taskbar of the main monitor, or a taskbar at the left or right edge of the screen. The icon next to the clock then shows the percentage. Windows does not officially support the symbol, so an update can break it.
- **The first start is slow**: the app unpacks itself to `%TEMP%\.net` once per version.
- **Something else is wrong**: exit the app, start it with `PulsarBattery.exe --verbose` and attach `log.txt` to your issue.

### Keyboard and command line

| Input | Effect |
|---|---|
| `F5` | Refresh the battery reading, or the mouse settings on their page |
| `Ctrl+1` to `Ctrl+4` | Open the dashboard, mouse settings, history or settings |
| `--background` or `--tray` | Start without showing the window |
| `--verbose` | Write a log file |

## Build from source

You need Windows 11 and the .NET 10 SDK. In Visual Studio 2026, install the workload "WinUI application development", open `PulsarBattery.slnx` and select the platform `x64`.

```powershell
dotnet build .\PulsarBattery\PulsarBattery.csproj -c Debug -p:Platform=x64
dotnet test .\PulsarBattery.Device.Tests\PulsarBattery.Device.Tests.csproj
dotnet publish .\PulsarBattery\PulsarBattery.csproj -c Release -p:Platform=x64 -p:PublishProfile=win-x64
```

The last command writes the single-file app to `PulsarBattery\bin\Publish\win-x64\`. Only this build can start with Windows. The tests need no mouse.

Local builds have the version `0.0.0-dev`. If the installed app is running, exit it first (right-click its icon next to the clock, then **Exit**). Otherwise your build only brings that copy to the front and closes. To publish a release, push a tag such as `v1.2.3`: the release workflow tests, builds and uploads the ZIP file with its checksum. The tag needs exactly three numbers.

`H.NotifyIcon.WinUI` stays on the prerelease `2.5.0-beta.3`, because the stable `2.4.1` can ignore the first click on the tray icon after a background start. Switch back once a stable version contains [both](https://github.com/HavenDV/H.NotifyIcon/commit/1c1eea68a9127f5a3452ff9dc37b927a932edea0) [fixes](https://github.com/HavenDV/H.NotifyIcon/commit/e254c9a193e2d860693d0494a8b4bdd6b39a6d84).

## Related projects

- [pulsar-x3-python](https://github.com/jonkristian/pulsar-x3-python/) inspired this project.
- [SimplePulsarBatteryNotification](https://github.com/Elehiggle/SimplePulsarBatteryNotification) is the Python app this project is based on. It also documents how the data format of the mouse was found.
- [Bibimbap](https://github.com/amassias/Bibimbap) documents and validates the same cMouse protocol on X2 CrazyLight hardware.
- [OpenPulsar](https://github.com/Andalrick/OpenPulsar) is a Linux alternative.

## Disclaimer

Pulsar Battery is a community project. It is not affiliated with Pulsar Gaming Gears and is neither supported nor sponsored by the company.

## Contributing

Contributions are welcome. If you find a problem or have an idea, please open an issue or a pull request.

## License

MIT, see [LICENSE.md](LICENSE.md).
