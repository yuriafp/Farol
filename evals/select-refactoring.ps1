# Applies spec 005's selection rule to a calibration (baseline-only) run of the refactoring candidates (the tasks whose
# task.json names a "tool"): every candidate grep + build failed at least once, in task-id order, up to -Count, with at
# least -PerTool per tool. When failures alone cannot fill the set, the candidates whose calibration runs cost the most
# tokens fill it, and the output says which ones. Runs that did not count (usage limit, interruption, isolation) are left
# out; a task needs -Runs counted runs to be judged.
#
#   ./evals/select-refactoring.ps1 -Calibration artifacts/evals/p5-calibration-haiku
param(
    [Parameter(Mandatory)] [string]$Calibration,
    [int]$Runs = 2,
    [int]$Count = 10,
    [int]$PerTool = 2)

$root = Split-Path $PSScriptRoot -Parent
$tools = @{}
foreach ($file in Get-ChildItem (Join-Path $root 'evals/tasks') -Recurse -Filter task.json) {
    $definition = Get-Content $file.FullName -Raw | ConvertFrom-Json
    if ($definition.tool) { $tools[$file.Directory.Name] = $definition.tool }
}

$records = Get-ChildItem $Calibration -Recurse -Filter run.json | ForEach-Object { Get-Content $_.FullName -Raw | ConvertFrom-Json } |
    Where-Object { $_.arm -eq 'baseline' -and $tools.ContainsKey($_.task) }
$valid = { param($r) $null -eq $r.isolationProblem -and -not $r.rateLimited -and $r.exit -ne 'cancelled' -and $null -eq $r.error }

$tasks = foreach ($group in $records | Group-Object task) {
    $counted = @($group.Group | Where-Object { & $valid $_ })
    [pscustomobject]@{
        Task = $group.Name
        Tool = $tools[$group.Name]
        Counted = $counted.Count
        Failed = @($counted | Where-Object { -not $_.success }).Count
        Tokens = if ($counted) { [long](($counted | ForEach-Object { $_.tokens.total } | Measure-Object -Average).Average) } else { 0 }
    }
}
$judged = @($tasks | Where-Object { $_.Counted -ge $Runs })
$failed = @($judged | Where-Object { $_.Failed -ge 1 } | Sort-Object Task)
$byCost = @($judged | Where-Object { $_.Failed -eq 0 } | Sort-Object Tokens -Descending)

$selected = [System.Collections.Generic.List[object]]::new()
$reason = @{}
function Add-Task($task, $why) { if (-not $reason.ContainsKey($task.Task)) { $selected.Add($task); $reason[$task.Task] = $why } }

# At least -PerTool per tool: its failures first, then its costliest.
foreach ($tool in @($tasks | ForEach-Object Tool) | Sort-Object -Unique) {
    $own = @($failed | Where-Object Tool -eq $tool | Select-Object -First $PerTool)
    foreach ($t in $own) { Add-Task $t 'failed' }
    foreach ($t in @($byCost | Where-Object Tool -eq $tool | Select-Object -First ($PerTool - $own.Count))) { Add-Task $t 'tokens' }
}
foreach ($t in $failed) { if ($selected.Count -lt $Count) { Add-Task $t 'failed' } }
foreach ($t in $byCost) { if ($selected.Count -lt $Count) { Add-Task $t 'tokens' } }

$tasks | Sort-Object Task | Format-Table Task, Tool, Counted, Failed, Tokens, @{ n = 'Selected'; e = { $reason[$_.Task] } } -AutoSize | Out-String -Width 160
$pending = @($tasks | Where-Object { $_.Counted -lt $Runs })
if ($pending) { "not judged yet (fewer than $Runs counted runs): $(($pending | ForEach-Object Task) -join ', ')" }
$filled = @($selected | Where-Object { $reason[$_.Task] -eq 'tokens' })
if ($filled) { "filled by token cost: $(($filled | Sort-Object Task | ForEach-Object Task) -join ', ')" }
'selected: ' + (($selected | Sort-Object Task | ForEach-Object Task) -join ',')
