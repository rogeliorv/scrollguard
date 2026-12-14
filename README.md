# ScrollGuard

**Make an Apple Magic Mouse scroll properly on Windows.**

![Magic Mouse → Apple's driver (jerky clicks and stray scrolls) → ScrollGuard (drops strays, smooths, accelerates, glides) → smooth scrolling in your apps](docs/how-it-works.svg)

## The problem

The Apple Magic Mouse has no scroll wheel: you scroll by sliding a finger on its touch surface. On a Mac that feels great. On Windows it goes wrong in two stages:

1. **Out of the box, scrolling doesn't work at all.** Windows treats the Magic Mouse as a generic mouse: the pointer and clicks work, but touching the surface does nothing.
2. **With Apple's own Windows driver installed, scrolling works but feels bad.** The driver (from Apple's Boot Camp package) turns every touch into coarse scroll-wheel clicks, with no touch filtering and no settings:
   - **The page jumps when you grab the mouse or click,** because your fingers brush the surface. This is the most annoying part.
   - **Scrolling is jerky:** it moves in whole wheel notches instead of following your finger.
   - **No momentum:** a flick stops dead instead of gliding, and there is no acceleration.
   - **Diagonal swipes drift sideways,** because nothing locks a scroll to one direction.

## What this repo gives you

1. **A guide to getting Apple's driver** (section 1 below): the official download from Apple's servers, the file hashes to verify it, and how to install it. That fixes stage 1.
2. **ScrollGuard,** a small background program that fixes stage 2. It sits between Apple's driver and your apps, throws away the accidental scrolls, and turns real scrolling into smooth, Mac-like scrolling with acceleration and momentum.

ScrollGuard is one C# file. It needs no installer and no downloads: Windows already includes the compiler. It has no window, makes no network connections and uses almost no CPU. It works on Windows 10 and 11.

## Quick start

1. Install Apple's mouse driver: [section 1](#1-get-scrolling-working-first-apples-driver).
2. Build ScrollGuard with one command: [section 2](#2-build-scrollguard).
3. Start it at login: [section 3](#3-run-it-at-login).
4. Optional: [natural (Mac-style) scroll direction](#optional-natural-mac-style-scrolling) and the [Magic Keyboard driver](#optional-the-magic-keyboard-driver).

## How ScrollGuard behaves, compared with a Mac

| macOS behaviour | ScrollGuard |
|---|---|
| Scrolling starts the moment you swipe | A swipe starts on its second step (typically 20–40 ms). A single step is held 150 ms and released only if the pointer was still and no click followed. |
| Grabbing or clicking the mouse doesn't scroll | Steps that arrive while the pointer is moving (4 px within 120 ms) are held back; they only scroll if 3 or more same-direction steps follow once the pointer is still (move, stop, scroll). Steps within 200 ms after a click are dropped. |
| A scroll stays on one axis | Each gesture locks to vertical or horizontal; off-axis steps are ignored until you lift (no steps for 250 ms). |
| Content follows the finger smoothly | Each step is replayed as small high-resolution steps that follow the swipe closely (50 ms time constant). |
| Acceleration rises with swipe speed | Distance per step scales smoothly with swipe speed, measured from the time between steps: about 0.7x when slow, 1x at 25 steps/s, up to 2x when fast. |
| A flick keeps gliding, a slow scroll stops | Momentum grows continuously with swipe speed (none below ~33 steps/s, full above ~67) and fades out over about a second. A slow scroll stops about 0.2 s after your finger stops. |
| Touching the mouse stops a glide | Grabbing, clicking or a new scroll stops it at once. |
| One-finger swipe left/right = Back/Forward | A quick horizontal swipe (4 steps' worth within 400 ms) in a browser under the pointer sends Back or Forward once, and that swipe stops scrolling the page. |
| Ctrl + scroll zooms | Passed through unchanged, with no smoothing or momentum. |

**Not possible on Windows:** pixel-exact finger tracking, the rubber-band bounce at the end of a page, taps (Smart Zoom, Mission Control) and two-finger gestures. Apple's Windows driver reports only wheel clicks, not finger positions, so no program can recover them without a custom driver.

The defaults were tuned on an hour of recorded real use. Replayed offline, they kept 96% of deliberate scrolls and blocked 94% of the accidental ones from grabbing and clicking.

It works with any mouse, but it was written for the Magic Mouse 2.

## 1. Get scrolling working first (Apple's driver)

Out of the box Windows uses a generic driver for the Magic Mouse 2: the pointer and clicks work, scrolling does not. Scrolling needs Apple's own Boot Camp driver, **AppleWirelessMouse 6.1.7700.0** (dated 08/08/2019). It covers:

| Mouse | Bluetooth hardware ID |
|---|---|
| Magic Mouse 2 (Lightning) | `VID&0001004c_PID&0269` |
| Magic Mouse (first generation, AA batteries) | `VID&000205ac_PID&030d` |
| Apple Wireless Mouse | `VID&000205ac_PID&0310` |

The newer USB-C Magic Mouse is not in this driver's list.

### Where to get it

The driver is part of Apple's Boot Camp support package, served from Apple's own update server. Package `041-84890` contains it (512 MB):

https://swcdn.apple.com/content/downloads/16/33/041-84890/kj5efmjgugmbrx9lknsl7ab6ray0ctwf5o/BootCampESD.pkg

That link comes from Apple's software update catalog (search it for `041-84890`):

https://swscan.apple.com/content/catalogs/others/index-10.15-10.14-10.13-10.12-10.11-10.10-10.9-mountainlion-lion-snowleopard-leopard.merged-1.sucatalog

Inside the package: `Payload` → `Library/Application Support/BootCamp/WindowsSupport.dmg` → `BootCamp/Drivers/Apple/AppleWirelessMouse/`. 7-Zip can open each layer on Windows, or open the `.dmg` on a Mac. [brigadier](https://github.com/timsutton/brigadier) automates the download and extraction.

The same three files are also re-hosted at [Rain9333/MagicMouse2DriversWin10x64](https://github.com/Rain9333/MagicMouse2DriversWin10x64). They are byte-for-byte identical to Apple's. Either way, check the SHA-256 hashes before installing:

| File | SHA-256 |
|---|---|
| `AppleWirelessMouse.sys` | `08f33d7e3ece2c73950a9706f1c4c9057894eaeaf1c4fb355f261f3c2333378f` |
| `AppleWirelessMouse.inf` | `7b17ed0622a30c615f046c8e256a0d5651af08ee6e404323c07bd84ff35552fc` |
| `AppleWirelessMouse.cat` | `d2d81f1a2800299ef57975c0c5859286b6e1699972f88acda1e68e3806ee044a` |

```powershell
Get-FileHash .\AppleWirelessMouse.*
```

The `.sys` and `.cat` carry Microsoft's WHQL signature (`Get-AuthenticodeSignature` shows "Microsoft Windows Hardware Compatibility Publisher", status Valid).

### Install it

From an administrator PowerShell, in the folder with the three files:

```powershell
pnputil /add-driver .\AppleWirelessMouse.inf /install
```

Then switch the mouse off and on. To remove it later: `pnputil /enum-drivers` to find its `oemNN.inf` name, then `pnputil /delete-driver oemNN.inf /uninstall`.

The driver is built for Windows 10 and works on Windows 11.

### Optional: the Magic Keyboard driver

The same Boot Camp package has Apple's Magic Keyboard driver, **Keymagic2 6.1.7800.0** (dated 11/11/2019), in `BootCamp/Drivers/Apple/AppleKeyboardMagic2/`. It covers the Magic Keyboard (`PID_0267`) and the Magic Keyboard with Numeric Keypad (`PID_026C`), over USB and Bluetooth. Over Bluetooth it installs only `Keymagic2.sys`, as a keyboard filter. Its INF maps F14, F15 and F16 to Print Screen, Scroll Lock and Pause, and turns on `OSXFnBehavior` (Mac-style top row: media keys, with Fn for F1-F12).

| File | SHA-256 |
|---|---|
| `Keymagic2.sys` | `b116cf11b98d9c2d28c3791c0e3170390f39ed17e35b5a14550cd4644451c673` |

```powershell
pnputil /add-driver .\Keymagic2.inf /install
```

### Optional: natural (Mac-style) scrolling

Set `FlipFlopWheel` (vertical) and `FlipFlopHScroll` (horizontal) to `1` under the mouse's device key, then restart the device. From an administrator PowerShell:

```powershell
$dev = Get-PnpDevice -Class Mouse -PresentOnly | Where-Object InstanceId -like '*PID&0269*'
$key = "HKLM:\SYSTEM\CurrentControlSet\Enum\$($dev.InstanceId)\Device Parameters"
New-ItemProperty -LiteralPath $key -Name FlipFlopWheel   -Value 1 -PropertyType DWord -Force
New-ItemProperty -LiteralPath $key -Name FlipFlopHScroll -Value 1 -PropertyType DWord -Force
pnputil /restart-device "$($dev.InstanceId)"
```

## 2. Build ScrollGuard

No SDK or install needed: Windows ships a C# compiler with .NET Framework 4.

```powershell
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" -nologo -optimize -target:winexe -out:ScrollGuard.exe ScrollGuard.cs
```

Check it:

```powershell
.\ScrollGuard.exe --unit | Out-Host       # model tests only: no input is touched
.\ScrollGuard.exe --selftest | Out-Host   # adds two live checks through a real hook
```

`--selftest` injects a few mouse moves and scroll steps and swallows them itself before any app sees them, so nothing on screen moves. Both print `PASS`/`FAIL` per case.

## 3. Run it at login

Copy `ScrollGuard.exe` somewhere permanent, then:

```powershell
$exe = "$env:LOCALAPPDATA\ScrollGuard\ScrollGuard.exe"   # wherever you put it
Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name ScrollGuard -Value "`"$exe`""
Start-Process $exe
```

It runs invisibly, and only one copy runs at a time. To stop it: `Stop-Process -Name ScrollGuard`. To remove it from login: `Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name ScrollGuard`.

## Options

| Option | Default | Meaning |
|---|---|---|
| `--move-px N` / `--move-ms N` | 4 / 120 | Pointer travel within that time that counts as "moving the mouse" |
| `--hold-ms N` | 150 | How long a single step waits before it scrolls on its own |
| `--click-ms N` | 200 | New scrolls are ignored this long after a click |
| `--end-ms N` | 250 | A pause this long ends the gesture (and its axis lock) |
| `--track-ms N` | 50 | How closely output follows the swipe (time constant; higher is smoother but laggier) |
| `--gain-min X` / `--gain-max X` | 0.7 / 2.0 | Distance per step at slow and fast swipes |
| `--gain-ref N` / `--gain-exp X` | 3000 / 0.6 | Swipe speed (units/s) at 1x, and how steeply gain rises |
| `--glide X` | 0.15 | Momentum strength (0 turns it off) |
| `--glide-ms N` | 350 | How slowly momentum fades (time constant) |
| `--glide-from N` / `--glide-full N` | 4000 / 8000 | Swipe speeds (units/s) where momentum starts and reaches full strength |
| `--no-smooth` | | Pass steps through unchanged (filtering still applies) |
| `--coarse-apps a,b` | | Processes that mishandle high-resolution scrolling get whole 120-unit steps |
| `--no-swipe` / `--swipe-reverse` | | No Back/Forward on swipes / swap the direction |
| `--swipe-units N` | 480 | Horizontal distance a swipe needs |
| `--trace` | off | Record raw wheel steps, pointer moves and clicks to `%TEMP%\ScrollGuard-trace.log` |
| `--replay FILE` | | Replay a trace through the model offline and print one line per gesture |
| `--log` | off | Log dropped scrolls, swipes and hook reinstalls to `%TEMP%\ScrollGuard.log` |
| `--unit` / `--selftest` | | Run the tests and exit |

Tuning: record a `--trace` while you use the mouse, then compare settings with `--replay` before changing what runs.

## Limits

- A scroll that arrives before the mouse starts moving (fingers land, then you push) is not caught.
- Low-level hooks don't see input to windows running as administrator unless ScrollGuard also runs as administrator. If Windows refuses the replayed steps, ScrollGuard passes real steps through unchanged for 2 seconds.
- It filters scrolling from every mouse, not only the Magic Mouse.
- Smooth scrolling sends high-resolution steps. Browsers, Office, File Explorer and most modern apps handle them; list any app that scrolls far too fast in `--coarse-apps`.
- If Windows ever drops the hook (it does so when a hook stalls), a watchdog reinstalls it within a few seconds.

## License

MIT. See [LICENSE](LICENSE). Apple's driver is Apple's software and is not included here.
