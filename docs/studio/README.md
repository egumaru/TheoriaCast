# TheoriaCast Studio 制御基盤ガイド（公開準備稿）

[English guide](README.en.md) · [対象範囲と検証記録](readiness.md)

**この演習は、未配布の参照候補のソースを受け取った方向けです。** 実行基盤の移行後も同じ操作結果を再現できるよう、候補の手順と期待値を記録しています。一般向けにはガイドと演出サンプルを公開しています。移行後の Studio の配布形態と時期は未定です。[移行の対応表と合格条件](aikernel-mapping.md)

モデルを用意せずに、番組の背景を青に変える演出を試します。Windows の手元の PC で演出を再生し、API で色を確認してシーンを JSON に保存します。次回は保存した色を読み戻して確認できます。この演習には、一般配布前の参照用ソースが必要です。

この演習で操作するのは手元の PC のシーンです。遠隔監督には、スマホで進行を確認・停止し、台詞を編集・承認して、配信 PC の実行結果をスマホで受け取る設計があります。この経路は未実装です。音声合成、Unity による描画、OBS への配信には別の制作環境が必要です。

## 用意するもの

この手順は、`TheoriaCast.slnx`、`scripts/Start-Local.ps1`、`scripts/verify_source.py` を含む Studio 基盤ソースの展開先で実行します。Windows、.NET SDK 10.0.401、Python 3.11 以上を用意してください。初回の復元には nuget.org への接続が必要です。

```powershell
python scripts/verify_source.py
dotnet restore TheoriaCast.slnx --configfile NuGet.Config --locked-mode
dotnet build TheoriaCast.slnx -c Release --no-restore
dotnet run --project src/TheoriaCast.Control -c Release --no-build --no-launch-profile -- --Studio:Profile=tutorial --Studio:Port=0
```

ターミナルに表示されたローカル URL のうち、ブラウザーでは末尾の `/mcp` を外したアドレスを開きます。「制御サーバー起動済み」とプロファイル名が表示されます。初回の「モデル未登録」「描画ソフト未接続」は、この演習を始められる状態です。ウィンドウは開いたままにします。

![起動済みの制御サーバー。モデルと描画ソフトそれぞれの状態が表示される。](setup.png)

## 演出を再生する

別の PowerShell を開き、同じソースの展開先で以下を実行します。サーバーは同じ PC からの接続だけを受け付けます。`tutorial` の接続ファイルには、そのプロファイルの制御 API と MCP に使うローカル専用のトークンが入っています。ログや配布物には含めないでください。

```powershell
$connection = Get-Content "$env:LOCALAPPDATA/TheoriaCast/profiles/tutorial/connection.json" -Raw | ConvertFrom-Json
$headers = @{ Authorization = "Bearer $($connection.token)" }
$server = $connection.url
$action = '{"id":"sample-blue-stage","label":"Blue stage","steps":[{"operation":"background","text":"#284C70"},{"operation":"wait","durationMs":250}]}'
Invoke-RestMethod "$server/api/actions" -Method Post -Headers $headers -ContentType application/json -Body $action | Out-Null
Invoke-RestMethod "$server/api/actions/sample-blue-stage/play" -Method Post -Headers $headers | Out-Null
```

次のコマンドで結果を確認します。`playback.status` が `completed`、背景が `#284C70` なら成功です。描画ソフトを接続していない場合も、シーンに保存された色を読み取れます。[編集用のサンプル JSON](samples/blue-stage.json)

```powershell
$deadline = [DateTime]::UtcNow.AddSeconds(5)
do {
    $state = Invoke-RestMethod "$server/api/snapshot" -Headers $headers
    if ($state.playback.status -eq 'completed') { break }
    Start-Sleep -Milliseconds 100
} while ([DateTime]::UtcNow -lt $deadline)
if ($state.playback.status -ne 'completed') { throw 'Cue did not complete within 5 seconds.' }
$state.playback.status
$state.scene.output.background
```

## プリセットを書き出す

次の操作で現在の配置を保存し、ドキュメントフォルダーに `blue-stage-preset.json` を書き出します。同名ファイルは上書きされます。以前のファイルを残す場合は `$destination` のファイル名を変更してください。最初に登録した演出の手順は `GET /api/actions/sample-blue-stage` で別に取得できます。

```powershell
Invoke-RestMethod "$server/api/presets" -Method Post -Headers $headers -ContentType application/json -Body '{"id":"saved-blue","label":"Blue preview"}' | Out-Null
$preset = Invoke-RestMethod "$server/api/actions/saved-blue" -Headers $headers
$destination = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'blue-stage-preset.json'
$preset | ConvertTo-Json -Depth 100 | Set-Content -Encoding UTF8 -LiteralPath $destination
$saved = Get-Content -Raw -LiteralPath $destination | ConvertFrom-Json
$saved.id
$saved.preset.output.background
```

最後の2行に `saved-blue` と `#284C70` が表示されれば、保存したファイルの ID と色が一致しています。サーバーのターミナルで Ctrl+C を押すと終了します。再開するときは同じ `tutorial` プロファイルで起動し、接続ファイルを読み直して `$headers` と `$server` を更新します。保存済みのプリセットは `GET /api/actions/saved-blue` で再取得できます。

## よくあるつまずき

- ブラウザーで接続できないときは、起動時の URL を確認してください。ポートは起動ごとに変わることがあります。
- API が 401 を返すときは、いま使っているプロファイルの接続ファイルを読み直してください。
- 模擬の進行を試すには `dotnet run --project examples/TheoriaCast.Assistant.Mock -c Release --no-build --no-restore` を実行します。`completed: 1` と `confirmed_lines: 1` は、模擬の配達完了通知を受け取った結果です。人による台詞の承認や実際の音声出力は、この例の対象外です。

## 素材とクレジット

ソースと合成サンプルには Apache-2.0、依存パッケージには各ライセンスが適用されます。同梱の `LICENSE`、`THIRD_PARTY_NOTICES.txt`、`CONTENT-POLICY.txt` を確認してください。この演習は出演・音楽のない制御例です。映像を制作する際は「出演」に使用モデルと権利者、「音楽生成」に実際のツールと必要な音源クレジット、「映像制作」に制作者を記載し、個別の素材条件に従います。

[公開サンプルに適用されるライセンス](../../LICENSE)
