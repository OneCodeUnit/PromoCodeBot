param(
    [string]$Results = 'TestResults/review',
    [string]$Output = 'artifacts/pages/badges',
    [string]$Scan = 'skipped',
    [string]$Tests = 'skipped'
)

$ErrorActionPreference = 'Stop'
$culture = [Globalization.CultureInfo]::InvariantCulture
$null = New-Item -ItemType Directory -Force -Path $Output

function Write-Badge([string]$Name, [string]$Label, [string]$Value, [string]$Color) {
    $left = 16 + 7 * $Label.Length
    $right = 16 + 7 * $Value.Length
    $width = $left + $right
    $labelX = [int]($left / 2)
    $valueX = $left + [int]($right / 2)
    $Label = [Security.SecurityElement]::Escape($Label)
    $Value = [Security.SecurityElement]::Escape($Value)
    @"
<svg xmlns="http://www.w3.org/2000/svg" width="$width" height="20" role="img" aria-label="$Label $Value">
  <title>$Label $Value</title>
  <clipPath id="round"><rect width="$width" height="20" rx="3"/></clipPath>
  <g clip-path="url(#round)">
    <rect width="$left" height="20" fill="#454c56"/>
    <rect x="$left" width="$right" height="20" fill="#$Color"/>
  </g>
  <g fill="#fff" font-family="DejaVu Sans Mono,monospace" font-size="11" text-anchor="middle">
    <text x="$labelX" y="14">$Label</text>
    <text x="$valueX" y="14">$Value</text>
  </g>
</svg>
"@ | Set-Content -Encoding utf8 -Path (Join-Path $Output "$Name.svg")
}

$green = '188049'
$red = 'ba3232'
$gray = '68717c'
$trx = Get-ChildItem -Path $Results -Filter '*.trx' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
$counts = $null
if ($trx) {
    $counts = ([xml](Get-Content -LiteralPath $trx.FullName -Raw)).TestRun.ResultSummary.Counters
}
if ([int]$counts.total -gt 0 -and $Tests -in 'success','failure') {
    $color = if ($Tests -eq 'failure') { $red } elseif ($counts.passed -eq $counts.total) { $green } else { 'a66800' }
    Write-Badge tests tests "$($counts.passed)/$($counts.total) passed" $color
} else {
    Write-Badge tests tests unknown $gray
}

$report = Get-ChildItem $Results -Filter '*.cobertura.xml' -Recurse -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
$package = $null
if ($report) {
    $package = ([xml](Get-Content $report.FullName -Raw)).coverage.packages.package |
        Where-Object name -eq 'PromoCodeBot'
}
if ($Tests -eq 'success' -and $package.'line-rate') {
    $percent = 100 * [double]::Parse($package.'line-rate', $culture)
    $color = if ($percent -ge 95) { $green } elseif ($percent -ge 90) { '548022' }
        elseif ($percent -ge 80) { 'a68700' } elseif ($percent -ge 70) { 'c26208' } else { $red }
    Write-Badge coverage coverage ($percent.ToString('0.##', $culture) + '%') $color
} else {
    Write-Badge coverage coverage unknown $gray
}

$json = Join-Path $Results 'trivy.json'
$scanReport = $null
if (Test-Path $json) {
    $scanReport = Get-Content $json -Raw | ConvertFrom-Json
}
$findings = @($scanReport.Results.Vulnerabilities | Where-Object { $_.Severity -in 'HIGH','CRITICAL' -and $_.FixedVersion })
if ($findings.Count -gt 0) {
    Write-Badge security security "$($findings.Count) high/critical" $red
} elseif ($Scan -eq 'success' -and $scanReport.Results) {
    Write-Badge security security '0 high/critical' $green
} else {
    Write-Badge security security unknown $gray
}

$tag = git tag --sort=-v:refname | Where-Object { $_ -cmatch '^v(0|[1-9]\d*)(\.(0|[1-9]\d*)){2}$' } | Select-Object -First 1
if (!$tag) { $tag = 'unknown' }
Write-Badge version version $tag '0969da'
$framework = ([xml](Get-Content Directory.Build.props -Raw)).SelectSingleNode('//TargetFramework').InnerText
Write-Badge dotnet .NET ($framework -replace '^net','') '512bd4'
$license = (Get-Content LICENSE -First 1) -replace '^# ','' -replace ' License .*',''
Write-Badge license license $license '25679b'
