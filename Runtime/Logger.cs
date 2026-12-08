// デバッグ時には以下の行を有効にしてください
// または、Unity Editor の Project Settings > Other Settings > Scripting Define Symbols に "PRECISE_BALL_DEBUG" を追加してください
// #define PRECISE_BALL_DEBUG

namespace prprpurin.PreciseBallPhysics
{
    /// <summary>
    /// ロギングユーティリティ
    /// PRECISE_BALL_DEBUG 定義時のみ Debug ログを出力（Info/Warning/Error は常時）
    /// </summary>
    public static class Logger
    {
        /// <summary>デバッグログ（開発時のみ）</summary>
        public static void Debug(string message, string componentName = "PreciseBallPhysics")
        {
#if PRECISE_BALL_DEBUG
            UnityEngine.Debug.Log("[" + componentName + "] " + message);
#endif
        }

        /// <summary>情報ログ</summary>
        public static void Info(string message, string componentName = "PreciseBallPhysics")
        {
            UnityEngine.Debug.Log("[" + componentName + "] " + message);
        }

        /// <summary>警告ログ</summary>
        public static void Warning(string message, string componentName = "PreciseBallPhysics")
        {
            UnityEngine.Debug.LogWarning("[" + componentName + "] " + message);
        }

        /// <summary>エラーログ</summary>
        public static void Error(string message, string componentName = "PreciseBallPhysics")
        {
            UnityEngine.Debug.LogError("[" + componentName + "] " + message);
        }
    }
}
