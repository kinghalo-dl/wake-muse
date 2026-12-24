# 配布用の zip を作る。使い方は docs/release.md。
# 出力はリポジトリの外の一時フォルダに作り、最後に artifacts\ へ zip だけ置く。
param([string]$Version = "")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Set-Location $root
if (-not $Version) {
    $Version = ([xml](Get-Content src\WakeMuse\WakeMuse.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
$name = "wake-muse-$Version-win-x64"
$stage = Join-Path ([IO.Path]::GetTempPath()) $name
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }

# .NET の実行環境ごと入れる。入れた人が .NET を別に入れなくて済む
dotnet publish src\WakeMuse\WakeMuse.csproj -c Release -r win-x64 --self-contained true -o $stage --nologo -m:1 -v:minimal -p:DebugType=none "-p:PathMap=$root=/wake-muse"
if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
dotnet publish src\WakeMuse.Boot\WakeMuse.Boot.csproj -c Release -r win-x64 --self-contained true -o (Join-Path $stage 'boot') --nologo -m:1 -v:minimal -p:DebugType=none "-p:PathMap=$root=/wake-muse"
if ($LASTEXITCODE -ne 0) { throw 'boot publish failed' }
# 起動役は本体と同じ場所へ置く（pending の差し替えがここを見る）。起動役の dll と
# 設定も一緒に置く。実行環境は本体の分をそのまま使える
Get-ChildItem (Join-Path $stage 'boot') -File | Where-Object { $_.Name -like 'wake-muse-boot*' } | Copy-Item -Destination $stage
Remove-Item (Join-Path $stage 'boot') -Recurse -Force
# 調べ物用の .pdb と、Windows 以外向けの部品は入れない
Get-ChildItem $stage -Recurse -File -Include *.pdb | Remove-Item
foreach ($d in 'cs', 'de', 'es', 'fr', 'it', 'ja', 'ko', 'pl', 'pt-BR', 'ru', 'tr', 'zh-Hans', 'zh-Hant') {
    if (Test-Path (Join-Path $stage $d)) { Remove-Item (Join-Path $stage $d) -Recurse -Force }
}

Copy-Item README.md, LICENSE, THIRD_PARTY_NOTICES.md $stage
New-Item -ItemType Directory (Join-Path $stage 'docs') | Out-Null
Copy-Item docs\spec.md, docs\setup-for-muse.md, docs\verb-interface.md, docs\emergency-route-spec.md (Join-Path $stage 'docs')
Copy-Item setup (Join-Path $stage 'setup') -Recurse
Get-ChildItem (Join-Path $stage 'setup') -Recurse -Directory -Filter __pycache__ | Remove-Item -Recurse -Force

foreach ($need in 'wake-muse.exe', 'wake-muse-boot.exe', 'wake-muse-boot.dll', 'wake-muse-boot.runtimeconfig.json',
    'libvosk.dll', 'WebView2Loader.dll', 'coreclr.dll') {
    if (-not (Test-Path (Join-Path $stage $need))) { throw "missing $need" }
}
$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory $artifacts -Force | Out-Null
$zip = Join-Path $artifacts "$name.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Remove-Item $stage -Recurse -Force
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash
"$name.zip  {0:0.0} MB  SHA256 $hash" -f ((Get-Item $zip).Length / 1MB)
