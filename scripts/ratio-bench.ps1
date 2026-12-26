param(
    [Parameter(Mandatory)] [string]$Cli,
    [Parameter(Mandatory)] [string]$Output,
    [string[]]$Sets = @("bench/arena-a", "bench/arena-b"),
    [int]$Runs = 3
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Output) { throw "Нужна новая папка для замеров: $Output" }
$null = New-Item -ItemType Directory -Path $Output
$cliFile = (Resolve-Path -LiteralPath $Cli).Path
foreach ($set in $Sets) {
    foreach ($mode in "plain", "prefixed") {
        $folder = (Resolve-Path -LiteralPath (Join-Path $set $mode)).Path
        $label = "$(Split-Path $set -Leaf)-$mode"
        # Нулевой прогон прогревает файловый кэш. В каждом новом процессе учитываем запуск CLI.
        foreach ($run in 0..$Runs) {
            $start = [System.Diagnostics.ProcessStartInfo]::new()
            $start.FileName = 'dotnet'
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.RedirectStandardOutput = $true
            $start.StandardOutputEncoding = [System.Text.Encoding]::UTF8
            foreach ($value in $cliFile, 'bench', $folder) { $start.ArgumentList.Add($value) }
            $clock = [System.Diagnostics.Stopwatch]::StartNew()
            $process = [System.Diagnostics.Process]::Start($start)
            $result = $process.StandardOutput.ReadToEndAsync()
            $peak = 0L
            while (-not $process.WaitForExit(20)) {
                $process.Refresh()
                if (-not $process.HasExited) { $peak = [Math]::Max($peak, $process.PeakWorkingSet64) }
            }
            $clock.Stop()
            $lines = $result.GetAwaiter().GetResult().Trim() -split '\r?\n'
            $lines | Out-File -LiteralPath "$Output/$label-$run.log" -Encoding utf8 -NoClobber
            $valid = $process.ExitCode -eq 0 -and $lines.Length -gt 2 -and
                @($lines[1..($lines.Length - 2)] | Where-Object { $_ -notmatch 'True \| ok$' }).Count -eq 0
            $process.Dispose()
            $row = [PSCustomObject]@{
                Set = $label
                Run = $run
                Milliseconds = $clock.ElapsedMilliseconds
                PeakBytes = $peak
                Valid = $valid
                Result = $lines[-1]
            }
            $row | Export-Csv -LiteralPath "$Output/summary.csv" -Append -Encoding utf8
            if (-not $valid) { throw "Ошибка в $label-$run.log" }
        }
        "$label $($lines[-1])"
    }
}
