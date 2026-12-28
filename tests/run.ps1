# Build app vào thư mục tạm, biên dịch bộ kiểm thử rồi chạy. Không cần internet, không đụng proxy Windows.
param([switch]$Soak)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $env:TEMP "cleartunnel-tests-$PID"
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
try {
    & "$root\build.ps1" -OutDir $out
    & "$fw\csc.exe" /nologo /codepage:65001 /target:exe "/out:$out\Tests.exe" "/r:$out\ClearTunnel.exe" "$PSScriptRoot\Tests.cs"
    if ($LASTEXITCODE -ne 0) { throw "Biên dịch bộ kiểm thử lỗi" }
    $a = @($root); if ($Soak) { $a += '--soak' }
    & "$out\Tests.exe" @a
    $code = $LASTEXITCODE
}
finally { Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue }
exit $code
