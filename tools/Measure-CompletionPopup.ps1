param(
    [Parameter(Mandatory = $true)]
    [string] $LogPath
)

$samples = foreach ($line in Get-Content -LiteralPath $LogPath -ErrorAction Stop) {
    if ($line -match 'COMPLETION_POPUP.*phase=(?<phase>\S+) kind=(?<kind>\S+) trigger=(?<trigger>\S+) \((?<milliseconds>\d+)ms\)') {
        [PSCustomObject]@{
            Phase = $Matches.phase
            Kind = $Matches.kind
            Trigger = $Matches.trigger
            Milliseconds = [int] $Matches.milliseconds
        }
    }
}

if (!$samples) {
    throw 'No COMPLETION_POPUP samples found. Enable Test mode and capture a completion session in SSMS.'
}

$samples | Group-Object Phase, Kind, Trigger | ForEach-Object {
    $ordered = @($_.Group.Milliseconds | Sort-Object)
    [PSCustomObject]@{
        Phase = $_.Group[0].Phase
        Kind = $_.Group[0].Kind
        Trigger = $_.Group[0].Trigger
        Samples = $ordered.Count
        P50Milliseconds = $ordered[[int][Math]::Ceiling($ordered.Count * 0.50) - 1]
        P95Milliseconds = $ordered[[int][Math]::Ceiling($ordered.Count * 0.95) - 1]
    }
}
