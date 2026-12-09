$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = "F:\WPS Colde Bridge\dist\WpsMount.exe"
$psi.WorkingDirectory = "F:\WPS Colde Bridge\dist"
$psi.RedirectStandardError = $true
$psi.RedirectStandardOutput = $true
$psi.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($psi)
Start-Sleep 10
if ($p.HasExited) {
    Write-Host ("已退出，退出码: " + $p.ExitCode)
    $err = $p.StandardError.ReadToEnd()
    $out = $p.StandardOutput.ReadToEnd()
    if ($err) { Write-Host ("STDERR: " + $err.Substring(0, [Math]::Min(1500, $err.Length))) }
    if ($out) { Write-Host ("STDOUT: " + $out.Substring(0, [Math]::Min(1500, $out.Length))) }
} else {
    Write-Host "10 秒仍存活——程序正常，杀掉"
    $p.Kill()
}
