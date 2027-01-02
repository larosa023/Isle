# Build check for Isle's Strata copy card, with a stand-in for Strata (a window named like
# Strata's main window, in this PowerShell process) so it runs without Strata installed.
#   1. Isle.exe --snap-strata: pictures of the card, and Pause / "Open in Strata" reach "Strata".
#   2. Guess mode: "Strata" copies files for a while and writes its usual log line; Isle should show
#      a copy card from the disk activity, then a done card from the log.
#   3. Reports: "Strata" sends its queue to Isle (WM_COPYDATA); Isle should show progress, then done.
# Prints "STRATA <check>: ok|FAIL …" lines. Usage: strata-check.ps1 <Isle.exe> <output folder>
param([string]$Isle = 'out/fd/Isle.exe', [string]$Out = 'snaps/strata')

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$Isle = (Resolve-Path $Isle).Path

Add-Type -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public static class FakeStrata
{
    delegate IntPtr WndProcFn(IntPtr h, uint m, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX { public int cbSize; public uint style; public WndProcFn lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm; }
    [StructLayout(LayoutKind.Sequential)] struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx(ref WNDCLASSEX c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint a, uint b);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, ref COPYDATASTRUCT l, uint f, uint t, out IntPtr r);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string n);

    static WndProcFn _proc = Proc;   // kept alive
    public static IntPtr Hwnd;
    public static readonly ConcurrentQueue<string> Received = new ConcurrentQueue<string>();

    static IntPtr Proc(IntPtr h, uint m, IntPtr w, IntPtr l)
    {
        if (m == 0x004A)
        {
            var cds = (COPYDATASTRUCT)Marshal.PtrToStructure(l, typeof(COPYDATASTRUCT));
            var text = cds.cbData > 0 ? Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2).TrimEnd('\0') : "";
            Received.Enqueue(string.Format("0x{0:X4} {1}", cds.dwData.ToInt64(), text));
            return new IntPtr(1);
        }
        return DefWindowProc(h, m, w, l);
    }

    public static void Start()
    {
        var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            var wc = new WNDCLASSEX { cbSize = Marshal.SizeOf(typeof(WNDCLASSEX)), lpfnWndProc = _proc, hInstance = GetModuleHandle(null), lpszClassName = "StrataMain" };
            RegisterClassEx(ref wc);
            Hwnd = CreateWindowEx(0, "StrataMain", "Strata", 0, 0, 0, 100, 100, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            ready.Set();
            MSG msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
        });
        t.IsBackground = true;
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        ready.Wait();
    }

    /// <summary>Sends a report to Isle the way Strata would. Returns Isle's answer (1 = taken).</summary>
    public static long Report(string json)
    {
        var isle = FindWindow(null, "Isle Island");
        if (isle == IntPtr.Zero) return -1;
        var ptr = Marshal.StringToHGlobalUni(json);
        try
        {
            var cds = new COPYDATASTRUCT { dwData = new IntPtr(0x1520), cbData = (json.Length + 1) * 2, lpData = ptr };
            IntPtr r;
            if (SendMessageTimeout(isle, 0x004A, Hwnd, ref cds, 2, 2000, out r) == IntPtr.Zero) return -2;
            return r.ToInt64();
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    static volatile bool _copying;
    public static long Copied;
    public static bool Copying { get { return _copying; } }

    /// <summary>Copies a file over and over on a background thread (in this process, like Strata's queue does).</summary>
    public static void CopyFor(string src, string dstDir, int seconds)
    {
        _copying = true;
        var t = new Thread(() =>
        {
            var end = DateTime.UtcNow.AddSeconds(seconds);
            int i = 0;
            while (DateTime.UtcNow < end)
            {
                var dst = Path.Combine(dstDir, "copy" + (i++ % 2) + ".bin");
                File.Copy(src, dst, true);
                Copied += new FileInfo(src).Length;
            }
            _copying = false;
        });
        t.IsBackground = true;
        t.Start();
    }
}
'@

$results = [System.Collections.Generic.List[string]]::new()
function Check($name, $ok, $detail) {
    $line = "STRATA ${name}: " + $(if ($ok) { 'ok' } else { 'FAIL' }) + $(if ($detail) { " - $detail" } else { '' })
    $results.Add($line); Write-Host $line
}
function Cards {
    # Invoke-RestMethod hands back a JSON array as one object: go through its items one by one.
    try { $r = Invoke-RestMethod http://127.0.0.1:47820/v1/activities -TimeoutSec 3; foreach ($x in $r) { if ($x.id -like 'strata:*') { $x } } }
    catch { }
}

[FakeStrata]::Start()
Write-Host "stand-in Strata window: $([FakeStrata]::Hwnd)"

# ── 1. pictures + buttons ──
$p = Start-Process -FilePath $Isle -ArgumentList '--snap-strata', $Out -PassThru
if (-not $p.WaitForExit(90000)) { $p.Kill(); Write-Host 'snap timed out' }
$notes = Get-Content (Join-Path $Out 'strata.txt') -ErrorAction SilentlyContinue
$notes | ForEach-Object { Write-Host "  $_" }
$got = @([FakeStrata]::Received.ToArray())
$got | ForEach-Object { Write-Host "  Strata received: $_" }
Check 'card from a report' ([bool]($notes | Select-String 'running: strata:7 \| Copying 1,204 items to Bids')) ''
Check 'pictures' ((Get-ChildItem $Out -Filter 'strata-*.png').Count -eq 4) "$((Get-ChildItem $Out -Filter 'strata-*.png').Name -join ', ')"
Check 'pause reaches Strata' ([bool]($got -match '^0x5360 pause:7$')) ''
Check 'done card' ([bool]($notes | Select-String 'done: strata:7:done \| Copied 1,204 items to Bids')) ''
Check 'open in Strata reaches Strata' ([bool]($got -match '^0x5354 D:\\Work\\Bids$')) ''

# ── 2. guess from disk activity ──
$log = Join-Path $env:APPDATA 'Strata\strata.log'
New-Item -ItemType Directory -Force (Split-Path $log) | Out-Null
$src = Join-Path $env:RUNNER_TEMP 'strata-src.bin'
$dstDir = Join-Path $env:RUNNER_TEMP 'strata-dst'
New-Item -ItemType Directory -Force $dstDir | Out-Null
$buf = New-Object byte[] (64MB); (New-Object Random 7).NextBytes($buf)
$fs = [IO.File]::Create($src); for ($i = 0; $i -lt 8; $i++) { $fs.Write($buf, 0, $buf.Length) }; $fs.Close()   # 512 MB

$isle = Start-Process -FilePath $Isle -PassThru
$up = $false
for ($i = 0; $i -lt 40 -and -not $up; $i++) { Start-Sleep -Milliseconds 500; try { Invoke-RestMethod http://127.0.0.1:47820/v1/status -TimeoutSec 2 | Out-Null; $up = $true } catch { } }
Check 'Isle started' $up ''
Start-Sleep -Seconds 4   # modules start after the first frame; the probe looks every 3 s

[FakeStrata]::CopyFor($src, $dstDir, 16)
$seenGuess = $null
$t0 = Get-Date
while ([FakeStrata]::Copying) {
    Start-Sleep -Milliseconds 700
    $c = Cards | Where-Object { $_.id -eq 'strata:guess' }
    if ($c -and -not $seenGuess) { $seenGuess = $c; Write-Host ("  guess card after {0:0.0} s: {1} | {2}" -f ((Get-Date) - $t0).TotalSeconds, $c.title, $c.subtitle) }
    elseif ($c) { Write-Host "  guess card: $($c.subtitle)" }
}
Write-Host ("  copied {0:0.0} GB in {1:0.0} s" -f ([FakeStrata]::Copied / 1GB), ((Get-Date) - $t0).TotalSeconds)
Add-Content -Path $log -Encoding utf8 -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') + '  Job 5 (Copying 3 items to Bids) finished: ok=1 cancelled=0 errors=0')
$seenDone = $null; $guessGone = $false
for ($i = 0; $i -lt 16; $i++) {
    Start-Sleep -Milliseconds 700
    $all = Cards
    if (-not $seenDone) { $seenDone = $all | Where-Object { $_.id -eq 'strata:5:done' } }
    if (-not ($all | Where-Object { $_.id -eq 'strata:guess' })) { $guessGone = $true }
    if ($seenDone -and $guessGone) { break }
}
Check 'guess card while copying' ([bool]$seenGuess) $(if ($seenGuess) { "$($seenGuess.title) | $($seenGuess.subtitle)" } else { 'no card' })
Check 'done card from the log' ([bool]$seenDone) $(if ($seenDone) { "$($seenDone.title) | $($seenDone.subtitle)" } else { 'no card' })
Check 'guess card closes' $guessGone ''

# ── 3. reports across processes ──
function MakeJob($state, $done) {
    '{"v":1,"controls":true,"jobs":[{"id":11,"kind":"copy","state":"' + $state + '","title":"Copying 40 items to Backup","dest":"C:\\Backup","current":"C:\\Photos\\IMG_0042.jpg","totalBytes":2147483648,"doneBytes":' + $done + ',"totalFiles":40,"doneFiles":' + [int]($done / 53687091) + ',"bytesPerSec":104857600,"etaSec":' + [int]((2147483648 - $done) / 104857600) + ',"errors":0,"skipped":0}]}'
}
$answers = @()
foreach ($d in 0, 268435456, 805306368, 1073741824) { $answers += [FakeStrata]::Report((MakeJob 'running' $d)); Start-Sleep -Milliseconds 600 }
$running = Cards | Where-Object { $_.id -eq 'strata:11' }
Check 'Isle takes reports' (-not ($answers | Where-Object { $_ -ne 1 })) "answers: $($answers -join ', ')"
Check 'progress card from reports' ([bool]$running) $(if ($running) { "$($running.title) | $($running.subtitle)" } else { 'no card' })
[FakeStrata]::Report((MakeJob 'running' 2147483648)) | Out-Null
[FakeStrata]::Report((MakeJob 'done' 2147483648)) | Out-Null
Start-Sleep -Milliseconds 800
$all = Cards
$done = $all | Where-Object { $_.id -eq 'strata:11:done' }
Check 'done card from reports' ([bool]$done -and -not ($all | Where-Object { $_.id -eq 'strata:11' })) $(if ($done) { "$($done.title) | $($done.subtitle)" } else { 'no card' })

Start-Process -FilePath $Isle -ArgumentList '--quit' | Out-Null
if (-not $isle.WaitForExit(15000)) { $isle.Kill() }
Remove-Item $src, $dstDir -Recurse -Force -ErrorAction SilentlyContinue
Get-Content "$env:APPDATA/Isle/isle.log" -ErrorAction SilentlyContinue | Select-String -SimpleMatch 'strata' | ForEach-Object { Write-Host "  log: $_" }
$results | Set-Content (Join-Path $Out 'results.txt')
