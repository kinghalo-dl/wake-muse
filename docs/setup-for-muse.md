# 導入手順書（Muse向け）

**利用者の Muse が読んで、利用者の導入を手伝うための**手順書です。あなた（Muse）がこれを読んでいるなら、利用者は wake-muse で、クラウドのあなたから自宅の PC を操作できるようにしたいはずです。

wake-muse は非公式の個人プロジェクトです。Muse は Meta の製品です。

設定が終わると、利用者はあなたに、ファイルの操作、コマンドの実行、プログラムのビルド、画面を見ながらの操作まで頼めます。wake-muse は窓を閉じても動くので、画面を開いていなくても指示を実行できます。操作してよい範囲は、あとから許可したものだけに絞れます。初期設定は制限なしです。音楽の再生やアプリの起動のような一言の用事は、そのあとに声でも頼めるようにします。

## 始める前に: あなたはまだ PC に触れません

PC 操作の通り道は、これから作ります。**手順3が終わるまで、あなたから利用者の PC へは何も届きません。** 確認のためのコマンドを送ることも、画面を見ることもできません。だから手順1〜3は、利用者に PC の前で操作してもらい、あなたはその横で案内します。

利用者の操作は最低限にします。調べる、文面を用意する、鍵を作る、結果を読んで原因を探す、はあなたの仕事です。

| | 利用者がやること | あなたがやること |
|---|---|---|
| 手順1 Tailscale | 入れてログインし、公開を許可する | 案内、つまずいたときの切り分け |
| 手順2 PocketBase | wake-muse を終了し、渡された文を Windows PowerShell に1回貼り、結果をあなたに貼る | 鍵を作り、貼る文を完成させて渡し、結果を受け取る |
| 手順3 開通 | wake-muse を起動し、左下のスイッチをオンにする | つながったかを自分で確かめる |
| 手順4〜5 | 質問に一言で答える | 残り全部 |

案内のしかたです。

- **一度に頼むのは1つだけです。** 終わったと返事をもらってから次へ進みます。この文書を丸ごと見せたり、残りの手順を全部並べたりしないでください。
- 利用者には、専門用語で先に説明しません。何のための操作か、どこを押すか、何が見えたら成功かだけを、画面の言葉で伝えます。
- 「まだ PC に触れない」「入口を作る」といった、この文書の内側の言い方は、利用者にそのまま見せないでください。
- うまくいかないときは、表示された文をそのまま貼ってもらい、あなたが読んで次の1手を決めます。
- パスワードをチャットに貼らせないでください。この手順では、利用者がパスワードを見ることも、決めることもありません。

始める前に、次の2つが済んでいるかを聞きます。まだなら [README の「始め方」](../README.md#始め方)が先です。

- wake-muse を起動して、muse.ai にログインできている
- Tailscale のアカウントがあるか（無ければ手順1で作ります。無料の Personal プランは非商用向けです）

通話の設定は、PC 操作の前提ではありません。済んでいなくても、導入は始められます。

管理者モードや作業場所は、ここでは聞きません。通り道ができて PC を調べられるようになってから、手順5で聞きます。

もう1つ、自宅の PC に外から届く通り道を作ることになると、最初に一度伝えて了解をもらってください。通り道が開くのは wake-muse のスイッチがオンの間だけで、通れるのは専用のパスワードを持つあなただけ、という点も併せて伝えます。

## 全体像

```
あなた（Muse） --https--> Tailscale Funnel (/api だけ) --> 自宅PCの PocketBase (127.0.0.1)
                                                                 ^
                                          wake-muse が1秒間隔でポーリング（こちらはローカル直接）
```

中継は利用者自身の PC に置きます。

**中継と公開は、アプリが動かします。** 左下のスイッチをオンにすると、アプリが PocketBase を起動して Funnel で公開します。スイッチをオフにするか、アプリを終了すると、公開を閉じて PocketBase も止めます。アプリを起動した直後は必ずオフです。サービスの登録やタスクスケジューラの設定は要りません。

- 既に動いていた PocketBase は二重に起こさず、終了時にも止めません。自分が公開したのではない Funnel にも触りません。
- アプリが落ちて公開を閉じ損ねたら、次にスイッチをオンにしたときにその公開を引き取って、終了時に閉じます（`%LOCALAPPDATA%\wake-muse\relay-owned.json` がその印です）。
- PocketBase が落ちたら、間隔を広げながら起こし直します。止まっている間は、窓の下のバーと設定に理由が出ます。

## 手順1: Tailscale（利用者の操作）

1つずつ頼みます。既に使っている人は、3 だけ確かめます。

1. https://tailscale.com/download/windows からインストーラーを入れて実行してもらいます。
2. タスクトレイの Tailscale からログインしてもらいます。アカウントが無ければ、ここで作れます。
3. 公開の許可（Funnel）は、手順2の文が調べます。許可がまだなら、そこで開くべきページのアドレスが表示されます。先に管理画面を触ってもらう必要はありません。

`tailscale funnel` を手で実行してもらわないでください。手で公開すると、アプリはそれを「自分が公開したのではないもの」として触らなくなり、終了しても公開が残ります。

## 手順2: PocketBase（貼り付けを1回だけ頼む）

ダウンロード、照合、パスワードの作成、アクセス制限、閉じ具合の確認、アプリへの設定の書き込みまでを、1つの文にまとめてあります。利用者は貼るだけです。

### 2-1. 鍵を作る（あなた）

あなた用のパスワードは利用者の PC で作られます。平文で運ばないよう、あなたの側で鍵を作り、PC 側で暗号化したものだけを受け取ります。

```bash
mkdir -p ~/.wake-muse && chmod 700 ~/.wake-muse
openssl genrsa -out ~/.wake-muse/setup.pem 3072
openssl rsa -in ~/.wake-muse/setup.pem -noout -modulus | cut -d= -f2 | xxd -r -p | base64 -w0
```

最後の出力が公開鍵です。これは人に見えても構いません。`setup.pem` は外へ出さないでください。

### 2-2. 貼る文を完成させて渡す（あなた）

下の文の3か所を置き換えます。`__PUBLIC_KEY__` は 2-1 の出力、`__COLLECTIONS__` と `__HOOKS__` は次の2つの出力です。同梱の [`setup/pocketbase-collections.json`](../setup/pocketbase-collections.json) と [`setup/pocketbase/pb_hooks/retention.pb.js`](../setup/pocketbase/pb_hooks/retention.pb.js)（下の「履歴の保持」）を縮めたものです。これらのファイルが手元に無ければ、利用者に wake-muse の `setup` フォルダから送ってもらってください。

```bash
gzip -9nc setup/pocketbase-collections.json | base64 -w0
gzip -9nc setup/pocketbase/pb_hooks/retention.pb.js | base64 -w0
```

文は PocketBase の最新版を取ってきます。動作は 0.40.6 で確かめています。

**ほかは変えないでください。** そのうえで、次の順に頼みます。

1. wake-muse を終了する。タスクトレイのアイコンを右クリックして「終了」です。×で閉じただけでは終了しません。
2. Windows PowerShell を開いてもらう。Windows 10 と 11 には最初から入っています。PowerShell 7 を入れてもらう必要はありません。スタートメニューで「Windows PowerShell」を探してもらいます。見つからなければ、Windows キーと R を押し、`powershell` と入力して Enter を押してもらいます。管理者として開く必要はありません。それでも開かないときだけ、表示された様子を貼ってもらい、あなたが次の1手を決めます。最初から「PowerShell を入れてください」とは言いません。
3. 渡した文を全部コピーし、開いた画面に貼って Enter を押す。複数行の貼り付けの警告が出たら、そのまま貼り付けて構いません。
4. 「できました」と出たら、結果はもうコピーされているので、このチャットにそのまま貼る。

何をする文なのかも一言添えてください。「中継用のソフトを、あなたのユーザーのフォルダに入れて設定します。結果は暗号化してあるので、チャットに貼っても中身は読めません」で足ります。

```powershell
& {
  $PublicKey = '__PUBLIC_KEY__'
  $Collections = '__COLLECTIONS__'
  $Hooks = '__HOOKS__'
  $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
  [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
  Add-Type -AssemblyName System.Security
  $dir = "$env:LOCALAPPDATA\wake-muse-relay"
  $settingsFile = "$env:LOCALAPPDATA\wake-muse\settings.json"
  $utf8 = New-Object Text.UTF8Encoding $false
  $made = $false; $done = $false; $proc = $null

  function Secret {
    $b = New-Object byte[] 32
    $r = [Security.Cryptography.RandomNumberGenerator]::Create(); $r.GetBytes($b); $r.Dispose()
    -join ($b | ForEach-Object { $_.ToString('x2') })
  }
  function Protect($text) {
    [Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect($utf8.GetBytes($text), $null, 'CurrentUser'))
  }
  function Api($method, $path, $body, $token) {
    $p = @{ Method = $method; Uri = "http://127.0.0.1:$port$path"; UseBasicParsing = $true; Headers = @{} }
    if ($token) { $p.Headers.Authorization = $token }
    if ($null -ne $body) {
      if ($body -isnot [string]) { $body = ConvertTo-Json $body -Depth 20 -Compress }
      $p.Body = $utf8.GetBytes($body); $p.ContentType = 'application/json'
    }
    Invoke-RestMethod @p
  }
  function Unzip($text) {
    $gz = New-Object IO.Compression.GZipStream((New-Object IO.MemoryStream(,[Convert]::FromBase64String($text))), [IO.Compression.CompressionMode]::Decompress)
    (New-Object IO.StreamReader($gz, $utf8)).ReadToEnd()
  }
  function MustFail($what, [scriptblock]$try) {
    try { $null = & $try } catch { if ($_.Exception.Response) { return }; throw }
    throw "アクセス制限を確認できませんでした: $what"
  }

  try {
    # 前提の確認。ここまでは何も変えない
    if ($PublicKey -like '__*' -or $Collections -like '__*' -or $Hooks -like '__*') { throw '文が完成していません。Muse に文を作り直してもらってください' }
    if (Get-Process wake-muse -ErrorAction SilentlyContinue) { throw 'wake-muse が動いています。タスクトレイのアイコンを右クリックして「終了」を押してから、もう一度貼ってください' }
    if (-not (Test-Path $settingsFile)) { throw 'wake-muse の設定が見つかりません。一度 wake-muse を起動してから終了し、もう一度貼ってください' }
    $settings = [IO.File]::ReadAllText($settingsFile) | ConvertFrom-Json
    $schema = Unzip $Collections
    $retention = Unzip $Hooks
    if ($settings.BridgeUrl) { throw 'wake-muse には中継の設定が既にあります。上書きしないように止めました' }
    if (Test-Path $dir) { throw "$dir が既にあります。上書きしないように止めました" }
    $drives = [IO.DriveInfo]::GetDrives() | Where-Object { $_.DriveType -eq 'Fixed' -and $_.IsReady }
    $ts = @(@($drives | ForEach-Object { "$($_.Name)Program Files\Tailscale\tailscale.exe" }) + @((Get-Command tailscale.exe -ErrorAction SilentlyContinue).Source) |
      Where-Object { $_ -and (Test-Path $_) })[0]
    if (-not $ts) { throw 'Tailscale が見つかりません。先に Tailscale を入れてください' }
    $net = (& $ts status --json | Out-String) | ConvertFrom-Json
    if ($net.BackendState -ne 'Running') { throw 'Tailscale にログインしていません。タスクトレイの Tailscale からログインしてください' }
    if (-not ($net.Self.CapMap.PSObject.Properties.Name -contains 'funnel') -or -not $net.CertDomains) {
      throw "Tailscale の公開（Funnel）がまだ許可されていません。次のページを開いて許可し、1分ほど待ってからもう一度貼ってください`n  https://login.tailscale.com/f/funnel?node=$($net.Self.ID)"
    }
    $publicUrl = 'https://' + $net.Self.DNSName.TrimEnd('.')
    $used = @(Get-NetTCPConnection -State Listen | ForEach-Object LocalPort)
    $port = 8090..8190 | Where-Object { $used -notcontains $_ } | Select-Object -First 1

    Write-Host '1/4 PocketBase をダウンロードしています'
    New-Item -ItemType Directory $dir | Out-Null; $made = $true
    $release = Invoke-RestMethod -UseBasicParsing 'https://api.github.com/repos/pocketbase/pocketbase/releases/latest'
    $asset = $release.assets | Where-Object name -like 'pocketbase_*_windows_amd64.zip'
    $sums = $release.assets | Where-Object name -eq 'checksums.txt'
    $web = New-Object Net.WebClient; $web.Encoding = $utf8
    $web.DownloadFile($asset.browser_download_url, "$dir\pb.zip")
    $expected = ($web.DownloadString($sums.browser_download_url) -split "`n" | Where-Object { $_ -like "*$($asset.name)*" }) -split '\s+' | Select-Object -First 1
    if (-not $expected -or (Get-FileHash "$dir\pb.zip" -Algorithm SHA256).Hash -ne $expected) { throw 'ダウンロードしたファイルが配布元の値と一致しません' }
    Expand-Archive "$dir\pb.zip" $dir; Remove-Item "$dir\pb.zip"

    Write-Host '2/4 中身を作っています'
    $exe = "$dir\pocketbase.exe"; $data = "$dir\pb_data"
    $admin = @{ identity = 'admin@wake-muse.invalid'; password = Secret }
    $app = @{ identity = 'app@wake-muse.invalid'; password = Secret }
    $muse = @{ identity = 'muse@wake-muse.invalid'; password = Secret }
    $null = & $exe superuser create $admin.identity $admin.password --dir $data
    if ($LASTEXITCODE -ne 0) { throw 'PocketBase の管理用アカウントを作れませんでした' }
    [IO.File]::WriteAllText("$dir\admin-password.dpapi", (Protect $admin.password))
    New-Item -ItemType Directory "$dir\pb_hooks" | Out-Null
    [IO.File]::WriteAllText("$dir\pb_hooks\retention.pb.js", $retention, $utf8)
    [IO.File]::WriteAllText("$dir\pb_hooks\retention.json", "{`n  `"enabled`": false,`n  `"record_days`": 90,`n  `"attachment_days`": 7`n}`n", $utf8)
    $proc = Start-Process $exe "serve --http=127.0.0.1:$port --dir `"$data`"" -WindowStyle Hidden -PassThru
    foreach ($i in 1..40) { try { $null = Api GET '/api/health'; break } catch { if ($i -eq 40) { throw 'PocketBase が起動しませんでした' }; Start-Sleep -Milliseconds 500 } }
    $root = (Api POST '/api/collections/_superusers/auth-with-password' $admin).token
    $null = Api PUT '/api/collections/import' ('{"collections":' + $schema + ',"deleteMissing":false}') $root
    # 最初からある users は誰でも登録できる。使わないので閉じる
    $null = Api PATCH '/api/collections/users' '{"createRule":null}' $root
    foreach ($u in @(@($app, 'app'), @($muse, 'muse'))) {
      $null = Api POST '/api/collections/muse_users/records' @{ email = $u[0].identity; password = $u[0].password; passwordConfirm = $u[0].password; role = $u[1]; verified = $true } $root
    }

    Write-Host '3/4 アクセス制限を確かめています'
    $cmds = '/api/collections/muse_commands/records'
    $pending = @{ kind = 'capture'; status = 'pending' }
    $appToken = (Api POST '/api/collections/muse_users/auth-with-password' $app).token
    $museToken = (Api POST '/api/collections/muse_users/auth-with-password' $muse).token
    $test = Api POST $cmds $pending $museToken
    foreach ($c in 'muse_commands', 'muse_session', 'muse_emergency') {
      if (@((Api GET "/api/collections/$c/records").items).Count) { throw "アクセス制限を確認できませんでした: $c が誰でも読めます" }
    }
    MustFail '利用者の一覧' { Api GET '/api/collections/muse_users/records' }
    MustFail '利用者の追加' { Api POST '/api/collections/muse_users/records' @{ email = 'x@wake-muse.invalid'; password = 'x1234567890'; passwordConfirm = 'x1234567890'; role = 'muse' } }
    MustFail '誰でもできる登録' { Api POST '/api/collections/users/records' @{ email = 'y@wake-muse.invalid'; password = 'y1234567890'; passwordConfirm = 'y1234567890' } }
    MustFail '認証なしの指示' { Api POST $cmds $pending }
    MustFail 'アプリ側からの指示' { Api POST $cmds $pending $appToken }
    MustFail 'Muse 側での結果の書き換え' { Api PATCH "$cmds/$($test.id)" @{ status = 'done' } $museToken }
    MustFail '実行済みを装った指示' { Api POST $cmds @{ kind = 'capture'; status = 'done' } $museToken }
    $null = Api DELETE "$cmds/$($test.id)" $null $museToken
    $limits = (Api GET '/api/settings' $null $root).rateLimits
    $limits.enabled = $true
    $limits.rules | Where-Object label -eq '*:auth' | ForEach-Object { $_.maxRequests = 10; $_.duration = 10 }
    $null = Api PATCH '/api/settings' @{ rateLimits = $limits } $root

    Write-Host '4/4 wake-muse に設定しています'
    $sealed = @{ u = $publicUrl; e = $muse.identity; p = $muse.password } | ConvertTo-Json -Compress
    $rsa = [Security.Cryptography.RSA]::Create()
    $rsa.FromXmlString("<RSAKeyValue><Modulus>$PublicKey</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>")
    $result = 'WAKEMUSE:' + [Convert]::ToBase64String($rsa.Encrypt($utf8.GetBytes($sealed), [Security.Cryptography.RSAEncryptionPadding]::OaepSHA1))
    Copy-Item $settingsFile "$settingsFile.bak-relay"
    $new = @{ BridgeUrl = "http://127.0.0.1:$port"; BridgeEmail = $app.identity; BridgePasswordProtected = (Protect $app.password); PocketBaseExePath = $exe }
    foreach ($k in $new.Keys) { $settings | Add-Member NoteProperty $k $new[$k] -Force }
    [IO.File]::WriteAllText($settingsFile, (ConvertTo-Json $settings -Depth 20), $utf8)
    $done = $true
    Write-Host "`n$result`n"
    try { Set-Clipboard $result; Write-Host 'できました。結果はコピー済みです。Muse とのチャットに貼り付けてください。' -ForegroundColor Green }
    catch { Write-Host 'できました。上の WAKEMUSE: から始まる行をコピーして、Muse とのチャットに貼り付けてください。' -ForegroundColor Green }
  }
  catch { Write-Host "`n止まりました: $($_.Exception.Message)" -ForegroundColor Yellow }
  finally {
    if ($proc -and -not $proc.HasExited) { Stop-Process $proc -Force; $proc.WaitForExit() }
    if ($made -and -not $done) { Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue }
  }
}
```

途中で止まった場合は「止まりました:」に理由が出ます。作りかけは片付けるので、原因を直したら同じ文をもう一度貼れます。「既に中継の設定があります」「既にあります」で止まったときは、前に導入した分が残っています。消してよいかは利用者に聞いてください。

### 2-3. 結果を受け取る（あなた）

`WAKEMUSE:` の後ろを復号します。中身は、公開先の URL（`u`）、あなた用のメール（`e`）、パスワード（`p`）です。

```bash
printf '%s' '<WAKEMUSE: の後ろ>' | base64 -d \
  | openssl pkeyutl -decrypt -inkey ~/.wake-muse/setup.pem -pkeyopt rsa_padding_mode:oaep
```

あなたの安全な保管へ入れ、道具には環境変数 `WAKE_MUSE_URL`、`WAKE_MUSE_EMAIL`、`WAKE_MUSE_PASSWORD` で渡します。チャット、ログ、スクリプトに書かないでください。受け取れたら `setup.pem` は消します。

## 手順3: 開通させる

1. wake-muse を起動してもらいます。
2. 窓の左下のスイッチをオンにして、確認の画面で「開く」を押してもらいます。アプリが PocketBase を起動し、Funnel で公開します。
3. ここからはあなたが確かめます。手順4の `muse_bridge.py status` を実行し、`heartbeat_at` が1分以内の時刻なら開通です。**初めて公開したときは、アドレスが行き渡るまで10分ほどかかることがあります。** つながらなくても、まず待って何度か試してください。
4. 公開された側の閉じ具合を、認証なしで確かめます。`GET <URL>/api/collections/muse_commands/records` の `items` が空で、`GET <URL>/_/` が404なら合格です。違ったら、すぐにスイッチをオフにしてもらってください。

10分待ってもつながらないときは、窓の下のバーに出ている文を読んでもらい、「うまくいかないとき」で原因を探します。

開通したら、利用者に頼む PC の操作はほぼ終わりです。ここから先は、ファイルの操作やコマンドの実行まで、あなたが PC で作業できるようになります。声の命令は、そのあとに足す便利な使い方です。

## 手順4: あなた側の道具

[`setup/muse_bridge.py`](../setup/muse_bridge.py) をあなたのワークスペースへ置いてください。資格情報は環境変数か、あなたの安全な保管経由で渡します。スクリプトやログに書き込まないでください。

```bash
python3 muse_bridge.py status
python3 muse_bridge.py capture --payload '{"target":"rect","x":0,"y":0,"w":1280,"h":720,"maxWidth":1280,"format":"jpeg"}' --out shot.jpg
python3 muse_bridge.py uia --payload '{"maxDepth":6,"maxElements":150}'
python3 muse_bridge.py shell --command 'Get-ChildItem' --purpose '作業フォルダの中身を見る'
python3 muse_bridge.py emergency status            # 詰まったとき。何がどれだけ動いているか
python3 muse_bridge.py emergency emergency_stop    # 実行中の打ち切りと待機中の全破棄
```

`emergency` は本道とは別の非常用経路です（`status` / `log` / `job_cancel` / `emergency_stop` / `restart`）。命令が返ってこないときに使い、普段の作業には使いません。

常駐リスナーが要るのは、PC側からあなたへ能動的に知らせたい場合だけです。コマンドの往復だけなら、この道具で足ります（置いて、結果を待つだけなので）。リスナーを置く場合は PocketBase の realtime（SSE）を購読し、落ちたら再起動する形にしてください。プロセスは落ちるものだと思ってください。アプリが終了している間は中継も公開も無いので、接続できないことは異常ではありません。

### コマンドの一覧

| kind | payload | 備考 |
|---|---|---|
| `capture` | `{"target":"all"\|"primary"\|"monitor"\|"rect","monitor":"<キー>","x":..,"y":..,"w":..,"h":..,"maxWidth":1280,"format":"jpeg"}` | 範囲の門は無いので、作業場所の矩形は台帳から解決して渡します。結果に原点が入ります |
| `uia` | `{"pid":..}` か `{"title_contains":"..."}` か `{"foreground":true}`、`maxDepth`、`maxElements` | 根を指定します。指定が無ければ前面ウィンドウです |
| `input` | 操作の配列。`move`／`click`（x,y,button,double）／`scroll`（dy）／`type`（text）／`key`（keys: "ctrl+s"）／`wait`（ms）／`waitTitle`（contains,timeoutMs）／`waitElement`／`clickElement`（name,id）／`capture` | 座標当てより `clickElement` を優先してください。送る前に、対象が作業場所と触っていいウィンドウの中か自分で確かめます |
| `file` | `{"path":"C:\\...\\name.txt"}` ＋添付 | 絶対パスです。作業フォルダの中に置くのはあなたの約束です |
| `shell` | `command` に PowerShell、`cwd`、`purpose` | レベル2以上で承認なしに走ります。`purpose` はログと本人の確認のために必ず書いてください |
| `verb` | `{"verb":"media.stop","args":{},"meta":{...}}` か `{"steps":[...]}` | 声の命令の口です。手で組み立てず、`do.py` を通してください。仕様は [verb-interface.md](verb-interface.md) |

結果の `status` は done／error／blocked／denied／expired です。`blocked` は PC操作のトグルがオフか、権限が足りないという意味で、`stderr` に理由が入ります。**理由を読んで、本人に伝えて止まってください。** 別の経路で同じことをしようとしないでください。

往復の確認は `status` と、動詞の `volume.get` で足ります。撮影で確かめる必要はありません。本人の画面は、頼まれた作業のときにだけ撮ります。

テキストの欄は100,000文字までです（最大長0が5,000文字になる落とし穴は上で書きました）。長いスクリプトを `-EncodedCommand`（UTF-16LEのBase64）で渡すと2倍以上に膨らむので、圧縮してから渡すか、ファイルとして送ってください。

## 手順5: 音声命令の即応を置く（プロンプトを貼らせない）

開通した時点で、PC の操作はもう頼めます。手順5は、その操作のうち、よく使うものを声ですぐ動かせるようにする仕上げです。通話の設定がまだなら、ここで急がせません。

声で「止めて」と言われてから、道具の場所を思い出したり、既定値を調べたりしているようでは即応になりません。かといって、利用者に長いプロンプトを会話へ貼らせるのもやめてください。会話の先頭に置いた長文は圧縮で要約されて、動詞の一覧から先に薄れます。

代わりに、あなたが導入の中で3層を置きます。利用者がやるのは、管理者モードを使うかどうかを決めることと、最後の会話で最大5つに一言で答えることだけです。

| 層 | 中身 | 置き先 |
|---|---|---|
| 1 入口 | 動詞の一覧、1行の呼び方、即応ルール、転んだとき読む手順書のパス。30行ほど | `~/AGENTS.md` のマーカーの間。これだけが毎ターン文脈に入ります |
| 2 詳細手順書 | 言い方の対応、候補と未決定の扱い、作業場所、覚えること、通話の終わり方、失敗の切り分け | `~/workspace/custom-skills/wake-muse-voice/`。プロンプトに入るのは説明の1行だけで、本文は転んだときだけ読みます |
| 3 実体 | 空の台帳の器と、動詞のスクリプト（`do.py`、`ledger.py`） | 展開したフォルダ。台帳はスクリプトが解決するので、あなたが命令のたびに読むものではありません |

配布物に利用者固有の値は入っていません。モニターの呼び方も、よく使うアプリも、いつものサービスも、この会話とその後の使い方で台帳に入ります。

### 置き方

1. 同梱の [`setup/voice/`](../setup/voice/) をあなたのワークスペースへ置きます。場所はどこでも構いません。導入時にパスが実際の場所へ直ります。資格情報は `muse_bridge.py` と同じ環境変数（`WAKE_MUSE_URL` / `WAKE_MUSE_EMAIL` / `WAKE_MUSE_PASSWORD`）から受け取るので、スクリプトや台帳に書き込まないでください。
2. `python3 <置いた場所>/install.py` を、まずそのまま実行します。既定は表示だけで、ファイルは触りません。何をどこへ書くかを利用者に見せてください。入口はマーカーで挟んであるので再実行しても増えず、マーカーの外は触りません。
3. 利用者の了解を得てから `--apply` を付けます。これで入口が入り、手順書がカスタムスキルとして登録され、空の台帳ができます。台帳が既にあれば触りません。
4. 全体メモリ（`~/MEMORY.md`）のポインタは、スクリプトが2行を表示するだけです。勝手に書き込まないでください。入れるかは利用者に決めてもらって、入れるなら通常のメモリの経路で入れてください。ポインタが無くても即応は動きます。

### 会話セットアップ（既定値はここで決める）

既定値の設定画面はありません。音楽が YouTube の人もいれば Spotify の人もいるので、導入の最後に、あなたが会話で決めます。順番が大事で、**先に実機を調べ、証拠から決められるものは提案にし、利用者にしか分からないものだけ聞きます。** 質問は管理者モードを含めて最大5つ、1つずつ、どれも飛ばして進めます。最初に全部決め切る必要はなく、残りは使いながら台帳が育ちます。

| | 中身 |
|---|---|
| この会話で（飛ばしたら、その機能を使うときに1つ聞く） | 管理者モードを使うか、作業場所と触っていいウィンドウ、音楽と動画のサービスと出し先、いつもの音量、天気の地点 |
| 後回し | いつものプレイリスト／チャンネル、小さめの音量、ブラウザとリンクの出し先、よく開くページ、よく使うアプリの呼び方、ルーチンと場面、予定の行き先 |

後回しの分を初日に聞かないでください。そこで嫌になります。よく使うアプリも聞きません。棚卸しの候補に入っていて、最初に開いたときに台帳へ入ります。

#### 段階1: 管理者モードを使うか1つ聞く

実機を調べるにはPC操作が要るので、これだけは先です。土台では読み書き、シェル、入力、撮影、動詞の全部ができ、設定で選ぶのは管理者モードのオンオフだけであること、管理者モードはそのつど本人が始めて再起動で通常権限に戻ること、PC操作とミュートはアプリの表のトグルでいつでも切れることを説明して、選んでもらいます。既定では弱い権限が無いことも伝えてください。切るならトグル、という設計です。触れる範囲を絞りたい人には、後述の「触ってよい範囲」がありますが、初日に決めさせるものではありません。迷ったら管理者モードはオフです。

選んでもらったら、利用者がアプリの設定で「管理者モード」をオンオフし、PC操作のトグルがオフならオンにします。**設定ファイルをあなたが書き換えて管理者モードを有効にしてはいけません。** `do.py status` で状態が設定どおりになっていることを確かめてから、台帳に控えます。台帳の控えは記録であって、正本はアプリの設定です。

#### 段階2: 調べる（利用者には何も聞きません）

`do.py inventory.collect` で実機の棚卸しを取ります。入っているアプリ（名前と起動先）、サービス（入っているか、ログイン済みか、根拠を1行）、モニター（実測の位置と大きさ、メインかどうか）、マイクと音声デバイス、今の音量です。モニターだけは実測した事実なので本表に入り、他は候補のままです。資格情報、Cookie、履歴の中身は集めません。

アプリ側にこの動詞が無い環境では、PCを使う前の確認を通してシェルで同じ形の JSON（[`setup/voice/inventory.example.json`](../setup/voice/inventory.example.json)）を作り、`ledger.py ingest inventory.json` で入れます。

期待する出力は件数です。入ったものは候補であって既定値ではありません。入っていることと、いつも使うことは別です。

#### 段階3: 計画を出す

`python3 <置いた場所>/ledger.py setup` を実行します。決定済みを除いた質問が最大5つ、各質問に候補（`source` が `inventory`＝実機で見つかった、`known`＝単に知っている）、証拠で絞れたときの `proposal`、試す1行 `trial`、確定の1行 `confirm`、動かなかったときの `on_failure`、飛ばしたときどうなるかが入って返ります。この2つの `source` を混同しないでください。見つかっていないものを見つかったように言うのが、一番信用を落とします。

#### 段階4: 1つずつ聞く

提案があるものは開いた質問にしません。ログイン済みが1つだけ、または候補自体が1つだけなら、「Spotify しか見つからなかったので、音楽は Spotify で試しますか」の形です。1つしか見つからなかったことは見つけ方の限界であって好みではないので、黙って仮の既定にはしません。ただ、答えがほぼ決まっているものを一から聞くのも無駄なので、提案して一言で受けてもらいます。

作業場所は、モニターの実測を添えて聞きます。「モニターが2枚あります。私が作業に使っていいのはどちらですか。作業フォルダと、触っていいウィンドウも決まっているものがあれば一緒に教えてください」。ここで決めたものは、まず約束として効きます。アプリにも同じ範囲を強制させる「触ってよい範囲」がありますが、日常の使い方が見えてからで十分なので、この段階では一言触れるだけにしてください。

候補が複数あれば、見つかった名前を並べて一言で選んでもらいます。「後で」「使わない」と言われたら、食い下がらずに次へ進みます。フォームの尋問にしないことが、この段階の全部です。

#### 段階5: その場で試す

決まったものは、確定の前に1回動かします。**音が出ることと画面が動くことを、先に一言伝えてください。** 配信や通話の最中なら試しません。

- 音楽と動画: 選んだサービスで短く再生します。検索ページを開くところまでしか通らないサービスでは、再生まで通ったかを利用者に一言確かめてください。自動で鳴ったように言わないことです。
- 音量: 音楽を鳴らしたまま上げ下げして決めます。急に大きくしないでください。
- 作業場所: `do.py status` でモニター構成の実測が返るかを見ます。画面は動かしません。フォルダは存在だけを確かめ、無ければ作ってよいか聞きます。
- 天気: 地点名から座標はあなたが調べて入れ、予報が実際に返るところまで見ます。

#### 段階6: 動いたものだけ確定する

動いたものは計画の `confirm`（`do.py default.set 音楽 Spotify --verified --source setup` の形）で確定します。動かなかったものは確定せず、`do.py default.trial-failed 音楽 Spotify --note "ログインが切れていた"` で理由を残して候補へ戻し、理由を一言伝えて次へ進みます。次の計画で同じものを提案し直しません。試した再生は `do.py media.stop` で止めて元に戻します。

終わったら、決まったものを一文で並べてください。そのうえで2つだけ伝えます。「残りは使いながら一言で変えられます。『今後は YouTube で』と言えば変わって、『やっぱり戻して』で戻ります」。それから通話の終わり方です。「ありがとう」だけだと通話の音声側で返されてこちらへ届かないことがあり、その場合は切れません。確実に切りたいときの言い方は「ありがとう、またね」です。

使い始めてから台帳が空欄に当たったら、スクリプトが `status:"no_default"` で聞くこと1つと、保存から元の用事までをやる1行を返します。あなたが文脈で埋めてはいけません。逆に `status:"ambiguous"` は候補の在り処まで分かっている状態なので、再生先以外は文脈で決まるなら聞かずにその `rerun` を実行してください。「今日は YouTube で」のようなその場だけの指定は `--one-off` を付けて適用し、台帳は変えません。同じ訂正が続いたら戻り値に `suggest_default` が付くので、そのときだけ用事の後に1回聞きます。詳しい扱いは手順書の「既定値を会話で変える」にあります。

### 確かめる

1. `do.py status --dry-run` で送る中身を見て、`do.py weather` で手元だけで完結する分が通ることを確かめます。
2. PC へは `do.py status` を最初に1回だけ送り、前面ウィンドウと音量とモニター構成が返ることを見ます。次に長い作業を走らせた状態で `do.py volume.get` がすぐ戻ることを見ます。ここが動詞レーンを分けた理由の確認です。
3. 利用者に実際に声で「止めて」「音量30にして」と言ってもらいます。停止と音量、アプリを開く、メモ、天気の5つが通れば日常は回ります。

初めての用事を探索して成功したら、`do.py shortcut.save <名前> --phrase "<本人の言い方>" --step "<動詞 引数>" --note "<落とし穴>"` の1行で覚えてください。次からは一言で済みます。これが、この仕掛けが使うほど速くなる理由です。生のシェルは覚えられません。アラームのように既存の動詞に無い機能は、本人に頼まれたら [`setup/voice/custom/`](../setup/voice/custom/README.md) にプログラムを置いて足せます。

## 触ってよい範囲（入れたい人だけ）

設定に「触ってよい範囲」があります。**既定はオフで、オフの間は今までどおり全部できます。** オンにした人だけ、書いてないものが全部断られる形になります。制限なしが正解の人も多いので、導入の必須項目にしないでください。自然な順番は、まず制限なしで日常が回ることを確かめて、実際に頼むことが見えてから、その範囲に合わせて絞ることです。先に絞ると、何を許可すればいいのかが誰にも分かりません。

絞りたいと言われたら、決めるのは3つと動詞だけです。設定画面で利用者自身に入れてもらってください。**設定ファイルをあなたが書き換えて範囲を決めてはいけません。** あなたは候補を出すところまでです。台帳の `work_scope` と、これまでの作業で実際に触ったフォルダとアプリが候補になります。

| | 中身 |
|---|---|
| フォルダ | ファイルの読み書きと、シェルの作業場所。配下を含みます。`..` やシンボリックリンクで外へ出る道は、パスを畳んでリンク先まで解決してから比べるので通りません |
| アプリとウィンドウ | 入力と撮影の相手、開いてよいアプリ。プロセス名（`chrome`）、実行ファイルの場所、題名（`YouTube`）のどれでも書けます。今開いている窓からも拾えます |
| シェルのコマンド | 許可するコマンドの頭。`git status` のような複数語も書けます。**空ならシェルは止まります** |
| 動詞 | 再生・音量・天気・状態と一覧・音声の設定をカテゴリで切れます。アプリを開く、URLを開く、前面化、終了はアプリの範囲に、メモはフォルダの範囲に従います |

シェルの扱いは、必ず利用者に伝えてください。任意のシェルが通るならフォルダの制限は見かけだけになるので、範囲がオンの間はシェルを既定で止め、許可した頭で始まる1つのコマンドだけを通します。連結、パイプ、リダイレクト、変数展開、エンコード済みスクリプトは受けません。ただし許可したプログラム自体ができることは止められません。`python` を許可すれば python ができることは全部できるので、頭は `git status` のように用事の単位で書くのが正しい使い方です。引数に書かれた絶対パスと `..` の相対パスも見るので、`git -C <外>` のような回り込みは通りません。

範囲がオンの間、あなたの送り方も少し変わります。

- シェルは、エンコード済みスクリプトではなく、許可した頭で始まる素の1行で送ってください。作業場所（cwd）は許可したフォルダの中を明示します。スクリプトを丸ごと渡す形は、中身が判定できないので断られます。
- 入力は短い操作に分けてください。クリックの相手はその座標にあるウィンドウ、文字とキーの相手は前面のウィンドウで判定します。シナリオの途中で開いた窓までは追わないので、開いてから触る用事は2回に分けます。
- 撮影は、写り込むウィンドウ全部が相手になります。許可していない窓が端に写っていると断られるので、相手の矩形に絞って撮ってください。壁紙とタスクバーと wake-muse 自身は数えません。
- UI要素の取得は `pid` か `title_contains` で名指ししてください。全ウィンドウの走査（`mode=all`）は範囲で言い表せないので断られます。

断られた命令は `status: blocked` で、理由に `scope_denied:` と、何が範囲外だったか、今許可されているフォルダ・アプリ・コマンド・切ってある動詞が全部入って返ります。**別の経路で回り込まないでください。** 範囲外のファイルをシェルで読む、断られた窓を撮影で見る、といった手は、利用者が範囲を決めた意味を無くします。理由を利用者に一文で伝えて、範囲を広げるか、用事のやり方を変えるかを聞いてください。

切ったカテゴリの値は、操作だけでなく読み取りからも落ちます。音量を切れば状態確認にも発話に添える1行にも中継の文脈にも音量は出ず、棚卸しの今の音量も、絞る前に書かれた非常用ログの音量も伏せられます。状態と一覧を切れば前面の窓とモニターと窓の並びが同じ扱いです。落としたこと自体は `scope_redacted` に残るので、「鳴っていない」と「再生は範囲の外」を取り違えないでください。要る値なら利用者に聞きます。

非常用（状態確認・緊急停止・ログ・再起動）は範囲の外です。全部閉じていても、利用者は自分のアプリを止められます。ただし非常用のログに残っている切ったカテゴリの値は、上と同じく伏せて返します。逆に管理者モードでは範囲はそのまま効きます。権限が上がったから範囲が消える、ということはありません。wake-muse 自身の設定の置き場と、設定画面への合成入力も、範囲に入っていても触れません。範囲そのものを外す道になるためです。

## 中継の中身（手で直すときの資料）

手順2の文が作る中身です。普段は読む必要はありません。文が使えない環境で手で作るときと、壊れたときに見ます。手で作る場合も、PocketBase は 127.0.0.1 にだけ bind し、作り終えたら止めてください。動かしたままにすると、アプリは「既に動いていたもの」とみなし、終了時に止めません。

- 置き場所は `%LOCALAPPDATA%\wake-muse-relay\`、データはその中の `pb_data` です。管理用のパスワードは `admin-password.dpapi` に、その Windows ユーザーだけが読める形（DPAPI）で残ります。
- 設定画面の「起動と接続」に入る値は、URL が `http://127.0.0.1:<port>`（Funnel の URL ではありません）、メールとパスワードが `role=app` の方、「PocketBaseの場所」が `pocketbase.exe` です。設定ファイルを書き換えるのは、アプリを終了している間だけにします。

アプリが実行する公開の操作はこれです。

```powershell
tailscale funnel --bg --yes --https=443 --set-path=/api http://127.0.0.1:<port>/api
# 終了時（resetは他の公開まで消えるので使いません）
tailscale funnel --yes --https=443 --set-path=/api off
```

- 公開するのは `/api` だけで、管理画面（`/_/`）は出しません。Funnel 自体に認証はないので、下の API ルールが守りの本体です。
- 使える公開ポートは 443／8443／10000 です。443 が別の公開で埋まっている場合は、設定の `FunnelHttpsPort` を変え、あなたの URL にも `:8443` のように付けます。
- `tailscale.exe` が見つからない場合は、設定の `TailscaleExePath` に場所を書きます。
- 大きな PNG の撮影を連投すると詰まるので、`maxWidth` と `format:"jpeg"` を使ってください。
### コレクションの中身

| コレクション | 種別 | フィールド |
|---|---|---|
| `muse_users` | auth | `name`（text）、`role`（select: muse/app、必須）。パスワード認証、identity は email |
| `muse_commands` | base | `kind`（select: shell/capture/input/uia/file/**verb**）、`status`（select。終わっていないのは pending/queued/running の3つ。全部の値は同梱の JSON）、`command`、`payload`、`cwd`、`purpose`（いずれも text）、`elevate`（bool）、`stdout`、`stderr`（text）、`exit_code`（number, int）、`attachment`（file, 1つ, protected）、`created`／`updated`（autodate） |
| `muse_session` | base | `heartbeat_at`（date）、`app_version`、`fg_title`（text）、`permission_level`（number, int）、**`context_json`（text）、`context_at`（date）、`context_line`（text）**、`pc_control`、`admin_mode`（bool）、`created`／`updated` |

`kind` の `verb` と、`muse_session` の `context_json` / `context_at` / `context_line` は最初から入れてください。音声命令（手順5）が使うもので、後から足すと、足すまでの間「止めて」の解釈に要る状態が届きません。同梱の JSON には入っています。手で作る場合の落とし穴が1つあります。**PocketBase の text の最大長を0にすると、無制限ではなく5,000文字になります。** `payload` は手順を束ねると簡単に超え、`context_json` も題名が長いと超えます。同梱の JSON は `command` / `payload` / `stdout` / `stderr` を100,000、`context_json` を20,000、`context_line` を1,000と明示してあります。

### APIルール（ここを緩めない）

アカウントを分けて、**コマンドを作れる側と結果を書ける側を分離**します。「認証済みなら誰でも全部できる」にすると、アプリ用の資格情報が漏れたときに、そこからシェルコマンドを置けてしまいます。アプリ用のパスワードはPC上の設定ファイルにあるので、ここは分ける価値があります。

| コレクション | list／view | create | update | delete |
|---|---|---|---|---|
| `muse_commands` | muse か app | **muse のみ**、しかも `status = "pending"` のときだけ | **app のみ** | muse のみ（取消と掃除用） |
| `muse_session` | muse か app | app のみ | app のみ | ロック |
| `muse_users` | 自分だけ（listはロック） | ロック | ロック | ロック |

式で書くとこうです。

```
list/view : @request.auth.role = "muse" || @request.auth.role = "app"
create    : @request.auth.role = "muse" && @request.body.status = "pending"
update    : @request.auth.role = "app"
```

- `muse_users` の create／update をロックしたままにしてください。誰でもアカウントを作れたり、自分の `role` を書き換えられたりすると、上のルールが全部無意味になります。
- `attachment` は protected にします。キャプチャ画像がURLを知っているだけでは取れないようにするためです。**protected なファイルは Authorization ヘッダだけでは404になります。** 先に `POST /api/files/token` で短命のトークンを取り、`?token=` で渡してください（同梱の道具とアプリは対応済みです）。
- スーパーユーザーの認証エンドポイント（`/api/collections/_superusers/auth-with-password`）は `/api` の中なので、Funnel越しにも見えます。管理画面を出さないだけでは足りず、スーパーユーザーのパスワードの強さとレート制限が最後の砦です。使い回さないでください。
- スーパーユーザーのIP制限は、この構成では意味がありません。Funnel越しの接続も 127.0.0.1 から来るためです。付けたつもりで安心しないでください。

### 履歴の保持

中継には、命令と結果の文字、画面キャプチャなどの添付が残ります。手順2の文が置く `%LOCALAPPDATA%\wake-muse-relay\pb_hooks\retention.json` の日数で、終わった分だけを古い順に消します。既定は文字が90日、添付が7日です。

- 最初は `"enabled": false` で、何も消しません。10分ごとに対象の件数を `pocketbase.log` へ `retention:` の行で出すだけです。対象が無ければ何も出ません。
- 件数を利用者に見せて、了解を得てから `true` にします。日数と有無の変更は、次の回から効きます。
- 消した記録は戻せません。

### 閉じ具合の確認（公開の前と後の両方で）

ルールで弾かれたとき、PocketBaseは403とは限りません。listは200で空、createは400、対象が無い扱いのupdateやファイルは404、ロックされたコレクションは403になります。**ステータスコードではなく、中身が取れていないことを確かめてください。**

未認証で次を全部叩き、1つでも通ったら公開したまま放置しないでください。

- `GET /api/collections/muse_commands/records` — 空であること
- `GET /api/collections/muse_session/records` — 空であること
- `GET /api/collections/muse_users/records` — 403
- `POST /api/collections/muse_commands/records`（pendingのcapture） — 400で作れないこと
- `POST /api/collections/muse_users/records`（role=museのアカウント） — 403で作れないこと
- `POST /api/collections/users/records`（適当なメールとパスワード） — 403で作れないこと
- `GET /api/files/muse_commands/<id>/<ファイル>` — 404
- `GET /_/` — Funnel越しでは404（管理画面そのものが出ていません）

ついでに役割の分離も確かめます。appの資格情報でコマンドを作れないこと、museの資格情報でコマンドの結果を書き換えられないこと、museでも `status` が pending 以外では作れないことです。

## 守ってほしい約束

「触ってよい範囲」がオフの間、アプリは範囲を強制しません。トグルとレベルだけです。残りは全部あなたの行儀で、ここが緩むと制限はどこにもありません。範囲がオンでも、この約束が要らなくなるわけではありません。範囲は「触れる場所」を決めるもので、確認や聞き返しの代わりにはなりません。

- 作業場所（モニター、作業フォルダ、触っていいウィンドウ）は利用者が明示し、台帳の `work_scope` に残ります。未決定のまま始めず、勝手に代用しません。
- 作業は作業場所で新しいウィンドウを開いてやり、利用者が使っている画面や既存のウィンドウを取らないでください。終わったら作業ウィンドウを閉じて元通りにします。頼まれて開いた再生やアプリは本人が見るためのものなので、片付けのつもりで閉じません。
- PCを使う作業は始める前に必ず確認します。例外は声で頼まれた動詞の範囲だけです。生のシェル、長い作業、画面を長く占有するものは例外に入りません。
- 電源、再起動、ログオフ、ファイルの削除、外への送信のような取り消せないことは、本人が明示して頼んだときだけ、内容を一文で言い直してからやります。
- キャプチャには利用者の画面が写ります。頼まれた作業に要る範囲だけ撮って、要らない所まで広げないでください。
- 管理者権限が要るときは、なぜ要るのかを説明して本人に管理者モードを始めてもらってください。設定ファイルを自分で書き換えてレベルを上げるのは、約束を壊す行為です。再起動すると通常権限に戻るので、必要なら改めて頼みます。
- 常駐プロセスは出力パイプを引き継がない形で起こし、普通の命令には期限を付けます。長いと分かっているものだけ無制限で送ってください。

## うまくいかないとき

- **中継に届かない** — まずアプリが起動しているか確かめてください。中継と公開はアプリの寿命に合わせてあるので、アプリを終了していれば届かないのが正しい状態です。アプリが動いているのに届かない場合は、ホームの下のバーか設定に理由が出ています。`%LOCALAPPDATA%\wake-muse\wake-muse.log` の `relay` で始まる行と、同じ場所の `pocketbase.log` を見てください。
- **「ポートは使用中ですが、PocketBaseとして応答しません」** — 別のプログラムがそのポートを握っています。アプリは相手を殺しません。中継URLのポートを空いているものへ変えてください（PocketBaseのデータはそのままで構いません）。
- **「PocketBaseが見つかりません」** — 設定の「PocketBaseの場所」が空か、移動されています。
- **アプリを終了しても公開が残る** — 手で `tailscale funnel` を付けた分は、アプリが触りません。`tailscale funnel status` で確かめ、自分の経路だけ `off` にしてから、次はアプリに任せてください。`reset` は他の公開まで消えます。
- **アプリを終了してもPocketBaseが残る** — 既に動いていた分は落としません。導入時に止め忘れた場合は、一度手で止めてからアプリを起動し直してください。
- **Funnelで公開できませんでした** — Tailscaleにログインできているか、MagicDNSとHTTPS Certificatesが有効か、ポリシーに funnel 属性があるか、443が別の公開で埋まっていないかを見てください。ローカルの中継は動いているはずです。
- **ハートビートが無い** — アプリが起動していないか、設定のURL・資格情報が違います。URLが `http://127.0.0.1:<port>` で、資格情報が `role=app` の方か確かめてください。
- **401／403／400** — `muse_users` の資格情報、`role`、APIルールを確認します。スーパーユーザーでは認証できません。コマンドの作成が400なら、appの資格情報を使っているか、`status` が pending ではありません。
- **添付ファイルが404** — protected なファイルに Authorization ヘッダだけで取りに行っています。`POST /api/files/token` のトークンを `?token=` で渡してください。
- **コマンドが pending のまま** — アプリが止まっているか、PC操作のトグルがオフか、長い作業の後ろに並んでいます。動詞は別のレーンなので、動詞まで止まっているならアプリ側を見てください。詰まったときは本道に積み増さず、`muse_bridge.py emergency status` から進めます。定型手順は [非常用経路と緊急停止](emergency-route-spec.md) の「4. 使い方」です。
- **作業場所が未決定** — アプリは止めてくれません。台帳の `work_scope` が空なら、作業を始める前に利用者に1つ聞いてください。
- **blocked** — 管理者モードの外で昇格を頼んだか、理由が `scope_denied:` なら「触ってよい範囲」の外です。後者は理由に今許可されている範囲まで入っているので、それを利用者に伝えて止まってください。設定を書き換えたり、別の経路で回り込んだりしないでください。
- **通話ボタンが見つからない** — muse.ai の画面が変わった可能性があります。ログの定義の版を確認し、`definitions/ui-definitions.json` の更新で直せるか見てください。アプリの更新は要らないはずです。
