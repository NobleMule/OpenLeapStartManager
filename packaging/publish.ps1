param(
    [string[]]$Runtimes = @("win-x64", "osx-arm64", "osx-x64", "linux-x64"),
    [string]$Configuration = "Release",
    [switch]$SelfContained = $true
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $repoRoot "src\OpenLeapStartManager.App\OpenLeapStartManager.App.csproj"
$outRoot = Join-Path $repoRoot "artifacts\publish"

foreach ($rid in $Runtimes) {
    $outDir = Join-Path $outRoot $rid
    Write-Host "Publishing OpenLeapStartManager.App for $rid ($Configuration)..." -ForegroundColor Cyan

    $scFlag = if ($SelfContained) { "true" } else { "false" }
    dotnet publish $appProj `
        -c $Configuration `
        -r $rid `
        --self-contained $scFlag `
        -p:PublishSingleFile=false `
        -o $outDir

    if ($LASTEXITCODE -ne 0) {
        throw "Publish failed for runtime $rid."
    }

    if ($rid -like "linux-*") {
        Copy-Item (Join-Path $PSScriptRoot "linux\99-leapstart.rules") -Destination $outDir -Force
        Copy-Item (Join-Path $PSScriptRoot "linux\openleapstartmanager.png") -Destination $outDir -Force
    }
}

Write-Host "Publish complete: $outRoot" -ForegroundColor Green
