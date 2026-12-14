$ErrorActionPreference = "Stop"
$hostName = "com.openai.pattern_sequencer"
$registryLocations = @(
    "HKCU:\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\$hostName",
    "HKCU:\Software\Chromium\NativeMessagingHosts\$hostName"
)
foreach ($location in $registryLocations) {
    if (Test-Path $location) { Remove-Item -Path $location -Recurse -Force }
}
$installDir = Join-Path $env:LOCALAPPDATA "SecuenciadorPatronesNativeHost"
if (Test-Path $installDir) { Remove-Item -Path $installDir -Recurse -Force }
Write-Host "Componente local desinstalado."
