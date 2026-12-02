<#
.SYNOPSIS
    QA helper: turns the camera at a constant speed while redhex.exe is the
    foreground window, by sending relative mouse movement (SendInput).

.DESCRIPTION
    RedHex's mouse look (REDHEX_KBM_PC=1, the launcher's default with mouse
    and keyboard on) reads the cursor's offset from the window centre each
    frame, so injected relative mouse moves turn the camera exactly as a real
    mouse does.

    Relative moves go through Windows pointer ballistics: turn off "Enhance
    pointer precision" (Mouse settings) so the turn speed is linear, and keep
    the same REDHEX_MOUSE_SENS on every run.

    The movement is computed from elapsed time (not per tick), so the turn
    speed is the same whatever the timer jitter: every run of an A/B gets the
    same camera motion.

    It sends nothing while another window is in front (launcher, UAC prompt,
    desktop), so it can stay running for a whole Smoke A/B battery. Stop it
    with Ctrl+C.

.PARAMETER PixelsPerSecond
    Horizontal mouse speed. Start with 400 and adjust so one full turn takes
    about 5-10 s; keep the same value for every run of a battery.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\spin-camera.ps1 -PixelsPerSecond 400
#>
param(
    [double]$PixelsPerSecond = 400,
    [int]$TickMs = 5,
    [string]$ProcessName = 'redhex'
)

$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class QaSpin {
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public INPUTUNION u; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);
    public static uint MoveX(int dx) {
        var i = new INPUT[1];
        i[0].type = 0; // INPUT_MOUSE
        i[0].u.mi.dx = dx;
        i[0].u.mi.dwFlags = 0x0001; // MOUSEEVENTF_MOVE (relative)
        return SendInput(1, i, Marshal.SizeOf(typeof(INPUT)));
    }
    public static uint ForegroundPid() {
        uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid); return pid;
    }
}
'@

$script:lastPid = 0
$script:lastIsRuntime = $false
function Test-RuntimeInFront {
    # Process lookup only when the foreground process changes: keeps the
    # helper's own CPU use negligible during measured runs.
    $fg = [QaSpin]::ForegroundPid()
    if ($fg -ne $script:lastPid) {
        $script:lastPid = $fg
        $p = if ($fg -ne 0) { Get-Process -Id $fg -ErrorAction SilentlyContinue } else { $null }
        $script:lastIsRuntime = ($null -ne $p -and $p.ProcessName -ieq $ProcessName)
    }
    return $script:lastIsRuntime
}

[void][QaSpin]::timeBeginPeriod(1)
Write-Host "spin-camera: $PixelsPerSecond px/s while '$ProcessName' is in front. Ctrl+C to stop."
$clock = [Diagnostics.Stopwatch]::StartNew()
$last = $clock.Elapsed.TotalSeconds
$carry = 0.0
$active = $false
try {
    while ($true) {
        Start-Sleep -Milliseconds $TickMs
        $now = $clock.Elapsed.TotalSeconds
        $dt = $now - $last
        $last = $now
        $front = Test-RuntimeInFront
        if ($front -ne $active) {
            $active = $front
            $carry = 0.0
            Write-Host ("{0:HH:mm:ss} {1}" -f (Get-Date), $(if ($active) { 'turning' } else { 'paused (runtime not in front)' }))
            continue
        }
        if (-not $active) { continue }
        $carry += $PixelsPerSecond * $dt
        $step = [int][Math]::Truncate($carry)
        if ($step -ne 0) {
            [void][QaSpin]::MoveX($step)
            $carry -= $step
        }
    }
}
finally {
    [void][QaSpin]::timeEndPeriod(1)
}
