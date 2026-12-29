# The workflow may publish only the six named files from this exact version.
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$manifest=[xml](Get-Content -LiteralPath (Join-Path $root 'desktop/Calarm.Windows/Package.appxmanifest') -Raw)
$version=$manifest.Package.Identity.Version
$release=([version]$version).ToString(3)
$path=Join-Path $root "artifacts/Calarm-${release}-Windows11-x64.zip"
$package="Calarm.Windows_${version}_x64.msix"
$allowed=@($package,'Calarm.cer','Install-Calarm.ps1','使用说明.txt','LICENSE','SHA256SUMS.txt')
$zip=[IO.Compression.ZipFile]::OpenRead($path)
try {
    $entries=@($zip.Entries.FullName)
    if($entries.Count -ne $allowed.Count -or (Compare-Object $allowed $entries -CaseSensitive)){
        throw 'Unexpected Windows distribution contents'
    }
    $sums=[IO.StreamReader]::new($zip.GetEntry('SHA256SUMS.txt').Open())
    try{$checksums=$sums.ReadToEnd().Split("`n",[StringSplitOptions]::RemoveEmptyEntries).Trim()}finally{$sums.Dispose()}
    foreach($name in $allowed | Where-Object { $_ -ne 'SHA256SUMS.txt' }){
        $stream=$zip.GetEntry($name).Open()
        try{$hash=(Get-FileHash -InputStream $stream -Algorithm SHA256).Hash.ToLowerInvariant()}finally{$stream.Dispose()}
        if($checksums -cnotcontains "$hash  $name"){throw "Checksum mismatch for $name"}
    }
    $cert=$zip.GetEntry('Calarm.cer').Open()
    try{
        $bytes=[byte[]]::new($zip.GetEntry('Calarm.cer').Length)
        $cert.ReadExactly($bytes,0,$bytes.Length)
        $public=[Security.Cryptography.X509Certificates.X509Certificate2]::new($bytes)
        if($public.HasPrivateKey -or $public.Subject -ne 'CN=Calarm Local'){throw 'Expected a public Calarm signing certificate'}
    }finally{$cert.Dispose()}

    $msix=$zip.GetEntry($package).Open()
    try {
        $app=[IO.Compression.ZipArchive]::new($msix,[IO.Compression.ZipArchiveMode]::Read)
        try {
            foreach($required in 'AppxSignature.p7x','LICENSE','Calarm.Core.dll','Calarm.Windows.dll'){
                if(-not $app.GetEntry($required)){throw "Missing package entry $required"}
            }
            foreach($file in $app.Entries){
                if($file.FullName -match '(^|/)(LocalState|accounts|backups|\.ssh|\.git|\.env[^/]*)(/|$)|(^|/)preferences\.json|\.(dpapi|invite|key|ppk|pem|pfx|p12|pdb|log|bak)(-|\.|$)|\.(sqlite3?|db)(-(wal|shm|journal))?(\.(bak|backup|tmp))?$'){
                    throw 'Private data or debugging files found inside MSIX'
                }
                if($file.Name -notin 'Calarm.Core.dll','Calarm.Windows.dll','Calarm.Windows.exe'){continue}
                $stream=$file.Open()
                try{
                    $bytes=[byte[]]::new($file.Length)
                    $stream.ReadExactly($bytes,0,$bytes.Length)
                }finally{$stream.Dispose()}
                # .NET constants use UTF-16, metadata and native paths include ASCII.
                $content=[Text.Encoding]::UTF8.GetString($bytes).Replace([string][char]0,'')
                if($content.Contains($root,[StringComparison]::OrdinalIgnoreCase) -or $content -match '([A-Z]:[\\/]Users[\\/]|-----BEGIN [A-Z ]*PRIVATE KEY-----)'){
                    throw 'Local build path or private key in application code'
                }
                # The executable includes Windows manifest namespaces and .NET apphost help.
                foreach($url in [regex]::Matches($content,'https?://[a-z0-9.\-:\[\]]+','IgnoreCase')){
                    if($url.Value -notin 'http://127.0.0.1:39361','http://schemas.microsoft.com','https://aka.ms'){
                        throw "Review unexpected hard-coded URL in $($file.Name)"
                    }
                }
                if($file.Name -eq 'Calarm.Core.dll' -and -not $content.Contains('http://127.0.0.1:39361/')){
                    throw 'Missing loopback default'
                }
            }
        }finally{$app.Dispose()}
    }finally{$msix.Dispose()}
    [pscustomobject]@{Path=$path;SHA256=(Get-FileHash -LiteralPath $path).Hash;Signer=$public.Thumbprint}
}finally{$zip.Dispose()}
