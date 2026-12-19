# DAMN — Don't Alter My Noise (you, Windows)

**AI disclosure: This line is the only line written by a human**

Something keeps changing your microphone level. Windows makes every new device you plug in the default without asking.
DAMN watches your audio settings, puts them back when something else changes them, and logs **who probably did it**.

- One portable `damn.exe` (~85 KB). No installer, no admin rights, nothing else to install. Windows 10 and 11.
- Lives in the tray (red **D**). Double-click it for the live log.

<img src="docs/screenshots/tray_contextmenu.png" alt="DAMN tray menu listing microphones (locked) and speakers (log only)" width="420">

## Download

Grab `damn.exe` from the [Releases](../../releases) page and run it. Windows SmartScreen will warn about an unsigned
app the first time: **More info → Run anyway**.

## What it does

| Watches | Default behaviour |
|---|---|
| Microphone level and mute | **Locked**: changes not made by you are reverted within milliseconds |
| Speaker / headphone level and mute | **Logged only** (you change these all the time). Lock per device in the tray menu |
| Default device (playback and recording, all three Windows roles) | Switched back when something else changes it |
| Devices being plugged in / removed | Logged; your preferred default is restored when it comes back |

**Windows offers no way to block a change before it happens**, so DAMN reacts right after it: it undoes it, then asks
or notifies. That can cause a brief blip.

### How DAMN tells your changes from everyone else's

Windows doesn't say who changed a setting. DAMN treats a change as yours when:

- the Sound control panel, the volume mixer or Windows Settings was in the foreground, or
- (playback only) the taskbar volume flyout was used or you just pressed a volume key, or
- you changed it from DAMN's own tray menu ("Set level...", "Preferred default devices").

Your changes are accepted and become the new locked value. Anything else gets reverted. The first revert for
each device in a session shows a notification:

![Notification: DAMN put the mic back to 100% and lists the suspects](docs/screenshots/popup_volume_notify.png)

Need to let an app change something? **Pause protection for 1 minute** from the tray menu.

### New default devices

When a device you haven't decided about becomes the default, DAMN switches back and asks in a small window at
the bottom right:

![Prompt asking what to do after a new device was made the default](docs/screenshots/popup_device_prompt.png)

- **Use it (always allow)**: switch to it, and never ask again for this device
- **Never as default**: always switch back silently
- **Not now** (also after 10 s without answer): stays switched back, asks again next time

You can change that decision per device in the tray menu.

### Fights

If something undoes DAMN's fix 5 times within 10 seconds (typical for an app's automatic gain control), DAMN stops
fighting, so you don't get an endless volume tug-of-war. It tells you and names the suspects. Re-arm it from the tray
menu after you've dealt with the culprit.

### Apps that ignore their device from Windows Settings

In **Settings → Sound → App volume and device preferences** you can send an app to a specific device. Many games
ignore that: Settings still shows your device, but the game plays on the default. Switching the app's device to
something else and back fixes it until the next restart.

DAMN does that switch for you. Every 2 seconds it looks at the apps on your default devices. If an app is playing on
a default device although Settings has another device saved for it, and not on that saved one, for more than 3
seconds, DAMN switches the saved device to default and back after 1 second. It tries up to 3 times, 8 seconds apart,
then gives up until the app restarts:

```
ROUTING 7DaysToDie.exe (pid 11788) plays on "SysSound" (the default) instead of its saved playback device "Games-B-In"  FLIPPED to default and back (try 1/3)
ROUTING 7DaysToDie.exe (pid 11788) now plays on its saved device "Games-B-In"  FIXED after 1 try
```

DAMN leaves an app alone when it also plays on its saved device (voice chat following the communications device,
say), or when it plays on a non-default device it picked itself.

The check is cheap: an app that ignores its device always lands on a default device, so DAMN only lists the sessions
of the default devices, not all of them. On a machine with 32 audio devices a check takes about 3 ms (1-2 ms CPU).
To check less often, set `"RouteScanSeconds"` in `damn.settings.json` while DAMN isn't running (default 2).

Windows saves these per exe path using the internal volume name (`\Device\HarddiskVolume4\...`), and that number can
change between boots. Then the app silently loses its device. When DAMN sees an app with no saved device but an
entry for the same path under an older volume number, it puts that device back (`RESTORED` in the log). DAMN watches
these registry entries: when you remove an app's device in Settings (or press Reset) while DAMN runs, it takes that as
your choice and won't restore it.

Turn this off in the tray menu: **Fix apps that ignore their device from Windows Settings**.

## Reading the log

`damn.log` sits next to `damn.exe` (or in `%LOCALAPPDATA%\DAMN` if that folder isn't writable). One line per event. Double-click the tray icon to watch it live:

![DAMN log window](docs/screenshots/log_window.png)

A line looks like this:

```
2026-12-15 21:04:11  MIC "Headset Mic" 80% -> 34%  REVERTED to 80%  suspects: [Discord.exe (pid 4242, mic stream active, foreground), chrome.exe (pid 777, mic stream open)]
```

Suspects are ranked by evidence:

1. **mic/playback stream active/open**: the process had an audio stream on that device at that moment (strongest clue)
2. **foreground**: it was the active window
3. **started Ns ago**: it started shortly before. Catches scripts and helpers that change something and exit.
   Start DAMN **as administrator** to use the WMI process-start trace, which also catches very short-lived processes.

Also worth noting:
- `ctx={guid}` means the app that made the change tagged it with its own ID. If you see the same GUID repeatedly, it's the same app.
- "changed while DAMN wasn't watching" lines show differences found at startup.

### Usual suspects for a drifting mic level

Apps with **automatic gain control** often change the *Windows* mic level, not just their own slider. This is
especially true of anything built on WebRTC:

- Discord: *Voice & Video → Automatic Gain Control*
- Chrome / Edge (Google Meet, web Discord, ...)
- Teams, Zoom, Skype: *Automatically adjust microphone settings*
- Steam voice chat, NVIDIA Broadcast, vendor audio tools (Realtek, ...), Voicemeeter

## Building

Needs the .NET 8 SDK (`winget install Microsoft.DotNet.SDK.8`). The app targets .NET Framework 4.8, which ships
with Windows 10 and 11, so the resulting exe has no dependencies.

```powershell
dotnet test tests/Damn.Tests
dotnet build src/Damn -c Release        # -> src/Damn/bin/Release/net48/damn.exe
```

Pushing a tag like `v0.1.0` makes GitHub Actions build `damn.exe` and attach it to a release.

### damn-poke (test tool, not shipped)

`tools/DamnPoke` plays the culprit so you can check that DAMN reacts:

```powershell
damn-poke list
damn-poke vol mic 34 --hold 3          # change the mic level while holding it open (shows up as a suspect)
damn-poke mute mic on
damn-poke fight mic 20 8 300           # keep pushing: DAMN should give up after 5 reverts
damn-poke default "CABLE" communications
damn-poke route 7DaysToDie             # show the device Windows has saved for a running app
damn-poke flip 7DaysToDie              # switch it to default and back, like DAMN does
```

## How it works

- Core Audio `IAudioEndpointVolumeCallback` / `IMMNotificationClient` report changes after they happen.
- DAMN tags its own changes with a fixed event-context GUID, so it can ignore its own reverts.
- Setting the default device uses the undocumented-but-stable `IPolicyConfig` interface, like every other audio switcher.
- Per-app devices are read and set through the undocumented `Windows.Media.Internal.AudioPolicyConfig` factory
  (the one EarTrumpet and SoundVolumeView use). Its saved entries live in
  `HKCU\Software\Microsoft\Multimedia\Audio\DefaultEndpoint`, which DAMN only reads.
- All audio work runs on one dedicated thread. The decision logic (`src/Damn/Policy`) is free of Windows calls and unit tested.

Not in v1: per-app volume (volume mixer) entries, exclusive mode / enhancements, and hooking other processes to
*block* changes beforehand.
