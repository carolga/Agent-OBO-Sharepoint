param(
    [Parameter(Mandatory = $true)]
    [string]$Registry,
    [string]$Tag = "phase1-private"
)

$ErrorActionPreference = "Stop"
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$project = Join-Path $repositoryRoot "src\Underwriting.Api\Underwriting.Api.csproj"
$publishDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "underwriting-api-publish-$([guid]::NewGuid().ToString('N'))"
$image = "$Registry/underwriting-api:$Tag"

try {
    dotnet publish $project --configuration Release --output $publishDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    docker build --platform linux/amd64 `
        --file (Join-Path $PSScriptRoot "Dockerfile.api-runtime") `
        --tag $image `
        $publishDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "docker build failed with exit code $LASTEXITCODE."
    }

    $platform = docker image inspect $image --format "{{.Os}}/{{.Architecture}}"
    if ($LASTEXITCODE -ne 0 -or $platform -ne "linux/amd64") {
        throw "Expected a linux/amd64 image, got '$platform'."
    }

    Write-Output "Built $image ($platform)."
}
finally {
    if (Test-Path -LiteralPath $publishDirectory) {
        Remove-Item -LiteralPath $publishDirectory -Recurse -Force
    }
}
