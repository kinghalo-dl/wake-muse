# リリースの作り方

配布は GitHub Releases に、ビルド済みの zip を置く形です。

## 版の付け方

`MAJOR.MINOR.PATCH` で、最初の公開は 1.0.0 です。版は `src/WakeMuse/WakeMuse.csproj` の `<Version>` の1か所に書きます。中継へ返す版の文字列も、ここから取られます。

- PATCH: 不具合の直しだけ
- MINOR: 機能の追加。設定の保存キーと動詞の形の互換は保つ
- MAJOR: 互換を壊す変更

## 手順

1. 作業ツリーが綺麗で、テストが全部通ることを確かめる（README の「ソースからビルド」と、`tests/` と `setup/voice/tests` の各テスト）
2. `definitions/ui-definitions.json` の版が、配布する版で使う定義になっていることを確かめる。アプリは起動時に `main` の定義を取りに行くので、公開する版は `main` に入っている必要がある
3. zip を作る

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\make-release.ps1
   ```

   `artifacts\wake-muse-<版>-win-x64.zip` と、その SHA-256 が出ます
4. zip を別のフォルダへ展開し、`wake-muse.exe` が起動して合言葉の案内が出ることを確かめる
5. タグ `v<版>` を付けてプッシュし、GitHub の Releases で新しいリリースを作り、zip を添付する。説明には変更点と SHA-256 を書く

## zip に入るもの

- `wake-muse.exe` と、その動きに要るファイル一式（.NET の実行環境を含む）
- `wake-muse-boot.exe`（自己更新の起動役）
- `README.md`、`LICENSE`、`THIRD_PARTY_NOTICES.md`
- `docs\spec.md`、`docs\setup-for-muse.md`、`docs\verb-interface.md`、`docs\emergency-route-spec.md`
- `setup\`（中継と音声命令の用意に使う物）

合言葉のモデルは入っていません。初回の起動で取ります。

## 自動化しない理由

今は手順書と手作業にしています。配布の前に、展開して起動するところまでを人が確かめる形にしたいためです。リリースの回数が増えて手作業が負担になったら、タグを付けたときにこの手順を回す GitHub Actions へ移せます。
