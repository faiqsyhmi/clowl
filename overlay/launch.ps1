# Starts clowl, the owl overlay (it exits at once if one is already running), and prints three lines
# for the mod: the sessions folder, this session's desktop id and the engine's process id.
# Builds the overlay first when its source changed.
$dir = Join-Path $env:LOCALAPPDATA 'clowl'
$sessions = Join-Path $dir 'sessions'
New-Item -ItemType Directory -Force -Path $sessions | Out-Null

$source = 'clowl.cs', 'tasks.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
$icon = Join-Path $PSScriptRoot 'hoot.ico'
# The exe lives outside the mod folder, so building it never triggers a mod reload.
$exe = Join-Path $dir 'clowl.exe'

$changed = (Get-Item ($source + $icon)).LastWriteTimeUtc | Sort-Object | Select-Object -Last 1
if (-not (Test-Path $exe) -or (Get-Item $exe).LastWriteTimeUtc -lt $changed) {
    # An older build may be running and holding the file; it is replaced by the new one.
    Get-Process clowl -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $csc /nologo /optimize+ /target:winexe /platform:x64 "/out:$exe" "/win32icon:$icon" "/resource:$icon,hoot.ico" `
        /r:System.Drawing.dll /r:System.Windows.Forms.dll $source | Out-Null
    # Workstation GC without the background GC thread: smaller heap, fewer threads.
    Set-Content -Encoding utf8 -Path "$exe.config" -Value @'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <runtime>
    <gcConcurrent enabled="false"/>
    <gcServer enabled="false"/>
  </runtime>
</configuration>
'@
}

if (Test-Path $exe) {
    Start-Process -FilePath $exe -ArgumentList "`"$sessions`""
}

# The mod runs this script directly (no shell), so its parent is the session's engine:
# while that process lives, the session is listed.
$engine = (Get-CimInstance Win32_Process -Filter "ProcessId=$PID").ParentProcessId
"$(Get-Date -Format s) host=$env:CLAUDE_CODE_HOST_SESSION_ID engine=$engine" | Add-Content -Path (Join-Path $dir 'launch.log')

Write-Output $sessions
Write-Output $env:CLAUDE_CODE_HOST_SESSION_ID
Write-Output $engine
