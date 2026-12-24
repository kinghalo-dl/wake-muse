# サードパーティのライセンス表示

| 物 | 用途 | ライセンス |
|---|---|---|
| Vosk（`libvosk.dll` ほか、NuGet `Vosk` 0.3.38） | 合言葉のオフライン認識 | Apache-2.0 |
| `vosk-model-small-ja-0.22`（Alpha Cephei） | 日本語小モデル。リポジトリには入れず、初回に公式配布元から取得します | Apache-2.0 |
| NAudio 2.2.1 | マイク入力 | MIT |
| Microsoft.Web.WebView2 | muse.ai の表示 | Microsoft のライセンス（NuGetパッケージに同梱） |
| System.Security.Cryptography.ProtectedData | 接続パスワードを DPAPI で包む | MIT |
| .NET 8 / WPF | ランタイム | MIT |
| Lucide `panel-right`（幾何のみ、`Icons.cs`） | チャットパネルのアイコン | ISC |
| Lucide `phone`（幾何のみ、`Icons.cs`） | 通話ボタンの受話器。通話中は135度回して置く形にする | ISC |
| Lucide `rotate-cw`（幾何のみ、`Icons.cs`） | ページ再読み込みのアイコン | ISC |

Apache-2.0 の全文は https://www.apache.org/licenses/LICENSE-2.0 です。Vosk のネイティブDLLに同梱される MinGW ランタイム（`libgcc_s_seh-1.dll`、`libstdc++-6.dll`、`libwinpthread-1.dll`）は、それぞれの配布条件に従います。

PocketBase と Tailscale は同梱していません。利用者が各自で用意します。Tailscale の無料 Personal プランは非商用向けなので、用途が合わない場合は有料プランか別の経路を使ってください。

Muse および muse.ai は Meta の製品・サービスです。このプロジェクトは Meta とは関係がなく、ロゴやブランド素材は使っていません。
