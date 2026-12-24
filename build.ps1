# 배포용 PadHop.zip을 만든다. 결과: dist\PadHop.zip
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
dotnet build -c Release -v q -nologo -o dist\PadHop
if ($LASTEXITCODE) { exit 1 }
Compress-Archive -Path dist\PadHop\PadHop.exe -DestinationPath dist\PadHop.zip -Force
Get-FileHash dist\PadHop.zip -Algorithm SHA256 | Format-List Path, Hash
