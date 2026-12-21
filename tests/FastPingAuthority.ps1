$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
[void][Reflection.Assembly]::LoadFrom((Join-Path $root 'bin\Release\WTFnetApp.exe'))
$flags = [Reflection.BindingFlags]'Instance,NonPublic'
$fp = New-Object WTFnetApp.WtfFastPing
$fp.UpdateTargets('1.1.1.1','8.8.8.8')
$primary = $fp.GetType().GetField('primary',$flags).GetValue($fp)
$secondary = $fp.GetType().GetField('secondary',$flags).GetValue($fp)
$success = $fp.GetType().GetMethod('RegisterSuccess_NoLock',$flags)
$miss = $fp.GetType().GetMethod('RegisterMiss_NoLock',$flags)
$recompute = $fp.GetType().GetMethod('RecomputeState_NoLock',$flags)
$analyzer = New-Object WTFnetApp.FastPingSignalAnalyzer
$resolver = New-Object WTFnetApp.NetworkSignalResolver -ArgumentList $analyzer
function Sample($target,[long]$rtt) {
    [void]$success.Invoke($fp,[object[]]@($target,$rtt))
    [void]$recompute.Invoke($fp,@())
}
function Miss($target) {
    [void]$miss.Invoke($fp,[object[]]@($target,$true))
    [void]$recompute.Invoke($fp,@())
}
function Resolve {
    $resolver.Resolve($null,$fp.GetState(),[WTFnetApp.NatState]::Stable)
}
function Check($condition,[string]$message) {
    if (!$condition) { throw $message }
    Write-Host "PASS: $message"
}
1..8 | ForEach-Object { Sample $primary 30; Sample $secondary 35 }
$fp.ApplyControlProbeResult('1.1.1.1',[Net.NetworkInformation.IPStatus]::Success,20)
$fp.UpdateTunnelLatency(55)
Sample $primary 243
$u = Resolve
Check ($u.DisplayedPingMs -eq 243 -and $u.LatencyMs -eq 243 -and $u.SpikeDetected) 'primary spike survives secondary, tunnel and control RTT'
Sample $primary 30
Sample $secondary 189
$u = Resolve
Check ($u.DisplayedPingMs -eq 189 -and $u.FastPingTelemetry.MeasurementTarget -eq '8.8.8.8') 'secondary spike survives primary'
Sample $secondary 35
$fp.ApplyControlProbeResult('1.1.1.1',[Net.NetworkInformation.IPStatus]::TimedOut,-1)
Check ((Resolve).DisplayedPingMs -eq 35 -and !(Resolve).IsStale) 'control timeout cannot override valid FastPing'
$fp.ApplyControlProbeResult('1.1.1.1',[Net.NetworkInformation.IPStatus]::Success,20)
1..12 | ForEach-Object { Miss $primary }
$u = Resolve
Check ($u.FastPingTelemetry.PrimaryMissStatus.ToString() -eq 'Expected' -and !$u.FastPingTelemetry.HasCorroboratedMiss -and $u.FastPingTelemetry.PrimaryLossRate -gt 0) 'expected fast miss preserves raw loss'
Check ($u.FastPingTelemetry.EarlyMissWarning -and $u.DisplayPingColorKey -eq 'red' -and $u.DisplayJitterText.Contains('fast miss')) 'expected misses keep early red warning'
$fp.ApplyControlProbeResult('8.8.8.8',[Net.NetworkInformation.IPStatus]::TimedOut,-1)
Check ((Resolve).FastPingTelemetry.PrimaryMissStatus.ToString() -eq 'Expected') 'other target cannot corroborate primary miss'
$fp.ApplyControlProbeResult('1.1.1.1',[Net.NetworkInformation.IPStatus]::TimedOut,-1)
$u = Resolve
Check ($u.FastPingTelemetry.HasCorroboratedMiss -and $u.DisplayJitterText.Contains('ICMP TO') -and $u.DisplayedPingMs -eq 35) 'same-host timeout corroborates without RTT override'
Miss $secondary
$u = Resolve
Check ($u.FastPingTelemetry.MeasurementHeld -and $u.DisplayPingText.StartsWith('~') -and $u.HealthState.ToString() -eq 'Critical') 'both corroborated misses retain explicitly held RTT'
$primary.GetType().GetField('LastControlOutcomeUtc').SetValue($primary,[DateTime]::UtcNow.AddSeconds(-10))
[void]$recompute.Invoke($fp,@())
Check ((Resolve).FastPingTelemetry.PrimaryMissStatus.ToString() -eq 'Unverified') 'expired control evidence is unverified'
Sample $primary 29
$u = Resolve
Check ($u.DisplayedPingMs -eq 29 -and !$u.FastPingTelemetry.MeasurementHeld -and $u.FastPingTelemetry.PrimaryMissStatus.ToString() -eq 'None') 'valid recovery immediately restores authority'
Check ($u.Clone().FastPingTelemetry.PrimaryMissStatus -eq $u.FastPingTelemetry.PrimaryMissStatus) 'clone preserves miss state'
