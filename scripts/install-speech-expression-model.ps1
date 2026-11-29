# Install the pinned quantized Apache-2.0 sentence-transformers model.
param([string]$Destination = (Join-Path $env:USERPROFILE ".cache/huggingface/hub/models--sentence-transformers--all-MiniLM-L6-v2/snapshots/c9745ed1d9f207416be6d2e6f8de32d1f16199bf"))
$ErrorActionPreference = "Stop"
$revision = 'c9745ed1d9f207416be6d2e6f8de32d1f16199bf'
$base = "https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/$revision"
$files = @(
    @{ Name = 'vocab.txt'; Hash = '07ECED375CEC144D27C900241F3E339478DEC958F92FDDBC551F295C992038A3' },
    @{ Name = 'onnx/model_quint8_avx2.onnx'; Hash = 'B941BF19F1F1283680F449FA6A7336BB5600BDCD5F84D10DDC5CD72218A0FD21' }
)
foreach ($item in $files) {
    $path = Join-Path $Destination $item.Name
    if ((Test-Path -LiteralPath $path) -and ((Get-FileHash -LiteralPath $path).Hash -eq $item.Hash)) { continue }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
    $tmp = "$path.download"
    Invoke-WebRequest -Uri "$base/$($item.Name)" -OutFile $tmp
    if ((Get-FileHash -LiteralPath $tmp).Hash -ne $item.Hash) { throw "Hash mismatch for $($item.Name)" }
    Move-Item -LiteralPath $tmp -Destination $path -Force
}
Write-Host "Speech expression model installed at $Destination. No inference-time network access is needed."
