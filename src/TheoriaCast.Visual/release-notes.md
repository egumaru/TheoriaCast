# 素材のアトリエ 開発版リリースノート

## 流れる楽譜と五線譜PNG

開発版のAtelierで「流れる楽譜」を選ぶと、既定の「譜面用紙」でMP4を生成します。0.2.5-preview.1の標準画面で使っていた暗色から、明るい紙面に変わります。暗い背景で歌詞を追いたい場合は「ナイトステージ」を選べます。既存動画は元のジョブからレシピを再生成できます。

五線譜PNGには曲名、ページ、BPM、拍子とト音記号が入ります。新しく作るページでは、各小節の内側に符頭と臨時記号を収めます。以前のレシピは保存時の描画方式で再現します。

In the development build, **Scrolling score** in Atelier creates a themed MP4 and defaults to the light **Paper** design. Users of the dark presentation in 0.2.5-preview.1 can choose **Night**. Replay an existing job to reproduce its recorded design. New PNG sheets show tempo, meter and treble clefs and place notes inside their measures.

[日本語ガイド](guide/index.html#score-design) · [English guide](guide/en/index.html#score-design)
