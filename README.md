# TheoriaCast.Vault 0.1.0

制作で選んだテイクから、原盤と仕上げの条件に戻れるようにする .NET ライブラリです。素材は保管先に残し、SQLite に所在・SHA-256・来歴・利用条件・採用状態を記録します。同じ内容のファイルには複数の所在を関連付けられます。

[公式サイト](https://theoriacast.online/#vault) · [リリース](https://github.com/egumaru/TheoriaCast/releases/tag/vault-v0.1.0)

## まず手元の WAV で試す

.NET 10 SDK と、フィルター loudnorm・equalizer・aresample が使える FFmpeg を用意します。後者はリマスタ時に必要です。FFmpeg は同梱していません。ソースのルートで次を実行します。

```sh
dotnet build TheoriaCast.Vault.slnx -c Release
dotnet run --project src/TheoriaCast.Vault.Remaster -c Release --no-build -- input.wav take-a standard
dotnet run --project src/TheoriaCast.Vault.Remaster -c Release --no-build -- input.wav take-b standard
```

- 自分が処理できるモノラルまたはステレオの非圧縮 PCM WAV を input.wav として用意してください。出力先には毎回新しいディレクトリ名を指定します。
- 出力は各フォルダの `remastered.wav` と `provenance.json` です。レシピの `measurements`、`conditions`、`output_sha256` を見比べてください。同じ入力・設定・実行環境での再現性を、実際の WAV の SHA-256 でも確認できます。
- 標準設定では、入力測定、EQ、バスコンプレッサー、音量調整、4倍オーバーサンプリングのトゥルーピークリミッター、再測定の順で処理します。目標は −14 LUFS（許容差 ±0.5 LU）、上限は −1 dBTP。gentle は −16 LUFS、strong は −13 LUFS です。任意の設定は [RemasterSettings](src/TheoriaCast.Vault.Remaster/RemasterSettings.cs) と同じ形式の JSON ファイル名で渡せます。第4引数で FFmpeg 実行ファイルを指定できます。
- 原盤は上書きしません。出力の再測定とハッシュを照合してから保存します。原盤は処理開始時に登録されるため、失敗時も原盤の記録は残り得ます。試聴して音色とダイナミクスを確認し、採用を判断してください。

## カタログを組み込む

[Vault 本体](src/TheoriaCast.Vault) をプロジェクト参照します。次はローカルで制作側のプログラムを組む例です。実体の識別子と公開用の ID は別々に扱います。

```csharp
using TheoriaCast.Vault;
using var db = Catalog.Open("vault.sqlite");
var catalog = new Catalog(db);
var takes = catalog.Search(new Filter(Kind: "audio"));
var published = catalog.Public(new Filter(Kind: "audio"));
```

既定ではリマスタ先の親に vault.sqlite が作られます。共用時は THEORIACAST_VAULT_DB を指定し、原盤と出力の基準ディレクトリを THEORIACAST_VAULT_SOURCE と THEORIACAST_VAULT_OUTPUT で固定します。DB、レシピ、原盤、出力先は非公開で保管してください。

## 公開用 MCP

信頼できる管理者のカタログに対して、ファイルの読み取り権限だけを持つ専用アカウントで実行してください。クライアントのコマンドは `dotnet`、引数はビルドした `TheoriaCast.Vault.Mcp.dll` のパスと `public` です。環境変数 THEORIACAST_VAULT_DB で既存の DB を指定します。標準入出力の JSON-RPC に対応します。

| ツール | 引数 | 返すもの |
|---|---|---|
| vault_search | query、kind、limit（1〜100）、offset は省略可 | 公開済みの作品一覧 |
| vault_get | id（公開スラッグ） | 該当する公開作品、または null |

応答の項目は id、title、kind、status、license、page に限定しています。status の published は採用後に公開承認を受けた状態です。公開一覧との対応、利用条件、公開承認を確認できない素材は返しません。試作、保管先、ハッシュ、制作メモ、加工方法、ファイル本体は取得できません。登録・更新ツールはありません。

この版の承認ポリシーは EgumaruMusic の公式作品ページと利用条件に限定されます。リマスタだけでは公開されず、新しい DB の公開検索は空です。他のサイトで利用する場合は利用条件と作品ページの対応を見直してください。DB の初期化やサイト照合などの管理は制作側の責任です。

## 制作 Skill

必要なフォルダを対応クライアントの Skill 配置先にコピーするか、手順書として読めます。音のアトリエなどの連携ツールを使う手順は、対応環境を別途用意してください。公開用 MCP に制作権限はありません。

- [制作依頼の整理](skills/theoriacast-production-brief/SKILL.md)
- [歌唱と歌詞の確認](skills/theoriacast-vocal-check/SKILL.md)
- [配信用リマスタ](skills/theoriacast-remaster/SKILL.md)
- [縦型ミュージックビデオ](skills/theoriacast-vertical-mv/SKILL.md)

## ライセンス

Copyright 2026 egumaru. この版のコード、MCP、制作 Skill は [Apache License 2.0](LICENSE) です。貢献者による特許実施許諾を第3条に明記している点を重視しました。カタログに記録される楽曲や映像には各素材の利用条件が適用されます。依存パッケージにはそれぞれのライセンスがあります。
