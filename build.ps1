# Build ClearTunnel.exe bằng trình biên dịch C# có sẵn trong Windows (.NET Framework 4.8) — không cần cài gì thêm.
param([string]$OutDir = '')
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$csc = Join-Path $fw 'csc.exe'
$out = if ($OutDir) { $OutDir } else { Join-Path $root 'bin' }
New-Item -ItemType Directory -Force $out | Out-Null

$refs = 'System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Net.Http.dll',
        'System.Web.Extensions.dll','System.Security.dll' | ForEach-Object { "/r:" + (Join-Path $fw $_) }
$src = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName }

& $csc /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /warn:4 `
    "/out:$out\ClearTunnel.exe" `
    "/win32icon:$root\assets\app.ico" "/win32manifest:$root\assets\app.manifest" `
    "/resource:$root\assets\app.ico,app.ico" "/resource:$root\assets\app_off.ico,app_off.ico" `
    @refs @src
if ($LASTEXITCODE -ne 0) { throw "Build lỗi ($LASTEXITCODE)" }
$f = Get-Item "$out\ClearTunnel.exe"
"OK: $($f.FullName)  ($([math]::Round($f.Length/1KB)) KB)"
