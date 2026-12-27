# Simple Hardware Bar

A tiny Windows 10 and 11 program that shows live hardware readings on the taskbar:

- **CPU**: name, temperature, load, power in watts
- **GPU**: name, temperature, load, power in watts
- **RAM**: used / total in GB and percent
- **VRAM**: used / total graphics card memory in GB and percent
- **DISK**: used / total space and activity of the system disk (decimal units, so a 2 TB disk shows as 2 TB)
- **NET**: upload (↑) and download (↓) of the active connection, in KB/s or MB/s (bytes, not bits)

One C# file, compiled with the compiler that ships with Windows.

## Requirements

- Windows 10 or 11, 64-bit
- NVIDIA graphics card for the GPU readings (uses NVML from the NVIDIA driver)
- Intel processor and the [PawnIO](https://pawnio.eu/) driver for the CPU temperature and power

Readings that are not available show `–`.

## Install

Build it, then run the installer in PowerShell **as administrator**:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

The installer:

- downloads and installs [PawnIO](https://github.com/namazso/PawnIO.Setup), if it is missing, and checks its SHA-256
- downloads the Intel module from [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) and checks its SHA-256
- copies the program to `C:\Program Files\SimpleHardwareBar`
- registers a scheduled task that starts it at logon as administrator (needed to read the CPU temperature)

PawnIO gives administrator programs low-level hardware access. Some anti-cheat systems may object to such drivers.

## Use

- **Click** the readings to open Task Manager.
- **Hover** over them to see the highest CPU and GPU temperature since the program started. **Reset highest temperatures** in the right-click menu starts over.
- **Click the camera** to take a screenshot of the full screen (the monitor you clicked on), the last active window or a selected area. It is saved as PNG in Downloads and copied to the clipboard. Esc or the right button cancels a selection.
- **Right-click** and open **Show** to choose what is visible.

When the taskbar icons leave too little room, readings are hidden in this order: names, NET, DISK, power, VRAM, RAM, camera. Hover over the bar to see what is hidden. They come back when there is room again. CPU and GPU always stay.

## Colors

A CPU or GPU temperature turns orange above 60°C and red above 80°C. Change the limits in the right-click menu under **Temperature limits**.

RAM, VRAM and disk usage turn orange above 90% and red above 95%.

Right-click the readings and open **Label colors** to pick one of 12 colors for each label (CPU, GPU, RAM, VRAM, DISK, NET).

## Overheating alert

When a temperature stays above its red limit for 30 seconds, you get one Windows notification and a sound. The next one comes only after it has cooled down by 5°C below the limit. Turn it off with **Overheating alert** in the right-click menu.

## Position

Right-click the readings to choose:

- **Far left** of the taskbar, available in Windows 11 when the taskbar icons are centered. When the Windows widgets button is there, the readings start right after it.
- **Next to the tray icons** (default)

The installer can set it too: `install.ps1 -Position Left`.

## Several monitors

The readings appear on the taskbar of every monitor. To have them on the main monitor only, turn off **Show my taskbar on all displays** in the Windows taskbar settings.

## Uninstall

In PowerShell as administrator:

```powershell
Stop-Process -Name SimpleHardwareBar
Unregister-ScheduledTask SimpleHardwareBar -Confirm:$false
Remove-Item "$env:ProgramFiles\SimpleHardwareBar" -Recurse
Remove-Item HKCU:\Software\SimpleHardwareBar -ErrorAction SilentlyContinue
```

Then remove PawnIO in **Settings > Apps**, unless another program uses it.

## Limitations

GPU readings come from the first NVIDIA card.

## License

[MIT](LICENSE). PawnIO and its modules are separate projects with their own licenses.
