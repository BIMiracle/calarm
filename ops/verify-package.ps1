param([Parameter(Mandatory)][string]$PackagePath,[Parameter(Mandatory)][string]$CertificatePath)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Security.Cryptography.Pkcs
$taskCert=[Security.Cryptography.X509Certificates.X509Certificate2]::new((Resolve-Path -LiteralPath $CertificatePath).Path)
$taskZip=[IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackagePath).Path)
$taskHash=[Security.Cryptography.SHA256]::Create()
try{
    $taskSignatureStream=$taskZip.GetEntry('AppxSignature.p7x').Open();$taskSignature=[IO.MemoryStream]::new()
    try{$taskSignatureStream.CopyTo($taskSignature);$taskBytes=$taskSignature.ToArray()}finally{$taskSignatureStream.Dispose();$taskSignature.Dispose()}
    if([Text.Encoding]::ASCII.GetString($taskBytes,0,4) -ne 'PKCX'){throw 'Invalid Appx signature prefix'}
    $taskCms=[Security.Cryptography.Pkcs.SignedCms]::new();$taskCms.Decode($taskBytes[4..($taskBytes.Length-1)]);$taskCms.CheckSignature($true)
    if($taskCms.SignerInfos.Count -ne 1 -or $taskCms.SignerInfos[0].Certificate.Thumbprint -ne $taskCert.Thumbprint){throw 'Unexpected package signer'}
    $taskMapReader=[IO.StreamReader]::new($taskZip.GetEntry('AppxBlockMap.xml').Open())
    try{$taskMap=[xml]$taskMapReader.ReadToEnd()}finally{$taskMapReader.Dispose()}
    if($taskMap.BlockMap.HashMethod -ne 'http://www.w3.org/2001/04/xmlenc#sha256'){throw 'Unexpected block hash algorithm'}
    $taskBuffer=[byte[]]::new(65536);$taskFiles=0
    foreach($taskFile in $taskMap.BlockMap.File){
        $taskName=$taskFile.Name.Replace('\','/');$taskEntry=$taskZip.GetEntry($taskName)
        if(-not $taskEntry -or $taskEntry.Length -ne [long]$taskFile.Size){throw "Package entry size mismatch: $taskName"}
        $taskStream=$taskEntry.Open();$taskRemaining=$taskEntry.Length
        try{
            foreach($taskBlock in $taskFile.Block){
                $taskCount=[int][Math]::Min(65536,$taskRemaining);$taskStream.ReadExactly($taskBuffer,0,$taskCount)
                $taskActual=[Convert]::ToBase64String($taskHash.ComputeHash($taskBuffer,0,$taskCount))
                if($taskActual -ne $taskBlock.Hash){throw "Package block hash mismatch: $taskName"}
                $taskRemaining-=$taskCount
            }
            if($taskRemaining -ne 0){throw "Incomplete block map: $taskName"}
        }finally{$taskStream.Dispose()}
        $taskFiles++
    }
    [pscustomobject]@{SignatureCryptography='Valid';VerifiedPayloadFiles=$taskFiles;SigningCertificate=$taskCert.Thumbprint;CertificateTrust='Not modified by this verification'} | ConvertTo-Json -Compress
}finally{$taskHash.Dispose();$taskZip.Dispose()}
