$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $csc /nologo /target:winexe /win32icon:assets\sun.ico /out:BrightnessLink.exe `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll `
        src\BrightnessLink.cs
    if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }
    Write-Host "已生成 $PSScriptRoot\BrightnessLink.exe" -ForegroundColor Green
}
finally {
    Pop-Location
}
