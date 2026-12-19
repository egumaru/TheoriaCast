# TheoriaCast 製品別の版表記

「TheoriaCast」は製品群の総称。全体には単一の版番号を付けず、一覧では製品ごとに配布版とリビジョンを併記する。正式版 0.2.5 は音のアトリエだけに適用する。

| 製品名 | 版の系列 | 配布版 | ソースのリビジョン |
|---|---|---|---|
| 音のアトリエ（TheoriaCast.Music） | 0.2.x | [正式 0.2.5](https://github.com/Egumaru/TheoriaCast/releases/tag/atelier-v0.2.5) | `a5c80ec93` |
| TheoriaCast Studio | 0.x | 開発中・正式配布なし | 公開版なし |
| TheoriaCast.Vault | 0.1.x | [0.1.0](https://github.com/Egumaru/TheoriaCast/releases/tag/vault-v0.1.0) | `57ec3e7fa` |
| 素材のアトリエ（TheoriaCast.Visual） | 先行配布物の版を明示 | [同梱先 0.2.5-preview.1](https://github.com/Egumaru/TheoriaCast/releases/tag/atelier-v0.2.5-preview.1) | `85efba707` |

## 配布時の確認

1. 製品名、正式・先行・開発の区別、製品の版、対応するGitコミットを別々に表示する。新規製品と次版は著者承認があるまで0.x系を維持する。
2. 開発既定値は Music 0.2.6-dev、Studio 0.1.0-dev、Vault 0.1.1-dev、Visual 0.2.5-preview.1.dev。配布時は承認済みの製品別プロパティ（`MusicVersion`、`StudioVersion`、`VaultVersion`、`VisualVersion`）を復元から発行まで同じ値で明示し、タグの確定済みソースから作る。開発用ラベルを正式版とみなさない。
3. リビジョンはソースのコミットIDを使う。画面では先頭9桁、照合には完全なIDを使う。Git情報がないときはビルド時に `SourceRevisionId` を渡す。特定できなければ「未取得」と表示する。ビルドごとの識別子や依存先の版は代用しない。
4. 音のアトリエでは画面自身と接続先APIの値を別々に確認する。画面は `/atelier/version`、APIは `/version` で照合する。接続前や旧APIで識別できない項目は推定しない。
5. 公開前に日英のサイト、インストール案内、展開済みの配布物を実際に表示する。タグ、ダウンロード先、表示値を照合し、未公開の製品に別製品の配布版を付けない。
