& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize /codepage:65001 `
  /r:System.Windows.Forms.dll /r:System.Drawing.dll "/lib:$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF" /r:UIAutomationClient.dll /r:UIAutomationTypes.dll /r:WindowsBase.dll "/out:$PSScriptRoot\SimpleHardwareBar.exe" "$PSScriptRoot\SimpleHardwareBar.cs"
exit $LASTEXITCODE
