$index = Get-Content "evals/expected/claims_index.json" -Raw | ConvertFrom-Json

foreach ($c in $index | Select-Object -First 20) {
    $urls = @($c.files | ForEach-Object {
        $rel = $_.TrimStart('/')
        if ($rel -notlike "$($c.claim_id)/*") {
            $rel = "$($c.claim_id)/$rel"
        }
        "http://localhost:9000/$rel"
    })

    $body = [ordered]@{
        claim_id      = $c.claim_id
        policy_number = $c.policy_number
        network       = $true
        files         = $urls
    } | ConvertTo-Json -Depth 3

    try {
        $res = Invoke-RestMethod -Method Post `
            -Uri "http://localhost:5102/api/eval/claims" `
            -ContentType "application/json" `
            -Body $body
        Write-Host "$($c.claim_id) -> $($res.status) (v$($res.submission_version), $($urls.Count) files)" -ForegroundColor Green
    }
    catch {
        Write-Host "$($c.claim_id) -> FAILED: $($_.Exception.Message)" -ForegroundColor Red
    }
}