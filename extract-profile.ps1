$bytes = [System.IO.File]::ReadAllBytes('bin\Release\HIDMaestro.Core.dll')
$text = [System.Text.Encoding]::UTF8.GetString($bytes)
foreach ($p in @('"id":"xbox-360-wired"','"id":"xbox-360-type2"','"id":"xbox-360-wireless"','"id":"dualshock-4-v2"','"id":"dualsense"')) {
    $i = $text.IndexOf($p)
    Write-Output "=== $p at $i ==="
    if ($i -ge 0) {
        $len = [Math]::Min(1400, $text.Length - $i)
        Write-Output $text.Substring($i, $len)
        Write-Output ''
    }
}
