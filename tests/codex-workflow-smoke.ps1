param([Parameter(Mandatory)][string]$Dev, [Parameter(Mandatory)][string]$State)
$ErrorActionPreference = 'Stop'
function Invoke-Check([string[]]$Arguments, [bool]$Success, [string]$Code = '') {
    $raw = & $Dev @Arguments
    $exit = $LASTEXITCODE
    $result = ($raw -join "`n") | ConvertFrom-Json
    if (($exit -eq 0) -ne $Success) { throw "Unexpected exit code for $($Arguments[0]): $exit" }
    if ($Code -and $result.code -ne $Code) { throw "Unexpected error classification: $($result.code)" }
    return $result
}
$null = Invoke-Check @('doctor', '--state', 'relative-state') $false 'invalid-arguments'
$null = Invoke-Check @('doctor', '--state', $env:TEMP) $false 'invalid-arguments'
$doctor = Invoke-Check @('doctor', '--state', $State) $true
if ($doctor.data.storage -ne 'encrypted-current-user') { throw 'Encrypted storage preflight failed.' }
$null = Invoke-Check @('diagnose', '--state', $State, '--name', '../escape') $false 'invalid-arguments'
$null = Invoke-Check @('diagnose', '--state', $State, '--name', 'missing') $false 'profile-not-found'
$null = Invoke-Check @('profiles', '--state', $State) $true
if (@(Get-ChildItem -LiteralPath $State -Force -Filter '.probe-*').Count) { throw 'Preflight left probe files.' }
$name = 'test-' + [Guid]::NewGuid().ToString('N')
$pairing = Join-Path $State ($name + '.json')
$profile = Join-Path $State ($name + '.brdprofile')
$marker = 'synthetic-test-secret-' + [Guid]::NewGuid().ToString('N')
try {
    # Invalid route deliberately fails before any network connection is attempted.
    @{host='example.invalid';port=47990;fingerprint=('A'*64);token=$marker;route='test-invalid-route'} |
        ConvertTo-Json | Set-Content -LiteralPath $pairing
    $saved = Invoke-Check @('connect','--state',$State,'--name',$name,'--connection',$pairing) $false 'invalid-arguments'
    if ($saved.phase -ne 'status' -or !(Test-Path -LiteralPath $profile)) { throw 'Access was not retained after route failure.' }
    if ([Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($profile)).Contains($marker)) { throw 'Profile was not encrypted.' }
    $again = Invoke-Check @('diagnose','--state',$State,'--name',$name) $false 'invalid-arguments'
    if ($again.phase -ne 'status') { throw 'A separate CLI process could not decrypt the saved profile.' }
    $listed = Invoke-Check @('profiles','--state',$State) $true
    if ($name -notin $listed.data.profiles) { throw 'Saved profile missing from listing.' }
    $before = (Get-FileHash -LiteralPath $profile).Hash
    $null = Invoke-Check @('connect','--state',$State,'--name',$name,'--seed-file','missing-seed') $false 'invalid-arguments'
    if ((Get-FileHash -LiteralPath $profile).Hash -ne $before) { throw 'Existing profile was overwritten.' }
    $null = Invoke-Check @('run','--state',$State,'--name',$name,'--','host') $false 'invalid-arguments'
    $null = Invoke-Check @('run','--state',$State,'--name',$name,'--','status','--connection',$pairing) $false 'invalid-arguments'
    $raw = & $Dev run --state $State --name $name -- status
    if ($LASTEXITCODE -eq 0 -or ($raw -join '').Contains($marker)) { throw 'Invalid route accepted or secret exposed.' }
    if (@(Get-ChildItem -LiteralPath $State -Force -Filter '.run-*').Count) { throw 'Credential handoff file was not removed.' }
} finally {
    Remove-Item -LiteralPath $pairing,$profile -Force -ErrorAction SilentlyContinue
}
Write-Output 'PASS CLI validation, encrypted cross-process profile reuse, failed-route retention, overwrite protection, named commands, and credential cleanup.'
