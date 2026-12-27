param([switch]$NoRestart)
$dir = "C:\Projects\SafarBus\companion\bin\Release\net10.0-windows"
Stop-Process -Name SafarBusCompanion -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600
$files = Get-ChildItem $dir -Filter "stops*.json" -ErrorAction SilentlyContinue
if ($files) {
    foreach ($x in $files) { Remove-Item $x.FullName -Force; "deleted " + $x.Name }
} else {
    "no stops files found"
}
if (-not $NoRestart) {
    Start-Process "$dir\SafarBusCompanion.exe"
}
"stops cleared"
