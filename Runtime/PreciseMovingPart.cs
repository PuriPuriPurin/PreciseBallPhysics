using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon.Common;

namespace prprpurin.PreciseBallPhysics
{
    /// <summary>
    /// Animator やスクリプトで動かす物に付ける（子のコライダーも含めて 1 つの部品として扱う）。
    /// 毎フレーム、位置と向きの変化から速度・回転の速さを測る。PreciseBall は、当たった点の部品の表面の速さで跳ね返る。
    /// Unity の作法どおり Rigidbody（Is Kinematic オン）も付けておくと、当たったコライダーからすぐ見つけられる（なくても親をたどって探す）。
    /// </summary>
    /// <remarks>
    /// 同期（syncEnabled）: オーナーの画面で動いている間だけ、ローカルの位置・向きを記録して送る。
    /// ほかの人の画面では、玉と同じ遅れ（playbackDelay）で再生する（Animator などが動かした後に上書きする）。
    /// 部品のオーナーと玉のオーナーは同じ人である前提（台を遊んでいる人が、玉も部品もオーナーになる）。
    /// 同期するときの移動は、初めのローカル位置から 2m 以内。
    /// </remarks>
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    [DefaultExecutionOrder(50)]
    public class PreciseMovingPart : UdonSharpBehaviour
    {
        #region Constants

        private const int BYTES_PER_SAMPLE = 16;
        // 先頭：0-3 最初の記録の番号
        private const int HEADER_BYTES = 4;
        private const float POS_RANGE = 2f;
        private const int BUF = 128;
        private const int MAX_WINDOW = 32;
        private const int WINDOW_OVERLAP = 4;
        private const float IDLE_TIME = 0.3f;
        private const int DEBUG_QUEUE = 16;
        private const float SQRT2 = 1.41421356f;
        private const float INV_SQRT2 = 0.70710678f;

        #endregion

        #region Synced Variables

        [UdonSynced] private double _sBaseTime;
        [UdonSynced] private byte[] _sData = new byte[0];

        #endregion

        #region Inspector Settings

        [Header("同期")]
        [Tooltip("ほかの人の画面でも、オーナーの画面と同じ動きを玉と同じ遅れで再生する（動いている間、姿勢を記録して送る）")]
        [SerializeField] private bool syncEnabled;
        [Tooltip("Animator で同じ動きを繰り返す部品向け。オンにすると何も送らず、Animator の再生位置をサーバー時刻から決めて、全員の画面で同じ動きにする（オーナー以外の画面では玉と同じ遅れ）。オンのときは「同期する」は使わない")]
        [SerializeField] private bool timeDriven;
        [Tooltip("時刻で動かす Animator（空ならこの GameObject の Animator）")]
        [SerializeField] private Animator animator;

        [Header("玉の計算の刻みに合わせる")]
        [Tooltip("オンにすると、近くの玉が 1 コマを細かく分けて計算するときに、この部品も前のコマの姿勢から今の姿勢へ少しずつ動かして当たりを調べる。" +
                 "速く動く部品に玉が押し込まれて壁にめり込むのを防ぐ。玉の側の「刻みを合わせる部品」にこの部品を入れておくこと。" +
                 "オフなら今までどおり（1 コマに 1 回だけ動く）")]
        [SerializeField] private bool substepMotion;
        [Tooltip("玉がこの距離（m）より近くにいるときだけ刻みを合わせる（部品の位置から）")]
        [SerializeField] private float substepRange = 0.15f;

        [Header("同期の詳細（基本的に変更不要。再生の遅れは玉と同じ値にする）")]
        [Tooltip("記録の周波数（Hz）。玉（15Hz）と違っていてよい（部品は向きも細かく残すため 30Hz）")]
        [SerializeField] private float sampleRate = 30f;
        [Tooltip("送る間隔（秒）")]
        [SerializeField] private float sendInterval = 0.25f;
        [Tooltip("再生の遅れ（秒）。同じ盤の玉と同じ値にする（ずれると、玉と部品がずれて見える）")]
        [SerializeField] private float playbackDelay = 0.6f;

        [Header("開発用（疑似リモート）")]
        [Tooltip("ここに入れた部品が送ったデータだけを、疑似的な遅れを付けて受け取り、受け取る側として再生する（エディタでの確認用）")]
        [SerializeField] private PreciseMovingPart debugMirrorOf;
        [SerializeField] private float debugLatency = 0.15f;

        #endregion

        #region 計測（読み取り用）

        [HideInInspector] public int debugEstBytes;

        #endregion

        #region Private Variables

        private bool _ready;
        private Animator _anim;
        private int _animHash;
        private float _animLen;
        private Vector3 _vel;
        private Vector3 _angVel;
        private Vector3 _prevPos;
        private Quaternion _prevRot;
        private bool _hasPrev;
        private Vector3 _fromPos;
        private Quaternion _fromRot = Quaternion.identity;

        private Vector3 _baseLocalPos;
        private float[] _bT;
        private Vector3[] _bP;
        private Quaternion[] _bR;
        private int[] _bIdx;
        private int _highest = -1;
        private int _cursor = -1;
        private float _nextSampleT;
        private float _lastSendT;
        private int _lastSentHighest = -1;
        private float _idleTimer;
        private bool _idle = true;
        private int _sendCount;
        private Vector3 _lastLocalPos;
        private Quaternion _lastLocalRot;

        private float[] _qArrive;
        private double[] _qBase;
        private byte[][] _qData;
        private int _qHead;
        private int _qLen;
        private int _mirrorSeen;

        #endregion

        #region Unity Lifecycle

        private void Start()
        {
            EnsureReady();
        }

        private void Update()
        {
            if (!timeDriven) return;
            EnsureReady();
            if (_anim == null) return;
            if (_animHash == 0)
            {
                // 最初に再生されたステートの長さを覚える（Animator が 1 回動いてから）
                AnimatorStateInfo info = _anim.GetCurrentAnimatorStateInfo(0);
                if (info.length <= 0.0001f) return;
                _animHash = info.fullPathHash;
                _animLen = info.length;
            }
            // サーバー時刻から再生位置を決める。オーナー以外（疑似リモートを含む）は、玉の再生と同じだけ遅らせる
            double t = Networking.GetServerTimeInSeconds();
            if (debugMirrorOf != null || !Networking.IsOwner(gameObject)) t -= playbackDelay;
            double cycles = t / _animLen;
            float norm = (float)(cycles - (double)(long)cycles);
            if (norm < 0f) norm += 1f;
            _anim.Play(_animHash, 0, norm);
        }

        private void LateUpdate()
        {
            EnsureReady();
            float dt = Time.deltaTime;
            if (debugMirrorOf != null && !timeDriven) DebugDeliver();

            // ほかの人の画面：記録を再生して姿勢を置く（Animator などが動かした後に上書きする）。時刻で動かす部品は何もしない
            if (timeDriven) { }
            else if ((syncEnabled || debugMirrorOf != null) && !IsSource()) PlaybackPose();
            else if (syncEnabled) RecordAndSend(dt);

            // 速度と回転の速さを測る（玉より先に、この部品のフレームの動きから）
            Vector3 pos = transform.position;
            Quaternion rot = transform.rotation;
            if (_hasPrev && dt > 1e-6f)
            {
                _vel = (pos - _prevPos) / dt;
                Quaternion dq = rot * Quaternion.Inverse(_prevRot);
                float angle;
                Vector3 axis;
                dq.ToAngleAxis(out angle, out axis);
                if (angle > 180f) angle -= 360f;
                // axis.x != axis.x は NaN（回転がないときに返ることがある）
                if (Mathf.Abs(angle) < 1e-5f || axis.x != axis.x) _angVel = Vector3.zero;
                else _angVel = axis.normalized * (angle * Mathf.Deg2Rad / dt);
            }
            // 刻み合わせ用：このコマの動きの始まり（前のコマの姿勢）と終わり（今の姿勢）
            if (_hasPrev)
            {
                _fromPos = _prevPos;
                _fromRot = _prevRot;
            }
            else
            {
                _fromPos = pos;
                _fromRot = rot;
            }
            _prevPos = pos;
            _prevRot = rot;
            _hasPrev = true;
        }

        #endregion

        #region Public Methods

        /// <summary>ワールドの点 point での、部品の表面の速度（m/s）。</summary>
        public Vector3 GetPointVelocity(Vector3 point)
        {
            return _vel + Vector3.Cross(_angVel, point - transform.position);
        }

        /// <summary>
        /// 実行中に同期の細かい値を変える（確認用）。rate・sendInt はこの部品のオーナーの画面で送るときに効き、
        /// delay はこの画面の見え方に効く（時刻で動かす部品の遅れにも使う）。delay は玉と同じ値にする。
        /// </summary>
        public void SetSyncTuning(float rate, float sendInt, float delay)
        {
            sampleRate = rate > 0.5f ? rate : 0.5f;
            sendInterval = sendInt > 0.02f ? sendInt : 0.02f;
            playbackDelay = delay > 0f ? delay : 0f;
        }

        /// <summary>刻み合わせの切り替え（実行中に変えられる）。</summary>
        public void SetSubstepMotion(bool on) { substepMotion = on; }

        public bool GetSubstepMotion() { return substepMotion; }

        /// <summary>
        /// PreciseBall が呼ぶ：この玉の計算で、部品を刻みごとに動かすか。切り替えがオンで、玉が近くにいて、このコマに部品が動いたときだけ。
        /// </summary>
        public bool _SubstepActive(Vector3 ballPos)
        {
            if (!substepMotion || !_hasPrev) return false;
            if ((ballPos - _prevPos).sqrMagnitude > substepRange * substepRange) return false;
            return (_fromPos - _prevPos).sqrMagnitude > 1e-12f || Quaternion.Angle(_fromRot, _prevRot) > 0.0005f;
        }

        /// <summary>PreciseBall が呼ぶ：このコマの動きの途中（u = 0 が前のコマの姿勢、1 が今の姿勢）へ部品を置く。</summary>
        public void _SetSubstepPose(float u)
        {
            transform.SetPositionAndRotation(Vector3.Lerp(_fromPos, _prevPos, u), Quaternion.Slerp(_fromRot, _prevRot, u));
        }

        /// <summary>PreciseBall が呼ぶ：部品を今のコマの姿勢へ戻す。</summary>
        public void _RestorePose()
        {
            transform.SetPositionAndRotation(_prevPos, _prevRot);
        }

        /// <summary>部品の速度（m/s）。</summary>
        public Vector3 GetVelocity() { return _vel; }

        /// <summary>部品の回転の速さ（rad/s）。</summary>
        public Vector3 GetAngularVelocity() { return _angVel; }

        public int _GetSendSerial() { return _sendCount; }
        public double _GetSyncBase() { return _sBaseTime; }
        public byte[] _GetSyncData() { return _sData; }

        #endregion

        #region Udon Events

        public override void OnDeserialization()
        {
            if (debugMirrorOf != null || IsSource()) return;
            ReceiveData(_sBaseTime, _sData);
        }

        #endregion

        #region Private Methods

        private void EnsureReady()
        {
            if (_ready) return;
            _ready = true;
            _anim = animator != null ? animator : GetComponent<Animator>();
            if (timeDriven && _anim == null) Logger.Warning(name + "：時刻で動かす部品ですが Animator がありません", "PreciseMovingPart");
            _baseLocalPos = transform.localPosition;
            _lastLocalPos = transform.localPosition;
            _lastLocalRot = transform.localRotation;
            _bT = new float[BUF];
            _bP = new Vector3[BUF];
            _bR = new Quaternion[BUF];
            _bIdx = new int[BUF];
            for (int i = 0; i < BUF; i++) _bIdx[i] = -1;
        }

        /// <summary>この画面で動かしている側（記録して送る側）か。</summary>
        private bool IsSource()
        {
            if (debugMirrorOf != null) return false;
            if (!syncEnabled) return true;
            return Networking.IsOwner(gameObject);
        }

        private float NowT()
        {
            return (float)(Networking.GetServerTimeInSeconds() - _sBaseTime);
        }

        private void RecordAndSend(float dt)
        {
            Vector3 lp = transform.localPosition;
            Quaternion lr = transform.localRotation;
            bool moving = (lp - _lastLocalPos).sqrMagnitude > 1e-12f || Quaternion.Angle(lr, _lastLocalRot) > 0.001f;
            _lastLocalPos = lp;
            _lastLocalRot = lr;

            float nowT = NowT();
            if (_sBaseTime == 0.0 || nowT > 4000f || nowT < -0.5f)
            {
                // 時刻の基準を決め直す（記録の時刻は 24bit の ms なので、約 4.6 時間ごと）。
                // 開始直後はサーバー時刻が合わせ直されて巻き戻ることがある。巻き戻ると記録の時刻がマイナスになって送らなくなるので、そのときも決め直す
                _sBaseTime = Networking.GetServerTimeInSeconds();
                for (int i = 0; i < BUF; i++) _bIdx[i] = -1;
                _highest = -1;
                _lastSentHighest = -1;
                _nextSampleT = 0f;
                _lastSendT = 0f;
            }
            float t = NowT();
            if (moving)
            {
                if (_idle)
                {
                    // 止まっていた姿勢を、動き出す直前の時刻で記録しておく（補間の始まり）
                    _idle = false;
                    Record(t - dt, _prevLocalPos, _prevLocalRot);
                }
                _idleTimer = 0f;
            }
            else if (!_idle)
            {
                _idleTimer += dt;
                if (_idleTimer >= IDLE_TIME)
                {
                    _idle = true;
                    Record(t, lp, lr);
                    Send(t);
                }
            }
            if (!_idle && t >= _nextSampleT)
            {
                Record(t, lp, lr);
                _nextSampleT = t + 1f / Mathf.Max(1f, sampleRate);
            }
            if (t - _lastSendT >= sendInterval) Send(t);
            _prevLocalPos = lp;
            _prevLocalRot = lr;
        }

        private Vector3 _prevLocalPos;
        private Quaternion _prevLocalRot = Quaternion.identity;

        private void Record(float t, Vector3 lp, Quaternion lr)
        {
            if (_highest >= 0 && t <= _bT[_highest % BUF]) t = _bT[_highest % BUF] + 0.0005f;
            int idx = _highest + 1;
            int slot = idx % BUF;
            _bT[slot] = t;
            _bP[slot] = lp;
            _bR[slot] = lr;
            _bIdx[slot] = idx;
            _highest = idx;
        }

        private void Send(float t)
        {
            _lastSendT = t;
            if (_highest <= _lastSentHighest) return;
            if (Networking.IsClogged) return;
            int from = _lastSentHighest + 1 - WINDOW_OVERLAP;
            if (from < _highest - MAX_WINDOW + 1) from = _highest - MAX_WINDOW + 1;
            if (from < 0) from = 0;
            int count = _highest - from + 1;
            byte[] d = new byte[HEADER_BYTES + count * BYTES_PER_SAMPLE];
            d[0] = (byte)(from & 0xFF);
            d[1] = (byte)((from >> 8) & 0xFF);
            d[2] = (byte)((from >> 16) & 0xFF);
            d[3] = (byte)((from >> 24) & 0xFF);
            for (int i = 0; i < count; i++)
            {
                int slot = (from + i) % BUF;
                int o = HEADER_BYTES + i * BYTES_PER_SAMPLE;
                int ms = (int)(_bT[slot] * 1000f + 0.5f);
                if (ms < 0) ms = 0;
                if (ms > 0xFFFFFF) ms = 0xFFFFFF;
                d[o] = (byte)(ms & 0xFF);
                d[o + 1] = (byte)((ms >> 8) & 0xFF);
                d[o + 2] = (byte)((ms >> 16) & 0xFF);
                Vector3 dp = (_bP[slot] - _baseLocalPos) / POS_RANGE;
                WriteShort(d, o + 3, dp.x);
                WriteShort(d, o + 5, dp.y);
                WriteShort(d, o + 7, dp.z);
                // 向き：いちばん大きい成分を除いた 3 成分（±1/√2）と、除いた成分の番号
                Quaternion q = _bR[slot];
                float ax = Mathf.Abs(q.x), ay = Mathf.Abs(q.y), az = Mathf.Abs(q.z), aw = Mathf.Abs(q.w);
                int big = 3;
                float bv = aw;
                if (ax > bv) { big = 0; bv = ax; }
                if (ay > bv) { big = 1; bv = ay; }
                if (az > bv) { big = 2; bv = az; }
                float sign = (big == 0 ? q.x : big == 1 ? q.y : big == 2 ? q.z : q.w) < 0f ? -1f : 1f;
                float c0, c1, c2;
                if (big == 0) { c0 = q.y; c1 = q.z; c2 = q.w; }
                else if (big == 1) { c0 = q.x; c1 = q.z; c2 = q.w; }
                else if (big == 2) { c0 = q.x; c1 = q.y; c2 = q.w; }
                else { c0 = q.x; c1 = q.y; c2 = q.z; }
                WriteShort(d, o + 9, c0 * sign * SQRT2);
                WriteShort(d, o + 11, c1 * sign * SQRT2);
                WriteShort(d, o + 13, c2 * sign * SQRT2);
                d[o + 15] = (byte)big;
            }
            _sData = d;
            _lastSentHighest = _highest;
            _sendCount++;
            // 送る量の見積もり（データ＋時刻の基準 8byte）
            debugEstBytes += d.Length + 8;
            if (debugMirrorOf == null) RequestSerialization();
        }

        private void ReceiveData(double baseTime, byte[] d)
        {
            if (d == null || d.Length < HEADER_BYTES) return;
            if (baseTime != _sBaseTime)
            {
                _sBaseTime = baseTime;
                for (int i = 0; i < BUF; i++) _bIdx[i] = -1;
                _highest = -1;
                _cursor = -1;
            }
            int from = d[0] | (d[1] << 8) | (d[2] << 16) | (d[3] << 24);
            int count = (d.Length - HEADER_BYTES) / BYTES_PER_SAMPLE;
            for (int i = 0; i < count; i++)
            {
                int idx = from + i;
                if (idx < 0 || idx <= _highest - BUF) continue;
                int o = HEADER_BYTES + i * BYTES_PER_SAMPLE;
                int slot = idx % BUF;
                _bT[slot] = (d[o] | (d[o + 1] << 8) | (d[o + 2] << 16)) * 0.001f;
                _bP[slot] = _baseLocalPos + new Vector3(ReadShort(d, o + 3), ReadShort(d, o + 5), ReadShort(d, o + 7)) * POS_RANGE;
                float c0 = ReadShort(d, o + 9) * INV_SQRT2;
                float c1 = ReadShort(d, o + 11) * INV_SQRT2;
                float c2 = ReadShort(d, o + 13) * INV_SQRT2;
                int big = d[o + 15];
                float cb = Mathf.Sqrt(Mathf.Max(0f, 1f - c0 * c0 - c1 * c1 - c2 * c2));
                Quaternion q;
                if (big == 0) q = new Quaternion(cb, c0, c1, c2);
                else if (big == 1) q = new Quaternion(c0, cb, c1, c2);
                else if (big == 2) q = new Quaternion(c0, c1, cb, c2);
                else q = new Quaternion(c0, c1, c2, cb);
                _bR[slot] = q;
                _bIdx[slot] = idx;
                if (idx > _highest) _highest = idx;
            }
        }

        private void PlaybackPose()
        {
            if (_highest < 0) return;
            float tp = NowT() - playbackDelay;
            int cursor = _cursor;
            if (!Holds(cursor) || cursor > _highest || _bT[cursor % BUF] > tp)
            {
                cursor = NextHeld(Mathf.Max(-1, _highest - BUF));
                if (cursor < 0) return;
            }
            int next = NextHeld(cursor);
            while (next >= 0 && _bT[next % BUF] <= tp)
            {
                cursor = next;
                next = NextHeld(cursor);
            }
            _cursor = cursor;
            int i0 = cursor % BUF;
            if (next < 0 || tp < _bT[i0])
            {
                transform.localPosition = _bP[i0];
                transform.localRotation = _bR[i0];
                return;
            }
            int i1 = next % BUF;
            float span = _bT[i1] - _bT[i0];
            float u = span > 0f ? Mathf.Clamp01((tp - _bT[i0]) / span) : 1f;
            transform.localPosition = Vector3.Lerp(_bP[i0], _bP[i1], u);
            transform.localRotation = Quaternion.Slerp(_bR[i0], _bR[i1], u);
        }

        private bool Holds(int n)
        {
            return n >= 0 && _bIdx[n % BUF] == n;
        }

        private int NextHeld(int from)
        {
            int start = Mathf.Max(from + 1, _highest - BUF + 1);
            for (int n = start; n <= _highest; n++) if (Holds(n)) return n;
            return -1;
        }

        private void WriteShort(byte[] b, int o, float x)
        {
            int v = Mathf.RoundToInt(Mathf.Clamp(x, -1f, 1f) * 32767f);
            if (v < 0) v += 65536;
            b[o] = (byte)(v & 0xFF);
            b[o + 1] = (byte)((v >> 8) & 0xFF);
        }

        private float ReadShort(byte[] b, int o)
        {
            int v = b[o] | (b[o + 1] << 8);
            if (v >= 32768) v -= 65536;
            return v / 32767f;
        }

        private void DebugDeliver()
        {
            if (_qArrive == null)
            {
                _qArrive = new float[DEBUG_QUEUE];
                _qBase = new double[DEBUG_QUEUE];
                _qData = new byte[DEBUG_QUEUE][];
                _mirrorSeen = debugMirrorOf._GetSendSerial();
            }
            float now = Time.time;
            int serial = debugMirrorOf._GetSendSerial();
            if (serial != _mirrorSeen && _qLen < DEBUG_QUEUE)
            {
                _mirrorSeen = serial;
                int slot = (_qHead + _qLen) % DEBUG_QUEUE;
                _qArrive[slot] = now + debugLatency;
                _qBase[slot] = debugMirrorOf._GetSyncBase();
                byte[] src = debugMirrorOf._GetSyncData();
                byte[] cp = new byte[src.Length];
                for (int i = 0; i < src.Length; i++) cp[i] = src[i];
                _qData[slot] = cp;
                _qLen++;
            }
            while (_qLen > 0 && _qArrive[_qHead] <= now)
            {
                ReceiveData(_qBase[_qHead], _qData[_qHead]);
                _qHead = (_qHead + 1) % DEBUG_QUEUE;
                _qLen--;
            }
        }

        #endregion
    }
}
