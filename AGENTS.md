# AGENTS.md

This file provides guidance to coding agents working in this repository.

## Project

Battery indicator and settings tool for Pulsar wireless mice. WinUI 3 unpackaged desktop app with a tray icon; reads status and supported settings over HID.

## Build & Run

```
dotnet build .\PulsarBattery\PulsarBattery.csproj -c Debug -p:Platform=x64
dotnet test .\PulsarBattery.Device.Tests\PulsarBattery.Device.Tests.csproj -c Debug
dotnet publish .\PulsarBattery\PulsarBattery.csproj -c Release -p:Platform=x64 -p:PublishProfile=win-x64
```

Publish output: `PulsarBattery\bin\Publish\win-x64\PulsarBattery.exe` (single file, self-contained runtime + Windows App SDK). `Properties\PublishProfiles\win-x64.pubxml` is the only place for the single-file, ReadyToRun, compression and trimming settings; the csproj imports it in every x64 build. Local builds have the version `0.0.0-dev`; while an installed release runs, they only bring it to the front and exit.

`PulsarBattery.exe --background` (or `--tray`) starts without showing the window.

Protocol, catalog, checksum, DPI-codec and app-service regression tests live in `PulsarBattery.Device.Tests`. Both workflows run them before publishing. `release.yml` accepts only `vMAJOR.MINOR.PATCH` with components 0 through 65534 and rewrites both manifests through `.github/scripts/Set-ReleaseVersion.ps1`. A separate release job receives repository write permission only after the tested build succeeds; it verifies the ZIP checksum before upload. `.github/scripts/Test-ReleaseVersion.ps1` tests tag validation and manifest updates on temporary copies. `global.json` selects stable .NET 10 SDKs.

## Architecture

Three projects (`PulsarBattery.slnx`):

**`PulsarBattery.Device`**: platform-agnostic class library, HID via [HidSharp](https://github.com/IntergatedCircuits/HidSharp). `IHidBackend` (per-protocol backend), `CmouseLegacyBackend` / `X2V1Backend` / `Sonix64Backend`, `HidHelpers` (shared read/write/parse), `DeviceStatus` (immutable status record), `DeviceTarget` (the one connection a status or settings snapshot came from; it holds device paths, so never show or log them).

**`PulsarBattery`**: WinUI 3 app, x64 only. No DI container; services are instantiated directly.

**`PulsarBattery.Device.Tests`**: xUnit golden-frame, strict-parser, catalog and DPI round-trip tests, plus source-linked app-service tests for storage, settings, device images, installation helpers and the mouse settings of the view model. Backend tests run against the in-memory mice in `FakeHid.cs`; no test opens HID hardware or needs WinUI.

- `Program.cs` is the entry point (`DISABLE_XAML_GENERATED_MAIN`), so a second start ends before WinUI, settings or HID are touched. `SingleInstance` lets the newest version win: an older or equal start only opens the running window. Local builds are `0.0.0` and never replace a release. Only the owner of the mutex publishes its version, so a copy started next to a hung one publishes when it inherits the mutex. Every copy exits for a newer one only and answers any other request at once that it stays (`_stays`), so later starts do not wait for the hung owner.
- `BundleGuard` keeps the files open that .NET extracts to `%TEMP%\.net`, because temp cleaners delete them under the running app, and removes the leftovers of older versions.
- `PulsarBatteryReader`: takes its backends from `DeviceRegistry.CreateBackends()` and asks the mouse that answered last first. All readers of the app share that `MouseChoice`, so window and monitor settle on the same mouse; which one a reader may write to stays its own. Only a mouse in use (`MousePresence.InUse`) ends the search; one on the cable or out of reach is held as a fallback. A silent Sonix receiver costs 900 ms, so behind a mouse on the cable it is only asked about once a minute. An edit carries the `DeviceTarget` of the snapshot it was made from, and `ApplyDeviceSettings` refuses it once settings of another one were read: two mice of one model look the same otherwise. As soon as another target reports, `MainViewModel` drops the shown settings until those of the new one are read. All reads serialized through the static `GlobalReadLock`.
- `BatteryMonitor`: background `Task.Run` loop (5s tick). Owns its own reader and alerts only from valid answers of the current check, including a level that a receiver repeats for a mouse out of reach. A missed reading stops the alarm only at a regular check of an unlocked session, because a mouse falls asleep soon after its user locks the PC and leaves. Never touches UI. Uses `SystemEvents.SessionSwitch` to wake immediately on workstation lock/unlock and reconciles WTS session state on each 5s tick. Selects the current lock threshold after HID reads; the 10s post-lock window starts at the lock event. A missed check is repeated after one minute, a threshold of 0 turns its warning off, and another mouse that charges, sleeps or is on the cable does not withdraw a warning. Every mouse (model plus protocol model id) has its own cooldown, but all share one toast and one alarm. Timing and cooldowns use monotonic timestamps. The hidden app keeps normal process priority while EcoQoS remains enabled.
- `LowBatteryNotifier` decides what a warning shows and plays and whether it reached anybody; `NotificationHelper` is its static front for toasts and sound. Low-battery sounds play independently of the muted toast, honoring `EnableBeeps`. The default is Windows `Media/Alarm02.wav`; custom files use the same path. `AlarmSoundPlayer` owns playback lifetime and invalidates pending starts on stop/replacement/shutdown. Its `IsPlaying` is true from the request on; only `Progress` tells whether an output has confirmed the sound. `WindowsAlarmAudio` creates a one-shot `MediaPlayer` per output. Optional `PlayAlarmOnAllAudioDevices` enumerates enabled outputs for each alarm, without adding a duplicate default output; enumeration failure/timeout falls back to the default. Audio diagnostics must never interrupt playback or shutdown.
- `MainViewModel`: a *second* polling loop, on a `DispatcherTimer`, driving all UI state plus history logging. A level with `IsMouseOnline` false counts as a missed read here: it is neither logged nor shown as current. Split by topic into partial files (`.MouseSettings`, `.Preferences`, `.DeviceImage`). Manual `INotifyPropertyChanged` (not CommunityToolkit `[ObservableProperty]`).
- `AppSettingsService`: static wrapper over `AppSettings`, thread-safe via `lock (Gate)`.
- `TrayIcon`: `H.NotifyIcon.WinUI`; created in `OnLaunched` after the window exists. Left click opens the main window; right click or the menu key opens `TrayFlyoutWindow`, a borderless acrylic window with the dashboard's `BatteryRing` that hides on deactivation and follows the system (taskbar) theme, not the app theme. Size it from `AppWindow.Size - ClientSize`, never `ResizeClient`, which reserves a caption it does not have.
- `TaskbarStrip`: optional (`UseTaskbarStrip`, off by default) layered child window of Explorer's `Shell_TrayWnd`, on its own thread because it shares Explorer's input queue. Unsupported by Windows: it reports `IsAvailable`, and `TrayIcon` shows the tray icon whenever that is false. `TaskbarStripLayout` holds the tested placement rule; `TaskbarStripRenderer` draws at physical size.
- `Insights/`: pure logic behind the pages (estimates, chart series, history rows, edit queue), linked into the test project by wildcard. Keep it free of WinUI types.
- `App.MainWindow`: static, set in `OnLaunched`; required for pickers, dialogs, tray init.

Both polling loops read the device independently. That is intentional, and `GlobalReadLock` is what keeps them from colliding.

### Adding a device backend
1. Implement `IHidBackend` in `PulsarBattery.Device`.
2. Register it in `DeviceRegistry.CreateBackends()` (order = probe order until one has answered).
3. A DPI write names its stage in `DeviceSettings.DpiStage`; refuse it when another stage is active, because the button on the mouse may have switched since the last read. The Sonix write cannot name a stage, so its stage is read right before and after, and a change counts as a failure. A value only counts once two readings of value and stage in a row agree. Stages count from 1 everywhere above the backends; the 17-byte protocol stores the active one from 0, and only `Legacy17DpiCodec.DecodeActiveStage` and `EncodeActiveStage` convert. A value written to the active stage is live at once, so do not write the stage again: it would undo a press of the button.
4. Name the same `DeviceTarget` in every status and settings snapshot of one connection, and ask the `preferred` one first.

### Settings & storage
- `AppSettings` is an immutable `record`. Mutate via `AppSettingsService.Update(s => s with { ... })`.
- `AppSettings.Sanitize(settings)` clamps ranges and normalizes `Language`; must run before persisting.
- Persisted as JSON under `%LOCALAPPDATA%\PulsarBattery\` (`settings.json` via `SettingsStore`, `readings.json` via `HistoryStore`). Writes use unique temporary files, flush to disk and atomically replace the destination (`SafeFile.Replace`, one attempt, the caller handles a failure). Only reads and the deletions of a clear wait while another program holds the file (`SafeFile.ReadAsync`, about two seconds). **Not** `ApplicationData.Current.LocalSettings`, because the app is unpackaged.
- `HistoryStore` validates, deduplicates and retains at most 12,000 readings. Every save rewrites the whole file, so `SaveInterval` grows with the history; `LogSchedule` decides when a routine reading is recorded. It recovers from `readings.json.bak` without replacing a healthy backup with a corrupt primary. `history.json` belongs to releases up to 0.5.4, which cut it to 500 readings: it is read and merged, never written. A readings file or backup that is damaged or that the app has no permission to read is moved to `*.unread` instead of being replaced; nothing reads it again. Clearing history renames every file to `*.cleared` first (`*.unread` included), then writes the empty file, then deletes the renamed ones. If a step fails, the clear is undone and `MainViewModel` saves the visible history again. Every load and save first finishes an interrupted clear, or undoes it if `readings.json` is missing. While another program still locks a file that the load could not read, saving and clearing fail before they change anything. History CSV export includes all retained readings and escapes spreadsheet formula prefixes.
- `SelfInstallService` copies the exe to `%LOCALAPPDATA%\Programs\PulsarBattery\PulsarBattery.exe`, whatever the download is called, unless a newer version, or one that cannot be opened, is installed there (`DescribeDowngrade`), writes `Pulsar Battery.lnk` to the Start menu and relaunches with `--cleanup-source-exe`. The shortcut and the process share `AppUserModelId`, otherwise a pinned entry and the open window become two taskbar buttons. `StartupRegistrationService` writes the `HKCU\...\CurrentVersion\Run` value with `--background`; the start state lives only in the registry.
- A newer copy started outside the install folder opens the settings page once and offers the update (`IsUpdateForInstalledCopy`). Releases up to 0.5.4 know no exit request, so `EndOutdatedCopies` ends them at start and once more a minute later. They also installed themselves under the name of the download, such as `PulsarBattery (1).exe`: only the startup entry tells that name, and `IsRenamedInstallation` must prove the file by folder, product and version before anything replaces it.

### JSON serialization
Trimming is off, because WinUI and HidSharp are not verified with it. To keep it possible, **all** serialization must go through the source-generated contexts in `Tools/JsonContext.cs` (`SettingsJsonContext`, `CompactJsonContext`). Adding a new serialized type means adding a `[JsonSerializable]` attribute there. Reflection-based `JsonSerializer` overloads would break a trimmed build at runtime.

### Localization
- The **English string is the key**. `Loc.T("Retry")` looks it up and falls back to the key itself.
- Translations live in `Strings\en-US.json` / `Strings\de-DE.json`, embedded as resources (`PulsarBattery.Strings.<locale>.json`). New user-facing text must be added to *both* files.
- In XAML use `Controls\TranslatedTextBlock` (its `Text` is translated on set, and mirrored to `AutomationProperties.Name`); in code-behind use `Loc.T`.
- Adding a locale: add the file, its `EmbeddedResource` entry in the csproj, and the locale to `LocalizationService.SupportedLocales`. `LocalizationService.Initialize` runs after settings load so a saved `Language` override wins; null follows the system UI culture.

### Page layout conventions
Every page uses the same shell (History puts it into the header of its `ListView`, which scrolls): `ScrollViewer` → `Grid Padding="32,24,32,32"` → `StackPanel Spacing="24" MaxWidth="1000"` → sections of `StackPanel Spacing="4"` headed by a `BodyStrongTextBlockStyle` `TranslatedTextBlock`. Settings rows are CommunityToolkit `SettingsCard` / `SettingsExpander` (`CommunityToolkit.WinUI.Controls.SettingsControls` is the only toolkit package). Card `Header`/`Description` are set from `ApplyLocalization()`, not XAML. Colors are always `{ThemeResource}`; shared brushes and styles live in `App.xaml`.

Two spacing traps, both hit in production and both documented inline where they apply:
- **Page titles carry `Margin="0,0,0,-8"`.** `TitleTextBlockStyle` puts a 28px font in a 36px line height, so ~8px of slack sits below the glyphs and a `Spacing="24"` panel optically reads ~33px under the title but ~25px between sections. The negative margin cancels it. Do not remove it. Dashboard and Mouse have a second line under the title instead.
- **A closed `InfoBar` still consumes `StackPanel.Spacing`.** `IsOpen="False"` collapses the template to 0px but leaves `Visibility="Visible"`, so the parent still allots a full gap. Bind `Visibility` to the same flag as `IsOpen`, as on `SettingsPage.StartupInfoBar`.

`SettingsPage.xaml` holds the page-local `SettingsNumberBoxStyle`. It must stay unbased: WindowsAppSDK ships no `DefaultNumberBoxStyle` key.

### Motion
- Everything that moves asks `Motion.IsEnabled` (Windows "Animation effects"). `Tween` eases one number, `Motion.FadeInWhenShown` fades content that appears. Motion answers an action or shows a state change; nothing moves on a routine poll.
- **Never set `Opacity` from a `VisualState` setter on an element with an `OpacityTransition`**: WinUI does not take the value back when the state ends. Set it in code.
- **`OpacityTransition` and `RenderTransform` on the same element throw at load.** Put the transform on an inner element.
- `NavigationView.PaneDisplayMode` is set once after the first layout. Setting it on every resize steals the focus.
- A value set in code overrides an active visual state setter, so do not set in code what a layout state also sets (`Grid.Column`, margins).
- A `ContentDialog` does not inherit the theme of the page: set `RequestedTheme = ActualTheme`.

### Change-handler guards
Pages are **not** cached (no `NavigationCacheMode` anywhere), so every visit reconstructs the page. `NavigationView` has `SelectionFollowsFocus="Disabled"`; keyboard focus alone must not navigate. `AppSettingsService.Update` persists on a 750 ms debounce, so programmatic control updates must not be mistaken for user edits.

The house pattern, in `SettingsPage` and `MouseSettingsPage`: a `_isUpdating*` latch **initialised to `true`**, cleared at the end of `Loaded`, and **re-armed in `Unloaded`**; every handler early-returns while it is set. A constructor-scoped guard is not enough, because WinUI raises `SelectionChanged` / `Toggled` both when a control is templated and again when the page is torn down.

Consequences worth keeping:
- Populate selection state in `Loaded`, not the constructor. `ViewModel` (`DataContext as MainViewModel`) is null in the constructor and only resolves by `Loading`. `ApplyLocalization()` is the exception and stays in the constructor so cards are not blank through first layout.
- Never persist from a null or untagged selection. `LanguageComboBox` items are declared in XAML and the "Auto" item carries `Tag="auto"`, a UI-only sentinel mapping to a null `AppSettings.Language`; a null `Tag` made "user picked Auto" indistinguishable from "fired with no selection" and wiped the saved language.
- `StartWithWindowsToggle` has **no** `IsOn` binding. A `Mode=OneWay` x:Bind pushes on load and raises `Toggled`, re-entering the autostart install flow. `IsOn` is only set through the latched `ApplyStartWithWindowsToggleState`. The one exception is the update offer at the end of `Loaded`: it sets `IsOn` without the latch, so that `Toggled` opens the install dialog.
- Settings and mouse inputs use guarded synchronization and explicit handlers. Keep guards active during capability, range and value updates; reject non-finite numeric input and gate mouse edits on write capability. A running read or write disables nothing: `SettingEdits` queues edits, and the page shows them until the mouse confirms or refuses them.
- A mouse edit belongs to the `DeviceTarget` and, for DPI, the stage that were on screen when the user began to choose. When either changes, a drag, typed text or an open list is discarded (`DiscardInput`), and edits waiting for another target become a notice without a retry button. A newer edit of the same setting and stage makes an older one and its failure obsolete.
- `F5` refreshes battery status, or the mouse settings while their page is open; `Ctrl+1` through `Ctrl+4` navigate to Dashboard, Mouse settings, History and Settings.

### Threading
- UI updates from background threads: `DispatcherQueue.TryEnqueue(...)`.
- HID reads: serialized by `PulsarBatteryReader.GlobalReadLock`.

### App lifecycle
- Show the window only through `MainWindow.ShowAndActivate()` (from other threads `App.ShowMainWindow()`), which restores its placement.
- `App.ExitApplication()` sets `IsExitRequested`, hides window and tray icon, cancels the monitor, stops the alarm, awaits `MainWindow.StopAsync()` for at most `ShutdownTimeout` and flushes settings before disposing resources and closing. `SingleInstance.ResponseTimeout` must stay longer than that. `MainViewModel.StopAsync()` saves the history first, finishes waiting mouse edits, then stops timers and invalidates pending UI updates. Preserve this order so shutdown cannot lose the last readings or let a late callback restart polling.

### Code style
- **No em dashes**, in code, comments, XML docs, commit messages or docs. Use a colon, a full stop, or parentheses instead.
- Do not HTML-escape inside `//` comments. `List<T>` is written literally; `&lt;` belongs only in `///` XML docs.

### Comments
**Comment only what the code cannot say, in at most two lines.**

A comment earns its place when it records *why*: a non-obvious constraint, a platform bug being worked around, a measured hardware behaviour, a decision that looks wrong until explained, or a trap that would otherwise get "cleaned up" (the negative title margin, the unbased NumberBox style, the guard latches above).

Delete on sight:
- Anything a competent developer already knows. `// ignore` on an empty catch, `// retry`, `// best-effort X`, `// fall through to Y`, `// Exact match`.
- Narration of the next statement. `// Build device info line`, `// Check if minimize to tray is enabled`.
- Section-divider banners. `<!-- Monitoring Section -->` above a header that already reads "Monitoring".
- `<exception>` docs that restate a `throw` visible three lines below, and `<param>` docs that only repeat the parameter name.

**Two lines is the cap, including XML docs.** When condensing, keep the finding and drop the narrative: state the behaviour and what the code does about it, not how it was discovered. The 9-line note on the dongle reporting 0% became two lines that still name the behaviour, the consequence (a false low-battery alert) and the exception (0% while charging is real).

Keep, whatever the length pressure: bit and frame layouts, register addresses and quirks, and anything only re-derivable with the hardware in hand. Prefer one line per `<param>` on records.

**Verification data belongs in tests, not comments.** Golden samples such as `07 07 00 47 = 400 DPI` live in `PulsarBattery.Device.Tests`; check they are covered there before removing them from a comment.

### Platform / project constraints
- x64 only (`<Platforms>x64</Platforms>`); do not add AnyCPU or x86.
- Targets `net10.0-windows10.0.22000.0` (min Windows 11 21H2). `WindowsAppSDKSelfContained` is `true`.
- The SDK picks up every `.xaml` file and everything under `Assets\` by itself; do not list them in the csproj.
- Reference the Windows App SDK component packages that are used (`Microsoft.WindowsAppSDK.WinUI`), not the `Microsoft.WindowsAppSDK` metapackage: it adds 26 MB of AI, search and widget runtimes.
