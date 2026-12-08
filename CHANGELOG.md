# Changelog

## 0.3.0 (2026-12-08)

- VPM パッケージ `com.prprpurin.ballsim` にした（以前は `Assets/prprpurin/BallSim/`）。
- namespace を `Assets.prprpurin.BallSim.Script.Core` から `prprpurin.BallSim` に変えた（使う側の `using` を書き換える必要がある）。
- 専用のインスペクタ（ロゴ・バージョン表示・詳細の折りたたみ）をやめ、UdonSharp の標準のインスペクタにした。
- サンプル（パチンコ風・ピンボール風の盤）はパッケージに入れていない。
- 動く部品の同期設定の見出しと説明を直した（再生の遅れだけを玉と同じ値にする）。

## 0.2.0 (2026-11-21)

- Booth 配布向けの形（`Assets/prprpurin/BallSim/`）での最後の版。
