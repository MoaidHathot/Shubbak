# `shubbak stop` waits for the instance locks. Replacing an executable also
# needs the owning process to finish its shutdown and release its image section.
function Stop-ResidentImages([string] $Directory) {
    $owned = [Collections.Generic.List[Diagnostics.Process]]::new()
    try {
        foreach ($name in 'shubbak-wm','taj','dalil','ayn') {
            foreach ($p in [Diagnostics.Process]::GetProcessesByName($name)) {
                try {
                    if ($p.Path -eq (Join-Path $Directory "$name.exe") -and -not $p.HasExited) {
                        $null = $p.Handle
                        $owned.Add($p)
                        continue
                    }
                } catch [InvalidOperationException] { }
                $p.Dispose()
            }
        }
        & (Join-Path $Directory 'shubbak.exe') stop
        if ($LASTEXITCODE -ne 0) { throw 'Could not stop the normal stack.' }
        foreach ($p in $owned) {
            if (-not $p.WaitForExit(10000)) { throw "PID $($p.Id) still owns a resident image after stop." }
        }
    } finally { foreach ($p in $owned) { $p.Dispose() } }
}

function Copy-ResidentImage([string] $Source, [string] $Destination) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try { [IO.File]::Copy($Source, $Destination, $true); return }
        catch [IO.IOException] {
            if (($_.Exception.GetBaseException().HResult -band 0xffff) -notin 32,33,1224 -or $watch.Elapsed.TotalSeconds -ge 5) { throw }
            Start-Sleep -Milliseconds 50
        }
    }
}
