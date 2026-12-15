# Run using authorized corporate Windows identity, not as an arbitrary SQL login.
# Local Portal TEST only. Password entered via secure prompt, never passed on command line.
[CmdletBinding()]
param(
 [Parameter(Mandatory=$true)][ValidateSet('ProvisionLocal','ResetLocal','DisableLocal','RevokeLocal','ProvisionAD','ChangeADAccess','DisableAD','EnableAD','RevokeAD')][string]$Action,
 [Parameter(Mandatory=$true)][string]$Username,
 [ValidateSet('FINANCE','LOGISTICS','SYSTEM_ADMIN')][string]$Role,
 [ValidateSet('1000','6000')][string]$Site,
 [ValidateRange(1,7)][int]$Days=7
)
$ErrorActionPreference='Stop'
if(@(Get-NetTCPConnection -LocalPort 7245 -State Listen -ErrorAction SilentlyContinue).Count -gt 0){throw 'STOP_PORTAL_API_FIRST'}
if(@(Get-CimInstance Win32_Process | Where-Object {$_.Name -match '^FinanceLogistics\.(Api|Worker)\.exe$' -or ($_.Name -eq 'dotnet.exe' -and $_.CommandLine -match 'FinanceLogistics\.(Api|Worker)\.dll')}).Count -gt 0){throw 'STOP_PORTAL_PROCESSES_FIRST'}
$actor=[Security.Principal.WindowsIdentity]::GetCurrent().User
if($null -eq $actor -or $actor.Value -notmatch '^S-1-5-21-'){throw 'CORPORATE_WINDOWS_IDENTITY_REQUIRED'}
$local=$Action.EndsWith('Local')
$salt=$null;$hash=$null;$upn=$null;$display=$null
$roleValue=$null;$siteValue=$null
if($local){
 $sam=$Username.Trim().ToUpperInvariant()
 $allowed=@{'TEST.ITADMIN'=@('SYSTEM_ADMIN',$null);'TEST.FINANCE'=@('FINANCE',$null);'TEST.LOGISTICS1000'=@('LOGISTICS','1000');'TEST.LOGISTICS6000'=@('LOGISTICS','6000')}
 if(-not $allowed.ContainsKey($sam)){throw 'RESERVED_LOCAL_TEST_ALIAS_REQUIRED'}
 if($Role -or $Site){throw 'LOCAL_TEST_ROLE_AND_SITE_ARE_FIXED'}
 $target='LOCALTEST:'+$sam;$display='LOCAL TEST - '+$sam.ToLowerInvariant()
 $roleValue=$allowed[$sam][0];$siteValue=$allowed[$sam][1]
}else{
 if($Username.Trim() -match '^(?i:TEST\.)'){throw 'RESERVED_LOCAL_TEST_ALIAS'}
 Import-Module ActiveDirectory -ErrorAction Stop
 $ad=Get-ADUser -Identity $Username.Trim() -Properties UserPrincipalName,DisplayName,Enabled -ErrorAction Stop
 if($null -eq $ad.SID -or $ad.SID.AccountDomainSid.Value -ne $actor.AccountDomainSid.Value){throw 'AD_ACCOUNT_MUST_BE_IN_GRANTOR_CORPORATE_DOMAIN'}
 if($Action -in @('ProvisionAD','EnableAD') -and -not $ad.Enabled){throw 'DIRECTORY_ACCOUNT_DISABLED'}
 $target=$ad.SID.Value;$sam=[string]$ad.SamAccountName;$upn=[string]$ad.UserPrincipalName;$display=[string]$ad.DisplayName
 if([string]::IsNullOrWhiteSpace($upn) -or [string]::IsNullOrWhiteSpace($sam)){throw 'AD_UPN_AND_SAM_REQUIRED'}
 if([string]::IsNullOrWhiteSpace($display)){$display=$sam}
 if($Action -in @('ProvisionAD','ChangeADAccess')){
  if(-not $Role){throw 'ROLE_REQUIRED'}
  if(($Role -eq 'LOGISTICS' -and -not $Site) -or ($Role -ne 'LOGISTICS' -and $Site)){throw 'INVALID_ROLE_SITE'}
  $roleValue=$Role;if($Site){$siteValue=$Site}
 }elseif($Role -or $Site){throw 'ROLE_SITE_NOT_ALLOWED_FOR_THIS_ACTION'}
}
if($target -eq $actor.Value){throw 'CANNOT_CHANGE_OWN_ADMINISTRATOR_ACCOUNT'}
Write-Host "Action: $Action | Account: $sam | Role: $roleValue | Site: $siteValue | Local: $local"
if((Read-Host 'Confirm authorized account change, current DB backup and stopped writers; type APPLY ACCOUNT') -cne 'APPLY ACCOUNT'){throw 'ACCOUNT_CHANGE_CANCELLED'}
$c=New-Object System.Data.SqlClient.SqlConnection 'Data Source=(localdb)\MSSQLLocalDB;Initial Catalog=FinanceLogistics_Dev_M1_Portal_Test;Integrated Security=True;Encrypt=False;Connect Timeout=10;'
$cmd=$null
try{
 if($Action -in @('ProvisionLocal','ResetLocal')){
  $secure=Read-Host 'New unique Local TEST password (16-128 characters)' -AsSecureString
  $confirm=Read-Host 'Repeat Local TEST password' -AsSecureString
  $ptr=[IntPtr]::Zero;$ptr2=[IntPtr]::Zero;$derive=$null;$rng=$null;$plain=$null;$plain2=$null
  try{
   $ptr=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure);$ptr2=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($confirm)
   $plain=[Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr);$plain2=[Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr2)
   if($plain.Length -lt 16 -or $plain.Length -gt 128 -or [string]::IsNullOrWhiteSpace($plain) -or -not [string]::Equals($plain,$plain2,[StringComparison]::Ordinal)){throw 'PASSWORD_POLICY_OR_CONFIRMATION_FAILED'}
   $salt=New-Object byte[] 32;$rng=[Security.Cryptography.RandomNumberGenerator]::Create();$rng.GetBytes($salt)
   # .NET Framework 4.7.2+ constructor; same PBKDF2-HMAC-SHA256/UTF8 contract as .NET 10 API.
   $derive=[Security.Cryptography.Rfc2898DeriveBytes]::new($plain,$salt,600000,[Security.Cryptography.HashAlgorithmName]::SHA256)
   $hash=$derive.GetBytes(32)
  }finally{
   if($null -ne $derive){$derive.Dispose()};if($null -ne $rng){$rng.Dispose()}
   if($ptr -ne [IntPtr]::Zero){[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)}
   if($ptr2 -ne [IntPtr]::Zero){[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr2)}
   $plain=$null;$plain2=$null;$secure.Dispose();$confirm.Dispose()
  }
 }
 $c.Open();$cmd=$c.CreateCommand();$cmd.CommandTimeout=30
 $cmd.CommandText=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'UAT05A_ManageAccount.sql'))
 function ParamValue([string]$name,[System.Data.SqlDbType]$type,[int]$size,$value){
   $p=$cmd.Parameters.Add($name,$type,$size);if($null -eq $value -or ($value -is [string] -and $value.Length -eq 0)){$p.Value=[DBNull]::Value}else{$p.Value=$value}
 }
 ParamValue '@Action' VarChar 30 $Action
 ParamValue '@ActorSid' NVarChar 184 $actor.Value
 ParamValue '@TargetSid' NVarChar 184 $target
 ParamValue '@Sam' NVarChar 256 $sam
 ParamValue '@Upn' NVarChar 320 $upn
 ParamValue '@DisplayName' NVarChar 200 $display
 ParamValue '@Role' VarChar 30 $roleValue
 ParamValue '@Site' NVarChar 20 $siteValue
 ParamValue '@Salt' VarBinary 32 $salt
 ParamValue '@Hash' VarBinary 32 $hash
 ParamValue '@Days' Int 4 $Days
 $reader=$cmd.ExecuteReader()
 try{if(-not $reader.Read() -or $reader.GetString(0) -ne 'UAT05A_ACCOUNT_ACTION_PASS'){throw 'ACCOUNT_ACTION_MARKER_MISSING'};Write-Host ('UAT05A_ACCOUNT_ACTION_PASS | '+$reader.GetString(1)+' | UserId='+$reader.GetInt64(2)) -ForegroundColor Green}finally{$reader.Dispose()}
}finally{if($null -ne $cmd){$cmd.Dispose()};$c.Dispose();if($null -ne $hash){[Array]::Clear($hash,0,$hash.Length)};if($null -ne $salt){[Array]::Clear($salt,0,$salt.Length)}}
