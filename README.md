# TheoriaCast

TheoriaCastは、アバター番組の配信と、音楽・映像の制作を支えるツール群です。音のアトリエで曲を作り、素材のアトリエで歌詞を映像に重ね、Vaultで制作に使った素材の来歴をたどれます。

配信本体のStudioは開発中です。作曲には音のアトリエ 0.2.5 正式版、画像や歌詞映像の制作には素材のアトリエ先行版、素材の登録にはVault 0.1.0のソースをお使いください。

TheoriaCast is a set of tools for avatar broadcasts, music and video. Compose a song in Sound Atelier, create a timed lyric overlay in Visual Atelier and trace the assets you used with Vault.

Studio, the broadcast platform, is in development. Start with Sound Atelier 0.2.5 for music, the Visual Atelier preview for images and lyric videos, or the Vault 0.1.0 source for cataloging assets.

## TheoriaCast.Music

Queue a song or instrumental from your browser, then compare the takes. Set up the API, your own engine and models on a GPU machine. Import its connection file into Sound Atelier on the computer where you compose.

製品名、配布版、ソースの確認方法は[製品別の版表記](docs/versioning.md)を参照してください。0.2.5 は音のアトリエの正式版です。

音のアトリエでは、ブラウザーからBGMや歌の作曲を予約し、届いたテイクを聴き比べられます。GPU機にAPIと作曲エンジン、モデルを用意し、作曲するPCのAtelierに接続ファイルを読み込みます。

- [日本語インストールガイドと操作マニュアル](src/TheoriaCast.Music/README.md)
- [English installation and user guide](src/TheoriaCast.Music/README.en.md)
- [Windows / Linux releases](https://github.com/egumaru/TheoriaCast/releases/tag/atelier-v0.2.5)
- [Review and verification / レビュー対応](src/TheoriaCast.Music/REVIEW.md)
- [Codex and Claude Code composition and editing skill](.agents/skills/theoriacast-music/SKILL.md)
- [公式サイト / Official site](https://theoriacast.online/)

## 操作ガイド / Illustrated guides

- 音のアトリエ 0.2.5 · Sound Atelier — [日本語](https://theoriacast.online/guide/) · [English](https://theoriacast.online/guide/en/)
- 素材のアトリエ 0.2.5-preview.1 · Visual Atelier — [日本語](https://theoriacast.online/guide/visual/) · [English](https://theoriacast.online/guide/visual/en/)
- [日英マニュアル・用途別ガイド・スキル ZIP / Offline manuals, workflows and skills](https://theoriacast.online/guide/downloads/TheoriaCast-Atelier-Guides-0.2.5.zip)

## TheoriaCast.Contracts

The shared C# data contracts for Unity and .NET are available as **org.theoriacast.contracts 1.0.0**. Unity と .NET の間でシーン、アクション、レンダラーの状態を交換するための共通型定義です。 [Installation and usage / 導入手順](src/TheoriaCast.Contracts/README.md)

## Build and test Music and Visual

Music の開発版は .NET 11 SDK（11.0.1xx）を使用します。Visual と Studio の公開ソースにある net10.0 プロジェクトの実行には .NET 10 ランタイムも必要です。

Use SDK 11.0.1xx to build this branch. Running Visual and public Studio projects targeting net10.0 also requires the .NET 10 runtime.

Music restores all dependencies from nuget.org using the SDK specified in `global.json`. To build Visual as well, extract the `vendor/nuget` folder from `TheoriaCast-Atelier-0.2.5-preview.1.zip` into the checkout. Visual uses those 13 frozen packages. [Preview archive](https://github.com/Egumaru/TheoriaCast/releases/tag/atelier-v0.2.5-preview.1)

音のアトリエは、リポジトリのルートで以下の Music 用コマンドを実行すると、全依存を nuget.org から復元できます。素材のアトリエもビルドする場合は、上記の先行版 ZIP から `vendor/nuget` を配置して Visual 用コマンドを実行します。起動手順は各ガイドを参照してください。[音のアトリエ](src/TheoriaCast.Music/README.md)・[素材のアトリエ](src/TheoriaCast.Visual/README.md)

```sh
dotnet restore TheoriaCast.Music.slnx
dotnet build TheoriaCast.Music.slnx -c Release --no-restore
dotnet run --project tests/TheoriaCast.Music.Tests -c Release --no-build
python src/TheoriaCast.Music/checks/singing_check.py
dotnet restore TheoriaCast.Visual.slnx
dotnet build TheoriaCast.Visual.slnx -c Release --no-restore
dotnet run --project tests/TheoriaCast.Visual.UnitTests -c Release --no-build
```

To build four self-contained distribution archives, run `python src/TheoriaCast.Music/package.py --music-version 0.2.6-dev --vault-version 0.1.1-dev` with Python 3.11+ and the .NET 11.0.1xx SDK. The release contains two separate applications on each OS. Model weights and external music engines are supplied by each user.

The Music source is licensed under [Apache License 2.0](LICENSE). Each binary archive includes notices for its distributed dependencies.

[配信用リマスタとVaultの移行手順](docs/vault/music-remaster.md)
