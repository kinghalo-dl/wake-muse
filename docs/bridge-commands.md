# テスト中にブリッジで送るコマンド

中継を用意した後の分です。どれも `kind=shell` で、長いものは `-EncodedCommand` で渡します。

## 起動

```powershell
Start-Process '<展開先>\wake-muse.exe'
Start-Sleep -Seconds 5
Get-Process wake-muse | Select-Object Id, StartTime, WorkingSet64
Get-Content "$env:LOCALAPPDATA\wake-muse\wake-muse.log" -Tail 40
```

## ログ回収

```powershell
Get-Content "$env:LOCALAPPDATA\wake-muse\wake-muse.log" -Tail 120
```

合言葉だけ見たいときは `| Select-String 'wake '`、通話だけなら `| Select-String 'call'` を付けます。

## 負荷の計測

常時聞き取りのCPUとメモリです。20秒測れば足ります。

```powershell
$p = Get-Process wake-muse
$t0 = $p.TotalProcessorTime.TotalSeconds; $s = Get-Date
Start-Sleep -Seconds 20
$p = Get-Process wake-muse
$used = $p.TotalProcessorTime.TotalSeconds - $t0
$span = ((Get-Date) - $s).TotalSeconds
"1コア換算 {0:N1}% / メモリ {1:N0}MB" -f (100*$used/$span), ($p.WorkingSet64/1MB)
```

## しきい値の調整材料

```powershell
Select-String -Path "$env:LOCALAPPDATA\wake-muse\wake-muse.log" -Pattern 'detected conf=|below-threshold|heard' |
  ForEach-Object { $_.Line }
```

## 終了と後片付け

```powershell
Get-Process wake-muse -ErrorAction SilentlyContinue | Stop-Process -Force
```

そのあとセッションを閉じます。設定とログは `%LOCALAPPDATA%\wake-muse\` に残しておくと、次のテストでログインし直さずに済みます。
