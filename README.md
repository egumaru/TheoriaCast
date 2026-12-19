# TheoriaCast
Theoria Castは、AIKernel.Theoria上に構築される、Local-first型の遠隔監督AIキャスティングシステムである。
AI推論、音声合成、アバター描画、配信処理は利用者のEdge環境で実行し、遠隔地のOperatorは軽量なRelayを介して承認・編集・停止を行う。
Relayは命令を中継するが、実行の最終権限は常にEdgeに残る。通信、認証、データ鮮度、承認期限のいずれかを検証できない場合、新しいAI発話を開始しない。
なお、まだ開発中のため、公開に向けて準備中。

## TheoriaCast.Music

TheoriaCast is an integrated broadcasting environment under development. Music is its independently distributed composition tool. Install the API alongside your own generation engine on a local or cloud GPU, then import the server's connection file into Sound Atelier.

製品名、配布版、ソースの確認方法は[製品別の版表記](docs/versioning.md)を参照してください。0.2.5 は音のアトリエの正式版です。

TheoriaCast 本体は開発中です。音のアトリエは0.2.5正式版を配布しています。手元またはクラウドの GPU 機にエンジンと API を用意し、Atelier に接続ファイルを読み込みます。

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

Music restores all dependencies from nuget.org using the SDK specified in `global.json`. To build Visual as well, extract the `vendor/nuget` folder from `TheoriaCast-Atelier-0.2.5-preview.1.zip` into the checkout. Visual uses those 13 frozen AIKernel packages. [Preview archive](https://github.com/Egumaru/TheoriaCast/releases/tag/atelier-v0.2.5-preview.1)

音のアトリエは、リポジトリのルートで以下の Music 用コマンドを実行すると、AIKernel を含む全依存を nuget.org から復元できます。素材のアトリエもビルドする場合は、上記の先行版 ZIP から `vendor/nuget` を配置して Visual 用コマンドを実行します。起動手順は各ガイドを参照してください。[音のアトリエ](src/TheoriaCast.Music/README.md)・[素材のアトリエ](src/TheoriaCast.Visual/README.md)

```sh
dotnet restore TheoriaCast.Music.slnx
dotnet build TheoriaCast.Music.slnx -c Release --no-restore
dotnet run --project tests/TheoriaCast.Music.Tests -c Release --no-build
python src/TheoriaCast.Music/checks/singing_check.py
dotnet restore TheoriaCast.Visual.slnx
dotnet build TheoriaCast.Visual.slnx -c Release --no-restore
dotnet run --project tests/TheoriaCast.Visual.UnitTests -c Release --no-build
```

To build four self-contained distribution archives, run `python src/TheoriaCast.Music/package.py --music-version 0.2.6-dev --vault-version 0.1.1-dev` with Python 3.11+ and the .NET 11 SDK. The release contains two separate applications on each OS. Model weights and external music engines are supplied by each user.

The Music source is licensed under [Apache License 2.0](LICENSE). Each binary archive includes notices for its distributed dependencies.
