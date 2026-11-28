<#
.SYNOPSIS
Runs the predeclared reviewer study: patients 0471-0490, both views, all three structures (120 runs).

.DESCRIPTION
Each run goes through run_camus_loop.py --review: upload, ED/ES reference anchors, propagation, submission, then the
reviewer decides every flagged frame in queue order (accept, correct with a mask PNG the reviewer drew, or reject and
re-propagate), approval and export. Most runs have no flagged frame and finish without a question. A finished run
(its paired_review.csv exists) is skipped, so the study can be stopped and resumed. When all 120 runs are done the
summary is printed (run_camus_loop.py --summarize-review).

The reviewer must decide from the image and the mask only: never open the reference masks or the frame Dice before
deciding. Needs the inference service and the API running.

.EXAMPLE
.\backend\scripts\run_review_study.ps1
#>
param(
    [string] $Report = 'outputs/paired_review',
    [double] $Threshold = 0.80   # the LLD default, kept for anchor tracking with R = A (DECISIONS 33)
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$python = Join-Path $root '.venv\Scripts\python.exe'
$script = Join-Path $root 'backend\scripts\run_camus_loop.py'
$runs = foreach ($number in 471..490) {
    foreach ($view in '2CH', '4CH') {
        foreach ($structure in 'LVCavity', 'Myocardium', 'LeftAtrium') {
            [pscustomobject]@{ Patient = 'patient{0:D4}' -f $number; View = $view; Structure = $structure }
        }
    }
}

$done = 0
foreach ($run in $runs) {
    $folder = Join-Path $root (Join-Path $Report "$($run.Patient)_$($run.View)_$($run.Structure)")
    if (Test-Path (Join-Path $folder 'paired_review.csv')) {
        $done++
        continue
    }
    Write-Host "`n=== run $($done + 1) of $($runs.Count): $($run.Patient) $($run.View) $($run.Structure) ===" -ForegroundColor Cyan
    & $python $script --patient $run.Patient --view $run.View --structure $run.Structure --review `
        --threshold $Threshold --report (Join-Path $root $Report)
    if ($LASTEXITCODE -ne 0) {
        throw "Run $($run.Patient) $($run.View) $($run.Structure) failed (exit $LASTEXITCODE). Fix the cause and start the script again; finished runs are skipped."
    }
    $done++
}

Write-Host "`nAll $($runs.Count) runs are done. Study summary:" -ForegroundColor Green
& $python $script --summarize-review (Join-Path $root $Report)
