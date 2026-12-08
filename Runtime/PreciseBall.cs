using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon.Common;
using Logger = prprpurin.PreciseBallPhysics.Logger;

namespace prprpurin.PreciseBallPhysics
{
    /// <summary>
    /// 小さな玉の自前物理。玉の GameObject に付ける（Rigidbody の代わり）。
    /// 同じ GameObject に SphereCollider（Is Trigger オン、半径が玉の大きさ）と Rigidbody（Is Kinematic オン）を付ける。
    /// 形との当たり判定だけを PhysX の SphereCast / Raycast / ComputePenetration で問い合わせ、
    /// 速度・反発・摩擦・回転・転がり抵抗はここで計算する（既定で 1 秒 480 回。SetSubstepHz で変えられる）。
    /// </summary>
    /// <remarks>
    /// 使い方は Rigidbody に寄せてある：velocity / angularVelocity / AddForce。出し入れは Spawn / Despawn
    /// （同期しない玉は SetActive でもよい）。入賞口などは Unity 標準のトリガー（OnTriggerEnter）で受ける。
    /// 動く物には PreciseMovingPart を付ける（当たった点の速さで跳ね返る）。
    /// 面に支えられて止まった玉（遅い状態が 1 秒続いた）はスリープし、計算を休む。ほかの玉に当てられた、動く部品が食い込んだ、
    /// 支えの面がなくなった・動いた、velocity・AddForce・置き直しのときに起きる。sleepMaterial を入れると、スリープ中の見た目を替えられる。
    ///
    /// 同期（syncEnabled）: オーナーだけが計算し、時刻付きの位置・速度を記録して Manual 同期で送る。
    /// 全員が「サーバー時刻 − 出した時刻 − playbackDelay」の時刻で再生する（PhysicTest の ReplayRoulette と同じ方式）。
    /// 記録は 15Hz と跳ね返った瞬間で、1 個 8byte（位置と時間。速度は送らず、受け取った側で前後の記録から求める）。
    /// 回転は送らず、受け取った側で速度から転がる向きを計算する。
    /// </remarks>
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    [DefaultExecutionOrder(100)]
    public class PreciseBall : UdonSharpBehaviour
    {
        #region Constants

        private const float DEFAULT_SUBSTEP_HZ = 480f;
        private const float MIN_SUBSTEP_HZ = 30f;
        private const int MAX_SUBSTEPS = 12;
        private const float SKIN = 0.0001f;
        private const float REST_SPEED = 0.04f;
        private const float ROLLING_RESISTANCE = 0.003f;
        private const float DEFAULT_BOUNCINESS = 0f;
        private const float DEFAULT_FRICTION = 0.6f;
        private const float BALL_RESTITUTION = 0.85f;

        // 同期
        // 記録 1 個：0-1 前の記録からの時間（ms、15bit）と跳ね返りの印（bit15）、2-7 出した位置からの差（16bit × 3）。速度は送らない
        private const int BYTES_PER_SAMPLE = 8;
        // 先頭：0 状態（bit0 出ている・bit1 終わった）、1-4 出した回の番号、5-8 最初の記録の番号、9-11 終わった時刻（ms）、
        // 12-13 範囲（cm）、14-16 最初の記録の時刻（ms）
        private const int HEADER_BYTES = 17;
        private const int MAX_DELTA_MS = 32767;
        private const int BUF = 256;
        private const int MAX_WINDOW = 32;
        private const float SETTLE_SPEED = 0.03f;
        private const float SETTLE_TIME = 1f;
        public const int INTERP_CURVE = 0;
        public const int INTERP_LINEAR = 1;
        public const int INTERP_NONE = 2;
        // 記録の間が空きすぎたとき（止まっていた後など）は、その前後を曲線でつながない
        private const float TANGENT_MAX_GAP = 0.3f;
        private const int DEBUG_QUEUE = 16;
        private const int TRUTH_BUF = 512;

        #endregion

        #region Synced Variables

        // 送るのは 3 つだけ。出した回の番号・範囲・出ているか・終わった時刻・記録の番号は _sData の先頭（HEADER_BYTES）に入れる
        [UdonSynced] private double _sLaunchTime;
        [UdonSynced] private Vector3 _sOrigin;
        [UdonSynced] private byte[] _sData = new byte[0];

        // 送る前・受け取った後の値（_sData の先頭と同じ内容）
        private int _sLaunchId;
        private float _sRange = 3f;
        private bool _sSpawned;
        private float _sEndTime = -1f;

        #endregion

        #region Inspector Settings

        [Header("当たり判定")]
        [Tooltip("玉が当たるコライダーのレイヤー（トリガーには当たらない）。Nothing のままなら、Player・PlayerLocal・MirrorReflection 以外")]
        [SerializeField] private LayerMask collisionMask;

        [Header("回収")]
        [Tooltip("出してからこの秒数で消える。0 以下なら時間では消えない")]
        [SerializeField] private float maxLifetime = 30f;
        [Tooltip("出した位置からこの距離（m）より離れたら消える。同期するときは、位置を縮めて送る範囲にも使う")]
        [SerializeField] private float maxDistance = 3f;

        [Header("動く部品と刻みを合わせる")]
        [Tooltip("ここに入れた部品のうち、部品側の「玉の計算の刻みに合わせる」がオンで、近くにあって動いているものを、" +
                 "1 コマの中で少しずつ動かして当たりを調べる。空なら今までどおり")]
        [SerializeField] private PreciseMovingPart[] substepParts;

        [Header("スリープ（止まった玉は計算を休む）")]
        [Tooltip("止まって計算を休んでいる間（スリープ）だけ、玉の材質をこれに替える（確認用）。空なら替えない。" +
                 "同期する玉は、受け取る側でも再生が止まった位置に来たときに替わる")]
        [SerializeField] private Material sleepMaterial;

        [Header("同期")]
        [Tooltip("複数人で同じ動きを見せる（オーナーが計算し、全員が少し遅れて再生する）")]
        [SerializeField] private bool syncEnabled;
        [Tooltip("オン：オーナーは遅れなしで見る（自分で操作する遊び向け）。オフ：オーナーも全員と同じ遅れで見る（抽選・観戦向け）")]
        [SerializeField] private bool ownerSeesLive = true;

        [Header("同期の詳細（基本的に変更不要）")]
        [Tooltip("記録の周波数（Hz）。跳ね返った瞬間は、これとは別に記録する")]
        [SerializeField] private float sampleRate = 15f;
        [Tooltip("送る間隔（秒）")]
        [SerializeField] private float sendInterval = 0.25f;
        [Tooltip("再生の遅れ（秒）。届くまでの遅れより大きくしておけば途切れない")]
        [SerializeField] private float playbackDelay = 0.6f;
        [Tooltip("跳ね返った瞬間を記録する最短の間隔（秒）。0 以下なら跳ね返った瞬間を記録しない")]
        [SerializeField] private float impactMinInterval = 1f / 60f;
        [Tooltip("前回送った記録のうち、重ねてもう一度送る数（1 回取りこぼしても欠けないように）")]
        [SerializeField] private int windowOverlap = 2;
        [Tooltip("記録の間のつなぎ方（0 曲線 / 1 直線 / 2 つながない）。比べる用")]
        [SerializeField] private int interpolationMode;

        [Header("開発用（疑似リモート）")]
        [Tooltip("ここに入れた玉が送ったデータだけを、疑似的な遅れを付けて受け取り、受け取る側として再生する（エディタでの確認用）")]
        [SerializeField] private PreciseBall debugMirrorOf;
        [Tooltip("疑似的な遅れ（秒）")]
        [SerializeField] private float debugLatency = 0.15f;

        #endregion

        #region 計測（読み取り用・疑似リモート）

        [HideInInspector] public float debugErrMax;
        [HideInInspector] public float debugErrMaxTime;
        [HideInInspector] public string debugErrMaxInfo = "";
        [HideInInspector] public int debugErrBig;
        [HideInInspector] public float debugErrSum;
        [HideInInspector] public int debugErrFrames;
        [HideInInspector] public int debugStarvedFrames;
        [HideInInspector] public int debugSentPackets;
        [HideInInspector] public int debugSentBytes;
        [HideInInspector] public int debugSentSamples;
        [HideInInspector] public int debugEstBytes;
        [HideInInspector] public int debugClogSkips;
        [HideInInspector] public int debugRecvPackets;
        [HideInInspector] public float debugDecodeMs;
        [Tooltip("開発用：オーナーが計算そのものの位置を記録しておく（疑似リモートのずれを、計算そのものと比べるため）")]
        [HideInInspector] public bool debugKeepTruth;

        #endregion

        #region Private Variables

        private bool _ready;
        private SphereCollider _col;
        private Rigidbody _rb;
        private Renderer[] _renderers;
        private int _uid;
        private int _mask;
        private int _ballMask;
        private float _r;
        private float _rc;
        private float _substepHz = DEFAULT_SUBSTEP_HZ;
        private float _h;
        private float _restTh;
        private Collider[] _overlaps;
        private PreciseMovingPart[] _activeParts;
        private int _activeCount;

        // 計算の状態（ワールド、m・m/s・rad/s）
        private bool _spawned;
        private bool _visible;
        private bool _visInit;
        private bool _originPending;
        private Vector3 _pos;
        private Vector3 _vel;
        private Vector3 _ang;
        private Vector3 _accel;     // 次のフレームの間だけ掛かる加速度（AddForce の Force / Acceleration）
        private int _air;
        private bool _sup;
        private Vector3 _supN;
        private float _acc;
        private float _life;
        private Vector3 _origin;
        private Vector3 _lastWritten;
        private float _settleTimer;
        // 止まって計算を休んでいる（スリープ）。同期するときは、送るデータの「止まった」印にもなる
        private bool _settled;
        // スリープの見た目
        private Material[] _origMats;
        private bool _sleepLook;

        // 動く部品の当たり（直前に調べたコライダーを覚えておく）
        private Collider _partCol;
        private PreciseMovingPart _partOf;

        // 記録（オーナーは自分の記録、受け取る側は受け取った記録）
        private float[] _bT;
        private Vector3[] _bP;
        private bool[] _bImp;          // 跳ね返った瞬間の記録（曲線をその前後で折り曲げる）
        private int[] _bIdx;
        private bool _playbackActive;   // 再生中（出ていない・再生が終わった玉は、毎フレームの処理を省く）

        // 開発用：計算そのものの位置の記録（疑似リモートのずれを測るため）
        private float[] _trT;
        private Vector3[] _trP;
        private int _trCount;
        private int _highest = -1;
        private int _cursor = -1;
        private int _localLaunchId;
        private float _frameT;        // 出してからの時刻（サーバー時刻基準）。オーナーの計算の時刻
        private float _nextSampleT;
        private float _lastForcedT;
        private float _lastSendT;
        private int _lastSentHighest = -1;
        private int _sendCount;
        private bool _wasOwnerSim;

        // 疑似リモート
        private float[] _qArrive;
        private double[] _qLaunchTime;
        private Vector3[] _qOrigin;
        private byte[][] _qData;
        private int _qHead;
        private int _qLen;
        private int _mirrorSeenPackets;

        private Vector3 _outPos;
        private Vector3 _outVel;
        private bool _starved;

        #endregion

        #region Unity Lifecycle

        private void Start()
        {
            EnsureReady();
        }

        private void OnEnable()
        {
            EnsureReady();
            // 同期しない玉は、有効になったら出す（SetActive で出し入れできる）
            if (!syncEnabled && debugMirrorOf == null) Spawn();
            else SetVisible(false);
        }

        private void OnDisable()
        {
            if (syncEnabled) return;
            _spawned = false;
            _settled = false;
            _settleTimer = 0f;
            ApplySleepLook(false);
            // 無効の間に入れた速度は、次に有効になったときに使う（有効にする前でも後でも velocity を入れられる）
            _vel = Vector3.zero;
            _ang = Vector3.zero;
        }

        private void LateUpdate()
        {
            EnsureReady();
            float dt = Time.deltaTime;
            if (debugMirrorOf != null) DebugDeliver();
            // 出ていなくて再生中でもない玉は、何もしない（受け取ったときに再生を始める）
            if (!_spawned && !_playbackActive) return;

            bool simHere = SimulatesHere();
            if (simHere && !_wasOwnerSim && syncEnabled) TakeOverFromBuffer();
            _wasOwnerSim = simHere;

            if (simHere && _spawned)
            {
                // 置き直し（遅れなしで見ている玉の Transform を外から動かした）。
                // 書き込んだ位置を読み戻すと丸め誤差（親の位置によっては 0.001mm 程度）が出るので、0.1mm 以上動いたときだけ置き直しとみなす
                if (LiveDisplay() && (transform.position - _lastWritten).sqrMagnitude > 1e-8f)
                {
                    WakeUp(_frameT);
                    _pos = transform.position;
                }
                // 同期しない玉は、SetActive(true) の後で位置を置き直すことが多いので、出した位置は最初の計算の直前に決める
                if (_originPending)
                {
                    _origin = _pos;
                    _originPending = false;
                }
                SimulateFrame(dt);
            }
            _accel = Vector3.zero;

            if (syncEnabled && !LiveDisplay()) PlaybackDisplay(dt);
        }

        #endregion

        #region Public Methods - Rigidbody と同じ使い方

        /// <summary>速度（ワールド、m/s）。同期する玉は、オーナーの画面でだけ書き込める。</summary>
        public Vector3 velocity
        {
            get { return _vel; }
            set
            {
                if (!CanControl()) return;
                WakeUp(_frameT);
                _vel = value;
            }
        }

        /// <summary>回転の速さ（ワールド、rad/s）。同期する玉は、オーナーの画面でだけ書き込める。</summary>
        public Vector3 angularVelocity
        {
            get { return _ang; }
            set
            {
                if (!CanControl()) return;
                _ang = value;
            }
        }

        /// <summary>力を加える（ForceMode.Force と同じ。次のフレームの間だけ掛かる）。</summary>
        public void AddForce(Vector3 force)
        {
            AddForce(force, ForceMode.Force);
        }

        /// <summary>力を加える。質量は Rigidbody の Mass。Force・Acceleration は次のフレームの間だけ掛かる。</summary>
        public void AddForce(Vector3 force, ForceMode mode)
        {
            EnsureReady();
            if (!CanControl()) return;
            float mass = _rb != null && _rb.mass > 1e-6f ? _rb.mass : 1f;
            if (mode == ForceMode.Force) _accel += force / mass;
            else if (mode == ForceMode.Acceleration) _accel += force;
            else if (mode == ForceMode.Impulse) _vel += force / mass;
            else _vel += force;
            WakeUp(_frameT);
        }

        /// <summary>今の Transform の位置で出す。速度は velocity の値。同期する玉は、オーナーの画面でだけ効く。</summary>
        public void Spawn()
        {
            EnsureReady();
            if (!CanControl())
            {
                Logger.Warning(name + "：オーナーでないので Spawn できません。先に Networking.SetOwner でオーナーになってください", "PreciseBall");
                return;
            }
            _pos = transform.position;
            _origin = _pos;
            _lastWritten = _pos;
            _life = 0f;
            _acc = 0f;
            _air = 0;
            _sup = false;
            _supN = Vector3.zero;
            _settled = false;
            _settleTimer = 0f;
            ApplySleepLook(false);
            _frameT = 0f;
            _spawned = true;
            _originPending = !syncEnabled;
            // 遅れて見る玉は、再生が出した時刻に追いつくまで隠す（前の回の再生が残っていても、ここで消す）
            SetVisible(LiveDisplay());

            if (syncEnabled)
            {
                _sLaunchId++;
                _sLaunchTime = Networking.GetServerTimeInSeconds();
                _sOrigin = _origin;
                _sRange = maxDistance > 0.01f ? maxDistance : 3f;
                _sSpawned = true;
                _sEndTime = -1f;
                ResetBuffer(_sLaunchId);
                _playbackActive = true;
                _trCount = 0;
                _nextSampleT = 0f;
                _lastForcedT = -1f;
                RecordSample(0f, _pos, false);
                _nextSampleT = 1f / Mathf.Max(1f, sampleRate);
                Send(0f);
            }
        }

        /// <summary>消す（見えなくして計算を止める）。同期する玉は、オーナーの画面でだけ効く。</summary>
        public void Despawn()
        {
            EnsureReady();
            if (!CanControl()) return;
            // オーナーが遅れて見ている玉は、見えている時刻（再生時刻）で終える。
            // 入賞口のトリガーなどは表示の玉で起きるので、計算の時刻（遅れの分だけ先）で終えると、入った後も動き続けて見える
            if (syncEnabled && !LiveDisplay())
            {
                float tp = (float)(Networking.GetServerTimeInSeconds() - _sLaunchTime) - playbackDelay;
                if (tp < 0f) tp = 0f;
                EndBallAt(tp);
                return;
            }
            EndBall();
        }

        /// <summary>
        /// 実行中に同期の細かい値を変える（確認用）。rate・impactInterval・sendInt・overlap は、この玉のオーナーの画面で送るときに効く。
        /// delay・interp は、この画面の見え方に効く。impactInterval が 0 以下なら、跳ね返った瞬間を記録しない。
        /// </summary>
        public void SetSyncTuning(float rate, float impactInterval, float sendInt, int overlap, float delay, int interp)
        {
            sampleRate = rate > 0.5f ? rate : 0.5f;
            impactMinInterval = impactInterval;
            sendInterval = sendInt > 0.02f ? sendInt : 0.02f;
            windowOverlap = overlap > 0 ? overlap : 0;
            playbackDelay = delay > 0f ? delay : 0f;
            interpolationMode = interp;
        }

        /// <summary>実行中に「オーナーは遅れなしで見る」を切り替える（確認用）。</summary>
        public void SetOwnerSeesLive(bool on)
        {
            ownerSeesLive = on;
        }

        /// <summary>
        /// 実行中に 1 秒あたりのサブステップ数（玉の動きを計算する回数）を変える（確認用）。30 未満は 30 にする。
        /// 同期する玉は、オーナーの画面で計算するときに効く。1 フレームに進める数の上限（12）は変えないので、
        /// Hz を上げすぎると画面が重いときにスローになる（480Hz なら 40fps、960Hz なら 80fps を下回ると遅れる）。
        /// </summary>
        public void SetSubstepHz(float hz)
        {
            EnsureReady();
            _substepHz = hz;
            ApplySubstepHz();
        }

        /// <summary>今使っている 1 秒あたりのサブステップ数。</summary>
        public float GetSubstepHz()
        {
            return _substepHz;
        }

        // サブステップの長さで決まる値（1 ステップの長さ・跳ねずに止まる速さ）を計算し直す。
        // 貯めている時間（_acc）は秒なので、Hz を変えてもそのまま使える
        private void ApplySubstepHz()
        {
            if (_substepHz < MIN_SUBSTEP_HZ) _substepHz = MIN_SUBSTEP_HZ;
            _h = 1f / _substepHz;
            _restTh = REST_SPEED;
            float minTh = Physics.gravity.magnitude * _h * 1.5f;
            if (_restTh < minTh) _restTh = minTh;
        }

        /// <summary>
        /// 止まって計算を休んでいる（スリープ）か。計算している画面では今の状態、受け取る側では最後に受け取った印
        /// （受け取る側は再生が遅れているので、見た目より少し早く変わる）。
        /// </summary>
        public bool IsSleeping()
        {
            if (SimulatesHere()) return _spawned && _settled;
            return _playbackActive && _rSettled;
        }

        /// <summary>同期する玉か。</summary>
        public bool IsSynced()
        {
            return syncEnabled;
        }

        /// <summary>出ているか（同期する玉の受け取る側では、再生上で出ているか）。</summary>
        public bool IsSpawned()
        {
            // 受け取る側：終わったと届いていない玉か、まだ再生中で見えている玉
            if (syncEnabled && !SimulatesHere()) return (_sSpawned && _sEndTime < 0f) || _visible;
            return _spawned;
        }

        #endregion

        #region Public Methods - 玉同士・開発用（利用者は呼ばない）

        public int _GetUid() { return _uid; }
        public bool _IsSimulatingHere() { return _spawned && SimulatesHere(); }
        public Vector3 _GetSimPos() { return _pos; }
        public Vector3 _GetSimVel() { return _vel; }
        public bool _IsSleeping() { return _settled; }
        public void _SetSimPair(Vector3 p, Vector3 v)
        {
            // スリープ中に、ほかの玉に押された（0.5mm より動いた）か速さをもらったら起こす
            if (_settled && ((p - _pos).sqrMagnitude > 2.5e-7f || v.sqrMagnitude > SETTLE_SPEED * SETTLE_SPEED)) WakeUp(_frameT);
            _pos = p;
            _vel = v;
        }
        public int _GetSendSerial() { return _sendCount; }
        public double _GetSyncLaunchTime() { return _sLaunchTime; }
        public Vector3 _GetSyncOrigin() { return _sOrigin; }
        public byte[] _GetSyncData() { return _sData; }
        public int _GetLaunchIdForTruth() { return _sLaunchId; }

        /// <summary>開発用：記録しておいた計算そのものの位置（出してからの時刻 t）。記録がなければ false（_truthOut は使わない）。</summary>
        public bool _GetTruthAt(float t)
        {
            if (_trCount < 2) return false;
            int n = _trCount < TRUTH_BUF ? _trCount : TRUTH_BUF;
            int newest = (_trCount - 1) % TRUTH_BUF;
            int oldest = (_trCount - n) % TRUTH_BUF;
            if (t < _trT[oldest] || t > _trT[newest]) return false;
            for (int k = _trCount - 1; k > _trCount - n; k--)
            {
                int s1 = k % TRUTH_BUF;
                int s0 = (k - 1) % TRUTH_BUF;
                if (_trT[s0] <= t)
                {
                    float span = _trT[s1] - _trT[s0];
                    float u = span > 0f ? (t - _trT[s0]) / span : 0f;
                    _truthOut = Vector3.Lerp(_trP[s0], _trP[s1], u);
                    return true;
                }
            }
            return false;
        }

        [HideInInspector] public Vector3 _truthOut;

        #endregion

        #region Udon Events

        public override void OnDeserialization()
        {
            if (debugMirrorOf != null) return;
            if (SimulatesHere()) return;
            ReceiveData(_sLaunchTime, _sOrigin, _sData);
        }

        public override void OnPostSerialization(SerializationResult result)
        {
            if (!result.success) return;
            debugSentPackets++;
            debugSentBytes += result.byteCount;
        }

        public override void OnOwnershipTransferred(VRCPlayerApi player)
        {
            // 計算を引き継ぐ処理は LateUpdate で行う（オーナーになった最初のフレーム）
        }

        #endregion

        #region Private Methods - 準備

        private void EnsureReady()
        {
            if (_ready) return;
            _ready = true;
            _col = GetComponent<SphereCollider>();
            _rb = GetComponent<Rigidbody>();
            _renderers = GetComponentsInChildren<Renderer>(true);
            _origMats = new Material[_renderers.Length];
            for (int i = 0; i < _renderers.Length; i++) if (_renderers[i] != null) _origMats[i] = _renderers[i].sharedMaterial;
            if (_col == null)
            {
                Logger.Error(name + "：SphereCollider がありません", "PreciseBall");
                _r = 0.005f;
            }
            else
            {
                if (!_col.isTrigger) Logger.Warning(name + "：SphereCollider の Is Trigger をオンにしてください", "PreciseBall");
                if (_col.center.sqrMagnitude > 1e-12f) Logger.Warning(name + "：SphereCollider の Center は 0 にしてください", "PreciseBall");
                Vector3 s = transform.lossyScale;
                float sc = Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z)));
                _r = _col.radius * sc;
            }
            if (_rb != null && !_rb.isKinematic) Logger.Warning(name + "：Rigidbody の Is Kinematic をオンにしてください", "PreciseBall");
            _rc = _r - SKIN;
            ApplySubstepHz();
            _mask = collisionMask.value;
            if (_mask == 0) _mask = ~((1 << 9) | (1 << 10) | (1 << 18));
            _ballMask = 1 << gameObject.layer;
            _overlaps = new Collider[8];
            _uid = Random.Range(1, 2000000000);
            _bT = new float[BUF];
            _bP = new Vector3[BUF];
            _bImp = new bool[BUF];
            _bIdx = new int[BUF];
            _trT = new float[TRUTH_BUF];
            _trP = new Vector3[TRUTH_BUF];
            for (int i = 0; i < BUF; i++) _bIdx[i] = -1;
            _lastWritten = transform.position;
            _wasOwnerSim = SimulatesHere();
        }

        private bool SimulatesHere()
        {
            if (debugMirrorOf != null) return false;
            if (!syncEnabled) return true;
            return Networking.IsOwner(gameObject);
        }

        private bool CanControl()
        {
            return SimulatesHere();
        }

        /// <summary>この画面で、Transform に計算そのもの（遅れなし）を写すか。</summary>
        private bool LiveDisplay()
        {
            if (!syncEnabled && debugMirrorOf == null) return true;
            return SimulatesHere() && ownerSeesLive;
        }

        private void SetVisible(bool on)
        {
            if (_visInit && _visible == on) return;
            _visInit = true;
            _visible = on;
            if (_renderers != null) for (int i = 0; i < _renderers.Length; i++) if (_renderers[i] != null) _renderers[i].enabled = on;
            if (_col != null) _col.enabled = on;
        }

        /// <summary>玉を終える（回収・Despawn）。同期する玉は終わった時刻を送る。</summary>
        private void EndBall()
        {
            EndBallAt(-1f);
        }

        /// <summary>玉を終える。endT が 0 以上なら、その時刻（再生時刻）で終えたことにする（それより後の記録は再生しない）。</summary>
        private void EndBallAt(float endT)
        {
            if (!_spawned) return;
            _spawned = false;
            if (LiveDisplay())
            {
                SetVisible(false);
                ApplySleepLook(false);
            }
            if (syncEnabled && SimulatesHere())
            {
                if (endT < 0f)
                {
                    RecordSample(_frameT, _pos, false);
                    endT = _frameT;
                }
                _sEndTime = endT;
                Send(_frameT);
            }
            if (!syncEnabled && debugMirrorOf == null) gameObject.SetActive(false);
        }

        #endregion

        #region Private Methods - 計算

        private void SimulateFrame(float dt)
        {
            _acc += dt;
            int steps = (int)(_acc / _h);
            if (steps > MAX_SUBSTEPS)
            {
                steps = MAX_SUBSTEPS;
                _acc = 0f;
            }
            else
            {
                _acc -= steps * _h;
            }

            // 出してからの時刻（サーバー時刻基準）。同期するときの記録の時刻
            float frameStartT = _frameT;
            if (syncEnabled) _frameT = (float)(Networking.GetServerTimeInSeconds() - _sLaunchTime);
            else _frameT += dt;
            if (_frameT < frameStartT) _frameT = frameStartT;

            // スリープ中（止まって計算を休んでいる）：起こす理由がなければ計算しない（毎フレーム、問い合わせ 2 回だけ）
            if (_settled)
            {
                if (ShouldWake()) WakeUp(frameStartT);
                else
                {
                    _acc = 0f;
                    _life += dt;
                    steps = 0;
                }
            }

            if (steps > 0)
            {
                // 刻みを合わせる部品を選ぶ（切り替えがオンで、近くにあって、このコマに動いたもの）
                _activeCount = 0;
                if (substepParts != null && substepParts.Length > 0)
                {
                    if (_activeParts == null || _activeParts.Length < substepParts.Length) _activeParts = new PreciseMovingPart[substepParts.Length];
                    for (int i = 0; i < substepParts.Length; i++)
                    {
                        PreciseMovingPart sp = substepParts[i];
                        if (sp != null && sp._SubstepActive(_pos)) _activeParts[_activeCount++] = sp;
                    }
                }
                Physics.SyncTransforms();
                Simulate(steps, frameStartT);
                _life += steps * _h;
                ResolveBallPairs();
            }

            // 回収
            if ((maxLifetime > 0f && _life > maxLifetime) || (maxDistance > 0f && (_pos - _origin).sqrMagnitude > maxDistance * maxDistance))
            {
                EndBall();
                return;
            }

            // 止まったかどうか：面に支えられたまま、遅い状態が SETTLE_TIME 続いたらスリープする
            // （玉の上に乗っている玉は、支えがなくなっても起きられないのでスリープしない）
            if (!_settled)
            {
                if (_vel.magnitude < SETTLE_SPEED && _sup) _settleTimer += dt;
                else _settleTimer = 0f;
                if (_settleTimer >= SETTLE_TIME) GoToSleep();
            }

            if (syncEnabled)
            {
                // 止まっている間は記録しない（送る間隔ごとの送信は続ける）
                if (!_settled && _frameT >= _nextSampleT)
                {
                    RecordSample(_frameT, _pos, false);
                    _nextSampleT = _frameT + 1f / Mathf.Max(1f, sampleRate);
                }
                if (_frameT - _lastSendT >= sendInterval) Send(_frameT);
                if (debugKeepTruth)
                {
                    int ts = _trCount % TRUTH_BUF;
                    _trT[ts] = _frameT;
                    _trP[ts] = _pos;
                    _trCount++;
                }
            }

            if (LiveDisplay())
            {
                float wm = _ang.magnitude;
                if (wm > 1e-4f) transform.rotation = Quaternion.AngleAxis(wm * steps * _h * Mathf.Rad2Deg, _ang / wm) * transform.rotation;
                transform.position = _pos;
                _lastWritten = _pos;
                SetVisible(true);
                ApplySleepLook(_settled);
            }
        }

        /// <summary>スリープに入る。止まった印を記録して送る（同期するとき）。</summary>
        private void GoToSleep()
        {
            _settled = true;
            _settleTimer = 0f;
            _vel = Vector3.zero;
            _ang = Vector3.zero;
            _acc = 0f;
            if (syncEnabled && SimulatesHere())
            {
                RecordSample(_frameT, _pos, true);
                Send(_frameT);
            }
        }

        /// <summary>スリープから起こす。t はその時刻（同期するとき、ここで動きが折れ曲がる記録を入れる）。</summary>
        private void WakeUp(float t)
        {
            if (!_settled) return;
            _settled = false;
            _settleTimer = 0f;
            _acc = 0f;
            if (syncEnabled && _spawned && SimulatesHere()) RecordSample(t, _pos, true);
        }

        /// <summary>
        /// スリープ中の玉を起こすか。何かが玉に食い込んできた（動く部品）、支えている面がなくなった、
        /// 支えている面が動く部品で、その面が動いている、のどれか。
        /// ほかの玉に当てられたときと、velocity・AddForce・置き直しのときは、それぞれの場所で起こす。
        /// </summary>
        private bool ShouldWake()
        {
            if (Physics.CheckSphere(_pos, _rc, _mask, QueryTriggerInteraction.Ignore)) return true;
            RaycastHit hit;
            if (!Physics.SphereCast(_pos, _rc, -_supN, out hit, 3f * SKIN, _mask, QueryTriggerInteraction.Ignore)) return true;
            PreciseMovingPart part = PartOf(hit.collider);
            if (part != null && part.GetPointVelocity(hit.point).sqrMagnitude > SETTLE_SPEED * SETTLE_SPEED) return true;
            return false;
        }

        /// <summary>スリープの見た目（sleepMaterial があるときだけ、材質を替える）。</summary>
        private void ApplySleepLook(bool on)
        {
            if (sleepMaterial == null || _origMats == null || _sleepLook == on) return;
            _sleepLook = on;
            for (int i = 0; i < _renderers.Length; i++)
            {
                if (_renderers[i] == null) continue;
                _renderers[i].sharedMaterial = on ? sleepMaterial : _origMats[i];
            }
        }

        /// <summary>当たったコライダーが動く部品なら、その部品（違えば null）。</summary>
        private PreciseMovingPart PartOf(Collider c)
        {
            if (c == _partCol) return _partOf;
            _partCol = c;
            _partOf = null;
            Rigidbody rb = c.attachedRigidbody;
            if (rb != null) _partOf = rb.GetComponent<PreciseMovingPart>();
            if (_partOf == null) _partOf = c.GetComponentInParent<PreciseMovingPart>();
            return _partOf;
        }

        private void MaterialOf(Collider c)
        {
            PhysicMaterial pm = c.sharedMaterial;
            if (pm != null)
            {
                _e = pm.bounciness;
                _mu = pm.dynamicFriction;
            }
            else
            {
                _e = DEFAULT_BOUNCINESS;
                _mu = DEFAULT_FRICTION;
            }
        }

        private float _e;
        private float _mu;
        private Vector3 _wp;
        private Vector3 _wv;

        /// <summary>_wp の位置の玉が面と重なっていたら押し戻す（_wp と _wv を書き換える）。</summary>
        private void ResolveOverlap()
        {
            Vector3 p = _wp;
            Vector3 v = _wv;
            float r = _r;
            int oc = Physics.OverlapSphereNonAlloc(p, r, _overlaps, _mask, QueryTriggerInteraction.Ignore);
            for (int k = 0; k < oc; k++)
            {
                Collider col = _overlaps[k];
                Transform ct = col.transform;
                Vector3 pd;
                float pdist;
                if (Physics.ComputePenetration(_col, p, Quaternion.identity, col, ct.position, ct.rotation, out pd, out pdist))
                {
                    // 部品が動いて押してきた場合は、部品の表面速度に合わせる
                    Vector3 vs = Vector3.zero;
                    PreciseMovingPart part = PartOf(col);
                    if (part != null) vs = part.GetPointVelocity(p - pd * r);
                    // 相手が凹メッシュだと、押し戻す距離として常に玉の半径が返ってくる（向きは正確）。
                    // 距離はレイで測り直す。レイが外れたとき（辺や角）は、返ってきた距離を小さく抑えて使う
                    float depth = pdist < 4f * SKIN ? pdist : 4f * SKIN;
                    RaycastHit rh;
                    if (Physics.Raycast(p, -pd, out rh, r * 1.5f, _mask, QueryTriggerInteraction.Ignore))
                    {
                        float dRay = r - rh.distance;
                        if (dRay > 0f && dRay <= pdist + SKIN) depth = dRay;
                        else if (dRay <= 0f) depth = 0f;
                    }
                    p += pd * (depth + SKIN);
                    float vn2 = Vector3.Dot(v - vs, pd);
                    if (vn2 < 0f) v -= pd * vn2;
                }
            }
            _wp = p;
            _wv = v;
        }

        /// <summary>steps サブステップ進める。計算の式は ZenmaiDo の BallPhysics と同じ（力で動く部品の部分を除く）。</summary>
        private void Simulate(int steps, float frameStartT)
        {
            float r = _r;
            float rc = _rc;
            float h = _h;
            float invR25 = 2.5f / r;
            Vector3 gDir = Physics.gravity;
            float gMag = gDir.magnitude;
            if (gMag > 1e-6f) gDir = gDir / gMag; else gDir = Vector3.down;
            Vector3 gh = Physics.gravity * h;
            Vector3 ah = _accel * h;
            RaycastHit hit;
            RaycastHit hit2;
            int nActive = _activeCount;

            // 刻みを合わせる部品は、まず前のコマの姿勢へ戻す（前のコマの終わりに玉と重なっていなかった姿勢）
            if (nActive > 0)
            {
                for (int i = 0; i < nActive; i++) _activeParts[i]._SetSubstepPose(0f);
                Physics.SyncTransforms();
            }

            // めり込みの解消。球キャストは開始時点で重なっている面を無視するので、
            // 動いた部品などで少しでも重なっていたら、計算の前に必ず押し戻す
            if (Physics.CheckSphere(_pos, rc, _mask, QueryTriggerInteraction.Ignore))
            {
                _wp = _pos;
                _wv = _vel;
                ResolveOverlap();
                _pos = _wp;
                _vel = _wv;
            }

            Vector3 p = _pos;
            Vector3 v = _vel;
            Vector3 w = _ang;
            int air = _air;
            bool sup = _sup;
            Vector3 supN = _supN;
            float frameSpan = _frameT - frameStartT;

            for (int s = 0; s < steps; s++)
            {
                if (nActive > 0)
                {
                    // 部品をこの刻みの終わりの姿勢へ進め、進んだ分だけ玉に重なっていたら押し戻す（1 コマ分を一度に押すより小さい）
                    float u = (float)(s + 1) / steps;
                    for (int i = 0; i < nActive; i++) _activeParts[i]._SetSubstepPose(u);
                    Physics.SyncTransforms();
                    if (Physics.CheckSphere(p, rc, _mask, QueryTriggerInteraction.Ignore))
                    {
                        _wp = p;
                        _wv = v;
                        ResolveOverlap();
                        p = _wp;
                        v = _wv;
                    }
                }
                v += gh + ah;
                float remain = h;
                bool rested = false;
                bool touched = false;
                bool impact = false;
                int airN = air;
                // 面に支えられている玉は、進む前にまず支えの面を真下（面の向き）へ探して接地を続ける（it = -1）
                for (int it = sup ? -1 : 0; it < 3; it++)
                {
                    float dist;
                    float castLen;
                    Vector3 dir;
                    if (it < 0)
                    {
                        // 面から離れる向きに動いている玉は引き戻さない
                        if (Vector3.Dot(v, supN) > 0f)
                        {
                            sup = false;
                            continue;
                        }
                        dir = -supN;
                        dist = 0f;
                        castLen = 2f * SKIN;
                    }
                    else
                    {
                        float spd = v.magnitude;
                        dist = spd * remain;
                        if (dist < 1e-9f) break;
                        dir = v / spd;
                        castLen = dist + SKIN;
                    }
                    if (!Physics.SphereCast(p, rc, dir, out hit, castLen, _mask, QueryTriggerInteraction.Ignore))
                    {
                        if (it < 0)
                        {
                            sup = false;
                            continue;
                        }
                        p += dir * dist;
                        break;
                    }

                    touched = true;
                    float hd = hit.distance;
                    Vector3 c = p + dir * hd;
                    Vector3 n = c - hit.point;
                    float nl = n.magnitude;
                    if (nl > 1e-7f) n = n / nl; else n = hit.normal;

                    // 面の向きの補正（わずかに曲がったメッシュで、球キャストが返す向きが数度ずれるため）
                    if (Physics.Raycast(c, -n, out hit2, r * 1.03f, _mask, QueryTriggerInteraction.Ignore))
                    {
                        Vector3 fn = hit2.normal;
                        if (Vector3.Dot(fn, n) > 0.985f) n = fn;
                    }

                    // 接触位置まで進め、面から必ず隙間ぶん離す
                    Vector3 pNew = c + n * SKIN;
                    if (Physics.CheckSphere(pNew, rc + SKIN * 0.9f, _mask, QueryTriggerInteraction.Ignore))
                    {
                        // 挟まれている（2 本の釘の間など）。通ってきた経路の上で、面の手前に止める
                        float an = -Vector3.Dot(dir, n);
                        if (an < 0.05f) an = 0.05f;
                        float tr = hd - SKIN / an;
                        if (tr < 0f) tr = 0f;
                        pNew = p + dir * tr;
                        hd = tr;
                    }
                    p = pNew;
                    if (it >= 0) remain = hd < dist ? remain * (1f - hd / dist) : 0f;

                    // 動く部品に当たったときは、部品の表面から見た速度で応答を計算する
                    Collider hc = hit.collider;
                    Vector3 surfV = Vector3.zero;
                    PreciseMovingPart part = PartOf(hc);
                    if (part != null)
                    {
                        surfV = part.GetPointVelocity(hit.point);
                        v -= surfV;
                    }

                    Vector3 u = v - Vector3.Cross(w, n) * r;
                    float vn = Vector3.Dot(v, n);
                    if (vn < 0f)
                    {
                        MaterialOf(hc);
                        float e = _e;
                        float mu = _mu;
                        // 面へ向かう速度のうち、隙間を落ちてくる間に重力が足した分を除いたもの
                        float ex = -vn + (airN + 1) * Vector3.Dot(gh, n);
                        if (ex < 0f) ex = 0f;
                        bool resting = ex < _restTh;
                        if (resting) e = 0f;
                        else impact = true;
                        float jn = -(1f + e) * vn;
                        Vector3 ut = u - n * vn;
                        float utm = ut.magnitude;
                        v += n * jn;
                        if (utm > 1e-6f)
                        {
                            // クーロン摩擦。滑りが止まる量（中実球は 2/7）を上限にする
                            float jt = mu * jn;
                            float stick = utm * 0.2857143f;
                            if (jt > stick) jt = stick;
                            Vector3 t = ut / utm;
                            v -= t * jt;
                            w += Vector3.Cross(n, t) * (jt * invR25);
                        }
                        if (resting)
                        {
                            rested = true;
                            if (-Vector3.Dot(n, gDir) > 0.3f)
                            {
                                sup = true;
                                supN = n;
                            }
                            // 曲がった面に沿って進むとき、浅い角度で面に入った分は削らずに進む速さへ戻す
                            float ke = 0.5f * v.sqrMagnitude + 0.2f * r * r * w.sqrMagnitude;
                            if (ex > 0f && ex * ex < 0.09f * v.sqrMagnitude && ke > 1e-12f)
                            {
                                float gain = Mathf.Sqrt(1f + 0.5f * ex * ex / ke);
                                v *= gain;
                                w *= gain;
                            }
                        }
                    }
                    v += surfV;
                    airN = 0;
                    if (it >= 0 && remain <= 0f) break;
                }

                // 面に触れたサブステップでは、その場で重なりを確かめて押し戻す
                if (touched && Physics.CheckSphere(p, rc, _mask, QueryTriggerInteraction.Ignore))
                {
                    _wp = p;
                    _wv = v;
                    ResolveOverlap();
                    p = _wp;
                    v = _wv;
                }

                // 転がり抵抗は接地したサブステップでかける。隙間を落ちていた間の分もまとめてかける
                if (rested)
                {
                    float vm = v.magnitude;
                    if (vm > 1e-5f)
                    {
                        float dec = ROLLING_RESISTANCE * gMag * h * (air + 1);
                        float f = vm > dec ? 1f - dec / vm : 0f;
                        v *= f;
                        w *= f;
                    }
                }
                if (touched) air = 0;
                else if (air < 4) air++;

                // 跳ね返った瞬間を記録に残す（補間で跳ね返りの角が丸まらないように）
                if (impact && syncEnabled && impactMinInterval > 0f)
                {
                    float ts = frameStartT + frameSpan * (s + 1) / steps;
                    if (ts - _lastForcedT >= impactMinInterval)
                    {
                        RecordSample(ts, p, true);
                        _lastForcedT = ts;
                    }
                }
            }

            // 刻みを合わせた部品を、今のコマの姿勢へ戻す（最後の刻みで同じ姿勢になっているが、丸めの差をなくす）
            if (nActive > 0)
            {
                for (int i = 0; i < nActive; i++) _activeParts[i]._RestorePose();
                Physics.SyncTransforms();
            }

            _pos = p;
            _vel = v;
            _ang = w;
            _air = air;
            _sup = sup;
            _supN = supN;
        }

        /// <summary>
        /// 玉同士の当たり（ZenmaiDo の BallPhysics と同じ簡易版：押し離す＋法線方向の反発）。
        /// 同じレイヤーにあって、この画面で計算している玉と当たる。番号の小さい方の玉がその組を解く。
        /// </summary>
        private void ResolveBallPairs()
        {
            int oc = Physics.OverlapSphereNonAlloc(_pos, _r * 2f, _overlaps, _ballMask, QueryTriggerInteraction.Collide);
            RaycastHit hit;
            for (int k = 0; k < oc; k++)
            {
                Collider c = _overlaps[k];
                if (c == _col) continue;
                PreciseBall other = c.GetComponent<PreciseBall>();
                if (other == null || other == this) continue;
                if (!other._IsSimulatingHere()) continue;
                // 番号の小さい方の玉がその組を解く。ただし相手がスリープ中なら、相手は計算しないのでこちらが解く
                if (other._GetUid() < _uid && !other._IsSleeping()) continue;
                Vector3 posI = _pos;
                Vector3 posJ = other._GetSimPos();
                Vector3 d = posJ - posI;
                float sq = d.sqrMagnitude;
                float d2 = 4f * _r * _r;
                if (sq >= d2 || sq < 1e-12f) continue;
                float len = Mathf.Sqrt(sq);
                Vector3 n = d / len;
                float half = (2f * _r - len) * 0.5f;
                // 押し離す先に面があるときは、その手前までしか動かさない
                float moveI = half;
                float moveJ = half;
                if (Physics.SphereCast(posI, _rc, -n, out hit, half + SKIN, _mask, QueryTriggerInteraction.Ignore))
                {
                    moveI = hit.distance - SKIN;
                    if (moveI < 0f) moveI = 0f;
                }
                if (Physics.SphereCast(posJ, _rc, n, out hit, half + SKIN, _mask, QueryTriggerInteraction.Ignore))
                {
                    moveJ = hit.distance - SKIN;
                    if (moveJ < 0f) moveJ = 0f;
                }
                Vector3 vi = _vel;
                Vector3 vj = other._GetSimVel();
                float rel = Vector3.Dot(vj - vi, n);
                if (rel < 0f)
                {
                    float jimp = -(1f + BALL_RESTITUTION) * rel * 0.5f;
                    vi -= n * jimp;
                    vj += n * jimp;
                }
                _pos = posI - n * moveI;
                _vel = vi;
                other._SetSimPair(posJ + n * moveJ, vj);
            }
        }

        #endregion

        #region Private Methods - 同期（記録と送信）

        private void ResetBuffer(int launchId)
        {
            _localLaunchId = launchId;
            for (int i = 0; i < BUF; i++) _bIdx[i] = -1;
            _highest = -1;
            _cursor = -1;
            _lastSentHighest = -1;
            _lastSendT = 0f;
        }

        private void RecordSample(float t, Vector3 p, bool impact)
        {
            if (_highest >= 0 && t <= _bT[_highest % BUF]) t = _bT[_highest % BUF] + 0.001f;
            int idx = _highest + 1;
            int slot = idx % BUF;
            _bT[slot] = t;
            _bP[slot] = p;
            _bImp[slot] = impact;
            _bIdx[slot] = idx;
            _highest = idx;
        }

        /// <summary>前回送ってから増えた記録と、その前の数個を送る（記録 1 個 8byte、計算はメソッドを呼ばずに書く）。</summary>
        private void Send(float t)
        {
            _lastSendT = t;
            bool final = _sEndTime >= 0f || !_sSpawned;
            if (_highest <= _lastSentHighest && !final && _sData.Length > 0) return;
            if (Networking.IsClogged && !final)
            {
                debugClogSkips++;
                return;
            }
            int from = _lastSentHighest + 1 - (windowOverlap > 0 ? windowOverlap : 0);
            if (from < _highest - MAX_WINDOW + 1) from = _highest - MAX_WINDOW + 1;
            if (from < 0) from = 0;
            if (from < _highest - BUF + 1) from = _highest - BUF + 1;
            // 前の記録からの時間は 15bit（約 32 秒）まで。それより空いた所があれば、その後の記録から送る
            for (int k = _highest; k > from; k--)
            {
                int ma = (int)(_bT[k % BUF] * 1000f + 0.5f);
                int mb = (int)(_bT[(k - 1) % BUF] * 1000f + 0.5f);
                if (ma - mb > MAX_DELTA_MS)
                {
                    from = k;
                    break;
                }
            }
            int count = _highest - from + 1;
            if (count < 0) count = 0;
            byte[] d = new byte[HEADER_BYTES + count * BYTES_PER_SAMPLE];

            // 先頭
            d[0] = (byte)((_sSpawned ? 1 : 0) | (_sEndTime >= 0f ? 2 : 0) | (_settled ? 4 : 0));
            WriteInt(d, 1, _sLaunchId);
            WriteInt(d, 5, from);
            int endMs = _sEndTime >= 0f ? (int)(_sEndTime * 1000f + 0.5f) : 0;
            if (endMs > 0xFFFFFF) endMs = 0xFFFFFF;
            d[9] = (byte)(endMs & 0xFF);
            d[10] = (byte)((endMs >> 8) & 0xFF);
            d[11] = (byte)((endMs >> 16) & 0xFF);
            int cm = (int)(_sRange * 100f + 0.5f);
            if (cm < 1) cm = 1;
            if (cm > 65535) cm = 65535;
            d[12] = (byte)(cm & 0xFF);
            d[13] = (byte)((cm >> 8) & 0xFF);

            // 記録
            float inv = 32767f / _sRange;
            int prevMs = 0;
            for (int i = 0; i < count; i++)
            {
                int slot = (from + i) % BUF;
                int o = HEADER_BYTES + i * BYTES_PER_SAMPLE;
                int ms = (int)(_bT[slot] * 1000f + 0.5f);
                if (ms < 0) ms = 0;
                if (ms > 0xFFFFFF) ms = 0xFFFFFF;
                int dl = 0;
                if (i == 0)
                {
                    d[14] = (byte)(ms & 0xFF);
                    d[15] = (byte)((ms >> 8) & 0xFF);
                    d[16] = (byte)((ms >> 16) & 0xFF);
                }
                else
                {
                    dl = ms - prevMs;
                    if (dl < 0) dl = 0;
                    if (dl > MAX_DELTA_MS) dl = MAX_DELTA_MS;
                }
                prevMs = ms;
                if (_bImp[slot]) dl |= 0x8000;
                d[o] = (byte)(dl & 0xFF);
                d[o + 1] = (byte)((dl >> 8) & 0xFF);
                Vector3 dp = _bP[slot] - _sOrigin;
                int qx = Mathf.RoundToInt(Mathf.Clamp(dp.x * inv, -32767f, 32767f));
                int qy = Mathf.RoundToInt(Mathf.Clamp(dp.y * inv, -32767f, 32767f));
                int qz = Mathf.RoundToInt(Mathf.Clamp(dp.z * inv, -32767f, 32767f));
                if (qx < 0) qx += 65536;
                if (qy < 0) qy += 65536;
                if (qz < 0) qz += 65536;
                d[o + 2] = (byte)(qx & 0xFF);
                d[o + 3] = (byte)((qx >> 8) & 0xFF);
                d[o + 4] = (byte)(qy & 0xFF);
                d[o + 5] = (byte)((qy >> 8) & 0xFF);
                d[o + 6] = (byte)(qz & 0xFF);
                d[o + 7] = (byte)((qz >> 8) & 0xFF);
            }
            _sData = d;
            _sendCount++;
            // 送る量の見積もり（データ＋出した時刻 8byte＋出した位置 12byte）
            debugEstBytes += d.Length + 20;
            _lastSentHighest = _highest;
            debugSentSamples += count;
            if (debugMirrorOf == null) RequestSerialization();
        }

        private void WriteInt(byte[] b, int o, int v)
        {
            b[o] = (byte)(v & 0xFF);
            b[o + 1] = (byte)((v >> 8) & 0xFF);
            b[o + 2] = (byte)((v >> 16) & 0xFF);
            b[o + 3] = (byte)((v >> 24) & 0xFF);
        }

        private int ReadInt(byte[] b, int o)
        {
            return b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);
        }

        /// <summary>オーナーになった最初のフレーム：最後に受け取った位置（と、その前の記録から求めた速度）から計算を続ける。</summary>
        private void TakeOverFromBuffer()
        {
            if (!_sSpawned || _sEndTime >= 0f || _highest < 0)
            {
                _spawned = false;
                return;
            }
            int slot = _highest % BUF;
            _pos = _bP[slot];
            _vel = Vector3.zero;
            if (Holds(_highest - 1))
            {
                int ps = (_highest - 1) % BUF;
                float span = _bT[slot] - _bT[ps];
                if (span > 1e-4f && span < TANGENT_MAX_GAP) _vel = (_bP[slot] - _bP[ps]) / span;
            }
            _ang = Vector3.zero;
            // 前のオーナーの画面でスリープしていても、引き継いだ画面ではいったん起きた状態から計算する（止まっていれば、またスリープする）
            _settled = false;
            _settleTimer = 0f;
            _origin = _sOrigin;
            _frameT = _bT[slot];
            _life = _frameT;
            _nextSampleT = _frameT;
            _lastSentHighest = _highest;
            _lastSendT = _frameT;
            _spawned = true;
            _lastWritten = transform.position;
            if (LiveDisplay())
            {
                transform.position = _pos;
                _lastWritten = _pos;
                SetVisible(true);
            }
            Logger.Debug(name + "：オーナーを引き継いで計算を続けます", "PreciseBall");
        }

        #endregion

        #region Private Methods - 同期（受信と再生）

        /// <summary>受け取ったデータを記録に入れる（計算はメソッドを呼ばずに書く。Udon はメソッドの呼び出しが遅いため）。</summary>
        private void ReceiveData(double launchTime, Vector3 origin, byte[] win)
        {
            if (win == null || win.Length < HEADER_BYTES) return;
            double t0 = Time.realtimeSinceStartupAsDouble;
            int launchId = win[1] | (win[2] << 8) | (win[3] << 16) | (win[4] << 24);
            if (launchId != _localLaunchId) ResetBuffer(launchId);
            _sLaunchId = launchId;
            _sLaunchTime = launchTime;
            _sOrigin = origin;
            _sSpawned = (win[0] & 1) != 0;
            _sEndTime = (win[0] & 2) != 0 ? (win[9] | (win[10] << 8) | (win[11] << 16)) * 0.001f : -1f;
            _rSettled = (win[0] & 4) != 0;
            int winStart = win[5] | (win[6] << 8) | (win[7] << 16) | (win[8] << 24);
            float range = (win[12] | (win[13] << 8)) * 0.01f;
            _sRange = range;
            float scale = range / 32767f;
            int ms = win[14] | (win[15] << 8) | (win[16] << 16);
            int count = (win.Length - HEADER_BYTES) / BYTES_PER_SAMPLE;
            for (int i = 0; i < count; i++)
            {
                int o = HEADER_BYTES + i * BYTES_PER_SAMPLE;
                int dl = win[o] | (win[o + 1] << 8);
                bool imp = (dl & 0x8000) != 0;
                if (i > 0) ms += dl & 0x7FFF;
                int idx = winStart + i;
                if (idx < 0 || idx <= _highest - BUF) continue;
                int qx = win[o + 2] | (win[o + 3] << 8);
                int qy = win[o + 4] | (win[o + 5] << 8);
                int qz = win[o + 6] | (win[o + 7] << 8);
                if (qx >= 32768) qx -= 65536;
                if (qy >= 32768) qy -= 65536;
                if (qz >= 32768) qz -= 65536;
                int slot = idx % BUF;
                _bT[slot] = ms * 0.001f;
                _bP[slot] = new Vector3(origin.x + qx * scale, origin.y + qy * scale, origin.z + qz * scale);
                _bImp[slot] = imp;
                _bIdx[slot] = idx;
                if (idx > _highest) _highest = idx;
            }
            _playbackActive = true;
            debugRecvPackets++;
            debugDecodeMs += (float)((Time.realtimeSinceStartupAsDouble - t0) * 1000.0);
        }

        private bool _rSettled;

        /// <summary>再生時刻の位置へ表示を置く（受け取る側と、遅れて見るオーナー）。</summary>
        private void PlaybackDisplay(float dt)
        {
            if (_highest < 0 || _localLaunchId == 0)
            {
                SetVisible(false);
                return;
            }
            float tp = (float)(Networking.GetServerTimeInSeconds() - _sLaunchTime) - playbackDelay;
            bool ended = _sEndTime >= 0f && tp >= _sEndTime;
            if (tp < 0f || ended || (!_sSpawned && _sEndTime < 0f))
            {
                SetVisible(false);
                // 再生が終わった玉は、次に受け取るか出すまで毎フレームの処理を省く
                if (tp >= 0f) _playbackActive = false;
                return;
            }
            _cursor = SampleTrack(tp);
            if (_cursor < 0)
            {
                SetVisible(false);
                return;
            }
            if (_starved) debugStarvedFrames++;
            // 回転は送らないので、速度の向きと重力から転がる向きを計算して回す
            float spd = _outVel.magnitude;
            if (spd > 1e-4f && _r > 0f)
            {
                Vector3 axis = Vector3.Cross(-Physics.gravity, _outVel);
                float am = axis.magnitude;
                if (am > 1e-6f) transform.rotation = Quaternion.AngleAxis(spd / _r * dt * Mathf.Rad2Deg, axis / am) * transform.rotation;
            }
            transform.position = _outPos;
            _lastWritten = _outPos;
            SetVisible(true);
            // スリープの見た目：止まった印があり、再生が最後の記録（止まった位置）まで来たとき
            bool settledFlag = SimulatesHere() ? _settled : _rSettled;
            ApplySleepLook(settledFlag && _cursor == _highest && tp >= _bT[_highest % BUF]);
            if (debugMirrorOf != null) DebugMeasure(tp);
        }

        /// <summary>再生時刻 tp の位置・速度を _outPos / _outVel に求め、カーソル（記録の番号）を返す。</summary>
        private int SampleTrack(float tp)
        {
            _starved = false;
            int cursor = _cursor;
            if (!Holds(cursor) || cursor > _highest || _bT[cursor % BUF] > tp)
            {
                cursor = NextHeld(Mathf.Max(-1, _highest - BUF));
                if (cursor < 0) return cursor;
            }
            int next = NextHeld(cursor);
            while (next >= 0 && _bT[next % BUF] <= tp)
            {
                cursor = next;
                next = NextHeld(cursor);
            }
            int i0 = cursor % BUF;
            if (next < 0 || tp < _bT[i0])
            {
                // 次の記録がまだ届いていない（止まっている玉は送らないので、そのまま止めておく）
                _starved = _sEndTime < 0f && (tp - _bT[i0]) > 0.05f && !(_rSettled && cursor == _highest);
                _outPos = _bP[i0];
                _outVel = Vector3.zero;
                return cursor;
            }
            // 記録の間を、前後の記録から求めた向き（速度）を使った 3 次の曲線でつなぐ。
            // 跳ね返った瞬間の記録では、その前後で曲線を折り曲げる（角が丸まらないように）
            int i1 = next % BUF;
            Vector3 p0 = _bP[i0];
            Vector3 p1 = _bP[i1];
            float t0 = _bT[i0];
            float t1 = _bT[i1];
            float span = t1 - t0;
            Vector3 chord = span > 1e-5f ? (p1 - p0) / span : Vector3.zero;
            Vector3 m0 = chord;
            Vector3 m1 = chord;
            if (!_bImp[i0] && span < TANGENT_MAX_GAP)
            {
                int prev = PrevHeld(cursor);
                if (prev >= 0)
                {
                    int ps = prev % BUF;
                    float tw = t1 - _bT[ps];
                    if (t0 - _bT[ps] < TANGENT_MAX_GAP && tw > 1e-5f) m0 = (p1 - _bP[ps]) / tw;
                }
            }
            if (!_bImp[i1] && span < TANGENT_MAX_GAP)
            {
                int nn = NextHeld(next);
                if (nn >= 0)
                {
                    int ns = nn % BUF;
                    float tw = _bT[ns] - t0;
                    if (_bT[ns] - t1 < TANGENT_MAX_GAP && tw > 1e-5f) m1 = (_bP[ns] - p0) / tw;
                }
            }
            float u = span > 0f ? Mathf.Clamp01((tp - t0) / span) : 1f;
            if (interpolationMode == INTERP_NONE)
            {
                _outPos = p0;
                _outVel = chord;
                return cursor;
            }
            if (interpolationMode == INTERP_LINEAR)
            {
                _outPos = p0 + (p1 - p0) * u;
                _outVel = chord;
                return cursor;
            }
            float u2 = u * u;
            float u3 = u2 * u;
            float h00 = 2f * u3 - 3f * u2 + 1f;
            float h10 = u3 - 2f * u2 + u;
            float h01 = -2f * u3 + 3f * u2;
            float h11 = u3 - u2;
            _outPos = h00 * p0 + h10 * span * m0 + h01 * p1 + h11 * span * m1;
            _outVel = m0 + (m1 - m0) * u;
            return cursor;
        }

        private int PrevHeld(int from)
        {
            int stop = Mathf.Max(0, _highest - BUF + 1);
            for (int n = from - 1; n >= stop; n--) if (Holds(n)) return n;
            return -1;
        }

        private bool Holds(int n)
        {
            return n >= 0 && _bIdx[n % BUF] == n;
        }

        private int NextHeld(int from)
        {
            int start = Mathf.Max(from + 1, _highest - BUF + 1);
            for (int n = start; n <= _highest; n++)
            {
                if (Holds(n)) return n;
            }
            return -1;
        }

        #endregion

        #region Private Methods - 疑似リモート（開発用）

        /// <summary>debugMirrorOf の玉が送ったデータを、疑似的な遅れを付けて受け取る。</summary>
        private void DebugDeliver()
        {
            if (_qArrive == null)
            {
                _qArrive = new float[DEBUG_QUEUE];
                _qLaunchTime = new double[DEBUG_QUEUE];
                _qOrigin = new Vector3[DEBUG_QUEUE];
                _qData = new byte[DEBUG_QUEUE][];
                _mirrorSeenPackets = debugMirrorOf._GetSendSerial();
            }
            float now = Time.time;
            // 元の玉が送ったら、その内容を積む
            int serial = debugMirrorOf._GetSendSerial();
            if (serial != _mirrorSeenPackets && _qLen < DEBUG_QUEUE)
            {
                _mirrorSeenPackets = serial;
                int slot = (_qHead + _qLen) % DEBUG_QUEUE;
                _qArrive[slot] = now + debugLatency;
                _qLaunchTime[slot] = debugMirrorOf._GetSyncLaunchTime();
                _qOrigin[slot] = debugMirrorOf._GetSyncOrigin();
                byte[] src = debugMirrorOf._GetSyncData();
                byte[] cp = new byte[src.Length];
                for (int i = 0; i < src.Length; i++) cp[i] = src[i];
                _qData[slot] = cp;
                _qLen++;
            }
            while (_qLen > 0 && _qArrive[_qHead] <= now)
            {
                int s = _qHead;
                ReceiveData(_qLaunchTime[s], _qOrigin[s], _qData[s]);
                _qHead = (_qHead + 1) % DEBUG_QUEUE;
                _qLen--;
            }
        }

        /// <summary>
        /// 疑似リモートのずれ：再生した位置と、元の玉の計算そのものの位置（同じ時刻）との差。
        /// 元の玉の debugKeepTruth がオンのときだけ測る。
        /// </summary>
        private void DebugMeasure(float tp)
        {
            if (debugMirrorOf == null) return;
            if (debugMirrorOf._GetLaunchIdForTruth() != _localLaunchId) return;
            if (!debugMirrorOf._GetTruthAt(tp)) return;
            Vector3 truth = debugMirrorOf._truthOut;
            float err = Vector3.Distance(_outPos, truth);
            if (err > debugErrMax)
            {
                debugErrMax = err;
                debugErrMaxTime = Time.time;
                debugErrMaxInfo = "再生 " + _outPos.ToString("F3") + " / 計算 " + truth.ToString("F3") + " 回 " + _localLaunchId
                    + " 再生時刻 " + tp.ToString("F3") + " 記録 " + _highest + " 終わり " + _sEndTime.ToString("F3");
            }
            if (err > 0.005f) debugErrBig++;
            debugErrSum += err;
            debugErrFrames++;
        }

        public bool _IsVisibleForDebug() { return _visible; }
        public int _GetSyncLaunchIdForDebug() { return _sLaunchId; }

        #endregion
    }
}
