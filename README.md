# ScrollGuard

A tiny Windows background tool that makes an Apple **Magic Mouse** scroll more like it does on a Mac:

- **No accidental scrolling** when you grab the mouse.
- **Smooth scrolling with momentum**: each scroll step is animated, and a quick flick keeps gliding and slows down after you lift your finger.
- **Scroll acceleration**: slow swipes stay precise, fast swipes go proportionally farther, as on macOS.
- **Swipe between pages**: a quick horizontal swipe in a web browser goes Back or Forward.

On Windows, Apple's Magic Mouse driver turns any touch on the mouse surface into scrolling. When you pick up or push the mouse, your fingers brush the surface and the page jumps. macOS filters these touches out; the Windows driver does not, and it has no sensitivity setting.

ScrollGuard watches mouse input with a low-level mouse hook and drops a scroll when:

- the pointer has moved 4 px or more in the last 250 ms (you are moving the mouse, not scrolling), **and**
- no scroll gesture is already in progress (a scroll that started while the mouse was still keeps going, even if your finger nudges the mouse).

A new gesture also has to look deliberate before anything scrolls: at least 2 steps in the same direction within 200 ms. A lone step, or the mix of vertical and horizontal steps that a grab produces, is thrown away. This holds back the start of a real scroll by about one step.

Smooth scrolling: ScrollGuard swallows each real scroll step and replays it as many small steps over a few hundred milliseconds, adding up to exactly the same distance. When you lift your finger after a fast flick (more than about 20 scroll steps a second), it keeps scrolling and slows down. Moving the mouse (after the scroll gesture ends) or clicking stops the glide, like touching the mouse on a Mac.

Acceleration: below 8 scroll steps a second, each step scrolls its normal distance. Above that, steps are boosted, up to 2x at 24 steps a second.

Swipe between pages: a quick, mostly horizontal swipe (4 scroll steps' worth within 400 ms, at least 3 times more horizontal than vertical) sends the Back or Forward key, once per swipe, when a browser (Edge, Chrome, Firefox, Brave, Opera, Vivaldi, Arc) has focus and is under the pointer. Horizontal scrolling still reaches the page.

It is one C# file, has no dependencies, no window, no network access, and reads no files. It works with any mouse, but it was written for the Magic Mouse 2.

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
.\ScrollGuard.exe --selftest | Out-Host
```

The self-test injects a few real mouse moves and scroll clicks (your cursor moves briefly and the window under it scrolls a little) and prints `PASS`/`FAIL` for each case. It ignores real mouse input, but the pointer-jiggle case reads the real pointer position. Keep your hands off the mouse while it runs: moving it can make that case fail.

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
| `--move-ms N` | 250 | How far back (ms) to look for pointer movement |
| `--move-px N` | 4 | Movement (px) within that time that counts as "moving the mouse" |
| `--gesture-ms N` | 300 | A scroll within this many ms of the last allowed scroll is never dropped |
| `--start-steps N` | 2 | Same-direction steps a new gesture needs before it scrolls (1 turns this off) |
| `--start-ms N` | 200 | Time window (ms) for those steps |
| `--smooth-ms N` | 70 | How long (ms, time constant) each scroll step is spread over |
| `--glide-ms N` | 320 | How slowly a glide fades out (ms, time constant) |
| `--glide X` | 0.35 | How far a flick glides (0 turns momentum off) |
| `--accel X` | 0.5 | Scroll acceleration strength (0 turns it off) |
| `--no-swipe` | | No Back/Forward on horizontal swipes |
| `--swipe-reverse` | | Swap which swipe direction is Back |
| `--swipe-units N` | 480 | Horizontal distance (120 = one scroll step) a swipe needs |
| `--trace` | off | Record every real scroll step to `%TEMP%\ScrollGuard-trace.log`, for tuning |
| `--no-smooth` | | Pass scrolling through unchanged; only drop stray scrolls |
| `--log` | off | Append a line to `%TEMP%\ScrollGuard.log` for each dropped scroll |
| `--selftest` | | Run the self-test and exit |

If stray scrolls still get through, raise `--move-ms` or lower `--move-px`. If real scrolls get eaten, do the opposite.

## Limits

- A scroll that arrives before the mouse starts moving (fingers land, then you push) is not caught.
- Low-level hooks don't see input to windows running as administrator unless ScrollGuard also runs as administrator.
- It filters scrolling from every mouse, not only the Magic Mouse.
- Smooth scrolling sends many small scroll steps (high-resolution scrolling). Browsers, Office, File Explorer and most modern apps handle them. A few old programs treat every small step as a full one and scroll much too fast; use `--no-smooth` if you rely on one.
- Scrolling over a window that runs as administrator while a normal window has focus can get lost, because Windows blocks the replayed steps from reaching it. Run ScrollGuard as administrator if you need that.

## License

MIT. See [LICENSE](LICENSE). Apple's driver is Apple's software and is not included here.
