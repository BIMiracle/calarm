param([switch]$Sign,[switch]$SkipTests)
$ErrorActionPreference='Stop'
$taskWorkspace=Split-Path -Parent $PSScriptRoot
Push-Location $taskWorkspace
try {
    if(-not $SkipTests){dotnet test desktop/Calarm.Core.Tests/Calarm.Core.Tests.csproj -p:RestoreLockedMode=true --nologo;if($LASTEXITCODE -ne 0){throw 'Core tests failed'}}
    dotnet restore desktop/Calarm.Windows/Calarm.Windows.csproj -p:Platform=x64 --locked-mode
    if($LASTEXITCODE -ne 0){throw 'Locked Windows restore failed'}
    dotnet build desktop/Calarm.Windows/Calarm.Windows.csproj -c Release -p:Platform=x64 -p:GenerateAppxPackageOnBuild=true -p:UapAppxPackageBuildMode=SideloadOnly -p:AppxSymbolPackageEnabled=false --no-restore
    if($LASTEXITCODE -ne 0){throw 'Windows package build failed'}
    $taskManifest=[xml](Get-Content -LiteralPath 'desktop/Calarm.Windows/Package.appxmanifest' -Raw)
    $taskVersion=$taskManifest.Package.Identity.Version
    $taskPackage=Get-Item -LiteralPath "artifacts/Calarm.Windows_${taskVersion}_x64_Test/Calarm.Windows_${taskVersion}_x64.msix"
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install-windows.ps1') -Destination (Join-Path $taskPackage.DirectoryName 'Install-Calarm.ps1') -Force
    if($Sign){
        $taskCert=Get-ChildItem Cert:\CurrentUser\My | Where-Object {$_.Subject -eq 'CN=Calarm Local' -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(30)} | Sort-Object NotAfter -Descending | Select-Object -First 1
        if(-not $taskCert){$taskCert=New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=Calarm Local' -CertStoreLocation Cert:\CurrentUser\My -KeyExportPolicy NonExportable -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(2)}
        $taskSignTool=Get-ChildItem -Path "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\signtool.exe" -File |
            Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
        if(-not $taskSignTool){throw 'Install Windows SDK x64 signing tools'}
        & $taskSignTool sign /fd SHA256 /sha1 $taskCert.Thumbprint $taskPackage.FullName
        if($LASTEXITCODE -ne 0){throw 'MSIX signing failed'}
        Export-Certificate -Cert $taskCert -FilePath (Join-Path $taskPackage.DirectoryName 'Calarm.cer') -Force | Out-Null
        & (Join-Path $PSScriptRoot 'verify-package.ps1') -PackagePath $taskPackage.FullName -CertificatePath (Join-Path $taskPackage.DirectoryName 'Calarm.cer')
        Write-Output "Signed package with local code-signing certificate: $($taskCert.Thumbprint)"
        & (Join-Path $PSScriptRoot 'package-windows.ps1') -PackageDirectory $taskPackage.DirectoryName
    }
    Get-FileHash -Algorithm SHA256 -LiteralPath $taskPackage.FullName
}finally{Pop-Location}
