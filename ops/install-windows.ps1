# Run this on a Windows 11 x64 computer to trust this build's public signing
# certificate in LocalMachine TrustedPeople and install the adjacent MSIX.
[CmdletBinding(SupportsShouldProcess)]
param()
$ErrorActionPreference='Stop'
$taskPackage=Get-ChildItem -LiteralPath $PSScriptRoot -Filter 'Calarm.Windows_*_x64.msix' | Select-Object -First 1
$taskCertificate=Join-Path $PSScriptRoot 'Calarm.cer'
if(-not $taskPackage -or -not (Test-Path -LiteralPath $taskCertificate)){throw 'Keep this script, Calarm.cer and the MSIX in the same folder'}
$taskCert=[Security.Cryptography.X509Certificates.X509Certificate2]::new($taskCertificate)
if($taskCert.Subject -ne 'CN=Calarm Local'){throw 'Unexpected signing certificate'}
Write-Output "Package: $($taskPackage.Name)"
Write-Output "Signing certificate SHA-1: $($taskCert.Thumbprint)"
if($PSCmdlet.ShouldProcess($taskPackage.Name,'Trust its code-signing certificate in LocalMachine TrustedPeople and install Calarm')){
    $taskTrustedPath='Cert:\LocalMachine\TrustedPeople\'+$taskCert.Thumbprint
    if(-not (Test-Path -LiteralPath $taskTrustedPath)){
        $taskAdmin=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        if(-not $taskAdmin){throw 'First installation: open PowerShell as administrator and run this script to trust this app certificate in LocalMachine TrustedPeople.'}
        Import-Certificate -FilePath $taskCertificate -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
    }
    $taskSignature=Get-AuthenticodeSignature -LiteralPath $taskPackage.FullName
    if($taskSignature.Status -ne 'Valid' -or $taskSignature.SignerCertificate.Thumbprint -ne $taskCert.Thumbprint){throw 'Package signature verification failed'}
    $taskExisting=Get-AppxPackage -Name Calarm.Desktop
    if($taskExisting -and $taskExisting.IsDevelopmentMode){Remove-AppxPackage -Package $taskExisting.PackageFullName -PreserveApplicationData}
    Add-AppxPackage -Path $taskPackage.FullName -ForceApplicationShutdown -ForceUpdateFromAnyVersion
    Write-Output 'Installed Calarm. Open it from the Start menu.'
}
