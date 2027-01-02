#Requires -Version 7.4
#Requires -RunAsAdministrator
# A separate service build is required for interactive enrollment.
param(
    [Parameter(Mandatory)][ValidateSet('Fixture','RotateFixture','Pair35','Observe35','Revoke')][string]$Action,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$Binding
)
$ErrorActionPreference='Stop'

# Only the paired installer may open this window. Read the control without
# returning the password to the PowerShell pipeline or creating a script string.
function New-InteractiveEnvelope34([Security.Cryptography.RSA]$Key,[byte[]]$Pin) {
    if (![Environment]::UserInteractive -or $env:GITHUB_ACTIONS -or $Pin.Length -ne 32) { throw 'No interactive enrollment' }
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

public static class RecoveryInput34 {
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, [Out] char[] buffer, int limit);
    public static byte[] Wrap(IntPtr window, RSA key, byte[] pin) {
        char[] text=new char[258];
        byte[] raw=null;
        try {
            int length=GetWindowText(window,text,text.Length);
            if(length<8 || length>256) throw new InvalidOperationException();
            for(int i=0;i<length;i++) if(char.IsControl(text[i])) throw new InvalidOperationException();
            int n=Encoding.UTF8.GetByteCount(text,0,length);
            if(n>256) throw new InvalidOperationException();
            raw=new byte[pin.Length+n];
            pin.CopyTo(raw,0);
            Encoding.UTF8.GetBytes(text,0,length,raw,pin.Length);
            return key.Encrypt(raw,RSAEncryptionPadding.OaepSHA256);
        } finally {
            Array.Clear(text,0,text.Length);
            if(raw!=null) CryptographicOperations.ZeroMemory(raw);
        }
    }
}
'@
    $form=[Windows.Forms.Form]::new()
    $inputBox=[Windows.Forms.TextBox]::new()
    try {
        $form.Text=if($Action -eq 'Observe35'){'Read-only verification / dedicated test account only'}else{'Recovery sender / dedicated test account only'}
        $form.StartPosition='CenterScreen'
        $form.ClientSize=[Drawing.Size]::new(520,130)
        $label=[Windows.Forms.Label]::new()
        $label.Text='Enter the approved test App Password. Never use a sign-in password.'
        $label.SetBounds(14,10,490,32)
        $inputBox.UseSystemPasswordChar=$true
        $inputBox.MaxLength=257
        $inputBox.SetBounds(14,45,490,32)
        $accept=[Windows.Forms.Button]::new()
        $accept.Text='Protect for sender'
        $accept.SetBounds(180,85,150,32)
        $accept.DialogResult='OK'
        $form.Controls.AddRange(@($label,$inputBox,$accept))
        if($form.ShowDialog() -ne 'OK'){ throw 'Enrollment cancelled' }
        return ,([RecoveryInput34]::Wrap($inputBox.Handle,$Key,$Pin))
    } finally {
        $inputBox.Clear()
        $form.Dispose()
    }
}

function Write-VaultRecord34([string]$Path,[byte[]]$Bytes) {
    $out=[IO.File]::Open($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try {
        $out.Write($Bytes)
        $out.Flush($true)
    } finally { $out.Dispose() }
}

$base=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'OpenCfDrive.Recovery33'
$sender='OCFDRecoverySender33'
$dir=Join-Path $base 'Vault'
foreach ($name in $base,$dir,"$base\ownership.json","$base\policy.json"){
    if ((Get-Item -LiteralPath $name -Force).Attributes -band 1024) { throw 'Unsafe enrollment path' }
}
$owner=Get-Content -LiteralPath "$base\ownership.json" -Raw|ConvertFrom-Json
$policy=Get-Content -LiteralPath "$base\policy.json" -Raw|ConvertFrom-Json
if($owner.ID -cne $Binding -or $policy.ID -cne $Binding -or $policy.Version -notin 33,35,36){ throw 'Deployment mismatch' }
$revoked="$dir\revoked"
$active="$dir\enrollment.active"
if($Action -eq 'Revoke'){
    if(!(Test-Path -LiteralPath $revoked)){Write-VaultRecord34 $revoked ([Text.Encoding]::ASCII.GetBytes($Binding))}
    return
}
$live=$Action -in 'Pair35','Observe35'
if (($Action -eq 'Observe35') -ne ($policy.Version -eq 36) -or $live -ne ($policy.Version -in 35,36) -or ($live -and ($env:CI -or $env:GITHUB_ACTIONS -or
    $policy.Request -cne (Get-FileHash -LiteralPath "$base\request.json").Hash.ToLowerInvariant() -or
    $policy.Transfer -cne (Get-FileHash -LiteralPath "$base\Import\handoff.json").Hash.ToLowerInvariant()))) {throw 'Wrong enrollment purpose'}
$service=Get-CimInstance Win32_Service -Filter "Name='$sender'"
$sid=([Security.Principal.NTAccount]::new("NT SERVICE\$sender")).Translate([Security.Principal.SecurityIdentifier])
$admins=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system=[Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$exe="$base\$sender.exe"
$stamp=(Get-FileHash -LiteralPath "$base\policy.json").Hash.ToLowerInvariant()
if($service.StartName -ne "NT SERVICE\$sender" -or $service.State -ne 'Stopped' -or $service.PathName -ne ('"'+$exe+'"') -or
   (Get-FileHash -LiteralPath $exe).Hash -ne $policy.Image -or $owner.Image -ne $policy.Image -or
   (Test-Path -LiteralPath $revoked) -or (Test-Path -LiteralPath "$base\enabled") -or
   [IO.File]::ReadAllText("$base\provision") -cne $stamp -or [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() -ge $policy.Until){
    throw 'No enrollment window'
}
$acl=Get-Acl -LiteralPath $dir
if(!$acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]) -ne $admins){ throw 'Vault ownership' }
foreach($ace in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){
    if($ace.IdentityReference -in $admins,$system){continue}
    if($ace.IdentityReference -ne $sid -or ([int]$ace.FileSystemRights -band 0xD0156)){throw 'Vault access'}
}

# Provisioning creates the files under the restricted sender token. Return
# ownership and DACL control to Administrators before releasing the envelope.
foreach($name in 'key.dpapi','public.der','canary'){
    $file=Join-Path $dir $name
    $info=Get-Item -LiteralPath $file -Force
    if(($info.Attributes -band 1024) -or $info.LinkType -or $info.Length -gt 8192){throw 'Unexpected key file'}
    # Keep inherited permissions so retirement removes the service's access
    # from child files as well as the parent directory.
    $descriptor=Get-Acl -LiteralPath $file
    if($descriptor.AreAccessRulesProtected -or
        $descriptor.GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier]).Count -ne 0){ throw 'Unexpected file ACL' }
    foreach($ace in $descriptor.GetAccessRules($false,$true,[Security.Principal.SecurityIdentifier])){
        if($ace.IdentityReference -in $admins,$system){continue}
        if($ace.IdentityReference -ne $sid -or ([int]$ace.FileSystemRights -band 0xD0156)){throw 'Vault file access'}
    }
    $descriptor.SetOwner($admins)
    Set-Acl -LiteralPath $file -AclObject $descriptor
    if((Get-Acl -LiteralPath $file).GetOwner([Security.Principal.SecurityIdentifier]) -ne $admins){ throw 'Vault file ownership' }
}
$key=[Security.Cryptography.RSA]::Create()
try {
    $der=[IO.File]::ReadAllBytes("$dir\public.der")
    $read=0
    $key.ImportSubjectPublicKeyInfo($der,[ref]$read)
    if($read -ne $der.Length -or $key.KeySize -ne 3072){throw 'Invalid sender key'}
    $fingerprint=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($der)).ToLowerInvariant()
    $purpose=if($Action -eq 'Observe35'){'observe-pair-v1'}elseif($live){'restricted-pair-v1'}else{'create-fixture-v1'}
    $context="OpenCfDrive/SCM/$purpose|$($sid.Value)|$base|$stamp|$fingerprint"
    $pin=[Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($context))
    if($live){
        if(Test-Path -LiteralPath $active){throw 'Already provisioned'}
        $cipher=New-InteractiveEnvelope34 $key $pin
    }else{
        $fixture=[byte[]]($pin+[Text.Encoding]::ASCII.GetBytes('fixture-only'))
        $cipher=$key.Encrypt($fixture,[Security.Cryptography.RSAEncryptionPadding]::OaepSHA256)
    }
    if($Action -eq 'RotateFixture'){
        $old=(Get-FileHash -LiteralPath $active).Hash.ToLowerInvariant()
        [IO.File]::Move($active,"$dir\retired-$old")
    }
    Write-VaultRecord34 $active $cipher
} finally {
    $key.Dispose()
}
