[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$projectRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$apiRoot = [System.IO.Path]::GetFullPath((Join-Path $projectRoot '..\ClickUpAPI'))
$generator = Join-Path $PSScriptRoot 'ClickUp.CatalogGenerator\ClickUp.CatalogGenerator.csproj'
$v2 = Join-Path $apiRoot 'Specs\clickup-api-v2.kiota.json'
$v3 = Join-Path $apiRoot 'Specs\clickup-api-v3.kiota.json'
$output = Join-Path $projectRoot 'Generated\ClickUpOperationCatalog.g.json'

foreach ($spec in @($v2, $v3)) {
    if (-not (Test-Path -LiteralPath $spec -PathType Leaf)) {
        throw "Missing normalized ClickUp specification: $spec. Run ClickUpAPI\tools\generate-clients.ps1 first."
    }
}

dotnet run --project $generator --configuration Release -- $v2 $v3 $output
if ($LASTEXITCODE -ne 0) { throw 'Failed to generate the ClickUp operation catalog.' }
