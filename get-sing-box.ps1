# Downloads sing-box (official SagerNet release) into SteamVPN\sing-box and verifies the archive checksum.
# Used for local builds and by GitHub Actions.
$ErrorActionPreference = 'Stop'
$version = '1.14.10'
$sha256 = 'D7511909646E200C4E37CA518755D9C111D890EB41DB7314E88C92C5F8005A77'

$dest = Join-Path $PSScriptRoot 'SteamVPN\sing-box'
$exe = Join-Path $dest 'sing-box.exe'
if (Test-Path $exe) {
    $have = (& $exe version | Select-Object -First 1)
    if ($have -match [regex]::Escape($version)) { "sing-box $version already present"; exit 0 }
}

$tmp = Join-Path ([IO.Path]::GetTempPath()) "sing-box-$version"
if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
New-Item -ItemType Directory -Force $tmp | Out-Null
$zip = Join-Path $tmp 'sing-box.zip'
$ProgressPreference = 'SilentlyContinue'
Invoke-WebRequest "https://github.com/SagerNet/sing-box/releases/download/v$version/sing-box-$version-windows-amd64.zip" -OutFile $zip

$hash = (Get-FileHash $zip -Algorithm SHA256).Hash
if ($hash -ne $sha256) { throw "sing-box checksum mismatch: $hash" }

Expand-Archive $zip $tmp -Force
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item (Join-Path $tmp "sing-box-$version-windows-amd64\sing-box.exe") $dest -Force
Copy-Item (Join-Path $tmp "sing-box-$version-windows-amd64\LICENSE") $dest -Force
Remove-Item $tmp -Recurse -Force
"sing-box $version downloaded"
