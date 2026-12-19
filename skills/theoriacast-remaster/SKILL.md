---
name: theoriacast-remaster
description: "採用したWAVを残し、音のアトリエで配信用の別ファイルを作る手順です。処理後の音量とピークを測り直し、レシピを照合してから、原盤と聴き比べます。 Prepare a separate distribution master in Sound Atelier. Keep the original WAV, recheck loudness and true peak, verify the recipe and listen to both versions at matched levels."
---

# 配信用リマスタ

先に `get_music_versions`、接続中のAPIの `GET /creator/remaster/presets`、MCPのツール一覧を確認する。`remaster_track` や `get_export` がない場合は接続用MCPとAPIの更新を案内し、別の曲棚に転送しない。公開検索用のVault MCPでは制作作業を行わない。

1. 採用されたテイクID、原盤の SHA-256 と利用条件を照合する。歌唱未確認、権利不明、入力差し替え時は保留する。Vault 内部検索で既存の同じ入力・設定・処理版の検証済み出力がないか確かめる。
2. 音のアトリエの `get_track` で原盤を確認し、`remaster_track` に `{"track":"<take-id>","settings":{"preset":"standard"}}` を渡す。CLIの指定があれば `TheoriaCast.Music.Api remaster`を使い、出力先を存在しないディレクトリにする。既存原盤と納品先を上書きしない。
3. 控えめは gentle（−16 LUFS）、標準は standard（−14）、しっかりは strong（−13）。既定天井は −1 dBTP。手動設定は変更理由と値を残す。歌唱のピッチやタイミングは触らない。
4. `get_export` が完了したら原盤・出力を再ハッシュする。レシピの測定前後のLUFS、TP、LRA、EQの中心・Q・増減、コンプの設定と削減、ゲイン、先読みリミッターと削減量、処理版、出力のサンプルレート・ビット深度・尺を確認する。
5. 再測定が目標±0.5 LUかつ天井以下で、レシピが verified、原盤不変、Vaultの出力に原盤とレシピの両IDがあれば試聴へ回す。一つでも欠けたら未検証と記録する。同条件を比較するときは同じツール版で別出力を作り、WAVのSHA-256を比べる。
6. 音量を揃えて原盤と往復試聴し、冒頭・サビ・終盤の歯擦音、低域、ポンピングを記録する。著者の採用を確認してから納品版を更新する。公開操作は含めない。
