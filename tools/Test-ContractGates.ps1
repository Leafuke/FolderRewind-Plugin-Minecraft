param(
    [Parameter(Mandatory)][string]$PackageRoot,
    [Parameter(Mandatory)][string]$CandidateProvenance,
    [string]$EvidenceDirectory = (Join-Path $PSScriptRoot '../artifacts/test-results/contract-gates')
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$repo = Split-Path $PSScriptRoot -Parent
$verify = Join-Path $PSScriptRoot 'Verify-Contract.ps1'
$candidatePath = [IO.Path]::GetFullPath($CandidateProvenance)
$candidate = Get-Content -LiteralPath $candidatePath -Raw | ConvertFrom-Json
if ($candidate.sourceState -cne 'development-candidate') { throw 'Supply a development candidate provenance file.' }
$contract = Get-Content -LiteralPath (Join-Path $repo 'contracts/source-manifest.json') -Raw | ConvertFrom-Json
$packageName = "folderrewind.plugin.abstractions.$($contract.version).nupkg"
$assemblyEntry = 'lib/net10.0/FolderRewind.Plugin.Abstractions.dll'
$sourcePackage = Join-Path $PackageRoot $packageName
$sourceReference = Join-Path $PackageRoot $assemblyEntry
$fixture = Join-Path ([IO.Path]::GetFullPath($EvidenceDirectory)) ([guid]::NewGuid().ToString('N'))
$package = Join-Path $fixture $packageName
$reference = Join-Path $fixture $assemblyEntry
New-Item -ItemType Directory -Path (Split-Path -Parent $reference) -Force | Out-Null
Copy-Item -LiteralPath $sourceReference -Destination $reference

function Assert-ContractCheck([string]$Name, [string]$ExpectedError, [string[]]$ExtraArguments) {
    $messages = & pwsh -NoProfile -NonInteractive -File $verify -ReferencePath $reference -PackageRoot $fixture @ExtraArguments 2>&1
    $exitCode = $LASTEXITCODE
    $messages | Set-Content -LiteralPath (Join-Path $fixture "$Name.log")
    if ($ExpectedError) {
        if ($exitCode -eq 0 -or ($messages -join [Environment]::NewLine) -notmatch [regex]::Escape($ExpectedError)) {
            throw "Unexpected verification result for '$Name' (exit $exitCode). See $fixture."
        }
    } elseif ($exitCode -ne 0) {
        throw "Verification failed for '$Name' (exit $exitCode). See $fixture."
    }
}

Assert-ContractCheck 'missing-package' 'The restored SDK package is missing'
Copy-Item -LiteralPath $sourcePackage -Destination $package
Assert-ContractCheck 'valid-public-package'
Add-Content -LiteralPath $package -Value 'Modified package'
Assert-ContractCheck 'modified-package' 'Restored SDK package SHA-256 differs from provenance'
Copy-Item -LiteralPath $sourcePackage -Destination $package -Force
Add-Content -LiteralPath $reference -Value 'Modified reference'
Assert-ContractCheck 'modified-reference' 'Actual resolved SDK DLL is missing or its SHA-256 differs from provenance'
Copy-Item -LiteralPath $sourceReference -Destination $reference -Force
Assert-ContractCheck 'candidate-without-opt-in' 'A provenance override requires explicit AllowDevelopmentContract=true' @(
    '-Provenance', $candidatePath
)
Write-Output "Passed SDK provenance checks. Evidence: $fixture"
