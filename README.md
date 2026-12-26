# Simple Hardware Bar

A tiny Windows 11 program that shows live hardware readings on the taskbar:

- **CPU**: name, temperature, load
- **GPU**: name, temperature, load
- **RAM**: used / total in GB and percent
- **VRAM**: used / total graphics card memory in GB and percent
- **NET**: upload (↑) and download (↓) of the active connection, in KB/s or MB/s (bytes, not bits)

One C# file, compiled with the compiler that ships with Windows.

## Requirements

- Windows 11, 64-bit
- NVIDIA graphics card for the GPU readings (uses NVML from the NVIDIA driver)
- Intel processor and the [PawnIO](https://pawnio.eu/) driver for the CPU temperature

Readings that are not available show `–`.

## Install

Build it, then run the installer in PowerShell **as administrator**:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

The installer:

- installs PawnIO with winget, if it is missing
- downloads the Intel module from [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) and checks its SHA-256
- copies the program to `C:\Program Files\SimpleHardwareBar`
- registers a scheduled task that starts it at logon as administrator (needed to read the CPU temperature)

PawnIO gives administrator programs low-level hardware access. Some anti-cheat systems may object to such drivers.

## Colors

A CPU or GPU temperature turns orange above 60°C and red above 80°C.

Right-click the readings and open **Label colors** to pick one of 12 colors for each label (CPU, GPU, RAM, VRAM, NET).

## Position

Right-click the readings to choose:

- **Far left** of the taskbar, available when the taskbar icons are centered. The Windows widgets button uses the same spot, so turn it off if they overlap.
- **Next to the tray icons** (default)

The installer can set it too: `install.ps1 -Position Left`.

## Uninstall

In PowerShell as administrator:

```powershell
Stop-Process -Name SimpleHardwareBar
Unregister-ScheduledTask SimpleHardwareBar -Confirm:$false
Remove-Item "$env:ProgramFiles\SimpleHardwareBar" -Recurse
Remove-Item HKCU:\Software\SimpleHardwareBar -ErrorAction SilentlyContinue
winget uninstall --id namazso.PawnIO
```

Skip the last line if another program uses PawnIO.

## Limitations

Main taskbar only. GPU readings come from the first NVIDIA card.

## License

[MIT](LICENSE). PawnIO and its modules are separate projects with their own licenses.
