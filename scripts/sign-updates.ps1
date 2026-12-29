# Requires PowerShell 7 on the Windows release machine.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$Folder
)
$ErrorActionPreference='Stop'
$keyFolder=Join-Path $env:LOCALAPPDATA 'MintOtpReleaseKeys'
$keyFile=Join-Path $keyFolder 'updates-p256-v1.dpapi'
$signer=[System.Security.Cryptography.ECDsa]::Create()
$signer.GenerateKey([Security.Cryptography.ECCurve]::CreateFromFriendlyName("nistP256"))
$scope=[System.Security.Cryptography.DataProtectionScope]::CurrentUser
if (!(Test-Path -LiteralPath $keyFile -PathType Leaf)) { throw "Missing release signing key for this Windows account" }
try {
    $keyBytes=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($keyFile),$null,$scope)
    try { $signer.ImportPkcs8PrivateKey($keyBytes,[ref]$null) } finally { [Security.Cryptography.CryptographicOperations]::ZeroMemory($keyBytes) }

    $publicKey=[Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo())
    $source=Join-Path $PSScriptRoot '../src/MintOtp/Services/UpdateInstaller.cs'
    if (![IO.File]::ReadAllText($source).Contains('"'+$publicKey+'"')) {throw "Signing key does not match the updater"}
    $hashAlgorithm=[Security.Cryptography.HashAlgorithmName]::SHA256
    $format=[Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation
    foreach ($name in "MintOtp-$Version-Windows-x64-Portable.exe","Mint-$Version-AppleSilicon.dmg") {
        $file=Get-Item -LiteralPath (Join-Path $Folder $name)
        $digest=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $message=[Text.Encoding]::UTF8.GetBytes($name+"`n"+$digest)
        $signature=$signer.SignData($message,$hashAlgorithm,$format)
        if (!$signer.VerifyData($message,$signature,$hashAlgorithm,$format)) {throw "Signature verification failed"}
        [IO.File]::WriteAllBytes(($file.FullName+".sig"),$signature)
        Write-Output "$digest  $name"
    }
}
finally { $signer.Dispose() }
