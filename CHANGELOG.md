# Changelog

## 0.4.0 (2026-12-08)

名前を BallSim から Precise Ball Physics に変えた。今までの使い方は変わらないが、名前が変わるので入れ直しと書き換えが必要。

- パッケージ ID：`com.prprpurin.ballsim` → `com.prprpurin.preciseballphysics`（VCC / ALCOM では別のパッケージになる。古い方を外して入れ直す）
- namespace・asmdef：`prprpurin.BallSim` → `prprpurin.PreciseBallPhysics`
- クラス：`BallSimBall` → `PreciseBall`、`BallSimMovingPart` → `PreciseMovingPart`
- ログの切り替え：`BALL_SIM_DEBUG` → `PRECISE_BALL_DEBUG`
- リポジトリ：`PuriPuriPurin/BallSim` → `PuriPuriPurin/PreciseBallPhysics`
- スクリプトの `.meta`（GUID）は変えていないので、シーン・プレハブに付けたコンポーネントは外れない。
- U# のプログラムアセットに、0.3.0 では古い namespace の情報が残っていたのを直した。

## 0.3.0 (2026-12-08)

- VPM パッケージ `com.prprpurin.ballsim` にした（以前は `Assets/prprpurin/BallSim/`）。
- namespace を `Assets.prprpurin.BallSim.Script.Core` から `prprpurin.BallSim` に変えた（使う側の `using` を書き換える必要がある）。
- 専用のインスペクタ（ロゴ・バージョン表示・詳細の折りたたみ）をやめ、UdonSharp の標準のインスペクタにした。
- サンプル（パチンコ風・ピンボール風の盤）はパッケージに入れていない。
- 動く部品の同期設定の見出しと説明を直した（再生の遅れだけを玉と同じ値にする）。

## 0.2.0 (2026-11-21)

- Booth 配布向けの形（`Assets/prprpurin/BallSim/`）での最後の版。
