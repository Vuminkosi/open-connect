[CmdletBinding()]
param(
    [switch] $Security,
    [switch] $ContractParity
)

$ErrorActionPreference = 'Stop'

if ($Security) {
    # Use NuGetAudit (VulnerabilityInfo v3 feed) in locked mode across all direct and transitive
    # packages at every severity (NU1901-NU1904) and fail closed on audit-source errors (NU1900).
    $securityReport = dotnet restore OpenConnect.slnx --locked-mode --force `
        '-p:NuGetAudit=true' `
        '-p:NuGetAuditMode=all' `
        '-p:NuGetAuditLevel=low' `
        '-p:WarningsAsErrors=NU1900%3BNU1901%3BNU1902%3BNU1903%3BNU1904' `
        '-p:WarningsNotAsErrors=' 2>&1 | Out-String
    $exitCode = $LASTEXITCODE
    $securityReport | Write-Output
    if ($exitCode -ne 0 -or $securityReport -match '\bNU190[0-4]\b') {
        Write-Error 'Vulnerable dependencies or NuGet audit errors were reported; resolve the advisories before merging.'
        exit $(if ($exitCode -ne 0) { $exitCode } else { 1 })
    }
}

if ($ContractParity) {
    $contractTestProjects = @(Get-ChildItem -Path 'tests' -Filter '*Contract*.csproj' -Recurse -ErrorAction SilentlyContinue)
    if ($contractTestProjects.Count -eq 0) {
        Write-Error 'Contract parity cannot be verified: no tests/*Contract*.csproj project was found. Add a contract test project or wire the pinned Python contract validator before allowing CI to pass.'
        exit 1
    }
    else {
        foreach ($project in $contractTestProjects) {
            dotnet test $project.FullName -c Release --no-build --filter 'Category=Contract|FullyQualifiedName~Contract'
            if ($LASTEXITCODE -ne 0) {
                exit $LASTEXITCODE
            }
        }
    }
}

if (-not $Security -and -not $ContractParity) {
    dotnet restore OpenConnect.slnx --locked-mode
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    dotnet build OpenConnect.slnx -c Release --no-restore -warnaserror
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    dotnet test OpenConnect.slnx -c Release --no-build
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    dotnet format OpenConnect.slnx --verify-no-changes --no-restore
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
