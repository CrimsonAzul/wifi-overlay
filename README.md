# Wi-Fi Overlay

A small always-on-top window for Windows that tells you whether your **Wi-Fi** or your **internet line** is the problem.

![The overlay in its different states](docs/overlay.png)

Signal bars only show how loud your router is. They can stay full while the link has slowed to a crawl. This overlay measures the link itself.

Plug in a network cable (or a USB network adapter) and it switches to **Ethernet** by itself, then back to Wi-Fi when you unplug it.

## What it shows

| State | Meaning |
|---|---|
| **GOOD** | The link between your PC and the router is fine |
| **SHAKY** | The link is slowing down |
| **BAD** | The Wi-Fi is stalled |
| **NO INTERNET** | The Wi-Fi is fine, but nothing beyond the router answers |
| **NOT CONNECTED** | No Wi-Fi network and no cable |

Below that are the last 60 readings as bars, the router's reply time, the speed the router is sending at, and the internet's reply time. The full view adds lost pings, signal, channel, current download and upload, and the average score. On a cable it shows the cable speed instead of the Wi-Fi details.

## Install

1. Download `WifiOverlay.exe` from [Releases](../../releases).
2. Put it in a folder of its own. It keeps its settings next to itself.
3. Run it. It doesn't need admin rights.

The program isn't signed, so Windows may warn you the first time. You can also [build it yourself](#build).

Made and tested on Windows 11 (64-bit). It uses the .NET Framework that comes with Windows.

## Use

- **Drag** it anywhere. It remembers the spot.
- **Double-click** to switch between mini, normal and full.
- **Ctrl+Alt+W** hides or shows it. So does opening the program again, for example from a desktop shortcut.
- **Right-click** it, or its coloured dot near the clock, for the options:
  - size, text size, background and corner position
  - only show when there's a problem
  - click through it
  - sound when it turns good or bad
  - check every 1, 2 or 5 seconds
  - save history to a CSV file
  - start with Windows
  - tell me about new versions

It may not appear over games in exclusive full screen. Borderless mode works.

## Updates

Once a day it asks GitHub whether there is a newer version, and shows a small window if there is. You choose: update now, later, or skip that version. Nothing is downloaded before you say yes, the download is checked, and nothing about you or your PC is sent. It waits while a full-screen game is running. You can switch it off in the menu.

## How the score works

Every 2 seconds it sends 6 large pings to your router.

- A reply within 40 ms scores 100, falling to 0 at 600 ms. A lost ping scores 0.
- The speed the router is sending at limits the score, because pings can slip through a link that is too slow to use: 15 at most at 2 Mbps or less, 35 up to 6.5 Mbps, and 60 up to 13.5 Mbps.
- The state is the average of the last few readings: 75 or more is GOOD, under 45 is BAD.

## Privacy

It pings your own router, `1.1.1.1` and `8.8.8.8`. Once a day it asks GitHub for the newest version, unless you switch that off. It sends nothing else and changes no network settings. History is saved only if you turn it on, and it stays on your PC.

## Build

No extra tools needed. It uses the C# compiler that comes with Windows:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

To build and run the self-test, which clicks through every option (quit the overlay first, or the shortcut check fails):

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1 -Out SelfTest.exe -Extra SelfTest.cs
.\SelfTest.exe test-output
```

The results are written to `test-output\result.txt`.
