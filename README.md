# Precise Ball Physics（com.prprpurin.preciseballphysics）

VRChat ワールド（UdonSharp）向けの、玉の精密な自前物理です（旧名 BallSim）。
当たり判定だけを PhysX に問い合わせ、速度・反発・摩擦・回転・転がり抵抗は自前で細かく計算します（既定で 1 秒 480 回）。
複数人で同じ動きを見せる同期（オーナーが計算し、全員が少し遅れて再生する）にも対応しています。

## 必要なもの

- Unity 2022.3
- VRChat SDK - Worlds 3.10 以降（UdonSharp を含む）

## 入れ方（VCC / ALCOM）

1. VCC（または ALCOM）の Settings → Packages → Add Repository に、次の URL を入れる。
   `https://puripuripurin.github.io/vpm/index.json`
2. プロジェクトの Manage Project で「Precise Ball Physics」を追加する。

Unity に直接入れたいときは、[Releases](https://github.com/PuriPuriPurin/PreciseBallPhysics/releases) の `.unitypackage` も使えます。

## 使い方（短く）

1. 玉の GameObject に `SphereCollider`（Is Trigger オン）、`Rigidbody`（Is Kinematic オン）、`PreciseBall` を付ける。
2. Animator やスクリプトで動かす物には `PreciseMovingPart` を付ける。
3. スクリプトからは `using prprpurin.PreciseBallPhysics;` を書き、`ball.velocity`・`ball.AddForce(...)`・`ball.Spawn()`・`ball.Despawn()` を使う。
4. 入賞口などは、トリガーのコライダーで `OnTriggerEnter` を受け、`other.GetComponent<PreciseBall>()` で玉か調べる。

## 中身

| パス | 内容 |
|---|---|
| `Runtime/PreciseBall.cs` | 玉 1 個の物理と同期 |
| `Runtime/PreciseMovingPart.cs` | 動く部品（速度を測る・同期する） |
| `Runtime/Logger.cs` | Scripting Define Symbols に `PRECISE_BALL_DEBUG` があるときだけ詳しいログを出す |

各設定の説明は、インスペクタで項目にマウスを載せると出ます。

## ライセンス

MIT License（[LICENSE](LICENSE)）
