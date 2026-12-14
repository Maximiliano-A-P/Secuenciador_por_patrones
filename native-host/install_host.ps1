$ErrorActionPreference = "Stop"
$hostName = "com.openai.pattern_sequencer"
$extensionId = "ipebbbkachffllkifmjkkpfjheddgmkj"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root "PatternSequencer.NativeHost.csproj"
$installDir = Join-Path $env:LOCALAPPDATA "SecuenciadorPatronesNativeHost"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "No se encontró dotnet. Instalá el SDK de .NET 10 y volvé a ejecutar este archivo."
}

New-Item -ItemType Directory -Force -Path $installDir | Out-Null
Write-Host "Compilando el componente local..."
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $installDir
if ($LASTEXITCODE -ne 0) { throw "Falló la compilación del componente local." }

$exePath = Join-Path $installDir "PatternSequencer.NativeHost.exe"
if (-not (Test-Path $exePath)) { throw "No se generó PatternSequencer.NativeHost.exe" }
$manifestPath = Join-Path $installDir "com.openai.pattern_sequencer.json"
$nativeManifest = @{
    name = $hostName
    description = "Componente local de teclado y mouse para Secuenciador por patrones"
    path = $exePath
    type = "stdio"
    allowed_origins = @("chrome-extension://$extensionId/")
} | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText($manifestPath, $nativeManifest, [System.Text.UTF8Encoding]::new($false))

$registryLocations = @(
    "HKCU\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\$hostName",
    "HKCU\Software\Chromium\NativeMessagingHosts\$hostName"
)
foreach ($location in $registryLocations) {
    & reg.exe add $location /ve /t REG_SZ /d $manifestPath /f | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "No se pudo registrar el componente local en el Registro: $location" }
}

Write-Host "Componente local instalado para Brave."
Write-Host "Identificador de extensión autorizado: $extensionId"
Write-Host "Ahora cerrá y volvé a abrir Brave."
