[CmdletBinding()]
param([string]$Destination = (Join-Path $env:LOCALAPPDATA 'GpsTrackerUltimate/tools/suite-1.12'))
$ErrorActionPreference = 'Stop'
$version = 'suite-1.12'
$sha256 = 'e3967f7d954567497b297e4671d36baef50755126fea5db8608ba6d94042fb82'
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$target = Join-Path $Destination 'dmm-tools.exe'
if ((Test-Path $target) -and ((Get-FileHash $target -Algorithm SHA256).Hash -eq $sha256)) {
    Write-Output $target
    return
}
$temp = Join-Path $Destination ('download-' + [Guid]::NewGuid().ToString('N') + '.tmp')
try {
    Invoke-WebRequest "https://github.com/SpaceManiac/SpacemanDMM/releases/download/$version/dmm-tools.exe" -OutFile $temp
    if ((Get-FileHash $temp -Algorithm SHA256).Hash -ne $sha256) { throw 'SpacemanDMM SHA256 mismatch' }
    Move-Item -Force $temp $target
    Unblock-File $target
    Write-Output $target
} finally { if (Test-Path $temp) { Remove-Item -Force $temp } }
