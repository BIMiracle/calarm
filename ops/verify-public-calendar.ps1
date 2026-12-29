param([string]$BaseUrl='http://127.0.0.1:39361/')
$ErrorActionPreference='Stop'
$taskBase=[Uri]::new($BaseUrl.TrimEnd('/')+'/')
if($taskBase.Scheme -ne 'https' -and -not ($taskBase.Scheme -eq 'http' -and $taskBase.IsLoopback)){throw 'Use HTTPS or a loopback test server'}
# Intentionally no cookies, default credentials or Authorization header.
$taskHeaders=@{'User-Agent'='Calarm/1.0'}
$taskYear=Invoke-RestMethod -Uri ([Uri]::new($taskBase,'v1/holidays/2026')) -Headers $taskHeaders -TimeoutSec 60
if(-not $taskYear.known -or -not $taskYear.version){throw 'Published 2026 holidays are unavailable anonymously'}
$taskCalendar=Invoke-RestMethod -Uri ([Uri]::new($taskBase,'v1/calendar?from=2026-09-28&to=2026-11-08')) -Headers $taskHeaders -TimeoutSec 30
if($taskCalendar.days.Count -ne 42){throw 'The public month grid must contain 42 days'}
$taskOff=$taskCalendar.days | Where-Object date -eq '2026-10-01'
$taskWork=$taskCalendar.days | Where-Object date -eq '2026-10-10'
if(-not $taskOff.dataKnown -or -not $taskOff.isRestDay -or $taskOff.dayKind -ne 'holiday'){throw 'October 1 must be an official holiday'}
if(-not $taskWork.dataKnown -or $taskWork.isRestDay -or $taskWork.dayKind -ne 'workday'){throw 'October 10 must be a makeup workday'}
foreach($taskSample in @(@{date='2026-10-08';term='寒露'},@{date='2026-10-23';term='霜降'})){
    $taskDay=$taskCalendar.days | Where-Object date -eq $taskSample.date
    if($taskDay.solarTerm -ne $taskSample.term){throw "Unexpected solar term on $($taskSample.date)"}
}
foreach($taskPath in @('v1/reminders','v1/devices','v1/sync','v1/events')){
    $taskPrivate=Invoke-WebRequest -Uri ([Uri]::new($taskBase,$taskPath)) -Headers $taskHeaders -TimeoutSec 30 -SkipHttpErrorCheck
    if($taskPrivate.StatusCode -ne 401){throw "Private endpoint $taskPath must require authentication"}
}
$taskInvalid=Invoke-WebRequest -Uri ([Uri]::new($taskBase,'v1/calendar?from=2026-01-01&to=2027-12-31')) -Headers $taskHeaders -TimeoutSec 30 -SkipHttpErrorCheck
if($taskInvalid.StatusCode -ne 400){throw 'Public calendar range validation failed'}
[pscustomobject]@{AnonymousCalendar='Passed';AnonymousHolidays='Passed';NationalDay='holiday';October10='workday';SolarTerms='Passed';PrivateEndpoints='401';RangeValidation='400';Source=$taskYear.source;Version=$taskYear.version} | ConvertTo-Json
