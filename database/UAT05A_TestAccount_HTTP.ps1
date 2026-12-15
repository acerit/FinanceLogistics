# Read-only business-data acceptance; authentication creates and revokes a test session/audit.
# Never displays passwords, bearer tokens, workbook contents or financial rows.
[CmdletBinding()]param([Parameter(Mandatory=$true)][ValidateSet('test.itadmin','test.finance','test.logistics1000','test.logistics6000')][string]$Username,[ValidatePattern('^20[0-9]{2}-(0[1-9]|1[0-2])$')][string]$Period='2026-01')
$ErrorActionPreference='Stop'
$base='https://localhost:7245';$session=New-Object Microsoft.PowerShell.Commands.WebRequestSession
$finance=@('PO_UPDATED','AP_REPORT','RECEIPT_APPLICATION','SUPPLIER_PAYMENT_REGISTER','EX_VND','EX_USD')
$a=@('NK_1000','XK_1000','OTHER_IMPORT_1000','OTHER_EXPORT_1000','PIN_TEST_1000');$b=@('NK_6000','XK_6000','OTHER_IMPORT_6000','OTHER_EXPORT_6000');$all=$finance+$a+$b
switch($Username){'test.itadmin'{$expected=$all;$role='SYSTEM_ADMIN';$sites=@('1000','6000');$permissionCount=9}'test.finance'{$expected=$all;$role='FINANCE';$sites=@('1000','6000');$permissionCount=7}'test.logistics1000'{$expected=$a;$role='LOGISTICS';$sites=@('1000');$permissionCount=3}'test.logistics6000'{$expected=$b;$role='LOGISTICS';$sites=@('6000');$permissionCount=3}}
function Check([bool]$ok,[string]$label){if(-not $ok){throw "AUTH_CHECK_FAILED: $label"};Write-Host "PASS: $label"}
function Same($actual,$wanted){return (@(Compare-Object -ReferenceObject @($wanted) -DifferenceObject @($actual)).Count -eq 0)}
function ExpectGet([string]$path,[int[]]$statuses){
 $code=0
 try{$r=Invoke-WebRequest -UseBasicParsing -Uri ($base+$path) -WebSession $session -Headers $headers -TimeoutSec 30 -MaximumRedirection 0;$code=[int]$r.StatusCode}
 catch{if($null -eq $_.Exception.Response){throw 'HTTP_REQUEST_FAILED (check HTTPS trust and runtime)'};$code=[int]$_.Exception.Response.StatusCode}
 Check ($code -in $statuses) ("GET $path -> $code")
}
$csrf=Invoke-RestMethod -Uri ($base+'/api/auth/csrf') -WebSession $session -TimeoutSec 30
$csrfHeaders=@{'X-CSRF-TOKEN'=$csrf.requestToken}
$secure=Read-Host "Password for $Username" -AsSecureString;$ptr=[IntPtr]::Zero;$body=$null;$plain=$null;$login=$null;$headers=$null
try{
 $ptr=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure);$plain=[Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
 $body=@{username=$Username;password=$plain}|ConvertTo-Json -Compress
 try{$login=Invoke-RestMethod -Method Post -Uri ($base+'/api/auth/login') -ContentType 'application/json' -Headers $csrfHeaders -WebSession $session -Body $body -TimeoutSec 30}catch{throw 'TEST_LOGIN_FAILED (check password, lockout and Local TEST flag)'}
}finally{if($ptr -ne [IntPtr]::Zero){[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)};$secure.Dispose();$body=$null;$plain=$null}
try{
 $headers=@{Authorization=('Bearer '+$login.token)}
 $me=Invoke-RestMethod -Uri ($base+'/api/me') -WebSession $session -Headers $headers -TimeoutSec 30
 Check ($me.username -eq $Username -and @($me.roles).Count -eq 1 -and $me.roles[0] -eq $role) 'Dedicated identity and single expected role'
 Check (Same $me.sites $sites) 'Expected site scope'
 Check (@($me.permissions).Count -eq $permissionCount) 'Expected permission count'
 $access=Invoke-RestMethod -Uri ($base+'/api/me/source-access') -WebSession $session -Headers $headers -TimeoutSec 30
 Check ((@($access).Count -eq $expected.Count) -and (Same @($access|ForEach-Object {$_.sourceCode}) $expected)) 'Exact authorized source set'
 foreach($src in $all){$scope=if($src -in $finance){'FINANCE_SHARED'}elseif($src -in $a){'SITE_1000'}else{'SITE_6000'};$want=if($src -in $expected){200}else{403};ExpectGet "/api/source-access/$src/$scope" @($want)}
 ExpectGet '/api/source-access/LOGISTICS_1000/SITE_1000' @(403)
 ExpectGet '/api/source-access/LOGISTICS_6000/SITE_6000' @(403)
 if($role -eq 'LOGISTICS'){
  ExpectGet '/api/po/templates' @(403)
  ExpectGet '/api/finance/AP_REPORT/templates' @(403)
  $other=if($sites[0] -eq '1000'){'NK_6000'}else{'NK_1000'}
  $own='NK_'+$sites[0]
  ExpectGet "/api/logistics/nk/$other/periods" @(403)
  # Read actual period and active batch IDs using local operator's authorized SQL connection. No business rows retrieved.
  $c=New-Object System.Data.SqlClient.SqlConnection 'Data Source=(localdb)\MSSQLLocalDB;Initial Catalog=FinanceLogistics_Dev_M1_Portal_Test;Integrated Security=True;Encrypt=False;Connect Timeout=10;'
  try{$c.Open();$cmd=$c.CreateCommand();$cmd.CommandText="IF DB_NAME()<>N'FinanceLogistics_Dev_M1_Portal_Test' OR ISNULL(CONVERT(int,SERVERPROPERTY('IsLocalDB')),0)<>1 THROW 51000,'Wrong DB',1; SELECT p.PeriodId,r.RequirementId,r.ActiveBatchId FROM ingest.SubmissionRequirement r JOIN cfg.ReportingPeriod p ON p.PeriodId=r.PeriodId WHERE p.PeriodCode=@period AND r.SourceCode=@source;";[void]$cmd.Parameters.AddWithValue('@period',$Period);[void]$cmd.Parameters.AddWithValue('@source',$other);$reader=$cmd.ExecuteReader();try{if(-not $reader.Read()){throw 'OTHER_SITE_REQUIREMENT_MISSING'};$otherPeriodId=$reader.GetInt32(0);$req=$reader.GetInt64(1);$batch=if($reader.IsDBNull(2)){$null}else{$reader.GetInt64(2)}}finally{$reader.Dispose();$cmd.Dispose()}}finally{$c.Dispose()}
  ExpectGet "/api/logistics/nk/$other/periods/$otherPeriodId/po-handoff/status" @(403)
  ExpectGet "/api/logistics/nk/$other/periods/$otherPeriodId/po-handoff" @(403)
  ExpectGet "/api/logistics/nk/$other/requirements/$req/history" @(403)
  ExpectGet "/api/logistics/nk/$own/requirements/$req/history" @(403,404)
  if($null -eq $batch){throw 'OTHER_SITE_ACTIVE_BATCH_REQUIRED_FOR_DOWNLOAD_NEGATIVE_TEST; choose a previously confirmed test period'}
  foreach($suffix in @('','/rows','/issues','/original','/review-workbook')){ExpectGet "/api/logistics/nk/$other/batches/$batch$suffix" @(403);ExpectGet "/api/logistics/nk/$own/batches/$batch$suffix" @(403,404)}
 }else{ExpectGet '/api/po/templates' @(200);ExpectGet '/api/finance/AP_REPORT/templates' @(200)}
 if($role -eq 'SYSTEM_ADMIN'){$o=Invoke-RestMethod -Uri ($base+'/api/react-pilot/submission-overview?period='+$Period) -WebSession $session -Headers $headers -TimeoutSec 30;Check (@($o.items).Count -eq 15) 'IT overview has 15 source statuses'}else{ExpectGet ('/api/react-pilot/submission-overview?period='+$Period) @(403)}
}finally{
 if($null -ne $login){Invoke-RestMethod -Uri ($base+'/api/auth/logout') -Method Post -WebSession $session -Headers $csrfHeaders -TimeoutSec 30|Out-Null}
}
ExpectGet '/api/me' @(401)
$headers=$null;$login=$null
Write-Host "UAT05A_HTTP_ACCOUNT_PASS | $Username | $($expected.Count) sources" -ForegroundColor Green
