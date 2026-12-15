#requires -Version 5.1
# Запуск через Windows PowerShell после сборки Release. Не обращается к AD или SAM.
param([string]$Exe = "$PSScriptRoot\..\PaswordChService\bin\Release\PaswordChService.exe")
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $Exe).Path)
$expiry = $assembly.GetType('PaswordChService.PasswordExpiry', $true)
$ad = $expiry.GetMethod('IsDomainDue',[Reflection.BindingFlags]'Static,NonPublic')
$local = $expiry.GetMethod('IsLocalDue',[Reflection.BindingFlags]'Static,NonPublic')
$work = $assembly.GetType('PaswordChService.PaswordChService').GetMethod('SelectWork',[Reflection.BindingFlags]'Static,NonPublic')
$now = [DateTime]::UtcNow
$set = $now.AddDays(-28).ToFileTimeUtc()
$soon = $now.AddHours(48).AddTicks(-1).ToFileTimeUtc()
function Assert-Expiry($actual, $expected, $case) {
    if ($actual -ne $expected) { throw "$case -> $actual, expected $expected" }
    Write-Output "OK $case"
}
function Test-Domain([long]$when, [uint32]$flags=512, [long]$last=$set) {
    $ad.Invoke($null, @($last,$when,$flags,$now))
}
function Test-Local([uint32]$age, [uint32]$max, [uint32]$flags=512, [uint32]$expired=0) {
    $local.Invoke($null, @($age,$max,$flags,$expired))
}
Assert-Expiry (Test-Domain $soon) $true 'AD under 48 h'
Assert-Expiry (Test-Domain $now.AddHours(48).ToFileTimeUtc()) $false 'exact 48 h'
Assert-Expiry (Test-Domain $now.AddDays(3).ToFileTimeUtc()) $false 'later'
Assert-Expiry (Test-Domain $now.ToFileTimeUtc()) $false 'expired now'
Assert-Expiry (Test-Domain $now.AddDays(-1).ToFileTimeUtc()) $false 'already expired'
Assert-Expiry (Test-Domain ([long]::MaxValue)) $false 'infinite'
Assert-Expiry (Test-Domain 0) $false 'must change'
Assert-Expiry (Test-Domain $soon 512 0) $false 'pwdLastSet zero'
Assert-Expiry (Test-Domain $soon 514) $false 'disabled'
Assert-Expiry (Test-Domain $soon 66048) $false 'never expires'
Assert-Expiry (Test-Local 2419201 2592000) $true 'local under 48 h'
Assert-Expiry (Test-Local 2419200 2592000) $false 'local exact 48 h'
Assert-Expiry (Test-Local 2592000 2592000) $false 'local expired'
Assert-Expiry (Test-Local 2419201 2592000 512 1) $false 'local must change'
Assert-Expiry (Test-Local 2419201 ([uint32]::MaxValue)) $false 'local infinite'
Assert-Expiry (Test-Local 900 86400) $false 'no repeated reset on short policy'
Assert-Expiry (Test-Local 50000 86400) $true 'short policy second half'
$ini = [IO.Path]::GetTempFileName()
try {
    function Get-Plan([string]$settings, [datetime]$last) {
        [IO.File]::WriteAllText($ini, "[Service]" + [Environment]::NewLine + $settings)
        $cfg = [PaswordChService.ServiceConfig]::Load($ini)
        $work.Invoke($null,@($cfg,$last,$now)).ToString()
    }
    $off = 'EnableScheduledChange=false'
    $on = 'AutoChangeBeforeExpiry=true'
    Assert-Expiry (Get-Plan '' ([datetime]::MinValue)) Full 'legacy first start'
    Assert-Expiry (Get-Plan '' $now) None 'legacy idle'
    Assert-Expiry (Get-Plan $on $now) Expiry 'between full cycles'
    Assert-Expiry (Get-Plan $on $now.AddDays(-30)) Full 'full cycle has priority'
    Assert-Expiry (Get-Plan $off ([datetime]::MinValue)) None 'both disabled'
    Assert-Expiry (Get-Plan ($off+[Environment]::NewLine+$on) ([datetime]::MinValue)) Expiry 'expiry only without lastrun'
    Assert-Expiry (Get-Plan 'EnableScheduledChange=bad' ([datetime]::MinValue)) None 'invalid switch'
} finally {
    Remove-Item -LiteralPath $ini
}
