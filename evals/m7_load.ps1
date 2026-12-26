param(
    [string]$ApiBase = "http://localhost:5102",
    [string]$FileBase = "http://localhost:9001"
)

$ErrorActionPreference = "Stop"

$cases = @(
    @{ claim_id = "M7_001"; policy_number = "STH2401961"; network = $true  },
    @{ claim_id = "M7_002"; policy_number = "STH2400074"; network = $true  },
    @{ claim_id = "M7_003"; policy_number = "STH2402405"; network = $false },
    @{ claim_id = "M7_004"; policy_number = "STH2400962"; network = $false },
    @{ claim_id = "M7_005"; policy_number = "STH2400814"; network = $false },
    @{ claim_id = "M7_006"; policy_number = "STH2400222"; network = $false }
)

foreach ($c in $cases) {
    $id = $c.claim_id
    $payload = @{
        claim_id      = $id
        policy_number = $c.policy_number
        network       = $c.network
        files         = @(
            "$FileBase/$id/bill.pdf",
            "$FileBase/$id/discharge_summary.pdf"
        )
    } | ConvertTo-Json -Depth 4

    Write-Host "Submitting $id (policy=$($c.policy_number), network=$($c.network))..." -ForegroundColor Cyan
    $resp = Invoke-RestMethod -Method Post -Uri "$ApiBase/api/eval/claims" -ContentType "application/json" -Body $payload
    Write-Host ("  -> {0} | status={1} | status_url={2}" -f $resp.claim_id, $resp.status, $resp.status_url) -ForegroundColor Green
}
