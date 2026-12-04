# Studio 移行第1段を検証する

第1段では製品プロファイルと移行判定用のデータを固定した。Studio の役割・素材名・衣装・表示項目は製品設定が持つ。汎用契約で新たに必要な機能は AIKernel 0.4.0 の対象である。ホストとケイパビリティの移行は、公開版とインタフェースの固定報告を確認してから始める。[機能ごとの対応表](aikernel-mapping.md)

## 製品プロファイルを選ぶ

移行作業用のローカルホストでは、起動引数 `--Studio:ProductProfile=<JSON の絶対パス>` で製品設定を選べる。引数を省略すると実行プロファイルのデータディレクトリにある `product-profile.json` を読む。ファイルがないときは役割も表示項目も空で起動する。次は架空の役割を使った最小例。

```json
{
  "roles": [
    { "id": "host", "label": "司会", "aliases": ["Cedar Studio"], "positionX": -0.48 },
    { "id": "guest", "label": "ゲスト", "aliases": ["Maple Studio"], "positionX": 0.48 }
  ],
  "variants": [{ "id": "casual", "aliases": ["Every Day"] }],
  "defaultVariant": "casual",
  "items": [{ "id": "item-blue" }],
  "assignments": [{ "id": "reader", "aliases": ["Paper Bird"], "task": "explain" }]
}
```

役割IDは素材選択、表示名は画面表示、別名は過去のモデル名・ファイル名の解決に使う。複数の役割に合う入力はエラーになる。新しい実行プロファイルのディレクトリに設定を置く場合は、先に同じプロファイルで `--Studio:PrepareOnly=true` を実行して初期化する。手元の旧構成を読む場合は、その構成に合う互換プロファイルを選ぶ。人物名・銘柄の実データは製品ごとに管理する。

## 公開部分を空キャッシュから検証する

Windows、.NET SDK 10.0.401、nuget.org へのアクセスが必要。次の PowerShell をリポジトリのルートから実行する。新しい一時ディレクトリを作成するので、普段使っている NuGet キャッシュを消す必要はない。

```powershell
$cache = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString("N"))
$project = 'tests/TheoriaCast.Studio.Tests/TheoriaCast.Studio.Tests.csproj'
dotnet restore $project --locked-mode --no-http-cache --packages $cache --configfile src/TheoriaCast.Studio/NuGet.Config -p:RestoreFallbackFolders=
if ($LASTEXITCODE) { throw 'Restore failed' }
dotnet build $project -c Release --no-restore
if ($LASTEXITCODE) { throw 'Build failed' }
dotnet run --project $project -c Release --no-build --no-restore
```

直接参照は公開 NuGet の `AIKernel.Abstractions` と `AIKernel.Dtos` の各 `[0.3.0.1]`。ロックファイルに推移依存と内容のハッシュを固定している。このプロジェクトの試験は、架空の役割、別名の境界・曖昧さ、空の設定、旧割当の読込、同じデータの再読込を検証する。

## 移行用ホストと参照候補を照合する

| 判定対象 | 固定したもの | 照合方法 |
| --- | --- | --- |
| 制御基盤199件、進行アシスタント61件、初回起動15件 | 成功したケース名ごとの SHA-256 | グループごとに全ケースの一致を要求する。失敗・欠落・重複を検出する。 |
| MCP 30操作 | 参照ホストから取得した全操作名と入力スキーマ | 型、入れ子、必須値、既定値を含めて比較する。旧構成の既定値は互換プロファイルで再現する。 |
| 旧シーンとプリセット | モデルなしの旧シーン JSON と、そこから実際に書き出したプリセット | 同じ旧ファイルで起動し、書出し時と再起動後の両方でプリセット全体を比較する。期待する ID は `saved-blue`、背景は `#284C70`。 |

比較器には、各実行から採取した証跡を渡す。初回起動は各ケース名・成否を含む結果 JSON、MCP は固定見本と同じ形式の実測 JSON を使う。Python のコマンド例は次のとおり。[固定した判定材料](../../tests/TheoriaCast.Studio.Tests/reference) · [比較器](../../tests/TheoriaCast.Studio.Tests/verify_reference.py)

```powershell
python tests/TheoriaCast.Studio.Tests/verify_reference.py --core core.log --assistant assistant.log --first-run first-run-cases.json --mcp migrated-mcp.json --preset exported-preset.json --reopened-preset reopened-preset.json
```

2026年12月4日、移行用コピーの空キャッシュからのロック復元、Release ビルド（警告0・エラー0）、上表の全275ケース、30入力スキーマ、プリセットの2回の読取が通った。互換設定で旧名から選んだモデルを2回ロードし、同じモデルIDも確認した。公開部分の単独プロジェクトでも、別の空キャッシュからの復元・ビルド・プロファイル試験が通った。

この段階で検証したのは参照候補を基にしたローカル制御と製品プロファイルである。AIKernel 0.4.0 の配線、Unity プレーヤーの描画、遠隔監督の通し動作は未検証。Studio の一般配布形態と時期は未定。
