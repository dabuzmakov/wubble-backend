$key = (Get-Content ".\FORCODEX.txt" -Raw).Trim()

try {
    $result = Invoke-RestMethod -Method Get -Uri "https://generativelanguage.googleapis.com/v1beta/models?pageSize=2" -Headers @{ "x-goog-api-key" = $key } -ErrorAction Stop
    $result | ConvertTo-Json -Depth 5
}
catch {
    Write-Host "HTTP error:" $_.Exception.Message
    Write-Host "Google response:" $_.ErrorDetails.Message
}