param([string]$PackageDirectory)
$ErrorActionPreference='Stop'
$taskManifest=[xml](Get-Content -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'desktop\Calarm.Windows\Package.appxmanifest') -Raw)
$taskVersion=$taskManifest.Package.Identity.Version
$taskReleaseVersion=([version]$taskVersion).ToString(3)
if(-not $PackageDirectory){$PackageDirectory=Join-Path (Split-Path -Parent $PSScriptRoot) "artifacts\Calarm.Windows_${taskVersion}_x64_Test"}
$taskDir=(Resolve-Path -LiteralPath $PackageDirectory).Path
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install-windows.ps1') -Destination (Join-Path $taskDir 'Install-Calarm.ps1') -Force
Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'LICENSE') -Destination (Join-Path $taskDir 'LICENSE') -Force
$taskCert=[Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $taskDir 'Calarm.cer'))
$taskNotes=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'windows-readme.txt')).Replace('{{CERT_THUMBPRINT}}',$taskCert.Thumbprint).Replace('{{APP_VERSION}}',$taskReleaseVersion)
[IO.File]::WriteAllText((Join-Path $taskDir '使用说明.txt'),$taskNotes)
$taskFiles=@("Calarm.Windows_${taskVersion}_x64.msix",'Calarm.cer','Install-Calarm.ps1','使用说明.txt','LICENSE') | ForEach-Object {Join-Path $taskDir $_}
$taskSums=$taskFiles | ForEach-Object {$h=Get-FileHash -LiteralPath $_ -Algorithm SHA256;$h.Hash.ToLowerInvariant()+'  '+[IO.Path]::GetFileName($_)}
$taskSumFile=Join-Path $taskDir 'SHA256SUMS.txt';[IO.File]::WriteAllLines($taskSumFile,$taskSums)
$taskZip=Join-Path (Split-Path -Parent $taskDir) "Calarm-${taskReleaseVersion}-Windows11-x64.zip"
Compress-Archive -LiteralPath ($taskFiles+$taskSumFile) -DestinationPath $taskZip -Force
$taskItem=Get-Item -LiteralPath $taskZip;$taskDigest=Get-FileHash -LiteralPath $taskZip -Algorithm SHA256
[pscustomobject]@{Path=$taskZip;SizeMB=[math]::Round($taskItem.Length/1MB,1);SHA256=$taskDigest.Hash.ToLowerInvariant()} | ConvertTo-Json -Compress
