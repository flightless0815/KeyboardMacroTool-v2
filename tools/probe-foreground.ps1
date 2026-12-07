# Foreground detection probe (M2b check): lists every visible top-level window with its process name,
# then samples the foreground process for a few seconds.
#
# It uses the same Win32 calls as Kmt.Infrastructure.Input.ForegroundWatcher
# (GetForegroundWindow + GetWindowThreadProcessId + OpenProcess(QUERY_LIMITED_INFORMATION) +
#  QueryFullProcessImageNameW, with a Process.GetProcessById fallback), so the names it prints are
# exactly the names the engine will match against application sets.
#
# Results are written as UTF-8 to a file (the console codepage mangles non-ASCII names).
# ASCII-only source on purpose: Windows PowerShell 5.1 reads BOM-less .ps1 as ANSI.

[CmdletBinding()]
param(
    [int] $Seconds = 12,
    [string] $Report = '',
    # When set, the probe tries to activate a window of each matching process and then samples the
    # foreground again - an automated way to prove the watcher follows real focus changes.
    [string[]] $Activate = @(),
    # When set, the probe also starts a --no-hook engine on this directory and reports what the
    # engine's own poller/status say about the foreground process and the active app set.
    [string] $EngineDir = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Report)) {
    $Report = Join-Path $env:TEMP 'kmt-foreground-probe.txt'
    if (-not (Test-Path $env:TEMP)) { $Report = Join-Path (Get-Location) 'kmt-foreground-probe.txt' }
}

$code = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

public static class FgProbe
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref uint size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static string WindowTitle(IntPtr hWnd)
    {
        var buffer = new StringBuilder(512);
        GetWindowTextW(hWnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    public static uint WindowProcessId(IntPtr hWnd)
    {
        uint pid;
        GetWindowThreadProcessId(hWnd, out pid);
        return pid;
    }

    /// <summary>Same logic as the engine's watcher: full path -> file name without .exe.</summary>
    public static string ProcessName(uint pid)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle != IntPtr.Zero)
            {
                var buffer = new StringBuilder(1024);
                uint size = (uint)buffer.Capacity;
                if (QueryFullProcessImageNameW(handle, 0, buffer, ref size))
                {
                    return Trim(buffer.ToString());
                }
            }

            try
            {
                using (Process p = Process.GetProcessById((int)pid)) return Trim(p.ProcessName);
            }
            catch { return "(unknown)"; }
        }
        finally
        {
            if (handle != IntPtr.Zero) CloseHandle(handle);
        }
    }

    private static string Trim(string path)
    {
        string name = path.Trim().Trim('"');
        int slash = name.LastIndexOfAny(new char[] { '\\', '/' });
        if (slash >= 0) name = name.Substring(slash + 1);
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
        return name.Trim();
    }

    public static List<string> VisibleWindows()
    {
        var rows = new List<string>();
        EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
        {
            if (!IsWindowVisible(hWnd)) return true;
            string title = WindowTitle(hWnd);
            if (title.Length == 0) return true;
            uint pid = WindowProcessId(hWnd);
            rows.Add(ProcessName(pid) + " | pid=" + pid + " | " + title);
            return true;
        }, IntPtr.Zero);
        rows.Sort(StringComparer.OrdinalIgnoreCase);
        return rows;
    }

    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attach2);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    /// <summary>
    /// Activate a window for real. A plain SetForegroundWindow is refused when the calling process is
    /// not the foreground one (Windows foreground lock); attaching the input queues is the standard way
    /// around it, which is what a test tool needs.
    /// </summary>
    public static string Activate(string pattern)
    {
        IntPtr target = IntPtr.Zero;
        string matched = "";
        EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
        {
            if (!IsWindowVisible(hWnd)) return true;
            if (WindowTitle(hWnd).Length == 0) return true;
            uint pid = WindowProcessId(hWnd);
            string name = ProcessName(pid);
            if (name.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) < 0) return true;
            target = hWnd;
            matched = name;
            return false;
        }, IntPtr.Zero);

        if (target == IntPtr.Zero) return "no window matched '" + pattern + "'";

        uint unusedPid;
        uint targetThread = GetWindowThreadProcessId(target, out unusedPid);
        uint currentThread = GetCurrentThreadId();
        bool attached = AttachThreadInput(currentThread, targetThread, true);
        try
        {
            ShowWindow(target, 9);          // SW_RESTORE
            BringWindowToTop(target);
            bool ok = SetForegroundWindow(target);
            SetFocus(target);
            return "matched=" + matched + " attached=" + attached + " SetForegroundWindow=" + ok
                   + " foregroundIsTarget=" + (GetForegroundWindow() == target);
        }
        finally
        {
            if (attached) AttachThreadInput(currentThread, targetThread, false);
        }
    }

    public static string Foreground()
    {
        IntPtr hWnd = GetForegroundWindow();
        if (hWnd == IntPtr.Zero) return "(no foreground window)";
        uint pid = WindowProcessId(hWnd);
        return ProcessName(pid) + " | pid=" + pid + " | " + WindowTitle(hWnd);
    }

    /// <summary>
    /// Can we read the name of this process, and with which access right?
    /// QUERY_LIMITED_INFORMATION works across integrity levels (that is why the watcher uses it);
    /// PROCESS_QUERY_INFORMATION usually fails on an elevated/protected process.
    /// </summary>
    public static string AccessCheck(string processName)
    {
        Process[] found = Process.GetProcessesByName(processName);
        if (found.Length == 0) return processName + ": not running";

        uint pid = (uint)found[0].Id;
        string limited = TryOpen(pid, 0x1000);
        string full = TryOpen(pid, 0x0400);
        return processName + " (pid " + pid + "): QUERY_LIMITED -> " + limited + " ; QUERY_INFORMATION -> " + full;
    }

    private static string TryOpen(uint pid, uint access)
    {
        IntPtr handle = OpenProcess(access, false, pid);
        if (handle == IntPtr.Zero) return "denied (err " + Marshal.GetLastWin32Error() + ")";
        CloseHandle(handle);
        return "ok";
    }
}
'@

Add-Type -TypeDefinition $code -Language CSharp

$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("===== visible top-level windows (what the engine could see) =====")
foreach ($row in [FgProbe]::VisibleWindows()) { $lines.Add("  " + $row) }

$lines.Add("")
$lines.Add("===== foreground samples (every 250 ms for $Seconds s) =====")
$deadline = (Get-Date).AddSeconds($Seconds)
$last = ""
while ((Get-Date) -lt $deadline) {
    $now = [FgProbe]::Foreground()
    if ($now -ne $last) {
        $lines.Add("  " + (Get-Date -Format 'HH:mm:ss.fff') + "  " + $now)
        $last = $now
    }
    Start-Sleep -Milliseconds 250
}

$lines.Add("")
$lines.Add("===== running processes whose name looks like an editor/CAD (cross-check) =====")
Get-Process | Where-Object { $_.ProcessName -match 'cad|eda|easy|kicad|autocad' } |
    Select-Object -Unique ProcessName | Sort-Object ProcessName | ForEach-Object { $lines.Add("  " + $_.ProcessName) }

$lines.Add("")
$lines.Add("===== access check (can a normal process read the name of these apps?) =====")
foreach ($name in @('CADAPP', 'Weixin', 'DingTalk', 'eda', 'eda2', 'eda3')) {
    $lines.Add("  " + [FgProbe]::AccessCheck($name))
}

if ($Activate.Count -gt 0) {
    $lines.Add("")
    $lines.Add("===== activate-and-sample (does the watcher follow real focus changes) =====")
    foreach ($pattern in $Activate) {
        $result = [FgProbe]::Activate($pattern)
        $lines.Add("  activate '" + $pattern + "' -> " + $result)
        Start-Sleep -Milliseconds 900
        $lines.Add("    foreground now: " + [FgProbe]::Foreground())
        Start-Sleep -Milliseconds 400
        $lines.Add("    foreground again: " + [FgProbe]::Foreground())
    }
}

$engineProcess = $null
if (-not [string]::IsNullOrWhiteSpace($EngineDir)) {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $engineExe = Join-Path $repoRoot 'src\Kmt.Engine\bin\Debug\net8.0-windows\Kmt.Engine.exe'

    $lines.Add("")
    $lines.Add("===== engine check (--no-hook, its own poller + app-set resolution) =====")
    if (-not (Test-Path $engineExe)) {
        $lines.Add("  [FAIL] engine not built: " + $engineExe)
    }
    else {
        New-Item -ItemType Directory -Force -Path $EngineDir | Out-Null
        $engineProcess = Start-Process -FilePath $engineExe -PassThru -WindowStyle Hidden -ArgumentList @(
            '--no-tray', '--no-hook', '--profile', 'fg-engine', '--config-dir', $EngineDir,
            '--status-interval', '1', '--heartbeat', '0')
        Start-Sleep -Seconds 3

        $statusPath = Join-Path $EngineDir 'status.fg-engine.json'
        foreach ($pattern in $Activate) {
            $result = [FgProbe]::Activate($pattern)
            Start-Sleep -Milliseconds 1200
            $status = $null
            if (Test-Path $statusPath) { $status = Get-Content $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json }
            if ($status -ne $null) {
                $lines.Add("  activate '" + $pattern + "' -> " + $result)
                $lines.Add("    engine: foreground=" + $status.foregroundProcess +
                           " preset=" + $status.activePresetName +
                           " appset=" + $status.activeAppSetName +
                           " locked=" + $status.appSetLocked +
                           " macros=" + $status.compiledMacroCount + "/" + $status.macroCount)
            }
            else {
                $lines.Add("  activate '" + $pattern + "' -> no status file yet")
            }
        }

        $logDir = Join-Path $EngineDir 'logs'
        if (Test-Path $logDir) {
            $log = Get-ChildItem $logDir -Filter 'engine-*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($log) {
                $lines.Add("  --- engine log (foreground/app-set lines) ---")
                # The engine keeps the log open for writing: open it with sharing instead of exclusive read.
                $stream = New-Object System.IO.FileStream($log.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
                $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::UTF8)
                try {
                    while ($null -ne ($line = $reader.ReadLine())) {
                        if ($line -match 'FOREGROUND_CHANGED|APPSET_|ENGINE_READY') { $lines.Add("    " + $line) }
                    }
                }
                finally {
                    $reader.Close()
                    $stream.Close()
                }
            }
        }

        # stop the engine through IPC-free means: simulate nothing, just kill it (this is a probe instance)
        if (-not $engineProcess.HasExited) { Stop-Process -Id $engineProcess.Id -Force }
        $lines.Add("  engine stopped (probe instance)")
    }
}

[System.IO.File]::WriteAllLines($Report, $lines, (New-Object System.Text.UTF8Encoding($false)))
Write-Host ("probe report: " + $Report)
Write-Host ("visible windows: " + ([FgProbe]::VisibleWindows().Count) + " ; sample seconds: " + $Seconds)
