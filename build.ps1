$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$bin = Join-Path $root 'bin'
$lib = Join-Path $root 'start-launcher\lib'
$framework = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$csc = "$framework\csc.exe"

Stop-Process -Name StartLauncher, TaskbarUngroup, FileBrowser -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

try {
    New-Item -ItemType Directory -Path $bin -Force | Out-Null
    Copy-Item "$lib\*.dll" $bin -Force

    & $csc /nologo /target:winexe /optimize+ "/out:$bin\TaskbarUngroup.exe" "$root\taskbar-ungroup\TaskbarUngroup.cs"
    if ($LASTEXITCODE -ne 0) {
        throw 'TaskbarUngroup build failed'
    }

    & $csc /nologo /target:winexe /platform:x64 /optimize+ "/out:$bin\StartLauncher.exe" "/lib:$framework\WPF" `
        "/r:$lib\Microsoft.Web.WebView2.Core.dll" "/r:$lib\Microsoft.Web.WebView2.WinForms.dll" `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
        /r:UIAutomationClient.dll /r:UIAutomationTypes.dll /r:WindowsBase.dll `
        "$root\start-launcher\StartLauncher.cs" "$root\start-launcher\Pins.cs" `
        "$root\start-launcher\Dock.cs" "$root\start-launcher\SystemStatus.cs" "$root\start-launcher\PowerPanel.cs" `
        "$root\shared\ShellIcons.cs"
    if ($LASTEXITCODE -ne 0) {
        throw 'StartLauncher build failed'
    }

    & $csc /nologo /target:winexe /platform:x64 /optimize+ "/out:$bin\FileBrowser.exe" "/win32icon:$root\file-browser\FileBrowser.ico" `
        "/r:$lib\Microsoft.Web.WebView2.Core.dll" "/r:$lib\Microsoft.Web.WebView2.WinForms.dll" `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
        "$root\file-browser\FileBrowser.cs" "$root\file-browser\ShellItems.cs" "$root\file-browser\FileOperations.cs" "$root\shared\ShellIcons.cs"
    if ($LASTEXITCODE -ne 0) {
        throw 'FileBrowser build failed'
    }
}
finally {
    # Task Scheduler gives the programs a clean user environment instead of this shell's
    foreach ($task in 'TaskbarUngroup', 'StartLauncher') {
        if ((Get-ScheduledTask -TaskName $task).State -ne 'Disabled') {
            Start-ScheduledTask -TaskName $task
        }
    }
}
