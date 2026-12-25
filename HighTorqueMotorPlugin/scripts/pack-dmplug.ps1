$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
if (-not $env:DOTNET_CLI_HOME) {
    $env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '..\.dotnet-home'
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$dotnetCandidates = @(
    (Join-Path $env:USERPROFILE '.dotnet11\dotnet.exe'),
    (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'),
    'dotnet'
)
$dotnet = $dotnetCandidates | Where-Object { $_ -eq 'dotnet' -or (Test-Path $_) } | Select-Object -First 1
Write-Host "Using dotnet: $dotnet"

$coreProj = Join-Path $repoRoot 'src\HighTorqueMotorPlugin\HighTorqueMotorPlugin.csproj'
$viewProj = Join-Path $repoRoot 'src\HighTorqueMotorPlugin.View\HighTorqueMotorPlugin.View.csproj'
$coreOutDir = Join-Path $repoRoot 'src\HighTorqueMotorPlugin\bin\Release\net11.0'
$viewOutDir = Join-Path $repoRoot 'src\HighTorqueMotorPlugin.View\bin\Release\net11.0'
$stageDir = Join-Path $repoRoot 'dist\stage'
$distDir = Join-Path $repoRoot 'dist'
$dmplugPath = Join-Path $distDir 'HighTorqueMotorPlugin.dmplug'

foreach ($proj in @($coreProj, $viewProj)) {
    Write-Host "Building $proj (Release)..."
    & $dotnet build $proj -c Release --disable-build-servers
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed for $proj with exit code $LASTEXITCODE"
    }
}

if (Test-Path $stageDir) {
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
New-Item -ItemType Directory -Path $distDir -Force | Out-Null

$coreFiles = @(
    'plugin.json',
    'HighTorqueMotorPlugin.dll',
    'HighTorqueMotorPlugin.deps.json'
)
$viewFiles = @(
    'HighTorqueMotorPlugin.View.dll',
    'HighTorqueMotorPlugin.View.deps.json'
)

foreach ($f in $coreFiles) {
    $src = Join-Path $coreOutDir $f
    if (-not (Test-Path $src)) { throw "Required core file missing: $src" }
    Copy-Item -LiteralPath $src -Destination (Join-Path $stageDir $f) -Force
}
foreach ($f in $viewFiles) {
    $src = Join-Path $viewOutDir $f
    if (-not (Test-Path $src)) { throw "Required view file missing: $src" }
    Copy-Item -LiteralPath $src -Destination (Join-Path $stageDir $f) -Force
}

# Guard against accidentally bundling host-provided assemblies
$forbidden = Get-ChildItem -LiteralPath $stageDir -Filter '*.dll' |
    Where-Object { $_.Name -like 'DmCanStudio.Contracts*' -or $_.Name -like 'Avalonia*' }
if ($forbidden) {
    throw "Forbidden host-provided assembly found in stage: $(($forbidden | ForEach-Object Name) -join ', ')"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $dmplugPath) {
    Remove-Item -LiteralPath $dmplugPath -Force
}
[System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $dmplugPath)
Remove-Item -LiteralPath $stageDir -Recurse -Force

# Validate archive contents
$requiredFiles = $coreFiles + $viewFiles
$zip = [System.IO.Compression.ZipFile]::OpenRead($dmplugPath)
try {
    $entries = $zip.Entries | ForEach-Object { $_.FullName }
    Write-Host "Packaged entries in $dmplugPath :"
    $entries | ForEach-Object { Write-Host "  - $_" }

    foreach ($e in $entries) {
        if ($e -like 'DmCanStudio.Contracts*' -or $e -like 'Avalonia*') {
            throw "Validation failed: host-provided assembly '$e' found inside .dmplug!"
        }
    }
    foreach ($f in $requiredFiles) {
        if ($entries -notcontains $f) {
            throw "Validation failed: $f missing from .dmplug!"
        }
    }

    $manifestEntry = $zip.GetEntry('plugin.json')
    $reader = New-Object System.IO.StreamReader($manifestEntry.Open())
    try {
        $manifest = $reader.ReadToEnd() | ConvertFrom-Json
    } finally {
        $reader.Dispose()
    }
    if ($manifest.api -ne 2) {
        throw "Validation failed: plugin.json api must be 2, got $($manifest.api)"
    }
    if ($manifest.minHostVersion -ne '1.0.2') {
        throw "Validation failed: plugin.json minHostVersion must be 1.0.2, got $($manifest.minHostVersion)"
    }
    if (-not $manifest.desktopView -or $manifest.desktopView.assembly -ne 'HighTorqueMotorPlugin.View.dll') {
        throw "Validation failed: plugin.json desktopView is missing or invalid"
    }
    Write-Host "Validated plugin.json: id=$($manifest.id), version=$($manifest.version), api=$($manifest.api), minHostVersion=$($manifest.minHostVersion), desktopView=$($manifest.desktopView.type)"
} finally {
    $zip.Dispose()
}

Write-Host "SUCCESS: $dmplugPath"
