# Automatic ducking

While a **trigger app** (Telegram by default) is audibly playing, for example a voice or video
message, every other app is faded down to a share of its own volume. Once the trigger has been
quiet for a moment, the volumes fade back.

Settings: **Settings → App rules → Automatic ducking**.

## How it behaves

| Step | Default | Setting |
|---|---|---|
| A trigger app's peak level stays above the threshold... | 3% | Sensitivity threshold |
| ...for at least this long (short notification sounds never duck) | 600 ms | Minimum sound length |
| Other apps fade to this share of their own volume | 20% (80% quieter) | Ducked volume |
| Fade length, down and back up | 250 ms | Fade duration |
| Volumes come back after the trigger is quiet for | 1500 ms | Restore after silence |

- **Trigger apps** and **never-duck apps** are per-app rules: open an app in *App rules* and turn
  on *Triggers ducking* or *Never duck*. The first time ducking is switched on, a Telegram trigger
  rule is added (only once, so deleting it sticks). Matching is by executable name, so
  `Telegram.exe`, `AyuGram.exe`, `Discord.exe` etc. can be added the same way.
- Apps with a *Keep muted* or *Lock* volume rule are never ducked (the rule would fight the fade).
  Muted apps, BetterTrumpet itself and the Windows system-sounds session are skipped
  (system sounds can be included).
- Only per-app session volumes are changed. Device (master) volume is never touched.
- All playback devices are covered: a trigger on any device ducks apps on every device.

## Edge cases

- **You move a slider while ducked:** your value wins. That app is left alone for the rest of the
  episode and is not "restored" over your change.
- **An app starts playing while ducked:** it is ducked too.
- **An app closes while ducked:** Windows remembers its ducked volume. Its original volume is kept
  and given back when the app reappears at that ducked level.
- **BetterTrumpet exits:** volumes are restored immediately, without a fade.
- **BetterTrumpet crashes or is killed:** the originals are kept in `ducking-state.json`
  (`%APPDATA%\BetterTrumpet`, or `config\` next to the exe in portable mode) and restored on
  the next start. An app whose volume was changed in the meantime is left alone.
- **Calls:** Windows' own communications ducking (Sound settings → Communications) also lowers apps
  during calls. With *Hold off during calls when Windows ducks* (on by default), BetterTrumpet stays
  out of the way while Windows reports an open communications stream, so the two never stack.
- **Browsers** usually have one audio session for all tabs, so the whole browser is ducked.
- Volume writes are tagged as automatic, so they never appear in the volume undo history.

## CLI

```
bt.cmd ducking on | off | toggle | status
```

See [CLI.md](CLI.md#ducking).

## Code map

Everything lives in `EarTrumpet/Ducking` (namespace `EarTrumpet.Ducking`) and reuses the existing
audio model; no new COM interfaces were added.

| File | Role |
|---|---|
| `DuckingPolicy.cs` | Defaults, limits, fade curve, exe-name normalisation. Pure. |
| `DuckingTriggerDetector.cs` | Peak samples → stable "trigger playing" (attack / gap tolerance / release). Pure. |
| `DuckingSupervisor.cs` | Which session goes to which volume, originals, user overrides, orphans, import/export of state. Pure. |
| `DuckingService.cs` | Polls `IAudioDeviceManager` sessions, reads peak meters, runs fades through `IAutomaticVolumeWrite`, persists state. |
| `DuckingStateStore.cs` | `ducking-state.json` for crash recovery. |
| `WindowsCommunicationDuckingMonitor.cs` | `IAudioSessionManager2.RegisterDuckNotification` + `UserDuckingPreference`. |

Hooks outside the folder: settings in `AppSettings.cs` (`UseDucking`, `Ducking*`, rule flags
`DuckingTrigger` / `DuckingExempt`), start/stop in `App.xaml.cs`, web settings bridge in
`UI/Views/WebSettingsWindow.xaml.cs`, React UI in `SettingsWeb/src/SettingsPages.tsx`, CLI in
`CLI/CliHandler.cs`, settings export in `DataModel/SettingsExportService.cs`, strings in
`Properties/Resources.resx` (+ `ru-RU`).

**Cost:** the poll timer runs only while ducking is on (500 ms with no trigger session, 75 ms while a
trigger app has a session) or while saved volumes still wait to be restored (1 s). The 16 ms fade
timer runs only during a fade. With ducking off and nothing to restore, there are no wakeups.

Logging goes through `Trace.WriteLine` with a `Ducking:` prefix (trigger playing / quiet, ducking /
restoring), written to the regular log in `%APPDATA%\BetterTrumpet\logs` (`config\logs` in portable mode).
