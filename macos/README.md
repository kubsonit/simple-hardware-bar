# Simple Hardware Bar for macOS

The macOS version of Simple Hardware Bar: the same live readings, in the menu bar. For Macs with an M-series processor and macOS 13 or later. One Objective-C file, compiled with Apple's command line tools. It needs no driver and no administrator rights to run.

- **CPU** and **GPU**: chip, temperature (average of the core sensors), load, power in watts
- **RAM**: used / total, counted like "Memory Used" in Activity Monitor
- **VRAM**: memory used by the graphics / the most macOS lets it use. It is part of the RAM, because the chip shares its memory
- **DISK**: used / total space as in Finder, and activity of the system disk
- **NET**: upload (↑) and download (↓) of the active connection

Readings that are not available show `–`.

## Install

Download the package from [Releases](https://github.com/kubsonit/simple-hardware-bar/releases/tag/macos-1.0.0) and open it, or build it yourself:

```sh
xcode-select --install   # only if the command line tools are missing
sh macos/build.sh
open macos/build/SimpleHardwareBar-1.0.0.pkg
```

The installer offers all users (asks for an administrator) or only you (goes to `~/Applications`). It starts the program and adds it to the login items. One reading is written to the installer log.

The package has no Apple Developer ID signature. On the Mac that built it, it opens normally. A copy downloaded from the internet is blocked at first; allow it in **System Settings > Privacy & Security**.

## Use

- **Click** the readings to open Activity Monitor, **hover** to see the highest temperatures, **right-click** for the menu.
- **Click the camera** for a screenshot of the screen, the last active window or a selected area, saved in Downloads and copied to the clipboard. macOS asks for the Screen Recording permission the first time.
- **Drag with ⌘** to move the readings along the menu bar.
- When there is little room, for example next to the camera housing of a MacBook, readings are hidden in this order: names, NET, DISK, power, VRAM, RAM, camera. Hover to see what is hidden.
- **Copy diagnostics** copies all readings and sensor names, useful when a new chip shows `–`.

Colors, limits and the overheating alert work as in the Windows version.

## Uninstall

Turn off **Start at login** and choose **Exit** in the menu, then move the program from Applications to the Trash.
