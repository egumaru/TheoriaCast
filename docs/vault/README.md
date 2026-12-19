# TheoriaCast.Vault（セオリアキャスト・ヴォルト）

公開作品の利用条件を調べるときは、vault_search で候補を探し、選んだ公開IDを vault_get に渡します。返るのは公開情報と公式ページで、原盤や制作メモは含まれません。公開用サーバーはファイル配信を行いません。

TheoriaCast.Vault は、エージェントが生成した素材を登録する .NET のカタログです。ファイルは元の場所に置き、SQLiteに所在、SHA-256、来歴、利用条件、採用状態と公開区分を記録します。複製が複数あるときも、採用した素材とその保管先をたどれます。

## 接続

.NET 11 SDK でリポジトリのルートからビルドします。

```sh
dotnet build src/TheoriaCast.Vault.Mcp -c Release
dotnet run --project tests/TheoriaCast.Vault.Tests -c Release
```

MCP クライアントの標準入出力型サーバーに以下を設定します。プレースホルダーはホスト側で展開してください。HTTP ポートは開きません。

```json
{
  "mcpServers": {
    "TheoriaCast.Vault": {
      "command": "dotnet",
      "args": ["<built-assembly>", "public"]
    }
  }
}
```

- `<built-assembly>` にビルドした TheoriaCast.Vault.Mcp.dll を指定します。起動引数は必須です。内部クライアントには別プロセスで `internal` を指定します。
- `THEORIACAST_VAULT_DB` に SQLite ファイルを設定します。内部用で初期化してから公開用を開きます。音のアトリエと統合する場合は更新版が管理する music.sqlite を指定し、初回の前にバックアップします。既存テイクは初回起動時に実体を照合します。オフラインの原盤は旧形式で引き続き読めます。
- 内部用の `THEORIACAST_VAULT_ROOTS` はマウント名から許可済み素材フォルダへの JSON オブジェクトです。例は `{"music":"<library-root>","clips":"<media-root>"}` です。素材専用の範囲に絞り、設定・鍵・ユーザーホームを含めないでください。マウントを変更しても素材 ID は変わりません。
- Google Drive と OneDrive の読み取りに限り、権限を対象素材に絞った短期アクセストークンをホストのシークレット管理から内部プロセスの `THEORIACAST_VAULT_GDRIVE_TOKEN` または `THEORIACAST_VAULT_ONEDRIVE_TOKEN` へ注入します。値を引数、リポジトリ、クライアント設定、ログに残しません。トークンの取得・更新はホストの責任です。共有リンクを入力せず、Google Drive の file ID またはサインインした利用者の OneDrive の item ID を指定します。OneDrive のダウンロード転送先には認証ヘッダーを送りません。
- 公開用には読み取り専用の実行ユーザーと DB のみを渡します。DB 自体は非公開で配布しません。マウント、クラウド権限、内部ツールには接続させません。WAL 使用時は読取可能な一貫したスナップショットを使うか、必要な共有メモリも読み取り可能にします。

## 最小例

MCP の初期化と tools/list 後、内部用の tools/call に以下の順で渡します。返却した ID を後続に使用します。

```json
{"name":"vault_register","arguments":{"title":"朝のテーマ","kind":"audio","location":{"store":"local","mount":"clips","key":"theme.wav"},"provenance":{"method":"recording"}}}
{"name":"vault_search","arguments":{"query":"テーマ","kind":"audio","store":"local","limit":10}}
{"name":"vault_get","arguments":{"id":"<asset-id>"}}
{"name":"vault_update","arguments":{"id":"<asset-id>","status":"adopted"}}
```

|ツール|入力と返却|実行範囲|
|---|---|---|
|vault_register|title, kind, location が必須。任意で provenance, license, primary。実体を読み SHA-256 から ID を返す。別の所在を同じ内容で登録すると複製になる|内部|
|vault_search|query は表題部分一致（内部用ではサイトの作品名も対象）、kind と組み合わせ可。limit は 1〜100、offset は 0 以上。内部でのみ status, store, license, model も AND 検索可。配列を返す|両方|
|vault_get|id が必須。内部では所在、取得方法、来歴、ライセンスを返す。content=true は検証済みの 65,536 バイト以下に限り Base64 を追加。取得不能時は retrieval が null、実体化待ちの場合は via が placeholder で base64 は null。取得成功として扱わない|両方|
|vault_update|id, status が必須。license, provenance は任意で置換。公開指定を解除する。審査状態を published にしただけでは掲載されない|内部|

- kind は audio, video, image, document, recipe, archive。status は unreviewed, reviewed, adopted, hold, rejected, published。license は unverified または egumarumusic。許諾は[公式規約](https://music.egumaru.info/license/)で確認します。
- location は local の相対キー（区切りは /）と mount、または gdrive / onedrive と key です。ローカル ZIP は member で読みます。初回の所在を正本とし、同一内容を primary=true で再登録すると切り替わります。同じ所在の内容が変わった場合は、後述の明示的な差し替えが必要です。取得は正本から順にストリームで検証し、ハッシュ不一致・時間切れ・到達不能なら次の所在に進みます。登録時の読み取りと取得は1候補45秒、MCPの要求全体は5分で取消を要求します。ファイルシステムの同期処理は即時に中断できない場合があります。
- 公開用は公開済みかつ公開可の素材だけを対象に、承認されたタイトル・種類・公式ページのスラッグとリンク・ライセンス参照と要約・任意の工程名を返します。公開用の id はスラッグです。未公開と未登録は同じ null です。公開用で content は指定できません。
- 1プロセスにつき直近60秒に60メッセージまで。超過は -32029。標準エラーに UTC、モード、操作区分、結果を記録します。引数・結果本文を記録しません。複数プロセスを提供する場合はホストでも利用者別に制限します。

## 同じ所在での差し替え

同じ SHA-256 の再登録では既存のメタデータを保持します。内部登録の応答で metadataDiffers が true なら既存の情報を読み戻してください。所在の内容を差し替えるときだけ、vault_register の引数に以下を追加します。

```json
{"replace":{"previousSha256":"<previous-digest>","reason":"歌詞修正版を採用"}}
```

内容を変えるときは旧ハッシュの一致が必要です。変更時には UTC 時刻、旧・新ハッシュ、理由、所在を記録し、旧版の公開指定を取り消します。旧版の別の複製があれば正本を選び直します。同じ内容の再送では履歴を増やさず、公開指定も維持します。元のファイルを保管する機能はありません。必要な版は差し替え前に別の所在にも保管してください。

Windows では実体で確認した表記を使用します。予約デバイス名、シンボリックリンク、ジャンクションは拒否します。クラウドファイルのプレースホルダーは読み取りを試みます。実体化できない場合は placeholder と表示し、取得では別の複製を優先します。保管先のクライアント設定によりダウンロードが発生します。

## データ構造とオフライン操作

|テーブル・ビュー|役割|
|---|---|
|vault_assets|不変の ID、SHA-256 一意、バイト数、種類、内部名、来歴（モデル・手順・採用経緯）、利用条件、状態、公開区分と承認済み表示項目|
|vault_locations|保管種別、キー、マウント、ZIP内の項目、正本フラグ。素材ごとの正本は一つ|
|vault_lineage|出力、原盤、処理レシピの素材ID三つ組|
|vault_site|サイトの作品名、スラッグ、分類、フル版と試聴版の別々の対応。対応しないファイルは空欄|
|vault_site_absent / vault_listed|直近の一覧で確認できないスラッグと、掲載を確認した対応だけを返すビュー|
|vault_takes / vault_shelf|音のアトリエの旧IDと素材の対応、テイク別の履歴・審査・再生情報を保持する互換ビュー|
|vault_changes / vault_site_log|所在変更の記録、サイト取り込みのバッチ・行ごとの結果|
|vault_index / vault_atelier_assets|テイクの索引状態と再照合用のファイル情報、棚で作成された素材の識別|
|vault_schema|カタログと棚のスキーマ版。更新後は書き込み可能な内部用を先に起動してビューを移行|
|vault_public|承認済み列だけを選ぶ公開ビュー。個別の審査記録、保存先、ハッシュ、認証付きリンクを含まない|

次のモードは管理者用の単発コマンドで、MCP には公開しません。

- `import` は信頼済み検査機で作った JSON Lines を標準入力からまとめて登録します。各行は `{"asset":<登録引数>,"fingerprint":{"sha256":"<lowercase-hex>","bytes":<size>}}`。事前に実測した SHA-256 または保管側の SHA-256 が必要です。信頼できない入力には通常の vault_register を使います。登録後の取得時にも再照合します。行ごとに確定し、失敗は行番号を添えて標準エラーに出します。失敗を含む場合の終了コードは1です。
- `site` には **必ずサイト全件** の UTF-8 tracks.json 配列を標準入力で渡します。省いた作品と取り込みに失敗した作品の公開指定を解除し、過去の対応は内部に保存します。一覧に戻しても再承認まで公開されません。対象外のスラッグは承認もできません。棚の採否判断は公開指定を変更しません。
- 空配列は取り込み全体を拒否します。現在公開している作品の半数を超えて公開停止になる場合も取り込み全体を拒否します。標準エラーと JSON の `reason` で理由を確認できます。大量除外の場合は JSON の `wouldWithdraw` と `publicBefore` に件数が入ります。意図的な大量除外は全件一覧を確認したうえで `site --allow-mass-withdrawal` を使用してください。空配列はこのオプションを指定しても拒否します。拒否時の終了コードは1です。
- 公開中の素材の差し替えや行の取り込み失敗で公開から外れる作品も、停止予定数に含めます。大量除外で拒否した場合、JSON の `rows` に失敗した行の理由を返します。取り込み全体を取り消すため、拒否された回のバッチは DB に保存されません。
- `THEORIACAST_VAULT_SITE_MOUNT` に音源ディレクトリを指すマウント名を指定し、slug 配下の file と previewFile を別々に照合します。マウントが不通なら全体を中止し、項目の衝突はその行だけを取り消します。旧対応を空にするのは、登録済みファイルの不在を確認した場合に限ります。差し替え時は replaceFile または replacePreview に上記 replace と同じ旧ハッシュと理由を渡します。各行の結果を標準出力と DB に残し、失敗を含む場合の終了コードは1です。
- `approve` は公開とライセンスを確認した管理者専用です。既に egumarumusic が確認済みで、adopted または published の素材に限ります。指定したスラッグのフル版または試聴版がその素材を指していることも必要です。スラッグは半角英小文字、数字、ハイフン、アンダースコアの1〜96文字です。内部 ID と公開用表記を明示した一行の JSON を渡します。形式は `{"id":"<asset-id>","publication":{"publicTitle":"<公開名>","slug":"<承認済みスラッグ>"}}`。公開ページの存在と表記を必ず人が確認します。工程名は既定で非表示。個別に許可した method に限り original, edit, remaster を定型文に変換します。外部サイトを更新する機能はありません。

## 音のアトリエと制作手順

従来の list_tracks / get_track はテイク単位で利用できます。リマスタの ZIP は WAV とレシピを別々の素材として登録します。単体コマンドでは `dotnet <music-api-assembly> remaster <input.wav> <new-directory> standard <ffmpeg>` を使用します。既定のDBは出力先の親に置く vault.sqlite です。複数の場所で共用する場合は DB と `THEORIACAST_VAULT_SOURCE`、`THEORIACAST_VAULT_OUTPUT` に基準ディレクトリを指定し、`THEORIACAST_VAULT_MOUNT`（既定 exports）とその末尾に -source を付けた名前を、それぞれ出力・入力の基準ディレクトリに対応させます。

棚では vault_state に ready、pending（未照合）、mismatch（原盤不一致）、placeholder（実体化待ち）が表示されます。vault_reason に理由、vault_action に対応方法が入ります。初期化は DB の準備だけを行い、サーバーがバックグラウンドで1件ずつ照合します。待機上限は1件10秒です。ファイルの読み取り中は DB の書き込みロックを取りません。変更のないファイルはハッシュを再利用し、プレースホルダーは開きません。照合できなくても最後に確認した対応は残ります。処理が保留中の対応を原盤の検証には使いません。

クライアント認証を使い `POST /tracks/{id}/vault-verify` に `{}` を送ると、そのテイクだけ実体を読み直します。手動の照合は自動処理とは別に最大45秒待ちます。ダウンロードが発生する場合があります。verification_busy は停止中の読み取りが2件あり自動処理を保留した状態です。手動で再照合できます。check_origin は出自と実体の相違や出自ハッシュの欠落を先に確認してください。replacement_required は同じ所在の別原盤です。出自の sha256 と実体の一致を確認したうえで、以下の形式で同じ API に承認を送ります。

```json
{"expectedSha256":"<新しい原盤のsha256>","replace":{"previousSha256":"<vault_previous_sha256>","reason":"更新したテイクの採用"}}
```

手動取り込みや生成完了時は、不一致と読み取り失敗で確定を中止します。リマスタの開始時には実体を照合し、未登録なら原盤を自動登録します。指定ハッシュと異なる原盤を元のテイクとして確定することはできません。完成した WAV の LUFS とトゥルーピークを再測定し、設定の範囲とレシピとの差（各0.01以内）の双方を確認します。

CLIで同じ原盤キーを差し替える場合だけ、最後に `--replace=<previous-sha256>` を追加します。相対出力先は作業ディレクトリを基準に解決します。新規原盤は処理開始時に登録します。差し替えは開始時に検査し、出力とレシピの検証に成功した時点で同時に確定します。再実行でも出力先には未使用のフォルダ名を指定してください。

配布パッケージの skills 下で必要なフォルダを対応クライアントの Skill ディレクトリにコピーし、名称で呼び出します。たとえば「theoriacast-vocal-check で歌詞と採用テイクを行ごとに照合し、修正候補だけ報告」と依頼します。残りは theoriacast-remaster、theoriacast-vertical-mv、theoriacast-production-brief です。各 SKILL.md 単体でも手順を確認できます。

[配信用リマスタの旧CLIからの移行と配布手順](music-remaster.md)
