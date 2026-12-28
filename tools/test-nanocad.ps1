#requires -Version 7.3
# Real host integration test. The -c switch starts a separate batch session.
param(
    [string] $NanoCad = "$env:ProgramW6432\Nanosoft\nanoCAD x64 26.0\nCad.exe",
    [string] $Plugin = "$PSScriptRoot\..\artifacts\local\Graph.NanoCad.dll"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = (Get-Item -LiteralPath $NanoCad).FullName
$dll = (Get-Item -LiteralPath $Plugin).FullName.Replace('\', '/')
$graph = (Get-Item -LiteralPath "$root/examples/truss.json").FullName.Replace('\', '/')
$dir = Join-Path $root "artifacts/host-$([guid]::NewGuid().ToString('N'))"
[void][IO.Directory]::CreateDirectory($dir)
$scriptPath = Join-Path $dir 'truss.scr'
$log = (Join-Path $dir 'result.txt').Replace('\', '/')

# Read back entities through LISP, independent of the .NET code being tested.
# Close the log after each step so that failures leave a diagnostic trail.
$instructions = @"
(defun nvp-log (s / f) (setq f (open "$log" "a")) (write-line s f) (close f))
(defun nvp-lines () (ssget "_X" '((0 . "LINE"))))
(defun nvp-count (/ ss) (if (setq ss (nvp-lines)) (sslength ss) 0))
(nvp-log (strcat "before=" (itoa (nvp-count))))
_NETLOAD "$dll"
(nvp-log "loaded")
NVPPREVIEW "$graph"
(nvp-log (strcat "preview=" (itoa (nvp-count))))
NVPDRAW "$graph"
(nvp-log (strcat "draw=" (itoa (nvp-count))))
(defun nvp-pt (p) (strcat (rtos (car p) 2 6) "," (rtos (cadr p) 2 6) "," (rtos (caddr p) 2 6)))
(setq nvp-ss (nvp-lines) nvp-i 0)
(repeat (nvp-count) (setq obj (entget (ssname nvp-ss nvp-i)) nvp-i (1+ nvp-i)) (nvp-log (strcat (nvp-pt (cdr (assoc 10 obj))) " " (nvp-pt (cdr (assoc 11 obj))))))
_U
(nvp-log (strcat "undo=" (itoa (nvp-count))))

"@
Set-Content -LiteralPath $scriptPath -Value $instructions -Encoding utf8NoBOM
Write-Host "Batch test: $dir"
$process = Start-Process -FilePath $exe -ArgumentList '-c', ('"' + $scriptPath + '"') -WorkingDirectory $dir -WindowStyle Hidden -PassThru
if (!$process.WaitForExit(90000)) {
    throw "Timeout waiting for nanoCAD (PID $($process.Id)). See $dir"
}
Write-Host "nanoCAD exit code: $($process.ExitCode)"
if (!(Test-Path -LiteralPath $log)) { throw "No test log: $log" }
$actual = Get-Content -LiteralPath $log
$actual | Write-Host
$expected = 'before=0','loaded','preview=0','draw=3','0,0,0 60,35,0','60,35,0 120,0,0','0,0,0 120,0,0','undo=0'
if ($process.ExitCode -ne 0 -or (Compare-Object $expected ($actual -replace '\.0+(?=,| |$)', ''))) {
    throw "Unexpected test results. See $log"
}
Write-Host 'PASS: nanoCAD truss preview, drawing and undo'
