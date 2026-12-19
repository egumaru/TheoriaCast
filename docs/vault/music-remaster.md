# 配信用マスターを作る

原盤と権利を確認してから、音のアトリエの「曲を直す」で曲棚のテイクを選ぶ。配信用リマスタを開き、控えめ（弱、−16 LUFS）、標準（−14）、しっかり（強、−13）を選ぶ。音を変えたい場合は手動調整で値を入れる。空欄は選んだプリセットの値を使う。

完了後に原盤と出力のLUFS、dBTP、LRAを比べ、試聴してからZIPを保存する。標準は目標から±0.5 LU以内、上限−1 dBTP。再測定に失敗したジョブは候補にしない。ZIPには remastered.wav と provenance.json が入る。自動採用や公開は行わない。

## 接続先を確認する

1. 接続中のAtelierとAPIを `get_music_versions` で確認する。APIの `GET /creator/remaster/presets` と接続用MCPの tools/list を照合する。三つのプリセット、`remaster_track`、`get_export` のいずれかがない場合は、該当するAPI・Atelier・接続用MCPを更新する。接続先を勝手に変更しない。
2. `remaster_track` に `{"track":"TAKE_ID","settings":{"preset":"standard"}}` を渡し、`get_export` で処理状態を確認する。HTTPは `POST /creator/remaster`、`GET /creator/jobs/{id}`。検証完了後にジョブの `/remaster.wav` で試聴し、`/download` で保存する。
3. `POST /tracks/{id}/vault-verify` は原盤照合用。Vaultは原盤、利用条件、来歴、所在、検証済み出力を照合する。家庭用曲棚は専用機能を保った対応版に更新後、同じ手順で確認する。

## CLI 移行表

| Vault 0.1.0 同梱版 | 次回からの Music |
|---|---|
| `TheoriaCast.Vault.Remaster <入力.wav> <新規フォルダ> standard [ffmpeg]` | `TheoriaCast.Music.Api remaster <入力.wav> <新規フォルダ> standard [ffmpeg]` |
| gentle、standard、strong、設定JSONのパス | 同じ引数を同じ順序で使用 |
| 既存フォルダ | 変更せず終了コード1。別の出力先を指定 |
| Ctrl+C | 一時処理を中止して130。正常完了0、処理エラー1 |

FFmpeg は Music 側に用意する。出力親ディレクトリの作業カタログは旧版と分ける。旧版の正本を新版で開かず、移行前の照合用に残す。既存登録の変更は、本人の明示的な依頼と旧SHA-256がそろったときだけ行う。

## 次回のVault配布

リポジトリ直下で `python docs/vault/package.py NEW-Vault-source.zip` を実行する。Vault本体と公開MCP、試験、ビルド設定、説明、制作手順だけを含める。過去の単体版のフォルダを再利用しない。展開後に .NET 11 SDK で `dotnet build src/TheoriaCast.Vault.Mcp -c Release` と `dotnet run --project tests/TheoriaCast.Vault.Tests -c Release` を実行する。音声処理、原盤、作業カタログは含めない。
