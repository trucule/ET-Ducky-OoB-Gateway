# Publishes ETDucky.Gateway as a self-contained single-folder build for support-friendly deployment.
# Example: .\packaging\publish-gateway.ps1 -Runtime win-x64 -Output dist\gateway-win-x64

param(
    [ValidateSet("win-x64", "linux-x64", "linux-arm64")]
    [string] $Runtime = "win-x64",
    [string] $Configuration = "Release",
    [string] $Output = ""
)

$ErrorActionPreference = "Stop"
$gatewayDir = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Output)) {
    $Output = Join-Path $gatewayDir "artifacts\gateway-$Runtime"
}

dotnet publish (Join-Path $gatewayDir "ETDucky.Gateway.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=false `
    -o $Output

Write-Host "Published to $Output"
