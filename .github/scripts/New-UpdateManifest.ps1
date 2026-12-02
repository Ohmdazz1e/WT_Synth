param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$Tag,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][AllowEmptyString()][string]$Notes
)

$ErrorActionPreference = 'Stop'
$publicKey = $env:WtSynthUpdatePublicKey
$privateKey = $env:WTSYNTH_UPDATE_SIGNING_KEY
if (-not $publicKey -or -not $privateKey) {
    throw 'Configure WTSYNTH_UPDATE_PUBLIC_KEY and WTSYNTH_UPDATE_SIGNING_KEY before publishing signed updates.'
}

$file = Get-Item -LiteralPath $Executable
$metadata = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName)
$fileVersion = [version]$metadata.FileVersion
$displayVersion = $fileVersion.ToString(3)
if ($fileVersion.Revision -gt 0) { $displayVersion += "-r$($fileVersion.Revision)" }
if ($fileVersion.Revision -lt 0 -or ($metadata.ProductVersion -split '\+')[0] -cne $displayVersion -or
    ($Tag -cne "WT_Synth_V$displayVersion" -and $Tag -cne "v$displayVersion")) {
    throw "The release tag, product version and file version disagree for $($file.Name)."
}
if ($file.Length -le 0 -or $file.Length -gt 128MB) {
    throw 'The executable size is outside the update client limits.'
}
if ($Notes.Length -gt 8000) { $Notes = $Notes.Substring(0, 8000) }

$payload = [ordered]@{
    schema = 1
    version = $displayVersion
    fileVersion = $fileVersion.ToString()
    tag = $Tag
    url = "https://github.com/Ohmdazz1e/WT_Synth/releases/download/$Tag/WtSynth.exe"
    size = $file.Length
    sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    notes = $Notes
}
$bytes = [System.Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Compress))

Add-Type @'
using System;
using System.Security.Cryptography;

public static class WtSynthReleaseSigner
{
    public static string Sign(byte[] payload, string privateKey, string publicKey)
    {
        byte[] keyBytes = Convert.FromBase64String(privateKey);
        using RSA rsa = RSA.Create();
        try
        {
            rsa.ImportPkcs8PrivateKey(keyBytes, out int read);
            if (read != keyBytes.Length || rsa.KeySize < 2048 ||
                Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()) != publicKey.Trim())
                throw new CryptographicException("The release signing key must match the embedded public key.");
            return Convert.ToBase64String(rsa.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }
}
'@

$envelope = [ordered]@{
    payload = [System.Convert]::ToBase64String($bytes)
    signature = [WtSynthReleaseSigner]::Sign($bytes, $privateKey, $publicKey)
}
$json = $envelope | ConvertTo-Json -Compress
if ([System.Text.Encoding]::UTF8.GetByteCount($json) -gt 128KB) {
    throw 'The update manifest exceeds the update client size limit.'
}
[System.IO.File]::WriteAllText([System.IO.Path]::GetFullPath($Output), $json, [System.Text.UTF8Encoding]::new($false))
