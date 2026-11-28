param([Parameter(Mandatory)][string] $File)

$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath $File -Raw
$namespace = [regex]::Match($source, '(?m)^namespace\s+([\w.]+);').Groups[1].Value
$classes = [regex]::Matches($source, '(?m)^public\s+(?:sealed\s+)?class\s+(\w+Tests)\b')
if (-not $namespace -or $classes.Count -eq 0) {
    throw "Could not identify the test classes in $File."
}
$filters = foreach ($class in $classes) {
    "FullyQualifiedName~$namespace.$($class.Groups[1].Value)."
}
$project = Join-Path $PSScriptRoot '..\tests\EchoWave.Tests\EchoWave.Tests.csproj'
dotnet test $project --configuration Release --filter ($filters -join '|')
exit $LASTEXITCODE
