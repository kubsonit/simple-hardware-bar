#Requires -RunAsAdministrator
# Installs the PawnIO driver (CPU temperature), copies the program to Program Files and starts it at logon.
param([ValidateSet('Left', 'Right')][string]$Position)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path "$PSScriptRoot\SimpleHardwareBar.exe")) { throw 'Run build.ps1 first.' }
$target = "$env:ProgramFiles\SimpleHardwareBar"

if (-not (Test-Path "$env:ProgramFiles\PawnIO\PawnIOLib.dll")) {
    winget install --id namazso.PawnIO --exact --source winget
    if (-not (Test-Path "$env:ProgramFiles\PawnIO\PawnIOLib.dll")) { throw 'PawnIO was not installed.' }
}

Get-Process SimpleHardwareBar -ErrorAction SilentlyContinue | Stop-Process -Force -PassThru | Wait-Process
# The program runs as administrator, so it must live where ordinary programs cannot replace it.
New-Item -ItemType Directory -Force $target | Out-Null

if (-not (Test-Path "$target\IntelMSR.bin")) {
    $zip = "$target\modules.zip"
    [Net.ServicePointManager]::SecurityProtocol = 'Tls12'
    Invoke-WebRequest -UseBasicParsing 'https://github.com/namazso/PawnIO.Modules/releases/download/0.2.12/release_0_2_12.zip' -OutFile $zip
    try {
        if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne '09698897ce19b92f1043a2e322cfcf0b1fe823e0b576971b178a65244fb0af9d') { throw 'PawnIO module checksum mismatch.' }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            $entry = $archive.Entries | Where-Object Name -eq 'IntelMSR.bin' | Select-Object -First 1
            if (-not $entry) { throw 'IntelMSR.bin is not in the archive.' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, "$target\IntelMSR.bin")
        } finally { $archive.Dispose() }
    } finally { Remove-Item $zip }
}
# Windows can keep the old file locked for a moment after the program exits.
for ($try = 1; ; $try++) {
    try { Copy-Item "$PSScriptRoot\SimpleHardwareBar.exe" $target -Force; break }
    catch [IO.IOException] { if ($try -ge 20) { throw }; Start-Sleep -Milliseconds 500 }
}

$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit 0
Register-ScheduledTask -TaskName SimpleHardwareBar -Force -Settings $settings `
    -Action (New-ScheduledTaskAction -Execute "$target\SimpleHardwareBar.exe") `
    -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $user) `
    -Principal (New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest) | Out-Null

if ($Position) {
    New-Item 'HKCU:\Software\SimpleHardwareBar' -Force | Out-Null
    Set-ItemProperty 'HKCU:\Software\SimpleHardwareBar' Position $Position
}

$log = "$target\test.txt"
Start-Process "$target\SimpleHardwareBar.exe" "--dump `"$log`"" -Wait
Get-Content $log -Encoding UTF8
Start-ScheduledTask SimpleHardwareBar
