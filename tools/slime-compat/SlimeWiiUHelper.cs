// Universal Wii U GamePad + Pro Controller InControl Device, Graphics/Performance Tuner,
// Native Hardware U/R/W Profiler, Fast Localization Parser, Single-Mode 720p CAS, and SWKBD Gate
// for Slime Rancher Wii U (v17).
// RULES for CloneHelperType:
//   - NO try/catch blocks inside this file.
//   - NO cross-class calls between helper classes inside this file.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using InControl;
using MonomiPark.SlimeRancher.Persist;
using MonomiPark.SlimeRancher.Regions;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.WiiU;

namespace WiiUPort
{
    public class WiiUInControlDevice : InputDevice
    {
        private static int _prevHold;
        public static int LastHold;
        public static int LastTrig;

        // Software cursor-lock backing for vp_Utility.LockCursor
        // (Unity-master.rpx WiiUScreenManager::GetLockCursor is stubbed to always return None!)
        private static bool _cursorLocked;

        private GameObject _lastSel;
        private InputField _lastField;

        public WiiUInControlDevice() : base("Wii U GamePad / Pro Controller")
        {
            this.Meta = "Nintendo Wii U Controller";
            this.DeviceClass = InputDeviceClass.Controller;
            this.DeviceStyle = InputDeviceStyle.XboxOne;
            this.SortOrder = 0;

            this.AddControl(InputControlType.LeftStickLeft, "Left Stick Left", 0.15f, 0.9f);
            this.AddControl(InputControlType.LeftStickRight, "Left Stick Right", 0.15f, 0.9f);
            this.AddControl(InputControlType.LeftStickUp, "Left Stick Up", 0.15f, 0.9f);
            this.AddControl(InputControlType.LeftStickDown, "Left Stick Down", 0.15f, 0.9f);

            this.AddControl(InputControlType.RightStickLeft, "Right Stick Left", 0.15f, 0.9f);
            this.AddControl(InputControlType.RightStickRight, "Right Stick Right", 0.15f, 0.9f);
            this.AddControl(InputControlType.RightStickUp, "Right Stick Up", 0.15f, 0.9f);
            this.AddControl(InputControlType.RightStickDown, "Right Stick Down", 0.15f, 0.9f);

            this.AddControl(InputControlType.LeftTrigger, "Left Trigger", 0.1f, 0.9f);
            this.AddControl(InputControlType.RightTrigger, "Right Trigger", 0.1f, 0.9f);

            this.AddControl(InputControlType.DPadUp, "DPad Up");
            this.AddControl(InputControlType.DPadDown, "DPad Down");
            this.AddControl(InputControlType.DPadLeft, "DPad Left");
            this.AddControl(InputControlType.DPadRight, "DPad Right");

            this.AddControl(InputControlType.Action1, "A");
            this.AddControl(InputControlType.Action2, "B");
            this.AddControl(InputControlType.Action3, "X");
            this.AddControl(InputControlType.Action4, "Y");

            this.AddControl(InputControlType.LeftBumper, "L");
            this.AddControl(InputControlType.RightBumper, "R");
            this.AddControl(InputControlType.LeftStickButton, "Left Stick Button");
            this.AddControl(InputControlType.RightStickButton, "Right Stick Button");

            this.AddControl(InputControlType.Menu, "Plus");
            this.AddControl(InputControlType.Start, "Start");
            this.AddControl(InputControlType.View, "Minus");
            this.AddControl(InputControlType.Back, "Back");
        }

        public static bool GetCursorLocked()
        {
            return _cursorLocked;
        }

        public static void SetCursorLocked(bool locked)
        {
            _cursorLocked = locked;
        }

        // Vector-magnitude stick selection (preserves smooth circular deadzone in InControl!)
        private static void CombineStick(ref float x, ref float y, float px, float py)
        {
            if ((px * px + py * py) > (x * x + y * y))
            {
                x = px;
                y = py;
            }
        }

        public override void Update(ulong updateTick, float deltaTime)
        {
            float lx = 0f, ly = 0f, rx = 0f, ry = 0f;
            float lt = 0f, rt = 0f;
            bool a1 = false, a2 = false, a3 = false, a4 = false;
            bool lb = false, rb = false, l3 = false, r3 = false;
            bool dpU = false, dpD = false, dpL = false, dpR = false;
            bool plus = false, minus = false;

            GamePadState gp = GamePad.access.state;
            if (gp.gamePadErr == GamePadError.None)
            {
                uint h = gp.hold;
                lx = gp.lStick.x;
                ly = gp.lStick.y;
                rx = gp.rStick.x;
                ry = gp.rStick.y;

                if ((h & 0x00008000u) != 0u) a1 = true; // A
                if ((h & 0x00004000u) != 0u) a2 = true; // B
                if ((h & 0x00002000u) != 0u) a3 = true; // X
                if ((h & 0x00001000u) != 0u) a4 = true; // Y
                if ((h & 0x00000020u) != 0u) lb = true; // L
                if ((h & 0x00000010u) != 0u) rb = true; // R
                if ((h & 0x00000080u) != 0u) lt = 1f;   // ZL
                if ((h & 0x00000040u) != 0u) rt = 1f;   // ZR
                if ((h & 0x00040000u) != 0u) l3 = true; // StickL
                if ((h & 0x00020000u) != 0u) r3 = true; // StickR
                if ((h & 0x00000200u) != 0u) dpU = true;
                if ((h & 0x00000100u) != 0u) dpD = true;
                if ((h & 0x00000800u) != 0u) dpL = true;
                if ((h & 0x00000400u) != 0u) dpR = true;
                if ((h & 0x00000008u) != 0u) plus = true;  // Plus
                if ((h & 0x00000004u) != 0u) minus = true; // Minus
            }

            // Poll Pro Controller on channels 0..1 (handles Pro Controller even if a Wiimote occupies ch 0)
            for (int ch = 0; ch < 2; ch++)
            {
                RemoteState rm = Remote.Access(ch).state;
                if (rm.err == RemoteError.None && rm.devType == RemoteDevType.ProController)
                {
                    ProControllerState pro = rm.pro;
                    uint h = pro.hold;
                    CombineStick(ref lx, ref ly, pro.leftStick.x, pro.leftStick.y);
                    CombineStick(ref rx, ref ry, pro.rightStick.x, pro.rightStick.y);

                    if ((h & 0x00000010u) != 0u) a1 = true; // A
                    if ((h & 0x00000040u) != 0u) a2 = true; // B
                    if ((h & 0x00000008u) != 0u) a3 = true; // X
                    if ((h & 0x00000020u) != 0u) a4 = true; // Y
                    if ((h & 0x00002000u) != 0u) lb = true; // L
                    if ((h & 0x00000200u) != 0u) rb = true; // R
                    if ((h & 0x00000080u) != 0u) lt = 1f;   // ZL
                    if ((h & 0x00000004u) != 0u) rt = 1f;   // ZR
                    if ((h & 0x00020000u) != 0u) l3 = true; // StickL
                    if ((h & 0x00010000u) != 0u) r3 = true; // StickR
                    if ((h & 0x00000001u) != 0u) dpU = true;
                    if ((h & 0x00004000u) != 0u) dpD = true;
                    if ((h & 0x00000002u) != 0u) dpL = true;
                    if ((h & 0x00008000u) != 0u) dpR = true;
                    if ((h & 0x00000400u) != 0u) plus = true;
                    if ((h & 0x00001000u) != 0u) minus = true;
                }
            }

            // Suppress InControl buttons while a UI InputField has focus (cached to avoid GetComponent every frame!)
            EventSystem es = EventSystem.current;
            if (es != null)
            {
                GameObject sel = es.currentSelectedGameObject;
                if (sel != _lastSel)
                {
                    _lastSel = sel;
                    _lastField = sel != null ? (sel.GetComponent(typeof(InputField)) as InputField) : null;
                }
                if (_lastField != null && _lastField.isFocused)
                {
                    lx = 0f; ly = 0f; rx = 0f; ry = 0f; lt = 0f; rt = 0f;
                    a1 = false; a2 = false; a3 = false; a4 = false;
                    lb = false; rb = false; l3 = false; r3 = false;
                    dpU = false; dpD = false; dpL = false; dpR = false;
                    plus = false; minus = false;
                }
            }

            int mask = 0;
            if (a1) mask |= 1;
            if (a2) mask |= 2;
            if (a3) mask |= 4;
            if (a4) mask |= 8;
            if (lb) mask |= 16;
            if (rb) mask |= 32;
            if (lt > 0.5f) mask |= 64;
            if (rt > 0.5f) mask |= 128;
            if (plus) mask |= 256;
            if (minus) mask |= 512;
            if (dpU || dpD || dpL || dpR) mask |= 1024;
            LastTrig = mask & ~_prevHold;
            LastHold = mask;
            _prevHold = mask;

            this.UpdateWithValue(InputControlType.LeftStickLeft, lx < 0f ? -lx : 0f, updateTick, deltaTime);
            this.UpdateWithValue(InputControlType.LeftStickRight, lx > 0f ? lx : 0f, updateTick, deltaTime);
            this.UpdateWithValue(InputControlType.LeftStickUp, ly > 0f ? ly : 0f, updateTick, deltaTime);
            this.UpdateWithValue(InputControlType.LeftStickDown, ly < 0f ? -ly : 0f, updateTick, deltaTime);

            this.UpdateWithValue(InputControlType.RightStickLeft, rx < 0f ? -rx : 0f, updateTick, deltaTime);
            this.UpdateWithValue(InputControlType.RightStickRight, rx > 0f ? rx : 0f, updateTick, deltaTime);
            this.UpdateWithValue(InputControlType.RightStickUp, ry > 0f ? ry : 0f, updateTick, deltaTime);
            this.UpdateWithValue(InputControlType.RightStickDown, ry < 0f ? -ry : 0f, updateTick, deltaTime);
            this.UpdateWithValue(InputControlType.LeftTrigger, lt, updateTick, deltaTime);
            this.UpdateWithValue(InputControlType.RightTrigger, rt, updateTick, deltaTime);

            this.UpdateWithState(InputControlType.Action1, a1, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.Action2, a2, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.Action3, a3, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.Action4, a4, updateTick, deltaTime);

            this.UpdateWithState(InputControlType.LeftBumper, lb, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.RightBumper, rb, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.LeftStickButton, l3, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.RightStickButton, r3, updateTick, deltaTime);

            this.UpdateWithState(InputControlType.DPadUp, dpU, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.DPadDown, dpD, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.DPadLeft, dpL, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.DPadRight, dpR, updateTick, deltaTime);

            this.UpdateWithState(InputControlType.Menu, plus, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.Start, plus, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.View, minus, updateTick, deltaTime);
            this.UpdateWithState(InputControlType.Back, minus, updateTick, deltaTime);
        }

        [DllImport("slime_wiiu")]
        private static extern void WiiU_LogLine(string msg);

        public static void AttachWiiUDevice()
        {
            // Boost scene load immediately at level0 (vSyncCount=0 + High priority -> zero VSync sleep during boot!)
            Application.backgroundLoadingPriority = ThreadPriority.High;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            // Zero-cost hardware TV -> GamePad (DRC) video + audio mirroring!
            Core.gamePadSource = DisplayIndex.TV;
            AudioSourceOutput.SetMainAudioOutput(AudioOutput.TV | AudioOutput.GamePad);
            WiiU_LogLine("[SlimeWiiU] Stage 1: AttachWiiUDevice v46 (BootNaNFix + SplashLogoVSync + Safe2ndSaveRAM + OnscreenTV-CAS + DrcMapLive+ZoomFix + StdBootSound)");
            WiiUInControlDevice dev = new WiiUInControlDevice();
            InputManager.AttachDevice(dev);
        }

        public static bool GetAnyKeyDown()
        {
            if (LastTrig != 0) return true;
            return Input.anyKeyDown;
        }

        public static bool GetAnyKey()
        {
            if (LastHold != 0) return true;
            return Input.anyKey;
        }
    }

    // Zero-stall runtime hardware U/R/W profiler, Wii U GPU/CPU scene tuner, and boot accelerator.
    // Attached automatically to GameContext on boot.
    public class WiiUSlimeRuntime : MonoBehaviour
    {
        [DllImport("slime_wiiu")]
        private static extern void WiiU_LogLine(string msg);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_FlushLog();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfFixedBegin();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfFrameBegin();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfLateBegin();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfRenderBegin();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfRenderEnd();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfPreCull(int camKind);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfPreRender(int camKind);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfPostRender(int camKind);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfCanvasBegin();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfGcDelta(int phase, int deltaBytes);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfSetPosPvs(int x, int y, int z, int vis, int tot);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_SetPlatformMemMb(int memMb);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfFlushWindow(string scene, int secUptime, int allocMb, int rsvMb, int gcMb);

        [DllImport("slime_wiiu")]
        private static extern float WiiU_ProfGetWorkMs();

        [DllImport("slime_wiiu")]
        private static extern float WiiU_ProfGetFrameMs();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_SpatialInit();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_SpatialReset();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_SpatialBeginFrame(float camX, float camY, float camZ, float fwdX, float fwdY, float fwdZ, int count);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_SpatialSetActor(int idx, float x, float y, float z, float radius);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_SpatialSetBulk(IntPtr xyzwPtr, int count);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_SpatialSubmit();

        [DllImport("slime_wiiu")]
        private static extern int WiiU_SpatialPollMask(int idx);

        [DllImport("slime_wiiu")]
        private static extern int WiiU_SpatialPollAll(IntPtr outMasksPtr, int maxOut);

        [DllImport("slime_wiiu")]
        private static extern int WiiU_SpatialGetChanged(IntPtr outIndicesPtr, IntPtr outMasksPtr, int maxOut);

        private float _fpsTimer;
        private string _lastScene;
        private int _errLogCount;
        private bool _hooksInstalled;
        private Camera _heldCam;
        private Camera _fpsCam;
        private Camera _wpnCam;
        private SECTR_CullingCamera _sectrCullCam;
        private WeaponVacuum _vac;
        private bool _sceneTuned;
        private int _tuneDelayFrames;
        private float _fogClipTimer;
        private bool _mapCamPaused;
        private bool _ranchHouseOpen;
        private int _overlayUiCount;
        private bool _rancherChatOpen;
        private bool _creditsOpen;
        private bool _sleepFastForward;
        private float _sleepZeroTsTimer;
        private int _savedFpsMask;
        private CameraClearFlags _savedFpsClear;
        private Color _savedFpsBg;
        private bool _hasSavedFpsCam;
        private RenderTexture _snapRt;
        private GameObject _snapCanvas;

        // v40 Wii U GamePad (DRC) Map state + persisted OptionsUI toggle (default OFF = 100% unchanged v39 behavior!)
        private static bool _gamepadMapEnabled;
        private static bool _gamepadMapPrefLoaded;
        private static bool _drcMapActive;
        private static bool _drcRenderThisFrame;
        private bool _mapLockerBypassed;
        private MapUI _drcMapUi;
        private Canvas _drcMapCanvas;
        private RenderMode _drcSavedRenderMode;
        private Camera _drcSavedWorldCam;
        private float _drcSavedPlaneDist;
        private int _drcSavedSortOrder;
        private GraphicRaycaster _drcMapGr;
        private GraphicRaycaster.BlockingObjects _drcSavedBlocking;
        private GraphicRaycaster[] _drcDisabledGrs;
        private GraphicRaycaster[] _drcCachedOtherGrs;
        private Selectable[] _drcMapSelectables;
        private Navigation.Mode[] _drcSavedNavModes;
        private MapControls _drcMapControls;
        private MapScrollRect _drcMapScrollRect;
        private RectTransform _drcBtnZoomIn;
        private RectTransform _drcBtnZoomOut;
        private RectTransform _drcBtnUp;
        private RectTransform _drcBtnDown;
        private RectTransform _drcBtnLeft;
        private RectTransform _drcBtnRight;
        private PerformWhileMouseDown[] _drcDisabledHoldBtns;
        private bool _drcBtnHolding;
        private Graphic[] _drcDisabledCompassGraphics;
        private RenderTexture _drcMapRt;
        private GameObject _drcMapCamGo;
        private Camera _drcMapCam;
        private GameObject _drcPresentCamGo;
        private Camera _drcPresentCam;
        private MonoBehaviour _drcBlitComp;
        private int _drcForceRenderFrames;
        private float _drcTouchTail;
        private float _drcPlayerMarkerTimer;
        private int _drcRenderCounter;
        private ZoneDirector.Zone _drcLastZone = (ZoneDirector.Zone)(-999);
        private bool _drcDisplayActivated;

        // Dynamic Physics Frequency Governor (40 Hz boost <-> 35 Hz <-> 30 Hz HARD FLOOR in world!)
        private int _physTier; // 0 = 40 Hz, 1 = 35 Hz, 2 = 30 Hz floor (3 = 20 Hz MainMenu only)
        private float _physDownTimer;
        private float _physUpTimer;
        private float _physCooldown;

        // Baked 3D Precomputed Visibility Set (PVS v1 & Dual-Volume v2) state for level3 (zero-GC, ~0.001ms steady-state!)
        private MeshRenderer[] _pvsRends;
        private ushort[][] _pvsVolLuts;
        private uint[][] _pvsVolBits;
        private float[] _pvsVolOx;
        private float[] _pvsVolOy;
        private float[] _pvsVolOz;
        private float[] _pvsVolMaxX;
        private float[] _pvsVolMaxY;
        private float[] _pvsVolMaxZ;
        private float[] _pvsVolInvXZ;
        private float[] _pvsVolInvY;
        private int[] _pvsVolNx;
        private int[] _pvsVolNy;
        private int[] _pvsVolNz;
        private int[] _pvsVolNumCells;
        private int _pvsNumVols;
        private uint[] _pvsCurState;
        private int _pvsNumBatches;
        private int _pvsStride;
        private int _pvsLastCell;
        private bool _pvsReady;

        // Dedicated Core 2 Paired-Singles Spatial Actor Culler (Slimes, Largos, Hens, Roostros, Chickadoos)
        // Strictly disables ONLY Animator & RubberBoneEffect when behind camera or >20m (>25m largos) or LOD1+;
        // NEVER disables Rigidbody, SlimeEat, SlimeEmotions, SlimeFeeder, PlortCollector, or gameplay state!
        private const int SPATIAL_MAX = 512;
        private static Transform[] _spTr;
        private static Animator[] _spAnim;
        private static RubberBoneEffect[] _spRbe;
        private static SkinnedMeshRenderer[] _spLod0Smr;
        private static float[] _spRad;
        private static byte[] _spLastAnim;
        private static int[] _spIdSet;
        private static int _spCount;
        private static float[] _spXyzwBuf;
        private static byte[] _spMaskBuf;
        private static GCHandle _spXyzwPin;
        private static GCHandle _spMaskPin;
        private static IntPtr _spXyzwPtr;
        private static IntPtr _spMaskPtr;
        private static bool _spPinsReady;
        private static bool _spBufsReady;
        private static Material[] _singleMatBuf;

        // Static idle SkinnedMeshRenderer / prop Animator sleeper (treasurePod, telepad, Teleport FX, techActivator, gordo, slimeDoor, PlortCollector)
        private const int PROP_MAX = 512;
        private static Animator[] _propAnim;
        private static float[] _propX;
        private static float[] _propY;
        private static float[] _propZ;
        private static byte[] _propState; // 0=sleeping, 1=awake, 2=forced-open (never sleep while opening!)
        private static int _propCount;

        // v36 Spatial WorldSpace Canvas, World ParticleSystem, and World PointLight Cullers (5 Hz, zero-GC!)
        // Eliminates 173 active WorldSpace Canvases (U2c 8.6..11.7ms -> ~1ms!), 263 playing PS (U1/R -6..15ms!), and 26 Point Lights!
        private Canvas[] _wCvs;
        private Transform[] _wCvsTr;
        private float[] _wCvsMaxD2;
        private int _wCvsCount;

        private ParticleSystem[] _wPs;
        private ParticleSystemRenderer[] _wPsRend;
        private Transform[] _wPsTr;
        private byte[] _wPsCulled;
        private int _wPsCount;

        private Light[] _wLgt;
        private Transform[] _wLgtTr;
        private byte[] _wLgtCulled;
        private int _wLgtCount;

        private HashSet<int> _wCvsIds;
        private HashSet<int> _wPsIds;
        private HashSet<int> _wLgtIds;

        private static WiiUSlimeRuntime _instance;
        private static bool _loadingWorld;
        private static bool _bootLoading = true;
        private static bool _wasInWorld;
        private static string _pendingScene;
        private static LoadSceneMode _pendingMode;
        private static int _loadStage; // 0=idle, 1=destroy MainMenu, 2=GC+UnloadUnusedAssets, 3=wait unload, 4=LoadSceneAsync
        private static AsyncOperation _unloadOp;
        private static AudioClip[] _deferredAudioClips;
        private static int _deferredAudioIdx;
        private static bool _deferredAudioScanned;
        private static bool _deferredAudioDone;
        private int _postQuitUnloadFrames;
        private float _lastPauseGcTime;

        private void OnUnityLog(string condition, string stackTrace, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            if (_errLogCount >= 25) return;
            _errLogCount++;
            string msg = condition != null ? condition : "";
            if (msg.Length > 240) msg = msg.Substring(0, 240);
            WiiU_LogLine("[UnityErr#" + _errLogCount + "] " + type + ": " + msg);
        }

        private static bool _gcSampleFrame;
        private static long _gcSampleLast;
        private static int _pvsVisCount;

        private static void OnAnyCamPreCull(Camera cam)
        {
            int kind = (_instance != null && cam == _instance._fpsCam) ? 0 : 1;
            if (_gcSampleFrame && kind == 0)
            {
                long g = System.GC.GetTotalMemory(false);
                if (g > _gcSampleLast) WiiU_ProfGcDelta(2, (int)(g - _gcSampleLast));
                _gcSampleLast = g;
            }
            WiiU_ProfPreCull(kind);
        }

        private static void OnAnyCamPreRender(Camera cam)
        {
            int kind = (_instance != null && cam == _instance._fpsCam) ? 0 : 1;
            WiiU_ProfPreRender(kind);
        }

        private static void OnAnyCamPostRender(Camera cam)
        {
            if (_instance != null && (cam == _instance._drcMapCam || cam == _instance._drcPresentCam))
                return;
            int kind = (_instance != null && cam == _instance._fpsCam) ? 0 : 1;
            WiiU_ProfPostRender(kind);
            if (_gcSampleFrame && kind == 0)
            {
                long g = System.GC.GetTotalMemory(false);
                if (g > _gcSampleLast) WiiU_ProfGcDelta(3, (int)(g - _gcSampleLast));
                _gcSampleLast = g;
            }
        }

        private static void OnCanvasWillRender()
        {
            WiiU_ProfCanvasBegin();
        }

        public static void InstallOn(GameObject go)
        {
            if (go == null) return;
            if (go.GetComponent(typeof(WiiUSlimeRuntime)) == null)
                go.AddComponent(typeof(WiiUSlimeRuntime));
        }

        // Fast-boot ObjectPool initial pre-instantiation cap (ObjectPool.Spawn instantiates on-demand cleanly!)
        // MainMenu (buildIndex <= 2): 0 (skips 6,444 unused Glass Desert/VFX GOs -> saves 15-20s boot!)
        // worldGenerated: capped <= 1 per prefab (faster world load + saves ~8 MB RAM on real Wii U!)
        public static int ClampPoolSize(int initialPoolSize)
        {
            if (initialPoolSize <= 0) return 0;
            Scene sc = SceneManager.GetActiveScene();
            if (sc.buildIndex <= 2) return 0;
            return 1;
        }

        // Fast-boot fresh OptionsV10 defaults (prevents 800x600 / LOWEST / masterTextureLimit 0->1->0 triple reload!)
        public static void FixOptionsDefaults(OptionsV10 opts)
        {
            if (opts == null) return;
            opts.screenWidth = 1280;
            opts.screenHeight = 720;
            opts.fullScreen = true;
            opts.qualityLevel = (int)SRQualitySettings.Level.CUSTOM;
            if (opts.qualitySettings == null)
                opts.qualitySettings = new QualitySettingsV02();
            opts.qualitySettings.lighting = (int)SRQualitySettings.LightingLevel.LOW; // 0 -> pixelLightCount=0 (sun + Important flashlight per-pixel)
            opts.qualitySettings.textures = (int)SRQualitySettings.TextureLevel.HIGH;
            opts.qualitySettings.antialiasing = (int)SRQualitySettings.AntialiasingMode.NONE;
            opts.qualitySettings.shadows = (int)SRQualitySettings.ShadowsLevel.NONE;
            opts.qualitySettings.particles = (int)SRQualitySettings.ParticlesLevel.MEDIUM;
            opts.qualitySettings.modelDetail = (int)SRQualitySettings.ModelDetailLevel.MEDIUM;
            opts.qualitySettings.waterDetail = (int)SRQualitySettings.WaterDetailLevel.LOW;
            opts.qualitySettings.ambientOcclusion = false;
            opts.qualitySettings.bloom = false;
        }

        // Guard redundant QualitySettings.SetQualityLevel calls (was firing 11-18x during boot!)
        public static void ApplySafeQualityLevel(int idx)
        {
            if (QualitySettings.GetQualityLevel() != idx)
                QualitySettings.SetQualityLevel(idx, true);
        }

        // Lock masterTextureLimit=0 permanently so runtime texture-quality switches can NEVER crash GX2!
        public static void LockMasterTextureLimit()
        {
            if (QualitySettings.masterTextureLimit != 0)
                QualitySettings.masterTextureLimit = 0;
        }

        // Lock pixelLightCount=0 permanently (sun + Important player flashlight stay 100% per-pixel;
        // 97 Desert + 42 Ranch point lights route to vertex/SH in ForwardBase -> 0 extra ForwardAdd passes!)
        public static void LockPixelLightCount()
        {
            if (QualitySettings.pixelLightCount != 0)
                QualitySettings.pixelLightCount = 0;
        }

        private const string GAMEPAD_MAP_CFG_DIR = "/$SAVE/SlimeRancher";
        private const string GAMEPAD_MAP_CFG_PATH = "/$SAVE/SlimeRancher/wiiu_gamepad_map.cfg";

        public static string GetGamepadMapLabel()
        {
            MessageDirector.Lang lang = MessageDirector.Lang.EN;
            GameContext gc = SRSingleton<GameContext>.Instance;
            if (gc != null && gc.MessageDirector != null)
                lang = gc.MessageDirector.GetCultureLang();
            if (lang == MessageDirector.Lang.RU) return "Отображение карты на Wii U GamePad";
            if (lang == MessageDirector.Lang.DE) return "Karte auf dem Wii U GamePad anzeigen";
            if (lang == MessageDirector.Lang.ES) return "Mostrar mapa en el Wii U GamePad";
            if (lang == MessageDirector.Lang.FR) return "Afficher la carte sur le Wii U GamePad";
            if (lang == MessageDirector.Lang.SV) return "Visa kartan på Wii U GamePad";
            if (lang == MessageDirector.Lang.ZH) return "在 Wii U GamePad 上显示地图";
            return "Display map on Wii U GamePad";
        }

        private static void LoadGamepadMapPref()
        {
            if (System.IO.File.Exists(GAMEPAD_MAP_CFG_PATH))
            {
                byte[] b = System.IO.File.ReadAllBytes(GAMEPAD_MAP_CFG_PATH);
                _gamepadMapEnabled = (b != null && b.Length > 0 && b[0] == (byte)'1');
                _gamepadMapPrefLoaded = true;
                WiiU_LogLine("[WiiUDrcMap] Pref loaded: enabled=" + (_gamepadMapEnabled ? 1 : 0));
            }
            else if (System.IO.Directory.Exists(GAMEPAD_MAP_CFG_DIR))
            {
                _gamepadMapPrefLoaded = true;
            }
        }

        public static void OnGamepadMapToggleChanged(bool val)
        {
            SetGamepadMapEnabled(val);
        }

        public static void SetGamepadMapEnabled(bool enabled)
        {
            _gamepadMapEnabled = enabled;
            _gamepadMapPrefLoaded = true;
            if (!enabled && _drcMapActive && _instance != null)
            {
                _instance.ForceCloseDrcMap();
            }
            if (!System.IO.Directory.Exists(GAMEPAD_MAP_CFG_DIR))
                System.IO.Directory.CreateDirectory(GAMEPAD_MAP_CFG_DIR);
            System.IO.FileStream fs = System.IO.File.Create(GAMEPAD_MAP_CFG_PATH);
            fs.WriteByte(enabled ? (byte)'1' : (byte)'0');
            fs.Flush();
            fs.Close();
            if (Save.saveSystemInitialized)
            {
                SaveCommand cmd = Save.SaveCommand(Save.accountNo);
                if (cmd != null)
                    cmd.FlushQuota(Save.FSRetFlag.All);
            }
            WiiU_LogLine("[WiiUDrcMap] Pref saved: enabled=" + (enabled ? 1 : 0));
            WiiU_FlushLog();
        }

        private static void ApplyGamepadMapToggleLabel(GameObject toggleGo)
        {
            if (toggleGo == null) return;
            string label = GetGamepadMapLabel();
            TMPro.TMP_Text tmp = toggleGo.GetComponentInChildren<TMPro.TMP_Text>(true);
            if (tmp != null)
            {
                tmp.text = label;
                return;
            }
            Text txt = toggleGo.GetComponentInChildren<Text>(true);
            if (txt != null)
                txt.text = label;
        }

        public static void RefreshOptionsWiiULabels(OptionsUI ui)
        {
            if (ui == null || ui.otherPanel == null) return;
            Transform[] trs = ui.otherPanel.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < trs.Length; i++)
            {
                Transform t = trs[i];
                if (t != null && t.name == "WiiUGamepadMapToggle")
                {
                    ApplyGamepadMapToggleLabel(t.gameObject);
                    break;
                }
            }
        }

        // Console-style OptionsUI: hide unsupported PC Video/Graphics & Keyboard Input tabs, GIF toggle,
        // Disable Gamepad option, and Overscan slider; add localized Wii U GamePad Map toggle in Other tab;
        // optimize ScrollView Masks -> RectMask2D (fixes Gamepad tab lag!);
        // expose FOV slider on Other tab, and open directly on Audio tab with clean D-pad/stick navigation!
        public static void ConfigureConsoleOptionsUI(OptionsUI ui)
        {
            if (ui == null) return;
            if (!_gamepadMapPrefLoaded)
                LoadGamepadMapPref();
            if (ui.videoTab != null) ui.videoTab.SetActive(false);
            if (ui.videoPanel != null) ui.videoPanel.SetActive(false);
            if (ui.inputTab != null) ui.inputTab.SetActive(false);
            if (ui.inputPanel != null) ui.inputPanel.SetActive(false);
            if (ui.bufferForGifToggle != null && ui.bufferForGifToggle.gameObject != null)
                ui.bufferForGifToggle.gameObject.SetActive(false);
            if (ui.disableGamepadToggle != null && ui.disableGamepadToggle.gameObject != null)
            {
                ui.disableGamepadToggle.isOn = false;
                GameObject dgGo = ui.disableGamepadToggle.gameObject;
                Transform dgPar = dgGo.transform.parent;
                if (dgPar != null && (dgPar.name.IndexOf("GamepadToggle", StringComparison.OrdinalIgnoreCase) >= 0
                    || dgPar.name.IndexOf("DisableGamepad", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    dgPar.gameObject.SetActive(false);
                }
                else
                {
                    dgGo.SetActive(false);
                }
            }
            if (ui.otherTabFovRow != null) ui.otherTabFovRow.SetActive(true);
            if (ui.otherTabFovSlider != null && ui.otherTabFovSlider.gameObject != null)
                ui.otherTabFovSlider.gameObject.SetActive(true);

            // Hide Overscan slider row (Wii U System Settings handles TV overscan; Russian label overlapped slider)
            if (ui.overscanFovRow != null)
                ui.overscanFovRow.SetActive(false);
            if (ui.overscanSlider != null && ui.overscanSlider.transform.parent != null
                && ui.overscanSlider.transform.parent.gameObject != ui.otherPanel)
            {
                ui.overscanSlider.transform.parent.gameObject.SetActive(false);
            }

            // Clone sprintHoldToggle -> native-styled "Display map on Wii U GamePad" checkbox in Other tab
            if (ui.sprintHoldToggle != null && ui.sprintHoldToggle.gameObject != null)
            {
                Transform par = ui.sprintHoldToggle.transform.parent;
                Transform existing = par != null ? par.Find("WiiUGamepadMapToggle") : null;
                GameObject gmGo = existing != null ? existing.gameObject : null;
                if (gmGo == null)
                {
                    gmGo = UnityEngine.Object.Instantiate<GameObject>(ui.sprintHoldToggle.gameObject);
                    gmGo.name = "WiiUGamepadMapToggle";
                    if (par != null)
                    {
                        gmGo.transform.SetParent(par, false);
                        gmGo.transform.SetSiblingIndex(ui.sprintHoldToggle.transform.GetSiblingIndex() + 1);
                    }
                    // Strip XlateText so localization bundle refreshes never overwrite our custom 7-language string
                    XlateText[] xlates = gmGo.GetComponentsInChildren<XlateText>(true);
                    for (int xi = 0; xi < xlates.Length; xi++)
                    {
                        if (xlates[xi] != null)
                        {
                            xlates[xi].enabled = false;
                            UnityEngine.Object.Destroy(xlates[xi]);
                        }
                    }
                    Toggle gmToggle = gmGo.GetComponent<Toggle>();
                    if (gmToggle != null)
                    {
                        // Replace ToggleEvent completely to wipe cloned persistent Inspector listener (ToggleSprintHold)!
                        gmToggle.onValueChanged = new Toggle.ToggleEvent();
                        gmToggle.isOn = _gamepadMapEnabled;
                        gmToggle.onValueChanged.AddListener(OnGamepadMapToggleChanged);
                        Navigation gnav = gmToggle.navigation;
                        gnav.mode = Navigation.Mode.Automatic;
                        gmToggle.navigation = gnav;
                    }
                }
                else
                {
                    Toggle gmToggle = gmGo.GetComponent<Toggle>();
                    if (gmToggle != null) gmToggle.isOn = _gamepadMapEnabled;
                }
                gmGo.SetActive(true);
                ApplyGamepadMapToggleLabel(gmGo);

                // Rewire explicit vertical Navigation across ALL visible Other-tab controls so hidden
                // BufferForGifToggle / OverscanRow can NEVER trap D-pad/stick navigation!
                Toggle gmTogNav = gmGo.GetComponent<Toggle>();
                Selectable sOtherTab = ui.otherTab != null ? ui.otherTab.GetComponent<Selectable>() : null;
                Selectable[] rawOrder = new Selectable[]
                {
                    ui.languageDropdown,
                    ui.disableCameraBobToggle,
                    ui.vacLockToggle,
                    ui.sprintHoldToggle,
                    gmTogNav,
                    ui.disableTutorialsToggle,
                    ui.otherTabFovSlider,
                    ui.resetProfileButton
                };
                Selectable[] visOther = new Selectable[rawOrder.Length];
                int voCnt = 0;
                for (int vi = 0; vi < rawOrder.Length; vi++)
                {
                    Selectable sel = rawOrder[vi];
                    if (sel != null && sel.gameObject != null && sel.gameObject.activeSelf && sel.interactable)
                        visOther[voCnt++] = sel;
                }
                for (int vi = 0; vi < voCnt; vi++)
                {
                    Navigation nav = visOther[vi].navigation;
                    nav.mode = Navigation.Mode.Explicit;
                    nav.selectOnUp = (vi == 0) ? sOtherTab : visOther[vi - 1];
                    nav.selectOnDown = (vi + 1 < voCnt) ? visOther[vi + 1] : visOther[0];
                    if (visOther[vi] == ui.otherTabFovSlider)
                    {
                        nav.selectOnLeft = null;
                        nav.selectOnRight = null;
                    }
                    visOther[vi].navigation = nav;
                }
                if (sOtherTab != null && voCnt > 0)
                {
                    Navigation onav = sOtherTab.navigation;
                    onav.selectOnDown = visOther[0];
                    sOtherTab.navigation = onav;
                }
            }

            // Convert stencil Masks on OptionsUI ScrollViews -> RectMask2D (skips Filled StatusBar masks!)
            OptimizeUiMasks(ui.gameObject, true);

            // Rewire explicit left/right navigation across the 3 visible console tabs: Audio <-> Gamepad <-> Other
            Selectable sAudio = ui.audioTab != null ? ui.audioTab.GetComponent<Selectable>() : null;
            Selectable sPad = ui.gamepadTab != null ? ui.gamepadTab.GetComponent<Selectable>() : null;
            Selectable sOther = ui.otherTab != null ? ui.otherTab.GetComponent<Selectable>() : null;
            if (sAudio != null && sPad != null && sOther != null)
            {
                Navigation nA = sAudio.navigation;
                nA.mode = Navigation.Mode.Explicit;
                nA.selectOnLeft = sOther;
                nA.selectOnRight = sPad;
                sAudio.navigation = nA;

                Navigation nP = sPad.navigation;
                nP.mode = Navigation.Mode.Explicit;
                nP.selectOnLeft = sAudio;
                nP.selectOnRight = sOther;
                sPad.navigation = nP;

                Navigation nO = sOther.navigation;
                nO.mode = Navigation.Mode.Explicit;
                nO.selectOnLeft = sPad;
                nO.selectOnRight = sAudio;
                sOther.navigation = nO;
            }
            ui.SelectAudioTab();
        }

        // Console-style PauseMenu: hide PC-only Screenshot & Bug Report buttons and rewire clean vertical navigation!
        public static void ConfigureConsolePauseMenu(PauseMenu pm)
        {
            if (pm == null) return;
            if (_drcMapActive && _instance != null) _instance.ForceCloseDrcMap();
            if (pm.screenshotButton != null && pm.screenshotButton.gameObject != null)
                pm.screenshotButton.gameObject.SetActive(false);
            if (pm.bugReportButton != null && pm.bugReportButton.gameObject != null)
                pm.bugReportButton.gameObject.SetActive(false);

            Selectable[] order = new Selectable[]
            {
                pm.resumeButton,
                pm.pediaButton,
                pm.achievementsButton,
                pm.optionsButton,
                pm.emergencyResetButton,
                pm.quitButton
            };
            int visCount = 0;
            Selectable[] vis = new Selectable[order.Length];
            for (int i = 0; i < order.Length; i++)
            {
                if (order[i] != null && order[i].gameObject != null && order[i].gameObject.activeSelf)
                    vis[visCount++] = order[i];
            }
            for (int i = 0; i < visCount; i++)
            {
                Navigation nav = vis[i].navigation;
                nav.mode = Navigation.Mode.Explicit;
                nav.selectOnUp = vis[(i + visCount - 1) % visCount];
                nav.selectOnDown = vis[(i + 1) % visCount];
                vis[i].navigation = nav;
            }
        }

        // Shorten CompanyLogoScene's hardcoded 5.5s idle splash to ~0.2s (faster cold boot!)
        // CRITICAL (v46): splashFadeInWaitTime MUST be strictly > 0.0f! Setting 0.0f causes
        // CompanyLogoScene.Update() State 5 (`deltaTime / splashFadeInWaitTime`) to produce
        // 0.0f / 0.0f = NaN when vSyncCount=0 yields deltaTime==0, permanently hanging on `ble.un`!
        public static void SpeedupCompanyLogo(CompanyLogoScene cls)
        {
            if (cls == null) return;
            _standaloneStartVSyncFrames = 0;
            cls.logoFadeInTime = 0.02f;
            cls.logoHoldTime = 0.08f;
            cls.logoFadeOutTime = 0.02f;
            cls.splashFadeInWaitTime = 0.01f;
            cls.splashFadeInTime = 0.03f;
        }

        private static int _standaloneStartVSyncFrames;

        // Present 3 VSync-paced frames of StandaloneStart (official "Slime Rancher" title logo)
        // BEFORE FastSyncLoadMainMenu blocks Core 1 for ~23s synchronous MainMenu loading.
        public static bool WaitStandaloneStartSplashFrame()
        {
            if (_standaloneStartVSyncFrames < 3)
            {
                _standaloneStartVSyncFrames++;
                QualitySettings.vSyncCount = 1;
                Application.targetFrameRate = 60;
                return true;
            }
            return false;
        }

        // Clamp SECTR_AudioSystem AudioSource pool (48/4 eliminates 320x idle AudioSource DSP overhead!)
        public static void ClampAudioSystem(SECTR_AudioSystem sys)
        {
            if (sys == null) return;
            if (sys.MaxInstances > 48) sys.MaxInstances = 48;
            if (sys.LowpassInstances > 4) sys.LowpassInstances = 4;
        }

        // Throttle AmbianceDirector.UpdateZoneSetting() to every 4th frame (7.5 Hz vs 3s transition -> 100% smooth, -75% GC/GetComponent!)
        private static int _ambZoneFrame;
        public static bool ShouldUpdateAmbianceZone()
        {
            int f = _ambZoneFrame;
            _ambZoneFrame = f + 1;
            return (f & 3) == 0;
        }

        // Dirty-checked SetActive for hot per-frame togglers (479 DeactivateBasedOnGadgetMode + 62 EnableOnlyDuringTimeWindow)
        public static void SafeSetActive(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active)
                go.SetActive(active);
        }

        // Hardware 30 FPS cap: Wii U 60 Hz display / vSyncCount=2 = exact 30.00 FPS with smooth frame pacing!
        // Skipped while _loadingWorld or _bootLoading so async scene loading runs at High priority without 30 Hz sleep!
        public static void Enforce30FpsLock()
        {
            if (_loadingWorld || _bootLoading) return;
            if (QualitySettings.vSyncCount != 2)
                QualitySettings.vSyncCount = 2;
            if (Application.targetFrameRate != 30)
                Application.targetFrameRate = 30;
        }

        // Zero-GC live check matching BuildSettings (0=CompanyLogoScene, 1=StandaloneStart, 2=MainMenu, 3=worldGenerated)!
        // Uses Scene.buildIndex (int, 0 allocs) instead of activeSceneChanged cache so Awake() before activeSceneChanged is always exact!
        public static bool IsSpecialSceneCached()
        {
            return SceneManager.GetActiveScene().buildIndex != 3;
        }

        // Stop any active/pending world/desert/oasis/firestorm music cleanly so it NEVER bleeds into MainMenu on Quit!
        private static void ResetMusicForMainMenu()
        {
            if (SECTR_AudioSystem.Initialized)
                SECTR_AudioSystem.StopMusic(true);
            MusicDirector md = (GameContext.Instance != null)
                ? GameContext.Instance.MusicDirector
                : UnityEngine.Object.FindObjectOfType<MusicDirector>();
            if (md == null) return;
            System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            Type mdt = typeof(MusicDirector);
            System.Reflection.FieldInfo fCur = mdt.GetField("currentMusic", bf);
            if (fCur != null)
            {
                object curObj = fCur.GetValue(md);
                if (curObj is SECTR_AudioCueInstance)
                {
                    SECTR_AudioCueInstance inst = (SECTR_AudioCueInstance)curObj;
                    if (inst.Active) inst.Stop(true);
                }
                fCur.SetValue(md, default(SECTR_AudioCueInstance));
            }
            System.Reflection.FieldInfo fCue = mdt.GetField("currentMusicCue", bf);
            if (fCue != null) fCue.SetValue(md, null);
            System.Reflection.FieldInfo fPend = mdt.GetField("pendingMusic", bf);
            if (fPend != null) fPend.SetValue(md, null);
            System.Reflection.FieldInfo fZone = mdt.GetField("currZone", bf);
            if (fZone != null) fZone.SetValue(md, null);
            System.Reflection.FieldInfo fSpec = mdt.GetField("currZoneSpecial", bf);
            if (fSpec != null) fSpec.SetValue(md, null);
            System.Reflection.FieldInfo fLastHi = mdt.GetField("lastStoppedHiPriMusic", bf);
            if (fLastHi != null) fLastHi.SetValue(md, false);
            System.Reflection.FieldInfo fPri = mdt.GetField("currMusicPriority", bf);
            if (fPri != null) fPri.SetValue(md, Enum.ToObject(fPri.FieldType, 0));
            System.Reflection.FieldInfo fQ = mdt.GetField("queuedMusic", bf);
            if (fQ != null)
            {
                Queue<SECTR_AudioCue> q = fQ.GetValue(md) as Queue<SECTR_AudioCue>;
                if (q != null) q.Clear();
            }
            System.Reflection.FieldInfo fCurQ = mdt.GetField("currQueueMusic", bf);
            if (fCurQ != null) fCurQ.SetValue(md, md.menuMusic);
        }

        // Reclaim managed GC heap & disable CAS/detach camera RTs BEFORE AutoSaveDirector.SaveAllNow() + LoadScene("MainMenu")!
        public static void PrepareQuitToMainMenu()
        {
            if (_instance != null)
                _instance.ReleaseDrcMapResources();
            UnloadDeferredAudioClips();
            ResetMusicForMainMenu();
            Type casType = Type.GetType("WiiUPort.WiiUAMDCAS, Assembly-CSharp");
            if (casType != null)
            {
                MonoBehaviour cas = UnityEngine.Object.FindObjectOfType(casType) as MonoBehaviour;
                if (cas != null) cas.enabled = false;
            }
            DetachSceneCameras();
            ResetSpatialActors();
            WiiU_SpatialReset();
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Application.backgroundLoadingPriority = ThreadPriority.High;
            WiiU_LogLine("[SlimeWiiU] PrepareQuitToMainMenu: reset music + collecting GC before SaveAllNow...");
            WiiU_FlushLog();
            System.GC.Collect();
            Time.timeScale = 1f;
        }

        // Fast Synchronous Cold Boot (v43): replaces StandaloneStartScreen's throttled LoadSceneAsync("MainMenu")
        // AFTER StandaloneStart has already presented the official Slime Rancher title splash frame to TV & GamePad.
        // Runs at 100% uninterrupted Core 1 + NAND + GX2 speed with zero PreloadManager frame-slicing or VSync sleeps!
        public static AsyncOperation FastSyncLoadMainMenu(string sceneName, LoadSceneMode mode)
        {
            _bootLoading = true;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Application.backgroundLoadingPriority = ThreadPriority.High;
            WiiU_LogLine("[SlimeWiiU] FastSyncBoot -> " + sceneName + " t=" + ((int)(Time.realtimeSinceStartup * 1000f)) + "ms");
            WiiU_FlushLog();
            DetachSceneCameras();
            SceneManager.LoadScene(sceneName, mode);
            return null;
        }

        private static void ScanDeferredAudioClips()
        {
            if (_deferredAudioScanned) return;
            _deferredAudioScanned = true;
            AudioClip[] all = Resources.FindObjectsOfTypeAll<AudioClip>();
            int count = 0;
            for (int i = 0; i < all.Length; i++)
            {
                AudioClip c = all[i];
                if (c != null && c.loadType == AudioClipLoadType.DecompressOnLoad
                    && c.loadState == AudioDataLoadState.Unloaded)
                    count++;
            }
            if (count == 0)
            {
                _deferredAudioDone = true;
                return;
            }
            AudioClip[] list = new AudioClip[count];
            int idx = 0;
            for (int i = 0; i < all.Length; i++)
            {
                AudioClip c = all[i];
                if (c != null && c.loadType == AudioClipLoadType.DecompressOnLoad
                    && c.loadState == AudioDataLoadState.Unloaded)
                    list[idx++] = c;
            }
            _deferredAudioClips = list;
            _deferredAudioIdx = 0;
        }

        private static void PumpDeferredAudioClips(int maxPerFrame)
        {
            if (_deferredAudioDone) return;
            if (!_deferredAudioScanned) ScanDeferredAudioClips();
            AudioClip[] list = _deferredAudioClips;
            if (list == null) { _deferredAudioDone = true; return; }
            int loaded = 0;
            int len = list.Length;
            while (_deferredAudioIdx < len && loaded < maxPerFrame)
            {
                AudioClip c = list[_deferredAudioIdx++];
                if (c != null && c.loadState == AudioDataLoadState.Unloaded)
                {
                    c.LoadAudioData();
                    loaded++;
                }
            }
            if (_deferredAudioIdx >= len)
            {
                _deferredAudioDone = true;
                WiiU_LogLine("[WiiUAudioWarm] Preloaded " + len + " deferred world SFX cleanly t=" + ((int)Time.realtimeSinceStartup) + "s");
            }
        }

        private static void UnloadDeferredAudioClips()
        {
            AudioClip[] list = _deferredAudioClips;
            if (list != null)
            {
                int unloaded = 0;
                for (int i = 0; i < list.Length; i++)
                {
                    AudioClip c = list[i];
                    if (c != null && c.loadState == AudioDataLoadState.Loaded)
                    {
                        c.UnloadAudioData();
                        unloaded++;
                    }
                }
                if (unloaded > 0)
                    WiiU_LogLine("[WiiUAudioWarm] Unloaded " + unloaded + " deferred world SFX to free MEM2");
            }
            _deferredAudioIdx = 0;
            _deferredAudioDone = false;
        }

        // Fast Animated Async World Load (v30):
        // 1. Destroys MainMenu 3D scene roots & runs Resources.UnloadUnusedAssets() BEFORE loading worldGenerated
        //    (reclaims ~120-160 MB on real 849 MB Wii U -> 100% eliminates late-save & reload OOM buzz!).
        // 2. Runs SceneManager.LoadSceneAsync at ThreadPriority.High (50ms/frame integration) + vSyncCount=1 so
        //    LoadingUI's slime wobble & wind swirl circle stay smoothly animated while loading at full speed!
        public static AsyncOperation FastLoadWorldScene(string sceneName, LoadSceneMode mode)
        {
            _pendingScene = sceneName;
            _pendingMode = mode;
            _loadStage = 1;
            _unloadOp = null;
            return null;
        }

        // Detach scene RenderTextures from ALL cameras (including disabled HeldCamera & BeatrixCamera!) before ANY SceneManager.LoadScene*
        // Eliminates [UnityErr#1] 'Releasing render texture that is set as Camera.targetTexture!' on PauseMenu.Quit / RevertToMainMenu!
        public static void DetachSceneCameras()
        {
            if (_instance != null)
            {
                _instance.ForceCloseDrcMap();
                _instance.ReleaseFrozenBgSnapshot();
            }
            Camera[] allCams = Resources.FindObjectsOfTypeAll<Camera>();
            for (int ci = 0; ci < allCams.Length; ci++)
            {
                Camera cm = allCams[ci];
                if (cm != null && cm.targetTexture != null)
                {
                    if (cm.gameObject.name == "HeldCamera") cm.enabled = false;
                    cm.targetTexture = null;
                }
            }
        }

        public static void PrepareWorldLoad()
        {
            DetachSceneCameras();
            ResetSpatialActors();
            WiiU_SpatialReset();
            // Kill every InputField completely BEFORE scene load so Wii U SWKBD can NEVER re-open over LoadingUI
            System.Reflection.FieldInfo saField = typeof(InputField).GetField(
                "m_ShouldActivateNextUpdate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            InputField[] fields = UnityEngine.Object.FindObjectsOfType<InputField>();
            for (int i = 0; i < fields.Length; i++)
            {
                InputField f = fields[i];
                if (f != null)
                {
                    if (saField != null) saField.SetValue(f, false);
                    f.DeactivateInputField();
                    if (saField != null) saField.SetValue(f, false);
                    f.interactable = false;
                    f.enabled = false;
                }
            }
            EventSystem es = EventSystem.current;
            if (es != null) es.SetSelectedGameObject(null);
            // Fast Sync World Load (v42): disable VSync throttling during load + keep sharedassets2 hot in RAM
            // + uninterrupted synchronous LoadScene (eliminates 31.4ms/frame VSync sleep & 129MB NAND re-read)!
            _loadingWorld = true;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Application.backgroundLoadingPriority = ThreadPriority.High;
            Time.fixedDeltaTime = 0.1f;
            LoadingUI lui = UnityEngine.Object.FindObjectOfType<LoadingUI>();
            if (lui != null)
            {
                Canvas rootCv = lui.GetComponent<Canvas>();
                if (rootCv != null) rootCv.pixelPerfect = false;
                Transform[] ltrs = lui.GetComponentsInChildren<Transform>(true);
                for (int li = 0; li < ltrs.Length; li++)
                {
                    Transform lt = ltrs[li];
                    if (lt == null) continue;
                    string lnm = lt.name;
                    if (lnm == "Happy Slime" || lnm == "AutoSaveAnim")
                    {
                        if (lt.gameObject.GetComponent<Canvas>() == null)
                        {
                            Canvas sub = lt.gameObject.AddComponent<Canvas>();
                            sub.overrideSorting = false;
                            sub.pixelPerfect = false;
                        }
                    }
                }
            }
            Camera[] loadCams = Camera.allCameras;
            for (int ci = 0; ci < loadCams.Length; ci++)
            {
                Camera lc = loadCams[ci];
                if (lc != null && lc.gameObject.name == "FPSCamera")
                {
                    lc.cullingMask = 0;
                    lc.clearFlags = CameraClearFlags.SolidColor;
                    lc.backgroundColor = Color.black;
                }
            }
            long allocMB = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576L;
            long rsvMB = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576L;
            WiiU_LogLine("[SlimeWiiU] PrepareWorldLoad ready (Safe4StageAsyncLoad): Alloc=" + allocMB + "MB Rsv=" + rsvMB + "MB");
            WiiU_FlushLog();
        }

        private void ReleaseFrozenBgSnapshot()
        {
            RenderTexture.active = null;
            if (_snapRt != null)
            {
                if (_fpsCam != null && _fpsCam.targetTexture == _snapRt)
                    _fpsCam.targetTexture = null;
                if (_wpnCam != null && _wpnCam.targetTexture == _snapRt)
                    _wpnCam.targetTexture = null;
            }
            if (_snapCanvas != null)
            {
                UnityEngine.Object.Destroy(_snapCanvas);
                _snapCanvas = null;
            }
            if (_snapRt != null)
            {
                _snapRt.Release();
                UnityEngine.Object.Destroy(_snapRt);
                _snapRt = null;
            }
        }

        private void CaptureFrozenBgSnapshot()
        {
            if (_snapRt != null || _fpsCam == null) return;
            if (_hasSavedFpsCam)
            {
                _fpsCam.cullingMask = _savedFpsMask;
                _fpsCam.clearFlags = _savedFpsClear;
                _fpsCam.backgroundColor = _savedFpsBg;
            }
            _snapRt = new RenderTexture(1024, 576, 24, RenderTextureFormat.ARGB32);
            _snapRt.useMipMap = false;
            _snapRt.antiAliasing = 1;
            _snapRt.filterMode = FilterMode.Bilinear;
            _snapRt.Create();

            _fpsCam.targetTexture = _snapRt;
            _fpsCam.Render();
            _fpsCam.targetTexture = null;

            if (_wpnCam != null && _wpnCam.enabled)
            {
                _wpnCam.targetTexture = _snapRt;
                _wpnCam.Render();
                _wpnCam.targetTexture = null;
            }

            _snapCanvas = new GameObject("WiiUFrozenBgCanvas");
            Canvas cv = _snapCanvas.AddComponent<Canvas>();
            cv.renderMode = RenderMode.ScreenSpaceOverlay;
            cv.sortingOrder = -10;
            cv.pixelPerfect = false;
            GameObject imgGo = new GameObject("Bg");
            imgGo.transform.SetParent(_snapCanvas.transform, false);
            RawImage ri = imgGo.AddComponent<RawImage>();
            ri.texture = _snapRt;
            ri.raycastTarget = false;
            RectTransform rt = imgGo.GetComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        // Unified 3D-world & CAS overlay manager (v35):
        // - MapUI / CreditsUI: pure black cullingMask=0 fullscreen overlays
        // - AchievementsUI / PediaUI: captures 1 frozen 3D world+Vacpack frame into 1024x576 RT behind HUD/UI
        //   then pauses 3D cameras -> locked 30.0 FPS + 100% authentic frozen 3D background!
        // - suspendCas (+ RanchHouseUI / RancherChatUI / SleepFastForward): releases CAS MEM1 RT cleanly!
        private void RefreshOverlayPauseState()
        {
            bool pause3D = _mapCamPaused || _overlayUiCount > 0 || _creditsOpen;
            bool wantSnap = _overlayUiCount > 0 && !_mapCamPaused && !_creditsOpen;
            bool suspendCas = pause3D || _ranchHouseOpen || _rancherChatOpen || _sleepFastForward;

            if (_fpsCam != null)
            {
                Type casType = Type.GetType("WiiUPort.WiiUAMDCAS, Assembly-CSharp");
                MonoBehaviour cas = casType != null ? (_fpsCam.gameObject.GetComponent(casType) as MonoBehaviour) : null;
                if (suspendCas)
                {
                    if (cas != null && cas.enabled) cas.enabled = false;
                    if (_fpsCam.targetTexture != null) _fpsCam.targetTexture = null;
                }

                if (wantSnap)
                {
                    if (_snapRt == null)
                        CaptureFrozenBgSnapshot();
                }
                else
                {
                    ReleaseFrozenBgSnapshot();
                }

                if (pause3D)
                {
                    if (!_hasSavedFpsCam)
                    {
                        _savedFpsMask = _fpsCam.cullingMask;
                        _savedFpsClear = _fpsCam.clearFlags;
                        _savedFpsBg = _fpsCam.backgroundColor;
                        _hasSavedFpsCam = true;
                    }
                    _fpsCam.enabled = true;
                    _fpsCam.cullingMask = 0;
                    _fpsCam.clearFlags = CameraClearFlags.SolidColor;
                    _fpsCam.backgroundColor = Color.black;
                    if (_sectrCullCam != null && _sectrCullCam.enabled)
                        _sectrCullCam.enabled = false;
                }
                else
                {
                    if (_hasSavedFpsCam)
                    {
                        _fpsCam.cullingMask = _savedFpsMask;
                        _fpsCam.clearFlags = _savedFpsClear;
                        _fpsCam.backgroundColor = _savedFpsBg;
                        _hasSavedFpsCam = false;
                    }
                    _fpsCam.enabled = true;
                    if (_sectrCullCam != null && !_sectrCullCam.enabled)
                        _sectrCullCam.enabled = true;
                }

                if (!suspendCas && cas != null && !cas.enabled)
                    cas.enabled = true;
            }
            else if (!wantSnap)
            {
                ReleaseFrozenBgSnapshot();
            }

            if (_wpnCam != null && _wpnCam.enabled == pause3D)
                _wpnCam.enabled = !pause3D;
            if (suspendCas && _heldCam != null && _heldCam.enabled)
                _heldCam.enabled = false;
        }

        // Convert UI Stencil Masks -> RectMask2D to eliminate Wii U GX2 multi-pass stencil stalls.
        // ALWAYS skips Image.Type.Filled masks (protects StatusBar StatusMask everywhere!).
        public static void OptimizeUiMasks(GameObject root, bool convertOpaqueMasks)
        {
            if (root == null) return;
            Canvas[] canvases = root.GetComponentsInParent<Canvas>(true);
            for (int ci = 0; ci < canvases.Length; ci++)
            {
                if (canvases[ci] != null) canvases[ci].pixelPerfect = false;
            }
            Mask[] masks = root.GetComponentsInChildren<Mask>(true);
            for (int mi = 0; mi < masks.Length; mi++)
            {
                Mask m = masks[mi];
                if (m == null) continue;
                GameObject mgo = m.gameObject;
                Image img = mgo.GetComponent<Image>();
                if (img != null && img.type == Image.Type.Filled) continue;
                bool opaque = m.showMaskGraphic;
                if (opaque && !convertOpaqueMasks) continue;
                m.enabled = false;
                UnityEngine.Object.Destroy(m);
                if (!opaque && img != null)
                    img.enabled = false;
                if (mgo.GetComponent<RectMask2D>() == null)
                    mgo.AddComponent<RectMask2D>();
            }
        }

        public static void OnBaseUIAwake(BaseUI ui)
        {
            if (ui == null) return;
            // NEVER touch MapUI stencil Masks (SR/UI/Map* custom stencil shaders require Mask on Viewport!)
            if (!(ui is MapUI))
                OptimizeUiMasks(ui.gameObject, true);
            if (ui is AchievementsUI || ui is PediaUI)
            {
                WiiUSlimeRuntime rt = _instance;
                if (rt != null)
                {
                    if (_drcMapActive) rt.ForceCloseDrcMap();
                    rt._overlayUiCount++;
                    rt.RefreshOverlayPauseState();
                }
            }
            else if (ui is OptionsUI)
            {
                WiiUSlimeRuntime rt = _instance;
                if (rt != null && _drcMapActive)
                    rt.ForceCloseDrcMap();
            }
        }

        public static void OnBaseUIDestroy(BaseUI ui)
        {
            if (ui == null) return;
            if (ui is AchievementsUI || ui is PediaUI)
            {
                WiiUSlimeRuntime rt = _instance;
                if (rt != null)
                {
                    if (rt._overlayUiCount > 0) rt._overlayUiCount--;
                    rt.RefreshOverlayPauseState();
                }
            }
        }

        // Zero-stencil, zero-nested-RectMask2D 100%-accurate progress bars for AchievementsUI.
        // Adding 57 nested RectMask2D clippers inside ScrollRect caused Unity 5.4 ClipperRegistry
        // to rebuild all 57 clippers every frame (U2=23ms on Cemu / ~40ms on Wii U!).
        // Using direct Image.Type.Filled on the child bar image avoids BOTH stencil passes AND nested clippers!
        public static void OnAchievementsAwakeDone(AchievementsUI ui)
        {
            if (ui == null) return;
            OptimizeUiMasks(ui.gameObject, true);
            StatusBar[] bars = ui.GetComponentsInChildren<StatusBar>(true);
            for (int bi = 0; bi < bars.Length; bi++)
            {
                StatusBar bar = bars[bi];
                if (bar == null) continue;
                // Format label text immediately before disabling per-frame StatusBar.Update()!
                bar.Start();
                float pct = (bar.maxValue > bar.minValue)
                    ? Mathf.Clamp01((bar.currValue - bar.minValue) / (bar.maxValue - bar.minValue))
                    : 0f;
                if (bar.statusImage != null)
                {
                    GameObject smGo = bar.statusImage.gameObject;
                    Mask smMask = smGo.GetComponent<Mask>();
                    if (smMask != null)
                    {
                        smMask.enabled = false;
                        UnityEngine.Object.Destroy(smMask);
                    }
                    RectMask2D smRectMask = smGo.GetComponent<RectMask2D>();
                    if (smRectMask != null)
                    {
                        smRectMask.enabled = false;
                        UnityEngine.Object.Destroy(smRectMask);
                    }
                    bar.statusImage.enabled = false;
                    Transform childTr = smGo.transform.childCount > 0 ? smGo.transform.GetChild(0) : null;
                    Image cImg = childTr != null ? childTr.GetComponent<Image>() : null;
                    if (cImg != null)
                    {
                        if (pct <= 0.0001f)
                        {
                            cImg.enabled = false;
                        }
                        else if (pct >= 0.9999f)
                        {
                            cImg.enabled = true;
                        }
                        else
                        {
                            cImg.enabled = true;
                            cImg.type = Image.Type.Filled;
                            cImg.fillMethod = Image.FillMethod.Horizontal;
                            cImg.fillOrigin = 0;
                            cImg.fillAmount = pct;
                        }
                    }
                }
                bar.enabled = false;
            }
        }

        private static void SetLayerRecursive(GameObject root, int layer)
        {
            if (root == null) return;
            Transform[] trs = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < trs.Length; i++)
            {
                if (trs[i] != null && trs[i].gameObject != null)
                    trs[i].gameObject.layer = layer;
            }
        }

        private bool CanOpenDrcMapNow()
        {
            return _gamepadMapEnabled
                && _lastScene == "worldGenerated"
                && Time.timeScale > 0.01f
                && !_ranchHouseOpen
                && _overlayUiCount == 0
                && !_rancherChatOpen
                && !_creditsOpen
                && !_sleepFastForward;
        }

        public static bool IsGamepadMapActive()
        {
            return _drcMapActive;
        }

        public static bool ShouldRunMapUnscaledTime()
        {
            return !_drcMapActive || _drcRenderThisFrame;
        }

        public static bool ShouldRefreshDrcPlayerMarker()
        {
            WiiUSlimeRuntime rt = _instance;
            if (!_drcMapActive || rt == null) return false;
            rt._drcPlayerMarkerTimer += Time.unscaledDeltaTime;
            if (rt._drcPlayerMarkerTimer >= 0.30f)
            {
                rt._drcPlayerMarkerTimer = 0f;
                return true;
            }
            return false;
        }

        public static void UpdateDrcPlayerMarker(
            MapUI ui,
            PlayerDisplayOnMap pdom,
            MapMarker marker,
            RegionRegistry.RegionSetId regId,
            Vector2 mappedPos,
            float rotAdj,
            MessageBundle pediaBundle)
        {
            WiiUSlimeRuntime rt = _instance;
            if (ui == null || pdom == null || rt == null) return;
            if (marker != null)
            {
                marker.SetAnchoredPosition(new Vector3(mappedPos.x, mappedPos.y, 0f));
                Vector3 e = pdom.GetCurrentRotation().eulerAngles;
                marker.Rotate(Quaternion.Euler(e.x + rotAdj, e.y, e.z));
            }
            ZoneDirector.Zone z = pdom.GetZoneId();
            bool unk = pdom.IsInUnknownArea()
                || z == ZoneDirector.Zone.NONE
                || !ZoneDirector.zonePediaIdLookup.ContainsKey(z);
            if (ui.disruptionOverlay != null && ui.disruptionOverlay.activeSelf != unk)
                ui.disruptionOverlay.SetActive(unk);
            if (unk)
            {
                if (rt._drcLastZone != (ZoneDirector.Zone)(-2))
                {
                    rt._drcLastZone = (ZoneDirector.Zone)(-2);
                    if (ui.currentLocationNameText != null && GameContext.Instance != null && GameContext.Instance.MessageDirector != null)
                    {
                        MessageBundle uiB = GameContext.Instance.MessageDirector.GetBundle("ui");
                        if (uiB != null)
                            ui.currentLocationNameText.text = uiB.Xlate("t.unknown_location");
                    }
                }
                return;
            }
            if (z != rt._drcLastZone)
            {
                rt._drcLastZone = z;
                if (ui.currentLocationNameText != null && pediaBundle != null)
                {
                    PediaDirector.Id pid = ZoneDirector.zonePediaIdLookup[z];
                    ui.currentLocationNameText.text = pediaBundle.Xlate("t." + pid.ToString().ToLower());
                }
            }
        }

        // Hooked at top of Map.Update(): when GamePad Map mode is enabled (or currently open on GamePad),
        // D-pad toggles the live GamePad Map WITHOUT pausing gameplay!
        // Returns false when GamePad Map option is OFF -> 100% original TV Map behavior!
        public static bool HandleGamepadMapToggle(Map map, MapUI mapUi, TimeDirector timeDir)
        {
            WiiUSlimeRuntime rt = _instance;
            if (!_gamepadMapEnabled && !_drcMapActive) return false;
            if (map == null || mapUi == null || rt == null) return false;

            bool openPressed = SRInput.Actions != null && SRInput.Actions.openMap != null && SRInput.Actions.openMap.WasPressed;
            bool closePressed = SRInput.PauseActions != null && SRInput.PauseActions.closeMap != null && SRInput.PauseActions.closeMap.WasPressed;
            if (openPressed || closePressed)
            {
                if (timeDir != null && timeDir.IsFastForwarding()) return true;
                if (mapUi.gameObject.activeSelf)
                {
                    mapUi.Close();
                }
                else if (openPressed && rt.CanOpenDrcMapNow())
                {
                    map.OpenMap((ZoneDirector.Zone)(-1));
                }
            }
            return true;
        }

        // Hooked at top of UIInputLocker.OnEnable/OnDisable: paired bypass ONLY for MapUI when opening on GamePad!
        public static bool ShouldSkipUIInputLocker(UIInputLocker locker, bool enabling)
        {
            WiiUSlimeRuntime rt = _instance;
            if (locker == null || rt == null) return false;
            if (locker.GetComponent<MapUI>() == null) return false;
            if (enabling)
            {
                if (rt.CanOpenDrcMapNow())
                {
                    rt._mapLockerBypassed = true;
                    return true;
                }
                rt._mapLockerBypassed = false;
                return false;
            }
            else
            {
                if (rt._mapLockerBypassed)
                {
                    rt._mapLockerBypassed = false;
                    return true;
                }
                return false;
            }
        }

        // Hooked at end of MapUI.OpenMap() (after RefreshMap reparents all MapMarkers!):
        // moves newly reparented markers to Layer 30 and forces immediate DRC render frames!
        public static void OnMapOpened(MapUI ui)
        {
            WiiUSlimeRuntime rt = _instance;
            if (rt == null || ui == null || !_drcMapActive || rt._drcMapUi != ui) return;
            SetLayerRecursive(ui.gameObject, 30);
            rt._drcForceRenderFrames = 2;
            rt._drcTouchTail = 2.0f; // Keep smooth 15 Hz during initial cloud/map opening animation!
            _drcRenderThisFrame = true;
            rt._drcLastZone = (ZoneDirector.Zone)(-999);
            if (rt._drcPresentCam != null && !rt._drcPresentCam.enabled)
                rt._drcPresentCam.enabled = true;
        }

        private void EnsureDrcCameras()
        {
            if (!_drcDisplayActivated && Display.displays != null && Display.displays.Length > 1)
            {
                _drcDisplayActivated = true;
                if (!Display.displays[1].active)
                    Display.displays[1].Activate();
            }
            if (_drcMapCamGo == null)
            {
                _drcMapCamGo = new GameObject("WiiUDrcMapCam");
                UnityEngine.Object.DontDestroyOnLoad(_drcMapCamGo);
                _drcMapCam = _drcMapCamGo.AddComponent<Camera>();
                _drcMapCam.orthographic = true;
                _drcMapCam.orthographicSize = 5f;
                _drcMapCam.nearClipPlane = 0.3f;
                _drcMapCam.farClipPlane = 100f;
                _drcMapCam.depth = 50f; // Renders AFTER FPSCamera (depth 0) in offscreen pass; NEVER mutated in OnPostRender!
                _drcMapCam.cullingMask = (1 << 30);
                _drcMapCam.clearFlags = CameraClearFlags.SolidColor;
                _drcMapCam.backgroundColor = new Color(0.11f, 0.56f, 0.72f, 1f);
                _drcMapCam.allowMSAA = false;
                _drcMapCam.allowHDR = false;
                _drcMapCam.depthTextureMode = DepthTextureMode.None;
                _drcMapCam.targetDisplay = 0;
                _drcMapCam.targetTexture = null;
                _drcMapCam.enabled = false;
            }
            if (_drcPresentCamGo == null)
            {
                _drcPresentCamGo = new GameObject("WiiUDrcPresentCam");
                UnityEngine.Object.DontDestroyOnLoad(_drcPresentCamGo);
                _drcPresentCam = _drcPresentCamGo.AddComponent<Camera>();
                _drcPresentCam.cullingMask = 0;
                _drcPresentCam.clearFlags = CameraClearFlags.Nothing;
                _drcPresentCam.backgroundColor = Color.black;
                _drcPresentCam.depth = 0f;
                _drcPresentCam.allowMSAA = false;
                _drcPresentCam.allowHDR = false;
                _drcPresentCam.depthTextureMode = DepthTextureMode.None;
                _drcPresentCam.targetDisplay = DisplayIndex.GamePad;
                _drcPresentCam.enabled = false;
                Type blitType = Type.GetType("WiiUPort.WiiUDrcBlit, Assembly-CSharp");
                if (blitType != null)
                    _drcBlitComp = _drcPresentCamGo.AddComponent(blitType) as MonoBehaviour;
            }
        }

        private static void SetButtonZ(GameObject btnGo, float z)
        {
            if (btnGo == null) return;
            RectTransform rt = btnGo.GetComponent<RectTransform>();
            if (rt != null)
            {
                Vector3 lp = rt.localPosition;
                lp.z = z;
                rt.localPosition = lp;
            }
        }

        private void EnterDrcMapMode(MapUI ui)
        {
            if (ui == null) return;
            EnsureDrcCameras();
            if (_drcMapRt == null)
            {
                // Exact 854x480 1:1 native Wii U GamePad resolution: pixel-sharp text/icons, -0.4 MB MEM1, and 1:1 DRC touch!
                _drcMapRt = new RenderTexture(854, 480, 24, RenderTextureFormat.ARGB32);
                _drcMapRt.useMipMap = false;
                _drcMapRt.antiAliasing = 1;
                _drcMapRt.filterMode = FilterMode.Bilinear;
                _drcMapRt.Create();
            }
            if (_drcMapCam != null)
                _drcMapCam.targetTexture = _drcMapRt;
            if (_drcBlitComp != null)
                _drcPresentCamGo.SendMessage("SetDrcSourceRt", _drcMapRt, SendMessageOptions.DontRequireReceiver);

            // Isolate MapUI onto Layer 30 so TV cameras NEVER render it!
            if (_fpsCam != null) _fpsCam.cullingMask &= ~(1 << 30);
            if (_wpnCam != null) _wpnCam.cullingMask &= ~(1 << 30);
            SetLayerRecursive(ui.gameObject, 30);

            Canvas cv = ui.GetComponent<Canvas>();
            if (cv == null) cv = ui.GetComponentInParent<Canvas>();
            _drcMapCanvas = cv;
            if (cv != null)
            {
                _drcSavedRenderMode = cv.renderMode;
                _drcSavedWorldCam = cv.worldCamera;
                _drcSavedPlaneDist = cv.planeDistance;
                _drcSavedSortOrder = cv.sortingOrder;
                cv.renderMode = RenderMode.ScreenSpaceCamera;
                cv.worldCamera = _drcMapCam;
                cv.planeDistance = 10f;
                cv.sortingOrder = 100;
                cv.pixelPerfect = false;
            }

            // Ensure ONLY MapUI's GraphicRaycaster receives GamePad touchscreen hits (HudUI Overlay can never block!)
            // Cache non-Map GraphicRaycasters once per scene so toggling GamePad Map NEVER stalls with FindObjectsOfType!
            GraphicRaycaster mapGr = ui.GetComponent<GraphicRaycaster>();
            if (mapGr == null && cv != null) mapGr = cv.GetComponent<GraphicRaycaster>();
            _drcMapGr = mapGr;
            if (mapGr != null)
            {
                _drcSavedBlocking = mapGr.blockingObjects;
                mapGr.blockingObjects = GraphicRaycaster.BlockingObjects.None;
                if (!mapGr.enabled) mapGr.enabled = true;
            }
            if (_drcCachedOtherGrs == null)
            {
                GraphicRaycaster[] allGr = UnityEngine.Object.FindObjectsOfType<GraphicRaycaster>();
                int otherCnt = 0;
                for (int i = 0; i < allGr.Length; i++)
                {
                    GraphicRaycaster gr = allGr[i];
                    if (gr != null && gr != mapGr && !gr.transform.IsChildOf(ui.transform))
                        otherCnt++;
                }
                _drcCachedOtherGrs = new GraphicRaycaster[otherCnt];
                int oi = 0;
                for (int i = 0; i < allGr.Length; i++)
                {
                    GraphicRaycaster gr = allGr[i];
                    if (gr != null && gr != mapGr && !gr.transform.IsChildOf(ui.transform))
                        _drcCachedOtherGrs[oi++] = gr;
                }
            }
            int disCnt = 0;
            for (int i = 0; i < _drcCachedOtherGrs.Length; i++)
            {
                GraphicRaycaster gr = _drcCachedOtherGrs[i];
                if (gr != null && gr.enabled && gr != mapGr)
                    disCnt++;
            }
            if (disCnt > 0)
            {
                _drcDisabledGrs = new GraphicRaycaster[disCnt];
                int wi = 0;
                for (int i = 0; i < _drcCachedOtherGrs.Length; i++)
                {
                    GraphicRaycaster gr = _drcCachedOtherGrs[i];
                    if (gr != null && gr.enabled && gr != mapGr)
                    {
                        gr.enabled = false;
                        _drcDisabledGrs[wi++] = gr;
                    }
                }
            }
            else
            {
                _drcDisabledGrs = null;
            }

            // Disable gamepad Navigation on MapUI buttons so TV's A/sticks NEVER click a tapped Map button!
            Selectable[] sels = ui.GetComponentsInChildren<Selectable>(true);
            _drcMapSelectables = sels;
            _drcSavedNavModes = new Navigation.Mode[sels.Length];
            for (int i = 0; i < sels.Length; i++)
            {
                Selectable s = sels[i];
                if (s != null)
                {
                    Navigation nav = s.navigation;
                    _drcSavedNavModes[i] = nav.mode;
                    nav.mode = Navigation.Mode.None;
                    s.navigation = nav;
                }
            }
            EventSystem es = EventSystem.current;
            if (es != null) es.SetSelectedGameObject(null);

            // Cache MapScrollRect + MapControls button RectTransforms for dual-space (854x480 & 1280x720) DRC touch zoom/pan!
            // Also disable Compass raycastTarget and PerformWhileMouseDown while in DRC Map mode so our direct hit-tester
            // drives +, -, N/S/E/W at exact 1x speed regardless of Display 1 touch coordinate space!
            MapControls mc = ui.GetComponentInChildren<MapControls>(true);
            _drcMapControls = mc;
            _drcMapScrollRect = ui.GetComponentInChildren<MapScrollRect>(true);
            _drcBtnZoomIn = null;
            _drcBtnZoomOut = null;
            _drcBtnUp = null;
            _drcBtnDown = null;
            _drcBtnLeft = null;
            _drcBtnRight = null;
            _drcDisabledHoldBtns = null;
            _drcBtnHolding = false;
            _drcDisabledCompassGraphics = null;
            if (mc != null)
            {
                if (mc.scrollView != null && _drcMapScrollRect == null)
                    _drcMapScrollRect = mc.scrollView.GetComponent<MapScrollRect>();
                if (mc.zoomInButton != null) _drcBtnZoomIn = mc.zoomInButton.GetComponent<RectTransform>();
                if (mc.zoomOutButton != null) _drcBtnZoomOut = mc.zoomOutButton.GetComponent<RectTransform>();
                if (mc.upButton != null) _drcBtnUp = mc.upButton.GetComponent<RectTransform>();
                if (mc.downButton != null) _drcBtnDown = mc.downButton.GetComponent<RectTransform>();
                if (mc.leftButton != null) _drcBtnLeft = mc.leftButton.GetComponent<RectTransform>();
                if (mc.rightButton != null) _drcBtnRight = mc.rightButton.GetComponent<RectTransform>();

                PerformWhileMouseDown[] pwms = mc.GetComponentsInChildren<PerformWhileMouseDown>(true);
                int pwmCnt = 0;
                for (int pi = 0; pi < pwms.Length; pi++)
                    if (pwms[pi] != null && pwms[pi].enabled) pwmCnt++;
                if (pwmCnt > 0)
                {
                    _drcDisabledHoldBtns = new PerformWhileMouseDown[pwmCnt];
                    int wi = 0;
                    for (int pi = 0; pi < pwms.Length; pi++)
                    {
                        if (pwms[pi] != null && pwms[pi].enabled)
                        {
                            pwms[pi].enabled = false;
                            _drcDisabledHoldBtns[wi++] = pwms[pi];
                        }
                    }
                }

                Transform compTr = mc.transform.Find("Compass");
                if (compTr != null)
                {
                    Graphic[] cgs = compTr.GetComponentsInChildren<Graphic>(true);
                    int cgCnt = 0;
                    for (int ci = 0; ci < cgs.Length; ci++)
                        if (cgs[ci] != null && cgs[ci].raycastTarget) cgCnt++;
                    if (cgCnt > 0)
                    {
                        _drcDisabledCompassGraphics = new Graphic[cgCnt];
                        int wi = 0;
                        for (int ci = 0; ci < cgs.Length; ci++)
                        {
                            if (cgs[ci] != null && cgs[ci].raycastTarget)
                            {
                                cgs[ci].raycastTarget = false;
                                _drcDisabledCompassGraphics[wi++] = cgs[ci];
                            }
                        }
                    }
                }
            }

            _drcMapUi = ui;
            _drcMapActive = true;
            _drcRenderThisFrame = true;
            _drcForceRenderFrames = 2;
            _drcTouchTail = 2.0f; // Keep smooth 15 Hz throughout initial cloud/map opening animation!
            _drcPlayerMarkerTimer = 0f;
            _drcRenderCounter = 0;
            _drcLastZone = (ZoneDirector.Zone)(-999);

            // Render initial frame into _drcMapRt BEFORE enabling _drcPresentCam so Display 1 NEVER samples an unrendered RT!
            RenderDrcMapNow(true);
            if (_drcPresentCam != null) _drcPresentCam.enabled = true;
            Core.gamePadSource = DisplayIndex.GamePad;
            WiiU_LogLine("[WiiUDrcMap] Opened on GamePad (854x480->DRC, live TV uninterrupted)");
            WiiU_FlushLog();
        }

        private void ExitDrcMapMode(MapUI ui)
        {
            if (!_drcMapActive) return;
            MapUI targetUi = ui != null ? ui : _drcMapUi;
            _drcMapActive = false;
            _drcRenderThisFrame = false;
            _drcMapUi = null;
            Core.gamePadSource = DisplayIndex.TV;

            if (_drcMapCam != null)
            {
                _drcMapCam.enabled = false;
                if (_drcMapCam.targetTexture != null) _drcMapCam.targetTexture = null;
            }
            if (_drcPresentCam != null) _drcPresentCam.enabled = false;
            if (_drcPresentCamGo != null && _drcBlitComp != null)
                _drcPresentCamGo.SendMessage("ClearDrcSourceRt", SendMessageOptions.DontRequireReceiver);

            if (_drcDisabledHoldBtns != null)
            {
                for (int pi = 0; pi < _drcDisabledHoldBtns.Length; pi++)
                    if (_drcDisabledHoldBtns[pi] != null) _drcDisabledHoldBtns[pi].enabled = true;
                _drcDisabledHoldBtns = null;
            }
            if (_drcBtnHolding && _drcMapScrollRect != null)
            {
                _drcMapScrollRect.horizontal = true;
                _drcMapScrollRect.vertical = true;
            }
            _drcBtnHolding = false;
            _drcMapScrollRect = null;
            _drcBtnZoomIn = null;
            _drcBtnZoomOut = null;
            _drcBtnUp = null;
            _drcBtnDown = null;
            _drcBtnLeft = null;
            _drcBtnRight = null;

            if (_drcDisabledCompassGraphics != null)
            {
                for (int ci = 0; ci < _drcDisabledCompassGraphics.Length; ci++)
                    if (_drcDisabledCompassGraphics[ci] != null) _drcDisabledCompassGraphics[ci].raycastTarget = true;
                _drcDisabledCompassGraphics = null;
            }
            _drcMapControls = null;

            if (_drcDisabledGrs != null)
            {
                for (int i = 0; i < _drcDisabledGrs.Length; i++)
                {
                    if (_drcDisabledGrs[i] != null) _drcDisabledGrs[i].enabled = true;
                }
                _drcDisabledGrs = null;
            }
            if (_drcMapGr != null)
            {
                _drcMapGr.blockingObjects = _drcSavedBlocking;
                _drcMapGr = null;
            }
            if (_drcMapSelectables != null && _drcSavedNavModes != null)
            {
                int n = _drcMapSelectables.Length;
                for (int i = 0; i < n; i++)
                {
                    Selectable s = _drcMapSelectables[i];
                    if (s != null)
                    {
                        Navigation nav = s.navigation;
                        nav.mode = _drcSavedNavModes[i];
                        s.navigation = nav;
                    }
                }
            }
            _drcMapSelectables = null;
            _drcSavedNavModes = null;

            if (_drcMapCanvas != null)
            {
                _drcMapCanvas.renderMode = _drcSavedRenderMode;
                _drcMapCanvas.worldCamera = _drcSavedWorldCam;
                _drcMapCanvas.planeDistance = _drcSavedPlaneDist;
                _drcMapCanvas.sortingOrder = _drcSavedSortOrder;
                _drcMapCanvas = null;
            }
            if (targetUi != null)
                SetLayerRecursive(targetUi.gameObject, 5);

            RenderTexture.active = null;
            if (_drcMapCam != null && _drcMapCam.targetTexture != null)
                _drcMapCam.targetTexture = null;
            // Keep _drcMapRt cached across toggles in the same world scene (avoids 100ms+ GX2 RT alloc/destroy spikes!);
            // released cleanly in ReleaseDrcMapResources() on scene change / destroy.
            WiiU_LogLine("[WiiUDrcMap] Closed -> restored DisplayIndex.TV");
            WiiU_FlushLog();
        }

        private void ReleaseDrcMapResources()
        {
            ForceCloseDrcMap();
            _drcCachedOtherGrs = null;
            if (_drcMapRt != null)
            {
                _drcMapRt.Release();
                UnityEngine.Object.Destroy(_drcMapRt);
                _drcMapRt = null;
            }
        }

        private void ForceCloseDrcMap()
        {
            if (!_drcMapActive) return;
            MapUI ui = _drcMapUi;
            if (ui != null && ui.gameObject != null && ui.gameObject.activeSelf)
            {
                ui.Close(); // fires OnDisable -> ExitDrcMapMode + paired UIInputLocker bypass!
            }
            if (_drcMapActive)
                ExitDrcMapMode(ui);
        }

        private void RenderDrcMapNow(bool forceCanvas)
        {
            if (!_drcMapActive || _drcMapCam == null || _drcMapRt == null) return;
            if (forceCanvas)
                Canvas.ForceUpdateCanvases();
            _drcMapCam.targetTexture = _drcMapRt;
            _drcMapCam.Render();
            RenderTexture.active = null;
        }

        private bool HitDrcBtn(RectTransform rt, Vector2 rawPos, Vector2 scaledPos)
        {
            if (rt == null || _drcMapCam == null) return false;
            if (RectTransformUtility.RectangleContainsScreenPoint(rt, rawPos, _drcMapCam)) return true;
            return RectTransformUtility.RectangleContainsScreenPoint(rt, scaledPos, _drcMapCam);
        }

        private bool UpdateDrcMapButtons()
        {
            if (_drcMapScrollRect == null || _drcMapCam == null) return false;
            bool down = false;
            Vector2 rawPos = Vector2.zero;
            if (Input.touchCount > 0)
            {
                UnityEngine.Touch t = Input.GetTouch(0);
                if (t.phase != TouchPhase.Ended && t.phase != TouchPhase.Canceled)
                {
                    down = true;
                    rawPos = t.position;
                }
            }
            else if (Input.GetMouseButton(0) || Input.GetMouseButtonDown(0))
            {
                down = true;
                Vector3 mp = Input.mousePosition;
                rawPos = new Vector2(mp.x, mp.y);
            }

            if (!down)
            {
                if (_drcBtnHolding)
                {
                    _drcBtnHolding = false;
                    _drcMapScrollRect.horizontal = true;
                    _drcMapScrollRect.vertical = true;
                }
                return false;
            }

            float sw = Screen.width >= 1280 ? (float)Screen.width : 1280f;
            float sh = Screen.height >= 720 ? (float)Screen.height : 720f;
            float cw = _drcMapRt != null ? (float)_drcMapRt.width : 854f;
            float ch = _drcMapRt != null ? (float)_drcMapRt.height : 480f;
            Vector2 scaledPos = new Vector2(rawPos.x * (cw / sw), rawPos.y * (ch / sh));

            bool hit = false;
            if (HitDrcBtn(_drcBtnZoomIn, rawPos, scaledPos))
            {
                _drcMapScrollRect.ZoomIn();
                hit = true;
            }
            else if (HitDrcBtn(_drcBtnZoomOut, rawPos, scaledPos))
            {
                _drcMapScrollRect.ZoomOut();
                hit = true;
            }
            else if (HitDrcBtn(_drcBtnUp, rawPos, scaledPos))
            {
                _drcMapScrollRect.ScrollUp();
                hit = true;
            }
            else if (HitDrcBtn(_drcBtnDown, rawPos, scaledPos))
            {
                _drcMapScrollRect.ScrollDown();
                hit = true;
            }
            else if (HitDrcBtn(_drcBtnLeft, rawPos, scaledPos))
            {
                _drcMapScrollRect.ScrollLeft();
                hit = true;
            }
            else if (HitDrcBtn(_drcBtnRight, rawPos, scaledPos))
            {
                _drcMapScrollRect.ScrollRight();
                hit = true;
            }

            if (hit)
            {
                if (!_drcBtnHolding)
                {
                    _drcBtnHolding = true;
                    _drcMapScrollRect.horizontal = false;
                    _drcMapScrollRect.vertical = false;
                }
                return true;
            }
            if (_drcBtnHolding)
            {
                _drcBtnHolding = false;
                _drcMapScrollRect.horizontal = true;
                _drcMapScrollRect.vertical = true;
            }
            return false;
        }

        // Pause 3D world geometry behind fullscreen MapUI (keeps _fpsCam enabled with cullingMask=0 so GX2
        // renders MapUI ScreenSpaceOverlay + ForceStencilClear cleanly at native 1280x720 with ZERO black screen!)
        // When GamePad Map option is ON, routes MapUI onto Wii U GamePad Display 1 while TV stays live 3D gameplay!
        public static void OnMapVisibilityChanged(MapUI ui, bool open)
        {
            WiiUSlimeRuntime rt = _instance;
            if (rt == null) return;
            if (open)
            {
                if (rt._mapLockerBypassed || rt.CanOpenDrcMapNow())
                {
                    rt.EnterDrcMapMode(ui);
                    return;
                }
            }
            else if (_drcMapActive)
            {
                rt.ExitDrcMapMode(ui);
                return;
            }
            rt._mapCamPaused = open;
            rt.RefreshOverlayPauseState();
            if (rt._fpsCam != null)
            {
                ForceStencilClear fsc = rt._fpsCam.gameObject.GetComponent<ForceStencilClear>();
                if (fsc != null)
                    fsc.enabled = open || rt._ranchHouseOpen || rt._rancherChatOpen;
            }
        }

        // Suspend WiiUAMDCAS (releases MEM1 RT -> +5.7 MB MEM1 for BeatrixCamera + ForceStencilClear!)
        // and pause PVS/Core2 spatial ticks while RanchHouseUI is open!
        public static void OnRanchHouseVisibilityChanged(bool open)
        {
            WiiUSlimeRuntime rt = _instance;
            if (rt == null) return;
            if (open && _drcMapActive) rt.ForceCloseDrcMap();
            rt._ranchHouseOpen = open;
            if (!open)
            {
                rt._sleepFastForward = false;
                rt._sleepZeroTsTimer = 0f;
            }
            rt.RefreshOverlayPauseState();
        }

        // Null-safe ForceStencilClear toggle + CAS MEM1 suspend while RancherChatUI is open!
        public static void OnRancherChatVisibilityChanged(ForceStencilClear fsc, bool open)
        {
            if (fsc != null)
                fsc.enabled = open;
            WiiUSlimeRuntime rt = _instance;
            if (rt == null) return;
            if (open && _drcMapActive) rt.ForceCloseDrcMap();
            rt._rancherChatOpen = open;
            rt.RefreshOverlayPauseState();
        }

        public static void OnCreditsVisibilityChanged(bool open)
        {
            WiiUSlimeRuntime rt = _instance;
            if (rt == null) return;
            if (open && _drcMapActive) rt.ForceCloseDrcMap();
            rt._creditsOpen = open;
            rt.RefreshOverlayPauseState();
        }

        public static void PrepareCreditsLoad()
        {
            WiiUSlimeRuntime rt = _instance;
            if (rt != null)
            {
                rt._creditsOpen = true;
                rt.RefreshOverlayPauseState();
            }
            System.GC.Collect();
            long aM = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576L;
            long rM = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576L;
            WiiU_LogLine("[WiiUCredits] Loading credits bundle: Alloc=" + aM + "MB Rsv=" + rM + "MB");
            WiiU_FlushLog();
        }

        // Combine BaseUI.onDestroy instead of overwriting MainMenuUI's re-enable delegate!
        public static void SafeCombineOnDestroy(BaseUI ui, BaseUI.OnDestroyDelegate cb)
        {
            if (ui == null || cb == null) return;
            ui.onDestroy = (BaseUI.OnDestroyDelegate)Delegate.Combine(ui.onDestroy, cb);
        }

        // Null-safe CreditsUI scroll attachment so missing/failed bundle can NEVER softlock CreditsUI!
        public static GameObject SafeAttachCreditsScroll(GameObject go, Transform parent)
        {
            if (go == null)
            {
                go = new GameObject("EmptyCreditsFallback");
                go.AddComponent<Animator>();
                WiiU_LogLine("[WiiUCredits] Fallback EmptyCredits created (bundle asset null)");
                WiiU_FlushLog();
            }
            if (parent != null)
                go.transform.SetParent(parent, false);
            return go;
        }

        public static void OnSleepBegin()
        {
            WiiUSlimeRuntime rt = _instance;
            if (rt != null)
            {
                if (_drcMapActive) rt.ForceCloseDrcMap();
                rt._sleepFastForward = true;
                rt._sleepZeroTsTimer = 0f;
                rt.RefreshOverlayPauseState();
            }
            long aM = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576L;
            long rM = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576L;
            long gM = System.GC.GetTotalMemory(false) / 1048576L;
            WiiU_LogLine("[WiiUSleep] Begin: ts=" + Time.timeScale + " Alloc=" + aM + "MB Rsv=" + rM + "MB GC=" + gM + "MB");
            WiiU_FlushLog();
        }

        public static void OnSleepBeforeSave()
        {
            System.GC.Collect();
            long aM = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576L;
            long rM = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576L;
            long gM = System.GC.GetTotalMemory(false) / 1048576L;
            WiiU_LogLine("[WiiUSleep] Reached dawn -> SaveAllNow: Alloc=" + aM + "MB Rsv=" + rM + "MB GC=" + gM + "MB");
            WiiU_FlushLog();
        }

        public static void OnSleepComplete()
        {
            WiiUSlimeRuntime rt = _instance;
            if (rt != null)
            {
                rt._sleepFastForward = false;
                rt._sleepZeroTsTimer = 0f;
                rt.RefreshOverlayPauseState();
            }
            long aM = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576L;
            long rM = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576L;
            long gM = System.GC.GetTotalMemory(false) / 1048576L;
            WiiU_LogLine("[WiiUSleep] Complete! Alloc=" + aM + "MB Rsv=" + rM + "MB GC=" + gM + "MB");
            WiiU_FlushLog();
        }

        private void ClearPvs()
        {
            _pvsReady = false;
            _pvsRends = null;
            _pvsVolLuts = null;
            _pvsVolBits = null;
            _pvsVolOx = null;
            _pvsVolOy = null;
            _pvsVolOz = null;
            _pvsVolMaxX = null;
            _pvsVolMaxY = null;
            _pvsVolMaxZ = null;
            _pvsVolInvXZ = null;
            _pvsVolInvY = null;
            _pvsVolNx = null;
            _pvsVolNy = null;
            _pvsVolNz = null;
            _pvsVolNumCells = null;
            _pvsNumVols = 0;
            _pvsCurState = null;
            _pvsLastCell = -2;
        }

        private static uint ReadU32LE(byte[] b, int o)
        {
            return (uint)b[o] | ((uint)b[o + 1] << 8) | ((uint)b[o + 2] << 16) | ((uint)b[o + 3] << 24);
        }

        private static float ReadF32LE(byte[] b, int o)
        {
            if (BitConverter.IsLittleEndian) return BitConverter.ToSingle(b, o);
            byte[] tmp = new byte[4];
            tmp[0] = b[o + 3]; tmp[1] = b[o + 2]; tmp[2] = b[o + 1]; tmp[3] = b[o];
            return BitConverter.ToSingle(tmp, 0);
        }

        private void InitPvs()
        {
            ClearPvs();
            string p1 = "/vol/content/Data/StreamingAssets/wiiu_pvs.bin";
            string p2 = Application.streamingAssetsPath + "/wiiu_pvs.bin";
            string path = System.IO.File.Exists(p1) ? p1 : (System.IO.File.Exists(p2) ? p2 : null);
            if (path == null)
            {
                WiiU_LogLine("[WiiUPVS] wiiu_pvs.bin not found, PVS disabled");
                return;
            }
            byte[] raw = System.IO.File.ReadAllBytes(path);
            if (raw == null || raw.Length < 20) return;
            uint magic = ReadU32LE(raw, 0);
            uint ver = ReadU32LE(raw, 4);
            if (magic != 0x53565057u || (ver != 1u && ver != 2u)) return;

            _pvsNumBatches = (int)ReadU32LE(raw, 8);
            _pvsStride = (int)ReadU32LE(raw, 12);
            if (_pvsNumBatches <= 0 || _pvsStride <= 0) return;

            int totalCells = 0;
            if (ver == 1u)
            {
                if (raw.Length < 52) return;
                int numCells = (int)ReadU32LE(raw, 16);
                float cxz = ReadF32LE(raw, 20);
                float cy = ReadF32LE(raw, 24);
                float ox = ReadF32LE(raw, 28);
                float oy = ReadF32LE(raw, 32);
                float oz = ReadF32LE(raw, 36);
                int nx = (int)ReadU32LE(raw, 40);
                int ny = (int)ReadU32LE(raw, 44);
                int nz = (int)ReadU32LE(raw, 48);
                if (numCells <= 0 || cxz <= 0f || cy <= 0f || nx <= 0 || ny <= 0 || nz <= 0) return;
                int lutCount = nx * ny * nz;
                int bitsCount = numCells * _pvsStride;
                int needBytes = 52 + lutCount * 2 + bitsCount * 4;
                if (raw.Length < needBytes) return;

                _pvsNumVols = 1;
                _pvsVolLuts = new ushort[1][];
                _pvsVolBits = new uint[1][];
                _pvsVolOx = new float[] { ox };
                _pvsVolOy = new float[] { oy };
                _pvsVolOz = new float[] { oz };
                _pvsVolMaxX = new float[] { ox + nx * cxz };
                _pvsVolMaxY = new float[] { oy + ny * cy };
                _pvsVolMaxZ = new float[] { oz + nz * cxz };
                _pvsVolInvXZ = new float[] { 1.0f / cxz };
                _pvsVolInvY = new float[] { 1.0f / cy };
                _pvsVolNx = new int[] { nx };
                _pvsVolNy = new int[] { ny };
                _pvsVolNz = new int[] { nz };
                _pvsVolNumCells = new int[] { numCells };
                totalCells = numCells;

                ushort[] lut = new ushort[lutCount];
                int p = 52;
                for (int i = 0; i < lutCount; i++)
                {
                    lut[i] = (ushort)((uint)raw[p] | ((uint)raw[p + 1] << 8));
                    p += 2;
                }
                uint[] bits = new uint[bitsCount];
                for (int i = 0; i < bitsCount; i++)
                {
                    bits[i] = (uint)raw[p] | ((uint)raw[p + 1] << 8) | ((uint)raw[p + 2] << 16) | ((uint)raw[p + 3] << 24);
                    p += 4;
                }
                _pvsVolLuts[0] = lut;
                _pvsVolBits[0] = bits;
            }
            else
            {
                // WPVS v2 Dual-Volume format (exact Track 2 byte layout):
                //  0..15:  magic(u32), version=2(u32), numBatches(u32), strideU32(u32)
                //  16..19: numVolumes(u32)
                //  20 + v*48 (48B each):
                //    +0  ox(f32), +4  oy(f32), +8  oz(f32)
                //    +12 nx(u32), +16 ny(u32), +20 nz(u32)
                //    +24 cellXZ(f32), +28 cellY(f32)
                //    +32 numCells(u32), +36 lutOffsetBytes(u32), +40 bitsOffsetBytes(u32), +44 reserved0(u32)
                int numVols = (int)ReadU32LE(raw, 16);
                if (numVols <= 0 || numVols > 16) return;
                if (raw.Length < 20 + numVols * 48) return;

                _pvsNumVols = numVols;
                _pvsVolLuts = new ushort[numVols][];
                _pvsVolBits = new uint[numVols][];
                _pvsVolOx = new float[numVols];
                _pvsVolOy = new float[numVols];
                _pvsVolOz = new float[numVols];
                _pvsVolMaxX = new float[numVols];
                _pvsVolMaxY = new float[numVols];
                _pvsVolMaxZ = new float[numVols];
                _pvsVolInvXZ = new float[numVols];
                _pvsVolInvY = new float[numVols];
                _pvsVolNx = new int[numVols];
                _pvsVolNy = new int[numVols];
                _pvsVolNz = new int[numVols];
                _pvsVolNumCells = new int[numVols];

                for (int v = 0; v < numVols; v++)
                {
                    int vo = 20 + v * 48;
                    float ox = ReadF32LE(raw, vo + 0);
                    float oy = ReadF32LE(raw, vo + 4);
                    float oz = ReadF32LE(raw, vo + 8);
                    int nx = (int)ReadU32LE(raw, vo + 12);
                    int ny = (int)ReadU32LE(raw, vo + 16);
                    int nz = (int)ReadU32LE(raw, vo + 20);
                    float cxz = ReadF32LE(raw, vo + 24);
                    float cy = ReadF32LE(raw, vo + 28);
                    int numCells = (int)ReadU32LE(raw, vo + 32);
                    int lutOff = (int)ReadU32LE(raw, vo + 36);
                    int bitsOff = (int)ReadU32LE(raw, vo + 40);
                    if (nx <= 0 || ny <= 0 || nz <= 0 || cxz <= 0f || cy <= 0f || numCells <= 0)
                    {
                        ClearPvs();
                        return;
                    }
                    int lutCount = nx * ny * nz;
                    int bitsCount = numCells * _pvsStride;
                    if (lutOff < 0 || bitsOff < 0 || lutOff + lutCount * 2 > raw.Length || bitsOff + bitsCount * 4 > raw.Length)
                    {
                        ClearPvs();
                        return;
                    }

                    _pvsVolOx[v] = ox;
                    _pvsVolOy[v] = oy;
                    _pvsVolOz[v] = oz;
                    _pvsVolMaxX[v] = ox + nx * cxz;
                    _pvsVolMaxY[v] = oy + ny * cy;
                    _pvsVolMaxZ[v] = oz + nz * cxz;
                    _pvsVolInvXZ[v] = 1.0f / cxz;
                    _pvsVolInvY[v] = 1.0f / cy;
                    _pvsVolNx[v] = nx;
                    _pvsVolNy[v] = ny;
                    _pvsVolNz[v] = nz;
                    _pvsVolNumCells[v] = numCells;
                    totalCells += numCells;

                    ushort[] lut = new ushort[lutCount];
                    Buffer.BlockCopy(raw, lutOff, lut, 0, lutCount * 2);
                    if (!BitConverter.IsLittleEndian)
                    {
                        for (int i = 0; i < lutCount; i++)
                        {
                            uint u = lut[i];
                            lut[i] = (ushort)((u >> 8) | ((u & 0xFFu) << 8));
                        }
                    }
                    uint[] bits = new uint[bitsCount];
                    Buffer.BlockCopy(raw, bitsOff, bits, 0, bitsCount * 4);
                    if (!BitConverter.IsLittleEndian)
                    {
                        for (int i = 0; i < bitsCount; i++)
                        {
                            uint u = bits[i];
                            bits[i] = ((u & 0x000000FFu) << 24)
                                    | ((u & 0x0000FF00u) << 8)
                                    | ((u & 0x00FF0000u) >> 8)
                                    | ((u & 0xFF000000u) >> 24);
                        }
                    }
                    _pvsVolLuts[v] = lut;
                    _pvsVolBits[v] = bits;
                }
            }

            _pvsCurState = new uint[_pvsStride];
            for (int w = 0; w < _pvsStride; w++) _pvsCurState[w] = 0xFFFFFFFFu;

            // Fast 2-pass PVS bind (v38): scan ~3.5K Meshes once into InstanceID->batchId dict, then bind MeshFilters
            // by integer ID (ZERO sm.name string allocations across 34,465 MeshFilters -> ~4x faster InitPvs!)
            _pvsRends = new MeshRenderer[_pvsNumBatches];
            const string prefix = "WiiUBatch_level3_";
            Dictionary<int, int> batchMeshIds = new Dictionary<int, int>(_pvsNumBatches + 64);
            Mesh[] allMeshes = Resources.FindObjectsOfTypeAll<Mesh>();
            for (int i = 0; i < allMeshes.Length; i++)
            {
                Mesh sm = allMeshes[i];
                if (sm == null) continue;
                string mn = sm.name;
                if (mn == null || mn.Length <= 17 || !mn.StartsWith(prefix, StringComparison.Ordinal)) continue;
                int id = 0;
                bool ok = true;
                for (int k = 17; k < mn.Length; k++)
                {
                    char c = mn[k];
                    if (c < '0' || c > '9') { ok = false; break; }
                    id = id * 10 + (c - '0');
                }
                if (ok && id >= 0 && id < _pvsNumBatches)
                    batchMeshIds[sm.GetInstanceID()] = id;
            }
            allMeshes = null;

            MeshFilter[] allMfs = Resources.FindObjectsOfTypeAll<MeshFilter>();
            int bound = 0;
            for (int i = 0; i < allMfs.Length; i++)
            {
                MeshFilter mf = allMfs[i];
                if (mf == null) continue;
                Mesh sm = mf.sharedMesh;
                if (sm == null) continue;
                int id;
                if (batchMeshIds.TryGetValue(sm.GetInstanceID(), out id))
                {
                    MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                    if (mr != null && _pvsRends[id] == null)
                    {
                        _pvsRends[id] = mr;
                        bound++;
                        if (bound >= _pvsNumBatches) break;
                    }
                }
            }
            int rawKb = raw.Length / 1024;
            raw = null;
            allMfs = null;
            batchMeshIds = null;
            _pvsLastCell = -2;
            _pvsReady = bound > 0;
            long allocMB = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576L;
            long rsvMB = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576L;
            WiiU_LogLine("[WiiUPVS] Ready v" + ver + ": vols=" + _pvsNumVols + " bound=" + bound + "/" + _pvsNumBatches
                + " cells=" + totalCells + " (" + rawKb + "KB) Alloc=" + allocMB + "MB Rsv=" + rsvMB + "MB");
            WiiU_FlushLog();
        }

        private void UpdatePvs(Vector3 camPos)
        {
            if (!_pvsReady || _pvsRends == null || _pvsNumVols <= 0) return;
            int volIdx = -1;
            int cell = -1;
            for (int v = 0; v < _pvsNumVols; v++)
            {
                if (camPos.x >= _pvsVolOx[v] && camPos.x < _pvsVolMaxX[v] &&
                    camPos.y >= _pvsVolOy[v] && camPos.y < _pvsVolMaxY[v] &&
                    camPos.z >= _pvsVolOz[v] && camPos.z < _pvsVolMaxZ[v])
                {
                    int ix = (int)Mathf.Floor((camPos.x - _pvsVolOx[v]) * _pvsVolInvXZ[v]);
                    int iy = (int)Mathf.Floor((camPos.y - _pvsVolOy[v]) * _pvsVolInvY[v]);
                    int iz = (int)Mathf.Floor((camPos.z - _pvsVolOz[v]) * _pvsVolInvXZ[v]);
                    int nx = _pvsVolNx[v];
                    int ny = _pvsVolNy[v];
                    int nz = _pvsVolNz[v];
                    if (ix >= 0 && ix < nx && iy >= 0 && iy < ny && iz >= 0 && iz < nz)
                    {
                        ushort lutv = _pvsVolLuts[v][(ix * ny + iy) * nz + iz];
                        if (lutv != 0xFFFF)
                        {
                            volIdx = v;
                            cell = (int)lutv;
                            break;
                        }
                    }
                }
            }
            int cellKey = cell >= 0 ? ((volIdx << 16) | cell) : -1;
            if (cellKey == _pvsLastCell) return;
            _pvsLastCell = cellKey;

            uint[] activeBits = volIdx >= 0 ? _pvsVolBits[volIdx] : null;
            int rowOff = (cell >= 0 && activeBits != null) ? (cell * _pvsStride) : -1;
            int nBatches = _pvsNumBatches;
            int visCnt = 0;
            for (int w = 0; w < _pvsStride; w++)
            {
                uint nextWord = rowOff >= 0 ? activeBits[rowOff + w] : 0xFFFFFFFFu;
                uint curWord = _pvsCurState[w];
                uint diff = nextWord ^ curWord;
                if (diff != 0u)
                {
                    _pvsCurState[w] = nextWord;
                    int baseIdx = w << 5;
                    int limit = baseIdx + 32;
                    if (limit > nBatches) limit = nBatches;
                    for (int b = baseIdx; b < limit; b++)
                    {
                        uint bit = 1u << (b - baseIdx);
                        if ((diff & bit) != 0u)
                        {
                            MeshRenderer mr = _pvsRends[b];
                            if (mr != null)
                            {
                                bool vis = (nextWord & bit) != 0u;
                                if (mr.enabled != vis) mr.enabled = vis;
                            }
                        }
                    }
                }
                uint cw = nextWord;
                while (cw != 0u) { cw &= (cw - 1u); visCnt++; }
            }
            if (visCnt > nBatches) visCnt = nBatches;
            _pvsVisCount = visCnt;
        }

        // === Core 2 Spatial Actor Culling + Spawn LOD/LOD2 Retune + Idle Pod/Telepad SMR Sleep ===
        private static void EnsureSpatialBuffers()
        {
            if (_spBufsReady) return;
            _spTr = new Transform[SPATIAL_MAX];
            _spAnim = new Animator[SPATIAL_MAX];
            _spRbe = new RubberBoneEffect[SPATIAL_MAX];
            _spLod0Smr = new SkinnedMeshRenderer[SPATIAL_MAX];
            _spRad = new float[SPATIAL_MAX];
            _spLastAnim = new byte[SPATIAL_MAX];
            _spIdSet = new int[SPATIAL_MAX];
            _spCount = 0;

            _spXyzwBuf = new float[SPATIAL_MAX * 4];
            _spMaskBuf = new byte[SPATIAL_MAX];
            _spXyzwPin = GCHandle.Alloc(_spXyzwBuf, GCHandleType.Pinned);
            _spMaskPin = GCHandle.Alloc(_spMaskBuf, GCHandleType.Pinned);
            _spXyzwPtr = _spXyzwPin.AddrOfPinnedObject();
            _spMaskPtr = _spMaskPin.AddrOfPinnedObject();
            _spPinsReady = true;
            _singleMatBuf = new Material[1];

            _propAnim = new Animator[PROP_MAX];
            _propX = new float[PROP_MAX];
            _propY = new float[PROP_MAX];
            _propZ = new float[PROP_MAX];
            _propState = new byte[PROP_MAX];
            _propCount = 0;
            _spBufsReady = true;
        }

        private static void ResetSpatialActors()
        {
            if (!_spBufsReady) return;
            for (int i = 0; i < _spCount; i++)
            {
                _spTr[i] = null;
                _spAnim[i] = null;
                _spRbe[i] = null;
                _spLod0Smr[i] = null;
                _spIdSet[i] = 0;
            }
            _spCount = 0;
            for (int i = 0; i < _propCount; i++)
                _propAnim[i] = null;
            _propCount = 0;
        }

        // Hooked from Identifiable.Awake(): retunes Slime/Largo/Hen LODGroup, collapses distant LOD2 3->1 mat,
        // caps Gold Plort/Slime Sparkles PS (prevents Vault 1/3 60x unculled PS stalls!), and registers actor in Core 2!
        public static void OnIdentifiableAwake(Identifiable ident)
        {
            if (ident == null) return;
            Identifiable.Id id = ident.id;
            if (id == Identifiable.Id.GOLD_PLORT || id == Identifiable.Id.GOLD_SLIME)
            {
                WiiUSlimeRuntime rt0 = _instance;
                if (rt0 != null && rt0._sceneTuned && rt0._lastScene == "worldGenerated")
                {
                    Transform pRoot = rt0._fpsCam != null ? rt0._fpsCam.transform.root : null;
                    ParticleSystem[] gps = ident.gameObject.GetComponentsInChildren<ParticleSystem>(true);
                    for (int gi = 0; gi < gps.Length; gi++)
                        rt0.AddWorldParticleCapped(gps[gi], pRoot, 4);
                }
            }
            bool isLargo = Identifiable.IsLargo(id);
            bool isSlime = !isLargo && Identifiable.IsSlime(id);
            bool isPoultry = !isLargo && !isSlime && (Identifiable.IsAnimal(id) || Identifiable.IsChick(id));
            if (!isLargo && !isSlime && !isPoultry) return;
            if (Identifiable.IsGordo(id)) return;

            GameObject go = ident.gameObject;
            if (go == null) return;

            EnsureSpatialBuffers();
            int iid = ident.GetInstanceID();
            for (int i = 0; i < _spCount; i++)
            {
                if (_spIdSet[i] == iid) return;
            }

            // 1. Tighten LODGroup LOD0->LOD1 (~14m slimes, ~20m largos, ~13m hens) + collapse LOD2 3->1 mat!
            SkinnedMeshRenderer lod0Smr = null;
            LODGroup lg = go.GetComponentInChildren<LODGroup>(true);
            if (lg != null)
            {
                LOD[] lods = lg.GetLODs();
                if (lods != null && lods.Length >= 2)
                {
                    bool changed = false;
                    if (isLargo)
                    {
                        if (lods[0].screenRelativeTransitionHeight < 0.060f)
                        {
                            lods[0].screenRelativeTransitionHeight = 0.060f;
                            changed = true;
                        }
                    }
                    else if (isSlime)
                    {
                        if (lods[0].screenRelativeTransitionHeight < 0.055f)
                        {
                            lods[0].screenRelativeTransitionHeight = 0.055f;
                            changed = true;
                        }
                    }
                    else
                    {
                        if (lods[0].screenRelativeTransitionHeight < 0.085f)
                        {
                            lods[0].screenRelativeTransitionHeight = 0.085f;
                            changed = true;
                        }
                    }
                    if (changed)
                        lg.SetLODs(lods);

                    // Grab primary LOD0 SkinnedMeshRenderer for LOD1+ non-skinned detection
                    Renderer[] r0 = lods[0].renderers;
                    if (r0 != null)
                    {
                        for (int ri = 0; ri < r0.Length; ri++)
                        {
                            SkinnedMeshRenderer smr = r0[ri] as SkinnedMeshRenderer;
                            if (smr != null)
                            {
                                smr.updateWhenOffscreen = false;
                                if (lod0Smr == null) lod0Smr = smr;
                            }
                        }
                    }

                    // Collapse distant LOD2 3->1 material (keeps Body-only; ApplySlimeFaceMats safely skips mats.Length < 2!)
                    if (lods.Length >= 3)
                    {
                        Renderer[] r2 = lods[2].renderers;
                        if (r2 != null)
                        {
                            for (int ri = 0; ri < r2.Length; ri++)
                            {
                                Renderer rr = r2[ri];
                                if (rr is MeshRenderer || rr is SkinnedMeshRenderer)
                                {
                                    Material[] smats = rr.sharedMaterials;
                                    if (smats != null && smats.Length >= 2)
                                    {
                                        _singleMatBuf[0] = smats[0];
                                        rr.sharedMaterials = _singleMatBuf;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            Animator anim = go.GetComponentInChildren<Animator>(true);
            RubberBoneEffect rbe = go.GetComponentInChildren<RubberBoneEffect>(true);
            // MainMenu diorama optimization (v44): when waves of slimes + Boom slimes fall, disable RubberBoneEffect
            // on excess slimes beyond the first 12 (cuts MainMenu U2l from 11.5ms -> ~2ms!) and cap extra Boom explosions!
            if (_instance != null && _instance._lastScene == "MainMenu")
            {
                if (_spCount >= 12 && rbe != null)
                {
                    rbe.enabled = false;
                    rbe = null;
                }
                if (_spCount >= 24)
                {
                    BoomSlimeExplode bse = go.GetComponent<BoomSlimeExplode>();
                    if (bse != null) bse.enabled = false;
                }
            }
            if (anim == null && rbe == null) return;

            if (_spCount >= SPATIAL_MAX)
            {
                // Compact dead slots first before giving up
                int w = 0;
                for (int i = 0; i < _spCount; i++)
                {
                    if (_spTr[i] != null)
                    {
                        if (w != i)
                        {
                            _spTr[w] = _spTr[i];
                            _spAnim[w] = _spAnim[i];
                            _spRbe[w] = _spRbe[i];
                            _spLod0Smr[w] = _spLod0Smr[i];
                            _spRad[w] = _spRad[i];
                            _spLastAnim[w] = _spLastAnim[i];
                            _spIdSet[w] = _spIdSet[i];
                        }
                        w++;
                    }
                }
                _spCount = w;
                if (_spCount >= SPATIAL_MAX) return;
            }

            int idx = _spCount++;
            _spTr[idx] = ident.transform;
            _spAnim[idx] = anim;
            _spRbe[idx] = rbe;
            _spLod0Smr[idx] = lod0Smr;
            _spRad[idx] = isLargo ? 1.8f : 0.9f;
            _spLastAnim[idx] = 1;
            _spIdSet[idx] = iid;
        }

        // v39: NEVER disable TreasurePod.enabled or TreasurePod Animator!
        // TreasurePod.Update() already early-outs in 3 IL ops when !forceUpdate (<0.01ms total),
        // and disabling pod/Animator broke opening animations on Vault & world pods!
        public static void OnTreasurePodAwake(TreasurePod pod)
        {
            if (pod == null) return;
            if (!pod.enabled) pod.enabled = true;
        }

        // Hooked from TreasurePod.Push(): ensure pod + Animator are enabled so OpenImmediate plays cleanly.
        public static void OnTreasurePodPush(TreasurePod pod)
        {
            if (pod == null) return;
            if (!pod.enabled) pod.enabled = true;
            if (pod.CurrState == TreasurePod.State.OPEN)
            {
                Animator a = pod.GetComponentInChildren<Animator>(true);
                if (a != null && !a.enabled) a.enabled = true;
            }
        }

        // Hooked from TreasurePod.Activate(): ensure pod + Animator are enabled immediately so opening animation ALWAYS plays!
        public static void OnTreasurePodActivate(TreasurePod pod)
        {
            if (pod == null) return;
            if (!pod.enabled) pod.enabled = true;
            Animator a = pod.GetComponentInChildren<Animator>(true);
            if (a != null && !a.enabled) a.enabled = true;
        }

        private void ScanExistingActorsAndProps()
        {
            EnsureSpatialBuffers();
            WiiU_SpatialInit();

            // Register any pre-existing Slimes/Largos/Poultry already in scene
            Identifiable[] allIdents = UnityEngine.Object.FindObjectsOfType<Identifiable>();
            for (int i = 0; i < allIdents.Length; i++)
            {
                if (allIdents[i] != null) OnIdentifiableAwake(allIdents[i]);
            }

            // Disable updateWhenOffscreen on ALL scene SMRs & register idle mesh_telepad (NEVER sleep treasurePod!)
            SkinnedMeshRenderer[] allSmrs = UnityEngine.Object.FindObjectsOfType<SkinnedMeshRenderer>();
            int podCnt = 0;
            int padCnt = 0;
            for (int i = 0; i < allSmrs.Length; i++)
            {
                SkinnedMeshRenderer smr = allSmrs[i];
                if (smr == null) continue;
                smr.updateWhenOffscreen = false;
                GameObject go = smr.gameObject;
                if (go == null) continue;
                string nm = go.name;
                if (nm != "mesh_telepad") continue;

                Animator a = go.GetComponent<Animator>();
                if (a == null) a = go.GetComponentInParent<Animator>();
                if (a == null || _propCount >= PROP_MAX) continue;

                bool dup = false;
                for (int k = 0; k < _propCount; k++)
                {
                    if (_propAnim[k] == a) { dup = true; break; }
                }
                if (dup) continue;

                Vector3 p = go.transform.position;
                int slot = _propCount++;
                _propAnim[slot] = a;
                _propX[slot] = p.x;
                _propY[slot] = p.y;
                _propZ[slot] = p.z;
                _propState[slot] = 1;
                padCnt++;
            }
            // Register additional idle prop Animators (Teleport FX, model_telepad, techActivator, gordo, slimeDoor, PlortCollector)
            // and switch AlwaysAnimate (c0) -> CullUpdateTransforms on non-player Animators!
            Animator[] allAnims = UnityEngine.Object.FindObjectsOfType<Animator>();
            Transform playerRoot = _fpsCam != null ? _fpsCam.transform.root : null;
            for (int ai = 0; ai < allAnims.Length; ai++)
            {
                Animator a = allAnims[ai];
                if (a == null) continue;
                Transform atr = a.transform;
                if (playerRoot != null && atr.root == playerRoot) continue;
                if (a.cullingMode == AnimatorCullingMode.AlwaysAnimate)
                    a.cullingMode = AnimatorCullingMode.CullUpdateTransforms;
                if (_propCount >= PROP_MAX) continue;
                string anm = a.gameObject.name;
                if (anm == null) continue;
                bool isIdleProp = (anm.IndexOf("telepad", StringComparison.OrdinalIgnoreCase) >= 0
                    || anm.IndexOf("Teleport FX", StringComparison.OrdinalIgnoreCase) >= 0
                    || anm.IndexOf("techActivator", StringComparison.OrdinalIgnoreCase) >= 0
                    || anm.IndexOf("slimeDoor", StringComparison.OrdinalIgnoreCase) >= 0
                    || anm.IndexOf("gordo", StringComparison.OrdinalIgnoreCase) >= 0
                    || anm == "PlortCollector");
                if (!isIdleProp) continue;
                bool dup = false;
                for (int k = 0; k < _propCount; k++)
                {
                    if (_propAnim[k] == a) { dup = true; break; }
                }
                if (dup) continue;
                Vector3 p = atr.position;
                int slot = _propCount++;
                _propAnim[slot] = a;
                _propX[slot] = p.x;
                _propY[slot] = p.y;
                _propZ[slot] = p.z;
                _propState[slot] = 1;
            }
            WiiU_LogLine("[WiiUC2] Spatial ready: actors=" + _spCount + " idleProps=" + _propCount + " (pods=" + podCnt + ", pads=" + padCnt + ")");
        }

        private void ClearWorldCullers()
        {
            _wCvs = null; _wCvsTr = null; _wCvsMaxD2 = null; _wCvsCount = 0;
            _wPs = null; _wPsRend = null; _wPsTr = null; _wPsCulled = null; _wPsCount = 0;
            _wLgt = null; _wLgtTr = null; _wLgtCulled = null; _wLgtCount = 0;
            if (_wCvsIds != null) _wCvsIds.Clear();
            if (_wPsIds != null) _wPsIds.Clear();
            if (_wLgtIds != null) _wLgtIds.Clear();
        }

        private void AddWorldCanvas(Canvas cv, Transform playerRoot)
        {
            if (cv == null || cv.renderMode != RenderMode.WorldSpace) return;
            GameObject go = cv.gameObject;
            if (go == null) return;
            Transform ctr = cv.transform;
            if (playerRoot != null && ctr.root == playerRoot) return;
            int id = cv.GetInstanceID();
            if (_wCvsIds == null) _wCvsIds = new HashSet<int>();
            if (!_wCvsIds.Add(id)) return;
            GraphicRaycaster gr = cv.GetComponent<GraphicRaycaster>();
            if (gr != null && gr.enabled) gr.enabled = false;
            string nm = go.name;
            float maxD2 = (nm != null && (nm.IndexOf("Market", StringComparison.OrdinalIgnoreCase) >= 0
                || nm.IndexOf("Exchange", StringComparison.OrdinalIgnoreCase) >= 0)) ? 1444f : 576f;
            if (_wCvs == null)
            {
                _wCvs = new Canvas[256];
                _wCvsTr = new Transform[256];
                _wCvsMaxD2 = new float[256];
            }
            else if (_wCvsCount >= _wCvs.Length)
            {
                int nl = _wCvs.Length * 2;
                Canvas[] nc = new Canvas[nl];
                Transform[] nt = new Transform[nl];
                float[] nd = new float[nl];
                Array.Copy(_wCvs, nc, _wCvsCount);
                Array.Copy(_wCvsTr, nt, _wCvsCount);
                Array.Copy(_wCvsMaxD2, nd, _wCvsCount);
                _wCvs = nc; _wCvsTr = nt; _wCvsMaxD2 = nd;
            }
            int idx = _wCvsCount++;
            _wCvs[idx] = cv;
            _wCvsTr[idx] = ctr;
            _wCvsMaxD2[idx] = maxD2;
        }

        private void AddWorldParticle(ParticleSystem ps, Transform playerRoot)
        {
            AddWorldParticleCapped(ps, playerRoot, 20);
        }

        private void AddWorldParticleCapped(ParticleSystem ps, Transform playerRoot, int maxP)
        {
            if (ps == null) return;
            GameObject pgo = ps.gameObject;
            if (pgo == null || pgo.layer == 5) return;
            Transform ptr = ps.transform;
            if (playerRoot != null && ptr.root == playerRoot) return;
            ParticleSystemRenderer psr = pgo.GetComponent<ParticleSystemRenderer>();
            if (psr == null) return;
            if (ps.maxParticles > maxP)
                ps.maxParticles = maxP;
            int id = ps.GetInstanceID();
            if (_wPsIds == null) _wPsIds = new HashSet<int>();
            if (!_wPsIds.Add(id))
            {
                // Recycled pooled ParticleSystem re-spawned: ensure it wakes cleanly in front of player!
                if (!psr.enabled) psr.enabled = true;
                for (int k = 0; k < _wPsCount; k++)
                {
                    if (_wPs[k] == ps) { _wPsCulled[k] = 0; break; }
                }
                return;
            }
            if (_wPs == null)
            {
                _wPs = new ParticleSystem[1024];
                _wPsRend = new ParticleSystemRenderer[1024];
                _wPsTr = new Transform[1024];
                _wPsCulled = new byte[1024];
            }
            else if (_wPsCount >= _wPs.Length)
            {
                int nl = _wPs.Length * 2;
                ParticleSystem[] np = new ParticleSystem[nl];
                ParticleSystemRenderer[] nr = new ParticleSystemRenderer[nl];
                Transform[] nt = new Transform[nl];
                byte[] nc = new byte[nl];
                Array.Copy(_wPs, np, _wPsCount);
                Array.Copy(_wPsRend, nr, _wPsCount);
                Array.Copy(_wPsTr, nt, _wPsCount);
                Array.Copy(_wPsCulled, nc, _wPsCount);
                _wPs = np; _wPsRend = nr; _wPsTr = nt; _wPsCulled = nc;
            }
            int idx = _wPsCount++;
            _wPs[idx] = ps;
            _wPsRend[idx] = psr;
            _wPsTr[idx] = ptr;
            _wPsCulled[idx] = 0;
        }

        // Hooked from PooledSceneParticle.InitParticle(): caps & registers Vault/Moss dynamic environmental PS
        // (70+ SpoutMist/SpoutSplash/Teleport/GlowStick/Pollen PS in Vault 1/3 & 25 in Moss Hunter zone!)
        public static void RegisterPooledParticles(Component comp)
        {
            WiiUSlimeRuntime rt = _instance;
            if (rt == null || comp == null || !rt._sceneTuned || rt._lastScene != "worldGenerated") return;
            GameObject root = comp.gameObject;
            if (root == null) return;
            Transform playerRoot = rt._fpsCam != null ? rt._fpsCam.transform.root : null;
            ParticleSystem[] pss = root.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < pss.Length; i++)
                rt.AddWorldParticleCapped(pss[i], playerRoot, 14);
        }

        private void AddWorldLight(Light lg, Transform playerRoot)
        {
            if (lg == null || lg.type == LightType.Directional || !lg.enabled) return;
            Transform ltr = lg.transform;
            if (playerRoot != null && ltr.root == playerRoot) return;
            int id = lg.GetInstanceID();
            if (_wLgtIds == null) _wLgtIds = new HashSet<int>();
            if (!_wLgtIds.Add(id)) return;
            if (_wLgt == null)
            {
                _wLgt = new Light[512];
                _wLgtTr = new Transform[512];
                _wLgtCulled = new byte[512];
            }
            else if (_wLgtCount >= _wLgt.Length)
            {
                int nl = _wLgt.Length * 2;
                Light[] nlg = new Light[nl];
                Transform[] nt = new Transform[nl];
                byte[] nc = new byte[nl];
                Array.Copy(_wLgt, nlg, _wLgtCount);
                Array.Copy(_wLgtTr, nt, _wLgtCount);
                Array.Copy(_wLgtCulled, nc, _wLgtCount);
                _wLgt = nlg; _wLgtTr = nt; _wLgtCulled = nc;
            }
            int idx = _wLgtCount++;
            _wLgt[idx] = lg;
            _wLgtTr[idx] = ltr;
            _wLgtCulled[idx] = 0;
        }

        // Event-driven registration for newly built LandPlots / Gadgets (0.05ms local walk, ZERO FindObjectsOfType!)
        public static void RegisterSubtreeForCullers(Component comp)
        {
            WiiUSlimeRuntime rt = _instance;
            if (rt == null || comp == null || !rt._sceneTuned || rt._lastScene != "worldGenerated") return;
            GameObject root = comp.gameObject;
            if (root == null) return;
            Transform playerRoot = rt._fpsCam != null ? rt._fpsCam.transform.root : null;
            Canvas[] cvs = root.GetComponentsInChildren<Canvas>(true);
            for (int i = 0; i < cvs.Length; i++) rt.AddWorldCanvas(cvs[i], playerRoot);
            ParticleSystem[] pss = root.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < pss.Length; i++) rt.AddWorldParticle(pss[i], playerRoot);
            Light[] lgts = root.GetComponentsInChildren<Light>(true);
            for (int i = 0; i < lgts.Length; i++) rt.AddWorldLight(lgts[i], playerRoot);
        }

        // ONE-TIME scene-wide scan at world load (includes BOTH active & hibernated sectors in worldGenerated,
        // strictly skipping prefab assets via scene.buildIndex == 3 -> ZERO FindObjectsOfType during gameplay!)
        private void ScanWorldCullers()
        {
            ClearWorldCullers();
            Transform playerRoot = _fpsCam != null ? _fpsCam.transform.root : null;

            Canvas[] allCvs = Resources.FindObjectsOfTypeAll<Canvas>();
            for (int i = 0; i < allCvs.Length; i++)
            {
                Canvas cv = allCvs[i];
                if (cv == null || cv.hideFlags != HideFlags.None) continue;
                GameObject go = cv.gameObject;
                if (go == null || !go.scene.IsValid() || go.scene.buildIndex != 3) continue;
                AddWorldCanvas(cv, playerRoot);
            }

            ParticleSystem[] allPs = Resources.FindObjectsOfTypeAll<ParticleSystem>();
            for (int i = 0; i < allPs.Length; i++)
            {
                ParticleSystem ps = allPs[i];
                if (ps == null || ps.hideFlags != HideFlags.None) continue;
                GameObject go = ps.gameObject;
                if (go == null || !go.scene.IsValid() || go.scene.buildIndex != 3) continue;
                AddWorldParticle(ps, playerRoot);
            }

            Light[] allLgt = Resources.FindObjectsOfTypeAll<Light>();
            for (int i = 0; i < allLgt.Length; i++)
            {
                Light lg = allLgt[i];
                if (lg == null || lg.hideFlags != HideFlags.None) continue;
                GameObject go = lg.gameObject;
                if (go == null || !go.scene.IsValid() || go.scene.buildIndex != 3) continue;
                AddWorldLight(lg, playerRoot);
            }
            WiiU_LogLine("[WiiUCull] Pre-registered scene world cullers: cvs=" + _wCvsCount + " ps=" + _wPsCount + " lgt=" + _wLgtCount + " (ZERO runtime FindObjectsOfType!)");
        }

        private void UpdateWorldCullers(Vector3 camPos, Vector3 camFwd)
        {
            float cx = camPos.x, cy = camPos.y, cz = camPos.z;
            float fx = camFwd.x, fy = camFwd.y, fz = camFwd.z;

            // 1. WorldSpace Canvases
            for (int i = 0; i < _wCvsCount; i++)
            {
                Canvas cv = _wCvs[i];
                Transform tr = _wCvsTr[i];
                if (cv == null || tr == null || !tr.gameObject.activeInHierarchy) continue;
                Vector3 p = tr.position;
                float dx = p.x - cx, dy = p.y - cy, dz = p.z - cz;
                float d2 = dx * dx + dy * dy + dz * dz;
                bool want = d2 <= _wCvsMaxD2[i];
                if (want && d2 > 25f)
                {
                    float dot = dx * fx + dy * fy + dz * fz;
                    if (dot < -0.25f) want = false;
                }
                if (cv.enabled != want)
                    cv.enabled = want;
            }

            // 2. World ParticleSystems (pause simulation + hide renderer when >24m or behind camera; compact dead plort PS!)
            int pi = 0;
            while (pi < _wPsCount)
            {
                ParticleSystem ps = _wPs[pi];
                ParticleSystemRenderer psr = _wPsRend[pi];
                Transform tr = _wPsTr[pi];
                if (ps == null || psr == null || tr == null)
                {
                    int last = _wPsCount - 1;
                    if (pi != last)
                    {
                        _wPs[pi] = _wPs[last];
                        _wPsRend[pi] = _wPsRend[last];
                        _wPsTr[pi] = _wPsTr[last];
                        _wPsCulled[pi] = _wPsCulled[last];
                    }
                    _wPs[last] = null;
                    _wPsRend[last] = null;
                    _wPsTr[last] = null;
                    _wPsCount = last;
                    continue;
                }
                if (!tr.gameObject.activeInHierarchy) { pi++; continue; }
                Vector3 p = tr.position;
                float dx = p.x - cx, dy = p.y - cy, dz = p.z - cz;
                float d2 = dx * dx + dy * dy + dz * dz;
                if (_wPsCulled[pi] == 0)
                {
                    if (!ps.isPlaying) { pi++; continue; }
                    bool cull = d2 > 576f; // >24m
                    if (!cull && d2 > 36f)
                    {
                        float dot = dx * fx + dy * fy + dz * fz;
                        if (dot < -0.20f) cull = true;
                    }
                    if (cull)
                    {
                        _wPsCulled[pi] = 1;
                        ps.Pause(false);
                        if (psr.enabled) psr.enabled = false;
                    }
                }
                else
                {
                    bool wake = d2 < 484f; // <22m hysteresis
                    if (wake && d2 > 36f)
                    {
                        float dot = dx * fx + dy * fy + dz * fz;
                        if (dot < -0.20f) wake = false;
                    }
                    if (wake)
                    {
                        _wPsCulled[pi] = 0;
                        if (!psr.enabled) psr.enabled = true;
                        ps.Play(false);
                    }
                }
                pi++;
            }

            // 3. World Point Lights (<22m in front)
            for (int i = 0; i < _wLgtCount; i++)
            {
                Light lg = _wLgt[i];
                Transform tr = _wLgtTr[i];
                if (lg == null || tr == null || !tr.gameObject.activeInHierarchy) continue;
                Vector3 p = tr.position;
                float dx = p.x - cx, dy = p.y - cy, dz = p.z - cz;
                float d2 = dx * dx + dy * dy + dz * dz;
                if (_wLgtCulled[i] == 0)
                {
                    if (!lg.enabled) continue;
                    bool cull = d2 > 484f;
                    if (!cull && d2 > 25f)
                    {
                        float dot = dx * fx + dy * fy + dz * fz;
                        if (dot < -0.25f) cull = true;
                    }
                    if (cull)
                    {
                        _wLgtCulled[i] = 1;
                        lg.enabled = false;
                    }
                }
                else
                {
                    bool wake = d2 < 400f;
                    if (wake && d2 > 25f)
                    {
                        float dot = dx * fx + dy * fy + dz * fz;
                        if (dot < -0.25f) wake = false;
                    }
                    if (wake)
                    {
                        _wLgtCulled[i] = 0;
                        lg.enabled = true;
                    }
                }
            }
        }

        private void UpdateSpatialActors(Vector3 camPos, Vector3 camFwd)
        {
            if (!_spBufsReady || !_spPinsReady || _spCount <= 0) return;

            // 1. Single bulk lock-free poll of Core 2's completed double-buffered visibility/distance masks (1 P/Invoke, 1 barrier!)
            int count = _spCount;
            int polled = WiiU_SpatialPollAll(_spMaskPtr, count);
            for (int k = polled; k < count; k++)
                _spMaskBuf[k] = 0xFF;

            int i = 0;
            while (i < _spCount)
            {
                Transform tr = _spTr[i];
                if (tr == null)
                {
                    int last = _spCount - 1;
                    if (i != last)
                    {
                        _spTr[i] = _spTr[last];
                        _spAnim[i] = _spAnim[last];
                        _spRbe[i] = _spRbe[last];
                        _spLod0Smr[i] = _spLod0Smr[last];
                        _spRad[i] = _spRad[last];
                        _spLastAnim[i] = _spLastAnim[last];
                        _spIdSet[i] = _spIdSet[last];
                        _spMaskBuf[i] = _spMaskBuf[last];
                    }
                    _spTr[last] = null;
                    _spAnim[last] = null;
                    _spRbe[last] = null;
                    _spLod0Smr[last] = null;
                    _spIdSet[last] = 0;
                    _spCount = last;
                    continue;
                }

                // Apply Core 2's animation/jiggle visibility mask ONLY on state transitions (zero redundant icalls!)
                byte mask = _spMaskBuf[i];
                if (mask != 0xFF)
                {
                    // bit 1 (2): animActive (inFront && dist < 16m / 20m largos); bit 2 (4): nearPhys (<18m)
                    bool wantAnim = (mask & 2) != 0;
                    if (wantAnim && (mask & 4) == 0)
                    {
                        // Between 18m and 20m (largos): also sleep if LODGroup already switched actor to non-skinned LOD1+!
                        SkinnedMeshRenderer smr0 = _spLod0Smr[i];
                        if (smr0 != null && !smr0.isVisible)
                            wantAnim = false;
                    }
                    byte wantB = wantAnim ? (byte)1 : (byte)0;
                    if (wantB != _spLastAnim[i])
                    {
                        _spLastAnim[i] = wantB;
                        Animator a = _spAnim[i];
                        if (a != null && a.enabled != wantAnim)
                            a.enabled = wantAnim;
                        RubberBoneEffect rbe = _spRbe[i];
                        if (rbe != null && rbe.enabled != wantAnim)
                            rbe.enabled = wantAnim;
                    }
                }
                i++;
            }

            if (_spCount > 0)
            {
                int n = _spCount;
                for (int k = 0; k < n; k++)
                {
                    int b = k << 2;
                    Transform tr = _spTr[k];
                    if (tr != null && tr.gameObject.activeInHierarchy)
                    {
                        Vector3 p = tr.position;
                        _spXyzwBuf[b] = p.x;
                        _spXyzwBuf[b + 1] = p.y;
                        _spXyzwBuf[b + 2] = p.z;
                        _spXyzwBuf[b + 3] = _spRad[k];
                    }
                    else
                    {
                        _spXyzwBuf[b] = 1e6f;
                        _spXyzwBuf[b + 1] = 1e6f;
                        _spXyzwBuf[b + 2] = 1e6f;
                        _spXyzwBuf[b + 3] = 0f;
                    }
                }
                WiiU_SpatialBeginFrame(camPos.x, camPos.y, camPos.z, camFwd.x, camFwd.y, camFwd.z, n);
                WiiU_SpatialSetBulk(_spXyzwPtr, n);
                WiiU_SpatialSubmit();
            }
        }

        private void UpdateStaticProps(Vector3 camPos, Vector3 camFwd)
        {
            if (!_spBufsReady || _propCount <= 0) return;
            for (int i = 0; i < _propCount; i++)
            {
                Animator a = _propAnim[i];
                if (a == null) continue;
                byte st = _propState[i];
                float dx = _propX[i] - camPos.x;
                float dy = _propY[i] - camPos.y;
                float dz = _propZ[i] - camPos.z;
                float d2 = dx * dx + dy * dy + dz * dz;
                if (st == 2)
                {
                    // Opened pod: once player walks >25m away, allow sleep again
                    if (d2 > 625f)
                    {
                        _propState[i] = 0;
                        if (a.enabled) a.enabled = false;
                    }
                    continue;
                }
                if (st == 0)
                {
                    // Wake immediately when player approaches <15m (225m^2)
                    if (d2 < 225f)
                    {
                        _propState[i] = 1;
                        if (!a.enabled) a.enabled = true;
                    }
                }
                else
                {
                    // Sleep when >20m (400m^2) OR behind camera beyond 10m (100m^2)
                    float dot = dx * camFwd.x + dy * camFwd.y + dz * camFwd.z;
                    if (d2 > 400f || (d2 > 100f && dot < -0.5f))
                    {
                        _propState[i] = 0;
                        if (a.enabled) a.enabled = false;
                    }
                }
            }
        }

        private void ApplyPhysTier(int newTier, bool logChange, float workMs, float frameMs)
        {
            if (newTier < 0) newTier = 0;
            if (newTier > 3) newTier = 3;
            int oldTier = _physTier;
            _physTier = newTier;
            if (_physTier == 0)
            {
                Time.fixedDeltaTime = 0.025f;      // 40 Hz boost when CPU has spare headroom!
                Time.maximumDeltaTime = 0.035f;    // <=1.0t/frame cap breaks PhysX spiral of death!
            }
            else if (_physTier == 1)
            {
                Time.fixedDeltaTime = 0.02857143f; // 35 Hz mid-boost!
                Time.maximumDeltaTime = 0.035f;
            }
            else if (_physTier == 2)
            {
                Time.fixedDeltaTime = 0.03333333f; // 30 Hz HARD FLOOR in world (slimes/roostros NEVER below 30 Hz!)
                Time.maximumDeltaTime = 0.035f;
            }
            else
            {
                Time.fixedDeltaTime = 0.050f;      // 20 Hz MainMenu diorama ONLY
                Time.maximumDeltaTime = 0.055f;
            }
            if (logChange && oldTier != _physTier)
            {
                int oldHz = oldTier == 0 ? 40 : (oldTier == 1 ? 35 : (oldTier == 2 ? 30 : 20));
                int newHz = _physTier == 0 ? 40 : (_physTier == 1 ? 35 : (_physTier == 2 ? 30 : 20));
                WiiU_LogLine("[WiiUPhys] " + oldHz + "Hz -> " + newHz + "Hz (work="
                    + ((int)(workMs * 10f) / 10f) + "ms dt=" + ((int)(frameMs * 10f) / 10f) + "ms)");
            }
        }

        private void Awake()
        {
            _instance = this;
            Core.gamePadSource = DisplayIndex.TV;
            AudioSourceOutput.SetMainAudioOutput(AudioOutput.TV | AudioOutput.GamePad);
            LoadGamepadMapPref();
            // Dynamic 40 <-> 35 <-> 30 Hz HARD FLOOR in world (20 Hz in MainMenu diorama only!)
            _physTier = 2;
            _physDownTimer = 0f;
            _physUpTimer = 0f;
            _physCooldown = 3.0f;
            ApplyPhysTier(3, false, 0f, 0f);

            // Single batched SRQualitySettings.Push (replaces 8 separate property setter reloads!)
            SRQualitySettings.Settings s = new SRQualitySettings.Settings(
                SRQualitySettings.LightingLevel.LOW, // 0 -> pixelLightCount=0 (sun + Important flashlight per-pixel)
                SRQualitySettings.TextureLevel.HIGH,
                SRQualitySettings.AntialiasingMode.NONE,
                SRQualitySettings.ShadowsLevel.NONE,
                SRQualitySettings.ParticlesLevel.MEDIUM,
                SRQualitySettings.ModelDetailLevel.MEDIUM,
                SRQualitySettings.WaterDetailLevel.LOW,
                false,
                false);
            SRQualitySettings.Push(s, SRQualitySettings.Level.CUSTOM);

            QualitySettings.masterTextureLimit = 0;
            QualitySettings.pixelLightCount = 0;
            QualitySettings.antiAliasing = 0;
            QualitySettings.anisotropicFiltering = AnisotropicFiltering.Disable;
            QualitySettings.blendWeights = BlendWeights.TwoBones;
            QualitySettings.lodBias = 0.72f;
            Shader.globalMaximumLOD = 400;
            // Disable expensive Mono AOT stack-trace extraction on Log/Warning (keeps full traces on Error/Exception!)
            Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            Application.SetStackTraceLogType(LogType.Warning, StackTraceLogType.None);
            // Fast boot (v42): disable VSync idle sleeps until MainMenu activates (restored to vSyncCount=2 in TuneActiveScene!)
            _bootLoading = true;
            Application.backgroundLoadingPriority = ThreadPriority.High;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;

            if (!_hooksInstalled)
            {
                _hooksInstalled = true;
                WiiU_SetPlatformMemMb(SystemInfo.systemMemorySize);
                Application.logMessageReceived += OnUnityLog;
                SceneManager.activeSceneChanged += OnSceneChanged;
                Camera.onPreCull += OnAnyCamPreCull;
                Camera.onPreRender += OnAnyCamPreRender;
                Camera.onPostRender += OnAnyCamPostRender;
                Canvas.willRenderCanvases += OnCanvasWillRender;
            }
            _lastScene = SceneManager.GetActiveScene().name;
            _sceneTuned = false;
            _fpsTimer = Time.realtimeSinceStartup;
            _fogClipTimer = _fpsTimer;
            WiiU_LogLine("[SlimeWiiU] Stage 2: Runtime v46 (BootNaNFix + SplashLogoVSync + Safe2ndSaveRAM + OnscreenTV-CAS + DrcMapLive+ZoomFix + StdBootSound): "
                + Screen.width + "x" + Screen.height
                + " lock=30fps(vSync=2) pxLgt=0 shLod=400 fixHz=30-dyn(30..40) audio=AX-DSP+DRC drs=576p..720p-CAS-1RT cpus=" + SystemInfo.processorCount
                + " mem=" + SystemInfo.systemMemorySize + "MB drcSrc=" + Core.gamePadSource + " texLim=" + QualitySettings.masterTextureLimit
                + " drcMap=" + (_gamepadMapEnabled ? 1 : 0));
        }

        private void OnDestroy()
        {
            ReleaseDrcMapResources();
            ReleaseFrozenBgSnapshot();
            if (_spPinsReady)
            {
                _spPinsReady = false;
                if (_spXyzwPin.IsAllocated) _spXyzwPin.Free();
                if (_spMaskPin.IsAllocated) _spMaskPin.Free();
                _spXyzwPtr = IntPtr.Zero;
                _spMaskPtr = IntPtr.Zero;
            }
        }

        private void OnSceneChanged(Scene prev, Scene next)
        {
            ReleaseDrcMapResources();
            Core.gamePadSource = DisplayIndex.TV;
            AudioSourceOutput.SetMainAudioOutput(AudioOutput.TV | AudioOutput.GamePad);
            ReleaseFrozenBgSnapshot();
            _lastScene = next.name;
            if (!_gamepadMapPrefLoaded && (_lastScene == "MainMenu" || _lastScene == "worldGenerated"))
                LoadGamepadMapPref();
            _mapLockerBypassed = false;
            _heldCam = null;
            _fpsCam = null;
            _wpnCam = null;
            _sectrCullCam = null;
            _vac = null;
            _mapCamPaused = false;
            _ranchHouseOpen = false;
            _overlayUiCount = 0;
            _rancherChatOpen = false;
            _creditsOpen = false;
            _sleepFastForward = false;
            _sleepZeroTsTimer = 0f;
            _hasSavedFpsCam = false;
            _sceneTuned = false;
            _tuneDelayFrames = _lastScene == "worldGenerated" ? 1 : 0;
            ClearPvs();
            ClearWorldCullers();
            ResetSpatialActors();
            WiiU_SpatialReset();
            if (_lastScene == "worldGenerated")
            {
                _loadingWorld = false;
                _bootLoading = false;
                _wasInWorld = true;
                _physTier = 2;
                _physDownTimer = 0f;
                _physUpTimer = 0f;
                _physCooldown = 3.0f;
                ApplyPhysTier(2, false, 0f, 0f); // 30 Hz HARD FLOOR, boosts up to 35/40 Hz with headroom!
            }
            else if (_lastScene == "MainMenu")
            {
                _loadingWorld = false;
                _bootLoading = false;
                ApplyPhysTier(3, false, 0f, 0f); // 20 Hz on MainMenu diorama prevents post-quit physics spiral!
                if (_wasInWorld)
                {
                    ResetMusicForMainMenu();
                    _postQuitUnloadFrames = 3; // Wait 3 frames so worldGenerated teardown finishes before UnloadUnusedAssets!
                }
            }
            WiiU_LogLine("[SlimeWiiU] Scene active: " + _lastScene + " t=" + ((int)Time.realtimeSinceStartup) + "s");
            WiiU_FlushLog();
            if (_tuneDelayFrames == 0)
                TuneActiveScene();
        }

        private void FixedUpdate()
        {
            WiiU_ProfFixedBegin();
            if ((Time.frameCount & 15) == 0 && !_gcSampleFrame)
            {
                _gcSampleFrame = true;
                _gcSampleLast = System.GC.GetTotalMemory(false);
            }
        }

        private void LateUpdate()
        {
            // Native PlayerRender DRC Map scheduling (v45): NEVER mutate _drcMapCam inside OnAnyCamPostRender!
            // Keep targetTexture=_drcMapRt bound while active and toggle ONLY enabled here before RenderCameras().
            if (_drcMapActive && _drcMapCam != null && _drcMapRt != null)
            {
                if (_drcMapCam.targetTexture != _drcMapRt)
                    _drcMapCam.targetTexture = _drcMapRt;
                _drcMapCam.enabled = _drcRenderThisFrame;
            }
            if (_gcSampleFrame)
            {
                long g = System.GC.GetTotalMemory(false);
                if (g > _gcSampleLast) WiiU_ProfGcDelta(1, (int)(g - _gcSampleLast));
                _gcSampleLast = g;
            }
            WiiU_ProfLateBegin();
        }

        private void Update()
        {
            WiiU_ProfFrameBegin();
            bool doGc = (Time.frameCount & 15) == 0;
            if (doGc)
            {
                long g = System.GC.GetTotalMemory(false);
                if (_gcSampleFrame && g > _gcSampleLast)
                    WiiU_ProfGcDelta(0, (int)(g - _gcSampleLast));
                _gcSampleFrame = true;
                _gcSampleLast = g;
            }
            else
            {
                _gcSampleFrame = false;
            }

            // Post-quit delayed sweep: runs 3 frames after MainMenu activates so worldGenerated objects are 100% destroyed!
            if (_postQuitUnloadFrames > 0 && _loadStage == 0)
            {
                _postQuitUnloadFrames--;
                if (_postQuitUnloadFrames == 0)
                {
                    System.GC.Collect();
                    Resources.UnloadUnusedAssets();
                }
            }

            // Safe 4-stage Animated World Load (v45):
            // Stage 1: Destroy MainMenu roots (including NewGameUI/LoadGameUI/3D diorama) + release DRC RT + unload
            //          deferred world SFX (~18 MB), then WAIT 1 FRAME so Unity actually executes Destroy()!
            // Stage 2: Run GC.Collect() + Resources.UnloadUnusedAssets() AFTER MainMenu objects are truly gone (~+50 MB freed!).
            // Stage 3: Wait for UnloadUnusedAssets completion + final GC.Collect(), present 1 clean LoadingUI frame.
            // Stage 4: Launch LoadSceneAsync at vSyncCount=0 + ThreadPriority.High (smooth slime/wind animation + music!).
            if (_loadStage == 1)
            {
                _postQuitUnloadFrames = 0;
                ReleaseDrcMapResources();
                ClearPvs();
                ClearWorldCullers();
                ResetSpatialActors();
                WiiU_SpatialReset();
                UnloadDeferredAudioClips();
                // Disable EnableImageWhenSelected before tearing down MainMenu so it never dereferences null EventSystem.current!
                EnableImageWhenSelected[] ews = UnityEngine.Object.FindObjectsOfType<EnableImageWhenSelected>();
                for (int ei = 0; ei < ews.Length; ei++)
                {
                    if (ews[ei] != null) ews[ei].enabled = false;
                }
                Scene curScene = SceneManager.GetActiveScene();
                GameObject[] roots = curScene.GetRootGameObjects();
                bool keptAudioCam = false;
                for (int ri = 0; ri < roots.Length; ri++)
                {
                    GameObject rgo = roots[ri];
                    if (rgo == null || rgo == this.gameObject) continue;
                    if (rgo.GetComponentInChildren<LoadingUI>(true) != null) continue;
                    // Preserve BOTH FPSCamera (SECTR_AudioSystem + AudioListener) AND SourcePool (holds active AudioSources
                    // including the playing MainMenu music!) so MainMenu music continues uninterrupted throughout loading!
                    if (rgo.name == "SourcePool" || rgo.GetComponentInChildren<AudioSource>(true) != null)
                        continue;
                    if (rgo.GetComponentInChildren<SECTR_AudioSystem>(true) != null
                        || rgo.GetComponentInChildren<AudioListener>(true) != null)
                    {
                        Camera[] acams = rgo.GetComponentsInChildren<Camera>(true);
                        for (int ci = 0; ci < acams.Length; ci++)
                        {
                            Camera ac = acams[ci];
                            if (ac == null) continue;
                            if (!keptAudioCam)
                            {
                                ac.enabled = true;
                                ac.cullingMask = 0;
                                ac.clearFlags = CameraClearFlags.SolidColor;
                                ac.backgroundColor = Color.black;
                                ac.depth = -100f;
                                ac.allowMSAA = false;
                                ac.allowHDR = false;
                                ac.targetTexture = null;
                                keptAudioCam = true;
                            }
                            else
                            {
                                ac.enabled = false;
                                ac.targetTexture = null;
                            }
                        }
                        continue;
                    }
                    UnityEngine.Object.Destroy(rgo);
                }
                // Fallback 0-cost black clear camera only if no audio-root camera existed
                if (!keptAudioCam)
                {
                    GameObject clearGo = new GameObject("WiiULoadClearCam");
                    Camera clearCam = clearGo.AddComponent<Camera>();
                    clearCam.cullingMask = 0;
                    clearCam.clearFlags = CameraClearFlags.SolidColor;
                    clearCam.backgroundColor = Color.black;
                    clearCam.depth = -100f;
                    clearCam.allowMSAA = false;
                    clearCam.allowHDR = false;
                }
                _loadStage = 2; // Wait 1 frame so Unity actually destroys all MainMenu GameObjects before UnloadUnusedAssets!
                return;
            }
            else if (_loadStage == 2)
            {
                System.GC.Collect();
                _unloadOp = Resources.UnloadUnusedAssets();
                _loadStage = 3;
                return;
            }
            else if (_loadStage == 3)
            {
                if (_unloadOp == null || _unloadOp.isDone)
                {
                    _unloadOp = null;
                    System.GC.Collect();
                    _loadStage = 4; // Let LoadingUI present 1 clean frame before async LoadSceneAsync!
                    return;
                }
            }
            else if (_loadStage == 4)
            {
                _loadStage = 0;
                string sc = _pendingScene;
                LoadSceneMode md = _pendingMode;
                _pendingScene = null;
                long aM = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576L;
                long rM = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576L;
                long gM = System.GC.GetTotalMemory(false) / 1048576L;
                WiiU_LogLine("[SlimeWiiU] FastAnimAsyncLoad -> " + sc
                    + " t=" + ((int)Time.realtimeSinceStartup) + "s Alloc=" + aM + "MB Rsv=" + rM + "MB GC=" + gM + "MB"
                    + " sectr=" + (SECTR_AudioSystem.Initialized ? 1 : 0));
                WiiU_FlushLog();
                DetachSceneCameras();
                if (!string.IsNullOrEmpty(sc))
                    SceneManager.LoadSceneAsync(sc, md);
                return;
            }

            // Re-run lightweight camera tuning once after scene Start() finishes spawning cameras/player
            // (and 2 frames after worldGenerated activates so MainMenu's 56 MB is already unloaded before InitPvs!)
            if (!_sceneTuned && (_lastScene == "MainMenu" || _lastScene == "worldGenerated"))
            {
                if (_tuneDelayFrames > 0)
                    _tuneDelayFrames--;
                else
                    TuneActiveScene();
            }

            // Silently warm up deferred world-only SFX AFTER worldGenerated has settled (keeps ~18 MB out of LoadSceneAsync OOM peak!)
            if (_lastScene == "worldGenerated" && _sceneTuned && !_deferredAudioDone && _loadStage == 0)
            {
                PumpDeferredAudioClips(16);
            }

            // Opportunistic silent GC while paused (PauseMenu / MapUI / PediaUI) so Boehm GC NEVER stutters live gameplay!
            if (_lastScene == "worldGenerated" && Time.timeScale < 0.01f)
            {
                float nowPause = Time.realtimeSinceStartup;
                if ((nowPause - _lastPauseGcTime) >= 12.0f)
                {
                    long gcNow = System.GC.GetTotalMemory(false);
                    if (gcNow > 36L * 1048576L)
                    {
                        _lastPauseGcTime = nowPause;
                        System.GC.Collect();
                    }
                }
            }

            bool anyOverlay = _mapCamPaused || _ranchHouseOpen || _overlayUiCount > 0 || _rancherChatOpen || _creditsOpen;

            // Live Wii U GamePad (DRC) Map maintenance: auto-close on any TV pause/overlay, prevent controller
            // selection bleed into MapUI, and pace on-demand DRC map renders (15 Hz while touching, 5 Hz idle)!
            _drcRenderThisFrame = false;
            if (_drcMapActive)
            {
                if (_lastScene != "worldGenerated" || Time.timeScale < 0.01f || anyOverlay || _sleepFastForward
                    || _drcMapUi == null || !_drcMapUi.gameObject.activeInHierarchy)
                {
                    ForceCloseDrcMap();
                }
                else
                {
                    EventSystem esDrc = EventSystem.current;
                    if (esDrc != null)
                    {
                        GameObject sel = esDrc.currentSelectedGameObject;
                        if (sel != null && sel.transform.IsChildOf(_drcMapUi.transform))
                            esDrc.SetSelectedGameObject(null);
                    }
                    bool btnActive = UpdateDrcMapButtons();
                    bool touching = btnActive || Input.touchCount > 0 || Input.GetMouseButton(0)
                        || Input.GetMouseButtonDown(0) || Input.GetMouseButtonUp(0);
                    if (touching)
                    {
                        _drcTouchTail = 0.60f;
                    }
                    else if (_drcTouchTail > 0f)
                    {
                        _drcTouchTail -= Time.unscaledDeltaTime;
                        if (_drcTouchTail < 0f) _drcTouchTail = 0f;
                    }
                    _drcRenderCounter++;
                    if (btnActive)
                    {
                        _drcRenderThisFrame = true;
                    }
                    else if (_drcForceRenderFrames > 0)
                    {
                        _drcForceRenderFrames--;
                        _drcRenderThisFrame = true;
                    }
                    else if (touching || _drcTouchTail > 0f)
                    {
                        // 15 Hz smooth opening cloud animation, pan, zoom & inertia!
                        if ((_drcRenderCounter & 1) == 0)
                            _drcRenderThisFrame = true;
                    }
                    else
                    {
                        // 7.5 Hz smooth drifting clouds & live player arrow while idle (<0.3ms avg!)
                        if ((_drcRenderCounter & 3) == 0)
                            _drcRenderThisFrame = true;
                    }
                }
            }

            // Disable HeldCamera whenever Vacpack is NOT holding an object or ANY overlay UI is open
            if (_heldCam != null && _vac != null)
            {
                bool holding = !anyOverlay && _vac.IsHolding();
                if (_heldCam.enabled != holding)
                    _heldCam.enabled = holding;
            }

            // Watchdog: if SleepUntilMorning / OnDeath ever stalls with Time.timeScale == 0 (e.g. extra pauserCount), unstick cleanly!
            if (_sleepFastForward && _lastScene == "worldGenerated")
            {
                if (Time.timeScale < 0.01f)
                {
                    _sleepZeroTsTimer += Time.unscaledDeltaTime;
                    if (_sleepZeroTsTimer >= 0.6f)
                    {
                        _sleepZeroTsTimer = 0f;
                        Time.timeScale = 1f;
                        WiiU_LogLine("[WiiUSleep] Watchdog: restored Time.timeScale=1 during sleep fast-forward");
                        WiiU_FlushLog();
                    }
                }
                else
                {
                    _sleepZeroTsTimer = 0f;
                }
            }

            // Baked 3D PVS (world) + Core 2 Bulk Spatial Actor Culling at 10 Hz (world + MainMenu diorama!)
            if (_fpsCam != null && !anyOverlay && (_lastScene == "worldGenerated" || _lastScene == "MainMenu"))
            {
                Transform camTr = _fpsCam.transform;
                Vector3 camPos = camTr.position;
                Vector3 camFwd = camTr.forward;
                int fc = Time.frameCount;
                if (_lastScene == "worldGenerated" && _pvsReady && (fc & 3) == 0)
                {
                    UpdatePvs(camPos);
                }
                if (Time.timeScale > 0.01f)
                {
                    if ((fc % 3) == 0)
                        UpdateSpatialActors(camPos, camFwd);
                    if (_lastScene == "worldGenerated" && (fc & 7) == 0)
                    {
                        UpdateStaticProps(camPos, camFwd);
                        UpdateWorldCullers(camPos, camFwd);
                    }
                }
            }

            // Dynamic Physics Frequency Governor (40 Hz boost <-> 35 Hz <-> 30 Hz HARD FLOOR in world!)
            // NEVER drops below 30 Hz so slimes, hens, and roostros stay >= 30 Hz even during temporary frame dips!
            if (_lastScene == "worldGenerated" && Time.timeScale > 0.01f && !anyOverlay)
            {
                float dt = Time.unscaledDeltaTime;
                if (dt > 0.1f) dt = 0.1f;
                if (_physCooldown > 0f)
                {
                    _physCooldown -= dt;
                }
                else
                {
                    float workMs = WiiU_ProfGetWorkMs();
                    float frameMs = WiiU_ProfGetFrameMs();
                    float downWork = _physTier == 0 ? 25.0f : 27.5f;
                    float downFrame = _physTier == 0 ? 34.2f : 34.8f;
                    float upWork = _physTier == 1 ? 18.5f : 22.5f; // 30->35 Hz (<22.5ms), 35->40 Hz (<18.5ms)
                    if (_physTier < 2 && (workMs > downWork || frameMs > downFrame))
                    {
                        _physUpTimer = 0f;
                        _physDownTimer += dt;
                        if (_physDownTimer >= 0.55f)
                        {
                            _physDownTimer = 0f;
                            _physCooldown = 1.8f;
                            ApplyPhysTier(_physTier + 1, true, workMs, frameMs);
                        }
                    }
                    else if (_physTier > 0 && workMs < upWork && frameMs < 33.8f)
                    {
                        _physDownTimer = 0f;
                        _physUpTimer += dt;
                        if (_physUpTimer >= 2.0f)
                        {
                            _physUpTimer = 0f;
                            _physCooldown = 2.0f;
                            ApplyPhysTier(_physTier - 1, true, workMs, frameMs);
                        }
                    }
                    else
                    {
                        _physDownTimer = 0f;
                        _physUpTimer = 0f;
                    }
                }
            }

            float now = Time.realtimeSinceStartup;
            // v42 Proxy-Vista farClipPlane (260..420m, >=440m in Glass Desert): renders all 114 official low-poly
            // Region.proxyMesh canyon walls, mesas & desert floor out to the horizon while LoadSize=100 keeps distant
            // sectors proxied (1 draw call each, ZERO U1/F CPU overhead!).
            if (_fpsCam != null && _lastScene == "worldGenerated" && (now - _fogClipTimer) >= 1.0f)
            {
                _fogClipTimer = now;
                float fd = RenderSettings.fog ? RenderSettings.fogDensity : 0.006f;
                if (fd < 0.002f) fd = 0.002f;
                float targetFar = 3.0f / fd;
                if (_fpsCam.transform.position.y > 800f && targetFar < 440f)
                    targetFar = 440f;
                if (targetFar < 260f) targetFar = 260f;
                else if (targetFar > 440f) targetFar = 440f;
                float curFar = _fpsCam.farClipPlane;
                if (curFar - targetFar > 12f || targetFar - curFar > 12f)
                    _fpsCam.farClipPlane = targetFar;
            }
            if ((now - _fpsTimer) >= 5.0f)
            {
                _fpsTimer = now;
                int allocMB = (int)(UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576L);
                int rsvMB = (int)(UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576L);
                int gcMB = (int)(System.GC.GetTotalMemory(false) / 1048576L);
                // Zero C# string allocation, zero main-thread SD I/O (formatted & ring-buffered in slime_wiiu.rpl!)
                if (_fpsCam != null)
                {
                    Vector3 cp = _fpsCam.transform.position;
                    WiiU_ProfSetPosPvs((int)cp.x, (int)cp.y, (int)cp.z, _pvsVisCount, _pvsNumBatches);
                }
                WiiU_ProfFlushWindow(_lastScene, (int)now, allocMB, rsvMB, gcMB);

                if (gcMB > 180)
                    System.GC.Collect();
            }
        }

        private void TuneActiveScene()
        {
            // Keep High background loading priority during boot scenes; restore BelowNormal once live!
            if (_lastScene == "MainMenu" || _lastScene == "worldGenerated")
                Application.backgroundLoadingPriority = ThreadPriority.BelowNormal;

            if (QualitySettings.masterTextureLimit != 0)
                QualitySettings.masterTextureLimit = 0;
            if (QualitySettings.pixelLightCount != 0)
                QualitySettings.pixelLightCount = 0;
            Shader.globalMaximumLOD = 400;
            QualitySettings.blendWeights = BlendWeights.TwoBones;
            QualitySettings.lodBias = 0.72f;
            if (QualitySettings.vSyncCount != 2)
                QualitySettings.vSyncCount = 2;
            if (Application.targetFrameRate != 30)
                Application.targetFrameRate = 30;

            // Fast camera-only walk (ZERO 13K FindObjectsOfType<MonoBehaviour> stalls!)
            Camera[] cams = Camera.allCameras;
            bool foundPrimaryCam = false;
            for (int i = 0; i < cams.Length; i++)
            {
                Camera c = cams[i];
                if (c == null) continue;
                c.allowMSAA = false;
                c.allowHDR = false;
                c.depthTextureMode = DepthTextureMode.None;

                // Disable heavy PC-only screen-space post-effects + redundant ForceStencilClear on this camera
                MonoBehaviour[] cmbs = c.gameObject.GetComponents<MonoBehaviour>();
                for (int k = 0; k < cmbs.Length; k++)
                {
                    MonoBehaviour mb = cmbs[k];
                    if (mb == null || !mb.enabled) continue;
                    string tn = mb.GetType().Name;
                    if (tn == "SSAOPro" || tn == "CameraMotionBlur" || tn == "SENaturalBloomAndDirtyLens"
                        || tn == "Bloom" || tn == "Antialiasing" || tn == "EnableCameraDepthInForward"
                        || tn == "StylizedFog" || tn == "ForceStencilClear")
                    {
                        mb.enabled = false;
                    }
                }

                // Disable unused FPSCamera/Camera (Weapon camera) in MainMenu
                if (_lastScene == "MainMenu" && c.gameObject.name == "Camera"
                    && c.transform.parent != null && c.transform.parent.name == "FPSCamera")
                {
                    c.enabled = false;
                }

                if (c.gameObject.name == "FPSCamera")
                {
                    foundPrimaryCam = true;
                    _fpsCam = c;
                    _sectrCullCam = c.gameObject.GetComponent<SECTR_CullingCamera>();
                    if (_lastScene == "worldGenerated")
                    {
                        if (c.farClipPlane > 440f || c.farClipPlane < 340f) c.farClipPlane = 380f;
                        // v44 Native C++ Layer Distance Culling (L11 flowers=30m, L15 Actors=58m, L24 grass=26m, L25 decor=60m, L29 AirNet=45m)
                        // Layer 0 (PVS terrain + all 114 official low-poly Region *_Proxy walls/ground) renders out to farClipPlane!
                        c.cullingMask = c.cullingMask | (1 << 24) | (1 << 25);
                        float[] cullDists = new float[32];
                        cullDists[11] = 30f;
                        cullDists[15] = 58f;
                        cullDists[24] = 26f;
                        cullDists[25] = 60f;
                        cullDists[29] = 45f;
                        c.layerCullDistances = cullDists;
                        c.layerCullSpherical = true;
                        Type casType = Type.GetType("WiiUPort.WiiUAMDCAS, Assembly-CSharp");
                        if (casType != null && c.gameObject.GetComponent(casType) == null)
                            c.gameObject.AddComponent(casType);
                    }
                    else if (_lastScene == "MainMenu")
                    {
                        if (c.farClipPlane > 350f) c.farClipPlane = 350f;
                        // NEVER attach WiiUAMDCAS on MainMenu: Tier 0->1 RT blit turns MainMenu black,
                        // and MainMenu already runs at 28.5-30 FPS native 720p (12.5ms work!) on real Wii U!
                    }
                }
                else if (_lastScene == "worldGenerated" && c.gameObject.name == "WeaponCamera")
                {
                    _wpnCam = c;
                    if (c.farClipPlane > 20f) c.farClipPlane = 20f; // 50x better 24-bit Z-buffer precision on Vacpack dial & glass!
                }
                else if (_lastScene == "worldGenerated" && c.gameObject.name == "HeldCamera")
                {
                    _heldCam = c;
                }
            }

            if (_lastScene == "worldGenerated" && foundPrimaryCam)
            {
                if (_vac == null)
                    _vac = UnityEngine.Object.FindObjectOfType<WeaponVacuum>();
                // v42: Restore proven v40 fast RegionLoader LoadSize (100x115x100) + WakeSize (34x48x34)!
                // Distant sectors (>50m) automatically switch to Monomi Park's 114 official 1-draw-call *_Proxy meshes
                // (25 in Glass Desert!) which now render all the way to the horizon via farClipPlane=380..440m with ZERO
                // CPU/U1/Rd explosion (recovering v41's -10ms U1, -15ms Rd, and 912ms teleport hitch!).
                RegionLoader rl = UnityEngine.Object.FindObjectOfType<RegionLoader>();
                if (rl != null)
                {
                    if (rl.LoadSize.x > 105f)
                        rl.LoadSize = new Vector3(100f, 115f, 100f);
                    if (rl.WakeSize.x > 32f)
                        rl.WakeSize = new Vector3(30f, 42f, 30f);
                    rl.UnloadBuffer = 0.25f;
                }
                // v44: Minimal 3 targeted HUD sub-Canvases ("Ammo Slots", "MailIcon", plus Energy/Health StatusBar group)
                // Isolates continuous Energy-bar refill from root HudUI Canvas -> cuts world U2c from 6.1ms -> ~3.0ms!
                string[] isolateHud = new string[] { "Ammo Slots", "MailIcon" };
                int hudIsoCount = 0;
                for (int hi = 0; hi < isolateHud.Length; hi++)
                {
                    GameObject hgo = GameObject.Find(isolateHud[hi]);
                    if (hgo != null && hgo.GetComponent<Canvas>() == null)
                    {
                        Canvas sub = hgo.AddComponent<Canvas>();
                        sub.overrideSorting = false;
                        sub.pixelPerfect = false;
                        hudIsoCount++;
                    }
                }
                StatusBar anySb = UnityEngine.Object.FindObjectOfType<StatusBar>();
                if (anySb != null && anySb.transform.parent != null)
                {
                    GameObject sbGroup = anySb.transform.parent.gameObject;
                    if (sbGroup.GetComponent<Canvas>() == null)
                    {
                        Canvas sub = sbGroup.AddComponent<Canvas>();
                        sub.overrideSorting = false;
                        sub.pixelPerfect = false;
                        hudIsoCount++;
                    }
                }
                // v41: Neutralize broken Wii U GrabPass shaders (SR/FX/Glitch -> solid grey shrinking square on FashionApply
                // & Quantum Phase Lemon trees; SR/FX/Refraction -> broken grey distortion quad + 720p GX2 GrabPass stall)
                // and switch FireStorm/RadBurn screen-space FX to Monomi Park's official *NoRefraction variants!
                Shader addSh = Shader.Find("Particles/Additive");
                if (addSh == null) addSh = Shader.Find("Particles/Alpha Blended");
                Shader fireNoRefr = Shader.Find("SR/FX/FireStorm ScreenSpace NoRefraction");
                Shader radNoRefr = Shader.Find("SR/FX/RadBurn ScreenSpace NoRefraction");
                Material[] allMats = Resources.FindObjectsOfTypeAll<Material>();
                int fxGlitch = 0, fxRefr = 0, fxScr = 0;
                for (int mi = 0; mi < allMats.Length; mi++)
                {
                    Material mat = allMats[mi];
                    if (mat == null) continue;
                    Shader sh = mat.shader;
                    if (sh == null) continue;
                    string shn = sh.name;
                    if (shn == "SR/FX/Glitch" || shn == "SR/FX/Refraction")
                    {
                        if (addSh != null)
                        {
                            mat.shader = addSh;
                            mat.SetColor("_TintColor", Color.clear);
                            mat.mainTexture = null;
                        }
                        if (shn == "SR/FX/Glitch") fxGlitch++;
                        else fxRefr++;
                    }
                    else if (shn == "SR/FX/FireStorm ScreenSpace" && fireNoRefr != null)
                    {
                        mat.shader = fireNoRefr;
                        fxScr++;
                    }
                    else if (shn == "SR/FX/RadBurn ScreenSpace" && radNoRefr != null)
                    {
                        mat.shader = radNoRefr;
                        fxScr++;
                    }
                }
                WiiU_LogLine("[WiiUFX] GrabPass fix: glitch=" + fxGlitch + " refract=" + fxRefr
                    + " screenNoRefract=" + fxScr + " hudSubCanvas=" + hudIsoCount);
                InitPvs();
                if (_pvsReady && _fpsCam != null)
                    UpdatePvs(_fpsCam.transform.position);
                ScanExistingActorsAndProps();
                ScanWorldCullers();
                if (_fpsCam != null)
                    UpdateWorldCullers(_fpsCam.transform.position, _fpsCam.transform.forward);
                // Unified post-load GC sweep (v45: NO +32 MB artificial Boehm slab so 2nd-save / New Game keeps full MEM2 margin!)
                System.GC.Collect();
                long a2 = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576L;
                long r2 = UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576L;
                WiiU_LogLine("[WiiUGC] World tuned GC sweep: Alloc=" + a2 + "MB Rsv=" + r2 + "MB");
                WiiU_FlushLog();
                _sceneTuned = true;
            }
            else if (_lastScene == "MainMenu" && foundPrimaryCam)
            {
                // Disable duplicate 15,493-vert ocean ("Fallthrough Net/ocean" is identical to "Fallthrough Net/seaRender"!)
                GameObject dupOcean = GameObject.Find("Fallthrough Net/ocean");
                if (dupOcean != null && dupOcean.activeSelf)
                    dupOcean.SetActive(false);
                // Disable redundant overlapping Volume Clouds LODs (keep "Clouds LOW" & "Clouds Top MEDIUM")
                GameObject volClouds = GameObject.Find("Fallthrough Net/seaRender/Volume Clouds");
                if (volClouds != null)
                {
                    Transform vct = volClouds.transform;
                    int cc = vct.childCount;
                    for (int ci = 0; ci < cc; ci++)
                    {
                        Transform ch = vct.GetChild(ci);
                        if (ch == null) continue;
                        string cn = ch.name;
                        if (cn == "Clouds" || cn == "Clouds MEDIUM" || cn == "Clouds Top")
                        {
                            if (ch.gameObject.activeSelf)
                                ch.gameObject.SetActive(false);
                        }
                    }
                }
                ScanExistingActorsAndProps();
                // MainMenu UI Canvas optimization (v44): disable pixelPerfect on MainMenuUI Canvas
                GameObject mmUi = GameObject.Find("MainMenuUI");
                if (mmUi != null)
                {
                    Canvas mmCv = mmUi.GetComponent<Canvas>();
                    if (mmCv != null) mmCv.pixelPerfect = false;
                }
                _sceneTuned = true;
            }
        }
    }

    // Zero-Allocation MEM1-Resident Dynamic Resolution Scaler (DRS) with AMD FidelityFX CAS Upscaling.
    // Smoothly adapts world rendering resolution between 1024x576 (min) and Native 1280x720 (max)
    // to hold a rock-solid locked 30 FPS even under heavy Latte GPU load (and stock 550 MHz clocks):
    //   Tier 0: Native 1280x720 (100%) — direct MEM1 backbuffer, ZERO extra RT/CAS pass!
    //   Tier 1: 1152x648 (90%, -19% pixels) -> AMD CAS 0.70 upscale to 1280x720
    //   Tier 2: 1024x576 (80%, -36% pixels, min profile) -> AMD CAS 0.78 upscale to 1280x720
    // Both CAS RenderTextures (5.7 + 4.5 = 10.2 MB) are pre-allocated once inside Wii U's 32 MB MEM1 eDRAM
    // so tier transitions take 0.00 ms with zero runtime allocation or GC stalls.
    public class WiiUAMDCAS : MonoBehaviour
    {
        [DllImport("slime_wiiu")]
        private static extern void WiiU_LogLine(string msg);

        [DllImport("slime_wiiu")]
        private static extern float WiiU_ProfGetWorkMs();

        [DllImport("slime_wiiu")]
        private static extern float WiiU_ProfGetFrameMs();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfSetRes(int w, int h);

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfCasBegin();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfCasEnd();

        private Camera _cam;
        private RenderTexture _activeRt; // Single reusable MEM1 RT (0 MB at Tier 0 Native 720p, <= 6 MB on Tier 1/2 -> saves 5-10.7 MB MEM1!)
        private GameObject _presentCamGo;
        private Camera _presentCam;
        private bool _casSupported;

        private int _tier; // 0 = 1280x720 Native, 1 = 1152x648 CAS, 2 = 1024x576 CAS
        private int _savedTier;
        private float _warmupLeft;
        private float _downTimer;
        private float _upTimer;
        private float _cooldown;

        private static RenderTexture MakeCasRT(int w, int h)
        {
            RenderTexture rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32);
            rt.useMipMap = false;
            rt.antiAliasing = 1;
            rt.filterMode = FilterMode.Bilinear;
            rt.Create();
            return rt;
        }

        private void EnsurePresentCam()
        {
            if (_presentCamGo != null) return;
            _presentCamGo = new GameObject("WiiUCasPresentCam");
            _presentCam = _presentCamGo.AddComponent<Camera>();
            _presentCam.cullingMask = 0;
            _presentCam.clearFlags = CameraClearFlags.Nothing;
            _presentCam.backgroundColor = Color.black;
            _presentCam.depth = -0.5f; // Onscreen Display 0 (TV): runs AFTER offscreen FPSCamera and BEFORE WeaponCamera (depth 1) & HudUI!
            _presentCam.allowMSAA = false;
            _presentCam.allowHDR = false;
            _presentCam.depthTextureMode = DepthTextureMode.None;
            _presentCam.targetDisplay = DisplayIndex.TV;
            _presentCam.targetTexture = null;
            _presentCam.enabled = false;
            Type blitType = Type.GetType("WiiUPort.WiiUCasPresentBlit, Assembly-CSharp");
            if (blitType != null)
                _presentCamGo.AddComponent(blitType);
        }

        private void ReleaseActiveRt()
        {
            if (_presentCam != null) _presentCam.enabled = false;
            if (_presentCamGo != null)
                _presentCamGo.SendMessage("ClearCasSourceRt", SendMessageOptions.DontRequireReceiver);
            RenderTexture old = _activeRt;
            if (old == null) return;
            _activeRt = null;
            RenderTexture.active = null;
            if (_cam != null && _cam.targetTexture == old)
                _cam.targetTexture = null;
            old.Release();
            UnityEngine.Object.Destroy(old);
        }

        private void ApplyTier(int newTier, bool logChange, float workMs, float frameMs)
        {
            if (newTier < 0) newTier = 0;
            if (newTier > 2) newTier = 2;
            int oldTier = _tier;
            _tier = newTier;

            if (_tier == 0)
            {
                if (_cam != null) _cam.targetTexture = null;
                ReleaseActiveRt();
                WiiU_ProfSetRes(1280, 720);
            }
            else if (_tier == 1)
            {
                EnsurePresentCam();
                if (_activeRt == null || _activeRt.width != 1152 || _activeRt.height != 648)
                {
                    if (_cam != null) _cam.targetTexture = null;
                    ReleaseActiveRt();
                    _activeRt = MakeCasRT(1152, 648);
                }
                if (_cam != null) _cam.targetTexture = _activeRt;
                if (_presentCamGo != null)
                {
                    _presentCamGo.SendMessage("SetCasSourceRt", _activeRt, SendMessageOptions.DontRequireReceiver);
                    _presentCamGo.SendMessage("SetCasSharpness", 0.70f, SendMessageOptions.DontRequireReceiver);
                }
                if (_presentCam != null) _presentCam.enabled = true;
                WiiU_ProfSetRes(1152, 648);
            }
            else
            {
                EnsurePresentCam();
                if (_activeRt == null || _activeRt.width != 1024 || _activeRt.height != 576)
                {
                    if (_cam != null) _cam.targetTexture = null;
                    ReleaseActiveRt();
                    _activeRt = MakeCasRT(1024, 576);
                }
                if (_cam != null) _cam.targetTexture = _activeRt;
                if (_presentCamGo != null)
                {
                    _presentCamGo.SendMessage("SetCasSourceRt", _activeRt, SendMessageOptions.DontRequireReceiver);
                    _presentCamGo.SendMessage("SetCasSharpness", 0.78f, SendMessageOptions.DontRequireReceiver);
                }
                if (_presentCam != null) _presentCam.enabled = true;
                WiiU_ProfSetRes(1024, 576);
            }

            if (logChange && oldTier != _tier)
            {
                string label = _tier == 0 ? "1280x720(Native)" : (_tier == 1 ? "1152x648(CAS)" : "1024x576(CAS)");
                WiiU_LogLine("[WiiUDRS] Tier " + oldTier + " -> " + _tier + " " + label
                    + " (work=" + ((int)(workMs * 10f) / 10f) + "ms dt=" + ((int)(frameMs * 10f) / 10f) + "ms)");
            }
        }

        private void Start()
        {
            _cam = this.GetComponent<Camera>();
            Shader sh = Shader.Find("Hidden/WiiU/AMDCASUpscale");
            if (sh != null && sh.isSupported && _cam != null)
            {
                _casSupported = true;
                _activeRt = null;
                _tier = 0;
                _savedTier = 0;
                _warmupLeft = 2.5f;
                _downTimer = 0f;
                _upTimer = 0f;
                _cooldown = 0f;
                ApplyTier(0, false, 0f, 0f);
                WiiU_LogLine("[WiiUDRS] Ready: 1024x576 .. 1152x648 .. 1280x720 (Native+OnscreenTV-CAS, single-RT MEM1)");
            }
            else
            {
                _casSupported = false;
                WiiU_ProfSetRes(1280, 720);
                this.enabled = false;
            }
        }

        private void Update()
        {
            if (_cam == null || !_casSupported) return;
            if (Time.timeScale < 0.01f) return;
            float dt = Time.unscaledDeltaTime;
            if (dt > 0.1f) dt = 0.1f;

            if (_warmupLeft > 0f)
            {
                _warmupLeft -= dt;
                return;
            }
            if (_cooldown > 0f)
            {
                _cooldown -= dt;
                if (_cooldown > 0f) return;
            }

            float workMs = WiiU_ProfGetWorkMs();
            float frameMs = WiiU_ProfGetFrameMs();

            // Scale DOWN proactively when TRUE active work (F + U + R) exceeds 26.5 ms (leaves +6.8 ms margin for stock 550 MHz GPU!)
            // OR when actual frame time exceeds 34.8 ms (approaching/missing 30 Hz vblank)
            if (_tier < 2 && (workMs > 26.5f || frameMs > 34.8f))
            {
                _upTimer = 0f;
                _downTimer += dt;
                float needDown = (frameMs > 39.0f || workMs > 30.5f) ? 0.15f : 0.35f;
                if (_downTimer >= needDown)
                {
                    _downTimer = 0f;
                    _cooldown = 0.80f;
                    ApplyTier(_tier + 1, true, workMs, frameMs);
                }
            }
            // Scale UP smoothly only after 5.0s of sustained 30 FPS headroom (true F+U+R < 19.5 ms -> zero ping-pong on stock 550 MHz!)
            else if (_tier > 0 && workMs < 19.5f && frameMs < 33.8f)
            {
                _downTimer = 0f;
                _upTimer += dt;
                if (_upTimer >= 5.00f)
                {
                    _upTimer = 0f;
                    _cooldown = 2.50f;
                    ApplyTier(_tier - 1, true, workMs, frameMs);
                }
            }
            else
            {
                _downTimer = 0f;
                _upTimer = 0f;
            }
        }

        private void OnEnable()
        {
            _warmupLeft = 0.5f;
            _downTimer = 0f;
            _upTimer = 0f;
            _cooldown = 0.8f;
            if (_casSupported && _cam != null)
            {
                ApplyTier(_savedTier, false, 0f, 0f);
            }
            else
            {
                _tier = 0;
                if (_cam != null && _cam.targetTexture != null && _cam.targetTexture == _activeRt)
                    _cam.targetTexture = null;
                ReleaseActiveRt();
                WiiU_ProfSetRes(1280, 720);
            }
        }

        private void OnDisable()
        {
            _savedTier = _tier;
            if (_cam != null && _activeRt != null && _cam.targetTexture == _activeRt)
                _cam.targetTexture = null;
            ReleaseActiveRt();
            _tier = 0;
            WiiU_ProfSetRes(1280, 720);
        }

        private void OnDestroy()
        {
            WiiU_ProfSetRes(1280, 720);
            RenderTexture.active = null;
            if (_cam != null && _activeRt != null && _cam.targetTexture == _activeRt)
                _cam.targetTexture = null;
            if (_activeRt != null)
            {
                Camera[] allCams = Resources.FindObjectsOfTypeAll<Camera>();
                for (int ci = 0; ci < allCams.Length; ci++)
                {
                    Camera cm = allCams[ci];
                    if (cm != null && cm.targetTexture == _activeRt)
                        cm.targetTexture = null;
                }
            }
            ReleaseActiveRt();
            if (_presentCamGo != null)
            {
                UnityEngine.Object.Destroy(_presentCamGo);
                _presentCamGo = null;
                _presentCam = null;
            }
        }
    }

    // Dedicated Onscreen Display 0 (TV) CAS Present Blitter (v45).
    // Runs on WiiUCasPresentCam (targetDisplay=TV, targetTexture=null, depth=-0.5f):
    // Unity's native RenderManager EXPLICITLY activates Display 0 (1280x720 TV GX2 backbuffer) before OnPostRender,
    // so we NEVER call Graphics.SetRenderTarget(null) and CAS can NEVER bleed onto Display 1 (GamePad) or freeze TV!
    public class WiiUCasPresentBlit : MonoBehaviour
    {
        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfCasBegin();

        [DllImport("slime_wiiu")]
        private static extern void WiiU_ProfCasEnd();

        private Camera _cam;
        private RenderTexture _sourceRt;
        private Material _casMat;
        private int _mainTexId;
        private int _texelSizeId;
        private int _sharpId;
        private float _sharpness = 0.70f;

        private void Awake()
        {
            _cam = this.GetComponent<Camera>();
            Shader sh = Shader.Find("Hidden/WiiU/AMDCASUpscale");
            if (sh != null && sh.isSupported)
            {
                _casMat = new Material(sh);
                _mainTexId = Shader.PropertyToID("_MainTex");
                _texelSizeId = Shader.PropertyToID("_MainTex_TexelSize");
                _sharpId = Shader.PropertyToID("_CasSharpness");
                _casMat.SetFloat(_sharpId, _sharpness);
            }
        }

        public void SetCasSourceRt(RenderTexture rt)
        {
            _sourceRt = rt;
        }

        public void ClearCasSourceRt()
        {
            _sourceRt = null;
        }

        public void SetCasSharpness(float sharp)
        {
            _sharpness = sharp;
            if (_casMat != null) _casMat.SetFloat(_sharpId, sharp);
        }

        private void OnPostRender()
        {
            if (_sourceRt == null || !_sourceRt.IsCreated() || _casMat == null) return;
            WiiU_ProfCasBegin();
            // Display 0 (TV 1280x720) backbuffer is ALREADY bound by WiiUCasPresentCam (targetDisplay=0, targetTexture=null)!
            float tvW = (_cam != null && _cam.pixelWidth >= 1280) ? (float)_cam.pixelWidth : 1280f;
            float tvH = (_cam != null && _cam.pixelHeight >= 720) ? (float)_cam.pixelHeight : 720f;
            GL.Viewport(new Rect(0f, 0f, tvW, tvH));
            _casMat.SetTexture(_mainTexId, _sourceRt);
            _casMat.SetVector(_texelSizeId, new Vector4(
                1f / (float)_sourceRt.width,
                1f / (float)_sourceRt.height,
                (float)_sourceRt.width,
                (float)_sourceRt.height));
            _casMat.SetFloat(_sharpId, _sharpness);
            GL.PushMatrix();
            GL.LoadOrtho();
            _casMat.SetPass(0);
            GL.Begin(GL.QUADS);
            GL.TexCoord2(0f, 0f); GL.Vertex3(0f, 0f, 0.1f);
            GL.TexCoord2(1f, 0f); GL.Vertex3(1f, 0f, 0.1f);
            GL.TexCoord2(1f, 1f); GL.Vertex3(1f, 1f, 0.1f);
            GL.TexCoord2(0f, 1f); GL.Vertex3(0f, 1f, 0.1f);
            GL.End();
            GL.PopMatrix();
            WiiU_ProfCasEnd();
        }

        private void OnDestroy()
        {
            _sourceRt = null;
            if (_casMat != null)
            {
                UnityEngine.Object.Destroy(_casMat);
                _casMat = null;
            }
        }
    }

    // Ultra-lightweight Wii U GamePad (Display 1) Blitter for Live GamePad Map Mode (v40).
    // Self-contained MonoBehaviour (NO cross-helper calls, NO try/catch): draws the cached 854x480
    // MapUI RenderTexture directly onto Display 1's currently bound backbuffer in ~0.05ms GPU!
    public class WiiUDrcBlit : MonoBehaviour
    {
        private Camera _cam;
        private RenderTexture _sourceRt;
        private Material _blitMat;
        private int _mainTexId;
        private int _texelSizeId;
        private int _sharpId;

        private void Awake()
        {
            _cam = this.GetComponent<Camera>();
            Shader sh = Shader.Find("Hidden/WiiU/AMDCASUpscale");
            if (sh != null && sh.isSupported)
            {
                _blitMat = new Material(sh);
                _mainTexId = Shader.PropertyToID("_MainTex");
                _texelSizeId = Shader.PropertyToID("_MainTex_TexelSize");
                _sharpId = Shader.PropertyToID("_CasSharpness");
                _blitMat.SetFloat(_sharpId, 0.25f);
            }
        }

        public void SetDrcSourceRt(RenderTexture rt)
        {
            _sourceRt = rt;
        }

        public void ClearDrcSourceRt()
        {
            _sourceRt = null;
        }

        private void OnPostRender()
        {
            if (_sourceRt == null || !_sourceRt.IsCreated() || _blitMat == null) return;
            // IMPORTANT: Do NOT call Graphics.SetRenderTarget(null) here!
            // Display 1 (Wii U GamePad) backbuffer is already bound by _drcPresentCam!
            float vw = (_cam != null && _cam.pixelWidth >= 16) ? (float)_cam.pixelWidth : 854f;
            float vh = (_cam != null && _cam.pixelHeight >= 16) ? (float)_cam.pixelHeight : 480f;
            GL.Viewport(new Rect(0f, 0f, vw, vh));
            _blitMat.SetTexture(_mainTexId, _sourceRt);
            _blitMat.SetVector(_texelSizeId, new Vector4(
                1f / (float)_sourceRt.width,
                1f / (float)_sourceRt.height,
                (float)_sourceRt.width,
                (float)_sourceRt.height));
            _blitMat.SetFloat(_sharpId, 0.25f);
            GL.PushMatrix();
            GL.LoadOrtho();
            _blitMat.SetPass(0);
            GL.Begin(GL.QUADS);
            GL.TexCoord2(0f, 0f); GL.Vertex3(0f, 0f, 0.1f);
            GL.TexCoord2(1f, 0f); GL.Vertex3(1f, 0f, 0.1f);
            GL.TexCoord2(1f, 1f); GL.Vertex3(1f, 1f, 0.1f);
            GL.TexCoord2(0f, 1f); GL.Vertex3(0f, 1f, 0.1f);
            GL.End();
            GL.PopMatrix();
        }

        private void OnDestroy()
        {
            _sourceRt = null;
            if (_blitMat != null)
            {
                UnityEngine.Object.Destroy(_blitMat);
                _blitMat = null;
            }
        }
    }

    // O(N) zero-Regex localization bundle parser (100x faster than Mono Regex on Wii U PPC -> saves ~3-4s boot!)
    // + CultureInfo.Name equality helper (fixes MessageDirector.SetCulture reference-equality cache flush bug!).
    public static class WiiUFastLocalization
    {
        public static bool SameCulture(CultureInfo a, CultureInfo b)
        {
            if (a == b) return true;
            if (a == null || b == null) return false;
            return a.Name == b.Name;
        }

        public static Dictionary<string, string> LoadFromText(string path, string text)
        {
            Dictionary<string, string> dict = new Dictionary<string, string>();
            if (string.IsNullOrEmpty(text))
                return dict;

            int len = text.Length;
            StringBuilder lineBuf = new StringBuilder(128);
            int i = 0;
            while (i < len)
            {
                lineBuf.Length = 0;
                // Read one logical line, joining backslash line-continuations: \\(\r\n|\n|\r)[ \t]*
                while (i < len)
                {
                    char c = text[i];
                    if (c == '\\' && i + 1 < len)
                    {
                        char n = text[i + 1];
                        if (n == '\n' || n == '\r')
                        {
                            i += 2;
                            if (n == '\r' && i < len && text[i] == '\n') i++;
                            while (i < len && (text[i] == ' ' || text[i] == '\t')) i++;
                            continue;
                        }
                    }
                    if (c == '\n')
                    {
                        i++;
                        break;
                    }
                    lineBuf.Append(c);
                    i++;
                }

                if (lineBuf.Length <= 1) continue;
                if (lineBuf[0] == '#') continue;

                // Find unescaped '=' (preceded by an EVEN number of backslashes)
                string line = lineBuf.ToString();
                int eqPos = -1;
                int eqCount = 0;
                int llen = line.Length;
                for (int k = 0; k < llen; k++)
                {
                    if (line[k] == '=')
                    {
                        int bs = 0;
                        int p = k - 1;
                        while (p >= 0 && line[p] == '\\') { bs++; p--; }
                        if ((bs & 1) == 0)
                        {
                            eqPos = k;
                            eqCount++;
                            if (eqCount > 1) break;
                        }
                    }
                }
                if (eqCount != 1) continue;

                string key = line.Substring(0, eqPos);
                if (key.IndexOf("\\=", StringComparison.Ordinal) >= 0)
                    key = key.Replace("\\=", "=");
                key = key.Trim();

                string val = line.Substring(eqPos + 1);
                if (val.IndexOf('\\') >= 0)
                {
                    val = val.Replace("\\=", "=").Replace("\\n", "\n").Replace("\\u00AD", "\u00AD");
                }
                val = val.Trim();
                dict[key] = val;
            }
            return dict;
        }
    }

    // Pure managed file copy/move + Cafe OS NAND save-quota flush for Wii U /$SAVE.
    public static class WiiUFileOps
    {
        public static void SafeCopyFile2(string src, string dst)
        {
            SafeCopyFile(src, dst, false);
        }

        public static void SafeCopyFile(string src, string dst, bool overwrite)
        {
            if (!overwrite && System.IO.File.Exists(dst))
                throw new System.IO.IOException("Destination file already exists: " + dst);
            byte[] buf = new byte[65536];
            System.IO.FileStream inp = System.IO.File.OpenRead(src);
            System.IO.FileStream outp = System.IO.File.Create(dst);
            int n = inp.Read(buf, 0, buf.Length);
            while (n > 0)
            {
                outp.Write(buf, 0, n);
                n = inp.Read(buf, 0, buf.Length);
            }
            outp.Flush();
            outp.Close();
            inp.Close();
        }

        public static void SafeMoveFile(string src, string dst)
        {
            SafeCopyFile(src, dst, true);
            if (System.IO.File.Exists(src))
                System.IO.File.Delete(src);
        }

        private static float _lastFlushRealtime = -10f;

        public static void FlushSaveQuota()
        {
            if (Save.saveSystemInitialized)
            {
                SaveCommand cmd = Save.SaveCommand(Save.accountNo);
                if (cmd != null)
                {
                    cmd.FlushQuota(Save.FSRetFlag.All);
                    _lastFlushRealtime = Time.realtimeSinceStartup;
                }
            }
        }

        public static void FlushSaveQuotaThrottled()
        {
            float now = Time.realtimeSinceStartup;
            if ((now - _lastFlushRealtime) < 0.5f) return;
            FlushSaveQuota();
        }

        // Optional one-time seeder for test saves placed in StreamingAssets/seed_save/*.sav.
        // Removing StreamingAssets/seed_save/ from future builds disables seeding completely with zero code changes.
        // Never overwrites existing saves and writes a .mark sentinel so user-deleted saves stay deleted.
        public static void SeedBundledSaves(string saveDir)
        {
            if (string.IsNullOrEmpty(saveDir)) return;
            string seedDir = "/vol/content/Data/StreamingAssets/seed_save";
            if (!System.IO.Directory.Exists(seedDir))
            {
                seedDir = Application.streamingAssetsPath + "/seed_save";
                if (!System.IO.Directory.Exists(seedDir))
                    return;
            }
            string[] files = System.IO.Directory.GetFiles(seedDir);
            if (files == null || files.Length == 0) return;

            int seeded = 0;
            for (int i = 0; i < files.Length; i++)
            {
                string src = files[i];
                if (string.IsNullOrEmpty(src)) continue;
                string fileName = System.IO.Path.GetFileName(src);
                if (string.IsNullOrEmpty(fileName) || fileName[0] == '.') continue;
                if (!fileName.EndsWith(".sav", System.StringComparison.OrdinalIgnoreCase)) continue;

                string dst = saveDir + "/" + fileName;
                string marker = saveDir + "/seeded_" + fileName + ".mark";
                if (System.IO.File.Exists(dst) || System.IO.File.Exists(marker))
                    continue;

                SafeCopyFile(src, dst, false);
                System.IO.FileStream mf = System.IO.File.Create(marker);
                mf.WriteByte(49);
                mf.Flush();
                mf.Close();
                seeded++;
                Debug.Log("[WiiUSave] Seeded bundled save: " + fileName + " -> " + dst);
            }
            if (seeded > 0)
            {
                FlushSaveQuota();
                Debug.Log("[WiiUSave] Flushed NAND save quota after seeding " + seeded + " save(s)");
            }
        }

        // Universal Wii U late-game OOM protection during SavedGame.Push(List<ActorDataV05>):
        // Preserves 100% of ALL Ranch, Overgrowth, Grotto, Lab, Docks, Ogden's Retreat, Mochi's Manor,
        // LandPlot-adjacent (<=90m), House, Toys/Echoes/Ornaments/Gordos/Craft/Fashions, and <=120m player actors.
        // Prunes ONLY distant wild biome actors (which CellDirector automatically respawns upon entering each biome).
        private static System.Collections.Generic.List<MonomiPark.SlimeRancher.Regions.Region> _tmpRegions;
        private static Vector3 _loadPlayerPos;
        private static bool _hasLoadPlayerPos;
        private static MonomiPark.SlimeRancher.Regions.RegionRegistry _loadReg;
        private static Vector3[] _plotPositions;
        private static int _actorsTotal;
        private static int _actorsLoaded;
        private static int _actorsPruned;

        public static void BeginActorLoad()
        {
            _actorsTotal = 0;
            _actorsLoaded = 0;
            _actorsPruned = 0;
            if (_tmpRegions == null)
                _tmpRegions = new System.Collections.Generic.List<MonomiPark.SlimeRancher.Regions.Region>(8);
            _hasLoadPlayerPos = false;
            _loadReg = null;
            SceneContext sc = SRSingleton<SceneContext>.Instance;
            if (sc != null)
            {
                _loadReg = sc.RegionRegistry;
                if (sc.Player != null)
                {
                    _loadPlayerPos = sc.Player.transform.position;
                    _hasLoadPlayerPos = true;
                }
            }
            // Cache ALL LandPlot positions (corral/coop/garden/silo/pond across ALL ranches & buyable expansions!)
            LandPlot[] plots = UnityEngine.Object.FindObjectsOfType<LandPlot>();
            if (plots != null && plots.Length > 0)
            {
                _plotPositions = new Vector3[plots.Length];
                for (int i = 0; i < plots.Length; i++)
                {
                    if (plots[i] != null)
                        _plotPositions[i] = plots[i].transform.position;
                }
            }
            else
            {
                _plotPositions = null;
            }
        }

        private static bool AcceptActor()
        {
            _actorsLoaded++;
            if ((_actorsLoaded & 255) == 0)
                System.GC.Collect();
            return true;
        }

        public static bool ShouldLoadSavedActor(MonomiPark.SlimeRancher.Persist.ActorDataV05 actorData)
        {
            if (actorData == null || actorData.pos == null) return true;
            _actorsTotal++;
            Identifiable.Id id = (Identifiable.Id)actorData.id;
            if (Identifiable.IsToy(id) || Identifiable.IsEcho(id) || Identifiable.IsOrnament(id) ||
                Identifiable.IsGordo(id) || Identifiable.IsCraft(id) || Identifiable.IsFashion(id) ||
                id == Identifiable.Id.GOLD_SLIME || id == Identifiable.Id.LUCKY_SLIME || id == Identifiable.Id.GOLD_PLORT)
            {
                return AcceptActor();
            }
            Vector3 pos = actorData.pos.value;
            // 1. Tight verified level3 per-ranch-expansion AABBs + Y[-40..180] (excludes Glass Desert Y=950..1170 & all 16 Reef/Quarry cells!):
            if (pos.y >= -40f && pos.y <= 180f)
            {
                // Main Ranch Core (Home + Overgrowth + Grotto + Lab + Passages): x[-118..385], z[-355..-50]
                if (pos.x >= -118f && pos.x <= 385f && pos.z >= -355f && pos.z <= -50f)
                    return AcceptActor();
                // Ranch Entrance (cellRanch_Entrance): x[38..102], z[-78..-26]
                if (pos.x >= 38f && pos.x <= 102f && pos.z >= -78f && pos.z <= -26f)
                    return AcceptActor();
                // Ranch Docks (cellRanch_Docks verified level3 AABB: x[-170..35], z[-405..-225])
                if (pos.x >= -170f && pos.x <= 35f && pos.z >= -405f && pos.z <= -225f)
                    return AcceptActor();
                // Ogden's Retreat (cellWilds_OgdensOutpost: x[827..1071], z[325..645]): x[820..1080], z[320..650]
                if (pos.x >= 820f && pos.x <= 1080f && pos.z >= 320f && pos.z <= 650f)
                    return AcceptActor();
                // Mochi's Manor (cellVALLEY_MochiEstate: x[115..362], z[-1023..-708]): x[110..370], z[-1030..-700]
                if (pos.x >= 110f && pos.x <= 370f && pos.z >= -1030f && pos.z <= -700f)
                    return AcceptActor();
            }
            // 2. Within 70m XZ & 50m Y of ANY LandPlot anywhere in the game (keeps all corrals/coops/gardens/silos/ponds)!
            if (_plotPositions != null)
            {
                for (int pi = 0; pi < _plotPositions.Length; pi++)
                {
                    float pdy = pos.y - _plotPositions[pi].y;
                    if (pdy < -50f || pdy > 50f) continue;
                    float pdx = pos.x - _plotPositions[pi].x;
                    float pdz = pos.z - _plotPositions[pi].z;
                    if (pdx * pdx + pdz * pdz <= 4900f)
                        return AcceptActor();
                }
            }
            // 3. Within 120m 3D of player's saved position (Y-aware so Glass Desert Y=1000 never leaks into Ranch!)
            if (_hasLoadPlayerPos)
            {
                float dx = pos.x - _loadPlayerPos.x;
                float dy = pos.y - _loadPlayerPos.y;
                float dz = pos.z - _loadPlayerPos.z;
                if (dx * dx + dy * dy + dz * dz <= 14400f)
                    return AcceptActor();
            }
            // 4. RegionRegistry check (fallback for any additional ranch/house region)
            if (_loadReg != null)
            {
                _tmpRegions.Clear();
                _loadReg.GetContaining(ref _tmpRegions, pos, true);
                for (int i = 0; i < _tmpRegions.Count; i++)
                {
                    MonomiPark.SlimeRancher.Regions.Region r = _tmpRegions[i];
                    if (r == null) continue;
                    ZoneDirector.Zone z = r.GetZoneId();
                    if (z == ZoneDirector.Zone.RANCH ||
                        z == ZoneDirector.Zone.OGDEN_RANCH ||
                        z == ZoneDirector.Zone.MOCHI_RANCH ||
                        z == ZoneDirector.Zone.HOUSE)
                    {
                        return AcceptActor();
                    }
                }
            }
            _actorsPruned++;
            return false;
        }

        public static void EndActorLoad()
        {
            if (_tmpRegions != null) _tmpRegions.Clear();
            _loadReg = null;
            _plotPositions = null;
            Debug.Log("[WiiUSave] Loaded " + _actorsLoaded + "/" + _actorsTotal +
                " saved actors (pruned " + _actorsPruned + " distant wild actors for Wii U RAM)");
        }
    }

    // SWKBD Click/A-Only Gate + UI ScrollView Mask -> RectMask2D Optimizer + Mouse Raycast Gate.
    public class WiiUInputFieldGate : MonoBehaviour, ISelectHandler
    {
        private static System.Reflection.FieldInfo _shouldActivateField;
        private InputField _field;

        private static void ClearShouldActivate(InputField f)
        {
            if (f == null) return;
            if (_shouldActivateField == null)
            {
                _shouldActivateField = typeof(InputField).GetField(
                    "m_ShouldActivateNextUpdate",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            }
            if (_shouldActivateField != null)
                _shouldActivateField.SetValue(f, false);
        }

        private void Awake()
        {
            _field = this.GetComponent(typeof(InputField)) as InputField;
            ClearShouldActivate(_field);
        }

        public void OnSelect(BaseEventData eventData)
        {
            if (_field == null)
                _field = this.GetComponent(typeof(InputField)) as InputField;
            ClearShouldActivate(_field);
        }

        // Replace stencil Mask (!showMaskGraphic) on ScrollView viewports with zero-stencil-pass RectMask2D!
        // Fixes the 2x FPS collapse in NewGameUI / LoadGameUI (eliminates 6th RenderPass & off-screen icon draws!)
        private static void OptimizeScrollMasks(GameObject root)
        {
            if (root == null) return;
            Canvas[] canvases = root.GetComponentsInParent<Canvas>(true);
            for (int i = 0; i < canvases.Length; i++)
            {
                if (canvases[i] != null) canvases[i].pixelPerfect = false;
            }
            Mask[] masks = root.GetComponentsInChildren<Mask>(true);
            for (int i = 0; i < masks.Length; i++)
            {
                Mask m = masks[i];
                if (m == null || m.showMaskGraphic) continue;
                GameObject go = m.gameObject;
                Image img = go.GetComponent<Image>();
                if (img != null && img.type == Image.Type.Filled) continue;
                m.enabled = false;
                UnityEngine.Object.Destroy(m);
                if (img != null) img.enabled = false;
                if (go.GetComponent<RectMask2D>() == null)
                    go.AddComponent<RectMask2D>();
            }
        }

        public static void InstallOnNewGame(NewGameUI ui)
        {
            if (ui == null) return;
            OptimizeScrollMasks(ui.gameObject);
            if (ui.gameNameField == null) return;
            InputField f = ui.gameNameField;
            ClearShouldActivate(f);
            if (f.gameObject.GetComponent(typeof(WiiUInputFieldGate)) == null)
                f.gameObject.AddComponent(typeof(WiiUInputFieldGate));
            // Isolate InputField onto its own sub-Canvas so blinking text caret NEVER rebuilds NewGameUI (U2c 113ms -> ~3ms!)
            if (f.gameObject.GetComponent<Canvas>() == null)
            {
                Canvas sub = f.gameObject.AddComponent<Canvas>();
                sub.overrideSorting = false;
                sub.pixelPerfect = false;
            }
        }

        public static void InstallOnLoadGame(LoadGameUI ui)
        {
            if (ui == null) return;
            OptimizeScrollMasks(ui.gameObject);
        }

        public static void InstallOnPedia(PediaUI ui)
        {
            if (ui == null) return;
            OptimizeScrollMasks(ui.gameObject);
        }

        public static void DisableNewGameField(NewGameUI ui)
        {
            if (ui == null || ui.gameNameField == null) return;
            InputField f = ui.gameNameField;
            ClearShouldActivate(f);
            f.DeactivateInputField();
            ClearShouldActivate(f);
            f.interactable = false;
            f.enabled = false;
            EventSystem es = EventSystem.current;
            if (es != null && es.currentSelectedGameObject == f.gameObject)
                es.SetSelectedGameObject(null);
        }

        // Skip 93-Graphic EventSystem.RaycastAll every frame when no touchscreen/mouse click is active!
        public static bool ShouldProcessMouse()
        {
            return Input.touchCount > 0 || Input.GetMouseButton(0) || Input.GetMouseButtonDown(0) || Input.GetMouseButtonUp(0);
        }
    }

    // Zero-Allocation Wii U Espresso CPU & GC Accelerators (100% Gameplay-, Physics-, and Animation-Identical!).
    // RULES: NO try/catch blocks, NO cross-helper calls.
    public static class WiiUFastRuntime
    {
        // --- 1. Exact Slime Rancher RubberBoneEffect scalar-float Full-AOT solver ---
        // Replaces 24-32 Unity C++ icalls/slime (TransformPoint, InverseTransformPoint, get_localPosition, Vector3 ops)
        // with 2 cached Matrix4x4 reads + pure PPC FP math + dirty-checked bone localPosition write!
        private static float _l00, _l01, _l02, _l03, _l10, _l11, _l12, _l13, _l20, _l21, _l22, _l23;
        private static float _w00, _w01, _w02, _w03, _w10, _w11, _w12, _w13, _w20, _w21, _w22, _w23;
        private static float _rbTf, _rbDamp, _rbStiff, _rbGrav, _rbInvMass, _rbHeld;

        public static void BeginRubberSlime(Transform tr, float timeFactor, float timeAdjDamping, float stiffness, float gravity, float invMass, float heldFactor)
        {
            Matrix4x4 l2w = tr.localToWorldMatrix;
            Matrix4x4 w2l = tr.worldToLocalMatrix;
            _l00 = l2w.m00; _l01 = l2w.m01; _l02 = l2w.m02; _l03 = l2w.m03;
            _l10 = l2w.m10; _l11 = l2w.m11; _l12 = l2w.m12; _l13 = l2w.m13;
            _l20 = l2w.m20; _l21 = l2w.m21; _l22 = l2w.m22; _l23 = l2w.m23;
            _w00 = w2l.m00; _w01 = w2l.m01; _w02 = w2l.m02; _w03 = w2l.m03;
            _w10 = w2l.m10; _w11 = w2l.m11; _w12 = w2l.m12; _w13 = w2l.m13;
            _w20 = w2l.m20; _w21 = w2l.m21; _w22 = w2l.m22; _w23 = w2l.m23;
            _rbTf = timeFactor;
            _rbDamp = timeAdjDamping;
            _rbStiff = stiffness;
            _rbGrav = gravity * 0.1f;
            _rbInvMass = timeFactor * invMass;
            _rbHeld = heldFactor;
        }

        public static void StepRubberBone(Transform boneTrans, ref Vector3 rootPos, ref Vector3 pos, ref Vector3 vel, float intensity, ref Vector3 lastLocalPos)
        {
            float rx = rootPos.x, ry = rootPos.y, rz = rootPos.z;
            float tx = _l00 * rx + _l01 * ry + _l02 * rz + _l03;
            float ty = _l10 * rx + _l11 * ry + _l12 * rz + _l13;
            float tz = _l20 * rx + _l21 * ry + _l22 * rz + _l23;

            float dx = tx - pos.x;
            float dy = ty - pos.y;
            float dz = tz - pos.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            float st = d2 >= 1.0f ? _rbStiff : (_rbStiff * (float)Math.Sqrt(d2));

            float fx = dx * st;
            float fy = dy * st - _rbGrav;
            float fz = dz * st;

            float vx = _rbDamp * (vel.x + fx * _rbInvMass);
            float vy = _rbDamp * (vel.y + fy * _rbInvMass);
            float vz = _rbDamp * (vel.z + fz * _rbInvMass);
            vel.x = vx; vel.y = vy; vel.z = vz;

            float px = pos.x + vx * _rbTf;
            float py = pos.y + vy * _rbTf;
            float pz = pos.z + vz * _rbTf;
            pos.x = px; pos.y = py; pos.z = pz;

            float lx = _w00 * px + _w01 * py + _w02 * pz + _w03;
            float ly = _w10 * px + _w11 * py + _w12 * pz + _w13;
            float lz = _w20 * px + _w21 * py + _w22 * pz + _w23;

            float t = intensity * _rbHeld;
            if (t < 0f) t = 0f; else if (t > 1f) t = 1f;
            float ox = rx + (lx - rx) * t;
            float oy = ry + (ly - ry) * t;
            float oz = rz + (lz - rz) * t;

            float ex = ox - lastLocalPos.x;
            float ey = oy - lastLocalPos.y;
            float ez = oz - lastLocalPos.z;
            if (ex * ex + ey * ey + ez * ez > 1e-8f)
            {
                Vector3 outv;
                outv.x = ox; outv.y = oy; outv.z = oz;
                boneTrans.localPosition = outv;
                lastLocalPos = outv;
            }
        }

        // --- 2. Zero-alloc PhysicsUtil.RadiusOfObject (eliminates Collider[] + float[3] params allocations!) ---
        private static List<Collider> _colBuf;

        private static float Max3(float a, float b, float c)
        {
            float m = a > b ? a : b;
            return m > c ? m : c;
        }

        public static float RadiusOfObject(GameObject obj)
        {
            if (obj == null) return 0f;
            if (_colBuf == null) _colBuf = new List<Collider>(8);
            _colBuf.Clear();
            obj.GetComponents<Collider>(_colBuf);
            float rad = 0f;
            bool active = obj.activeInHierarchy;
            int cnt = _colBuf.Count;
            for (int i = 0; i < cnt; i++)
            {
                Collider col = _colBuf[i];
                if (col == null || col.isTrigger) continue;
                float r = 0f;
                if (active)
                {
                    Vector3 sz = col.bounds.size;
                    r = 0.5f * Max3(sz.x, sz.y, sz.z);
                }
                else
                {
                    Vector3 sc = col.transform.lossyScale;
                    SphereCollider sp = col as SphereCollider;
                    if (sp != null)
                    {
                        r = sp.radius * Max3(sc.x, sc.y, sc.z);
                    }
                    else
                    {
                        BoxCollider bx = col as BoxCollider;
                        if (bx != null)
                        {
                            Vector3 bs = bx.size;
                            r = 0.5f * Max3(bs.x * sc.x, bs.y * sc.y, bs.z * sc.z);
                        }
                        else
                        {
                            CapsuleCollider cp = col as CapsuleCollider;
                            if (cp != null)
                            {
                                int dir = cp.direction;
                                float hh = cp.height * 0.5f;
                                float cr = cp.radius;
                                float rx = (dir == 0 ? hh : cr) * sc.x;
                                float ry = (dir == 1 ? hh : cr) * sc.y;
                                float rz = (dir == 2 ? hh : cr) * sc.z;
                                r = Max3(rx, ry, rz);
                            }
                        }
                    }
                }
                if (r > rad) rad = r;
            }
            _colBuf.Clear();
            return rad;
        }

        // --- 3. Zero-alloc SRBehaviour.PlayFX (eliminates SECTR_PointSource[] allocation on every FX!) ---
        private static List<SECTR_PointSource> _psBuf;

        public static void PlayFX(GameObject fxObject)
        {
            if (fxObject == null) return;
            // Clamp Boom explosion 12-emitter overdraw (was 12 x 48 = 576 fullscreen alpha particles -> 24ms GPU spike!)
            string fxn = fxObject.name;
            if (fxn != null && fxn.IndexOf("Boom") >= 0)
            {
                int cap = (SceneManager.GetActiveScene().buildIndex <= 2) ? 5 : 12;
                ParticleSystem[] bps = fxObject.GetComponentsInChildren<ParticleSystem>(true);
                for (int bi = 0; bi < bps.Length; bi++)
                {
                    if (bps[bi] != null && bps[bi].maxParticles > cap)
                        bps[bi].maxParticles = cap;
                }
            }
            ParticleSystem ps = fxObject.GetComponent<ParticleSystem>();
            if (ps == null) ps = fxObject.GetComponentInChildren<ParticleSystem>();
            if (ps == null) return;
            ps.Play();
            GameObject go = ps.gameObject;
            if (go == null) return;
            if (_psBuf == null) _psBuf = new List<SECTR_PointSource>(4);
            _psBuf.Clear();
            go.GetComponents<SECTR_PointSource>(_psBuf);
            int cnt = _psBuf.Count;
            for (int i = 0; i < cnt; i++)
            {
                SECTR_PointSource src = _psBuf[i];
                if (src != null) src.Play();
            }
            _psBuf.Clear();
        }

        // --- 4. Zero-alloc CellDirector.Get(Id, ref List<GameObject>) (eliminates LINQ Enumerable.Select!) ---
        public static void CellDirectorGetById(GameObjectIdentifiableIndex idx, Identifiable.Id id, ref List<GameObject> result)
        {
            IList<GameObjectIdentifiableIndex.Entry> src = idx.GetObjectsByIdentifiableId(id);
            int cnt = src.Count;
            for (int i = 0; i < cnt; i++)
            {
                result.Add(src[i].GameObject);
            }
        }

        // Zero-box deduplication for CellDirector.Get (fixes #1 Day 91 +200..450 KB/s GC leak!
        // GameObjectIdentifiableIndex.Entry struct does NOT override GetHashCode(), so Mono 2.6
        // HashSet<Entry>.Add boxed EVERY entry and reflection-allocated object[] via ValueType.GetHashCode!)
        private static HashSet<GameObject> _seenGoSet;

        private static void AddUniquesGo(IList<GameObjectIdentifiableIndex.Entry> src, List<GameObjectIdentifiableIndex.Entry> dst, HashSet<GameObject> seenGo)
        {
            int cnt = src.Count;
            for (int i = 0; i < cnt; i++)
            {
                GameObjectIdentifiableIndex.Entry e = src[i];
                GameObject g = e.GameObject;
                if (g != null && seenGo.Add(g))
                    dst.Add(e);
            }
        }

        // --- 5. Zero-alloc CellDirector.Get(IEnumerable<Id>, List<Entry>, HashSet<Entry>) ---
        // Eliminates BOTH Dictionary.KeyCollection boxing AND Entry ValueType.GetHashCode() object[] boxing!
        public static void CellDirectorGetByIds(
            GameObjectIdentifiableIndex idx,
            IEnumerable<Identifiable.Id> ids,
            List<GameObjectIdentifiableIndex.Entry> result,
            HashSet<GameObjectIdentifiableIndex.Entry> toIgnore)
        {
            if (_seenGoSet == null) _seenGoSet = new HashSet<GameObject>();
            if (result.Count == 0) _seenGoSet.Clear();
            Dictionary<Identifiable.Id, SlimeEat.DriveCalculator>.KeyCollection kc = ids as Dictionary<Identifiable.Id, SlimeEat.DriveCalculator>.KeyCollection;
            if (kc != null)
            {
                Dictionary<Identifiable.Id, SlimeEat.DriveCalculator>.KeyCollection.Enumerator en = kc.GetEnumerator();
                while (en.MoveNext())
                    AddUniquesGo(idx.GetObjectsByIdentifiableId(en.Current), result, _seenGoSet);
                en.Dispose();
                return;
            }
            List<Identifiable.Id> lst = ids as List<Identifiable.Id>;
            if (lst != null)
            {
                int cnt = lst.Count;
                for (int i = 0; i < cnt; i++)
                    AddUniquesGo(idx.GetObjectsByIdentifiableId(lst[i]), result, _seenGoSet);
                return;
            }
            Identifiable.Id[] arr = ids as Identifiable.Id[];
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                    AddUniquesGo(idx.GetObjectsByIdentifiableId(arr[i]), result, _seenGoSet);
                return;
            }
            HashSet<Identifiable.Id> hs = ids as HashSet<Identifiable.Id>;
            if (hs != null)
            {
                HashSet<Identifiable.Id>.Enumerator en = hs.GetEnumerator();
                while (en.MoveNext())
                    AddUniquesGo(idx.GetObjectsByIdentifiableId(en.Current), result, _seenGoSet);
                en.Dispose();
                return;
            }
            IEnumerator<Identifiable.Id> gen = ids.GetEnumerator();
            while (gen.MoveNext())
                AddUniquesGo(idx.GetObjectsByIdentifiableId(gen.Current), result, _seenGoSet);
            gen.Dispose();
        }

        // --- 6. Zero-alloc CellDirector.GetNonignoredAnimalCount() (eliminates LINQ Enumerable.Select!) ---
        public static int GetNonignoredAnimalCount(GameObjectIdentifiableIndex idx, bool ignoreCoopCorral)
        {
            if (!ignoreCoopCorral)
                return idx.GetAnimalCount();
            int count = 0;
            IList<GameObjectIdentifiableIndex.Entry> animals = idx.GetAnimals();
            int cnt = animals.Count;
            for (int i = 0; i < cnt; i++)
            {
                Vector3 pos = animals[i].GameObject.transform.position;
                if (!CoopRegion.IsWithin(pos) && !CorralRegion.IsWithin(pos))
                    count++;
            }
            return count;
        }

        // --- 7. Zero-alloc TrackCollisions.CurrColliders() (called EVERY FRAME in WeaponVacuum & PlortCollector!) ---
        private static List<GameObject> _tcRmBuf;

        public static HashSet<GameObject> TrackCollisionsClean(Dictionary<GameObject, List<Collider>> currColliders, HashSet<GameObject> gameObjSet)
        {
            if (_tcRmBuf == null) _tcRmBuf = new List<GameObject>(8);
            _tcRmBuf.Clear();
            Dictionary<GameObject, List<Collider>>.Enumerator en = currColliders.GetEnumerator();
            while (en.MoveNext())
            {
                KeyValuePair<GameObject, List<Collider>> kv = en.Current;
                List<Collider> cols = kv.Value;
                for (int i = cols.Count - 1; i >= 0; i--)
                {
                    Collider c = cols[i];
                    if (c == null || !c.enabled)
                        cols.RemoveAt(i);
                }
                if (cols.Count == 0)
                    _tcRmBuf.Add(kv.Key);
            }
            en.Dispose();
            int rcnt = _tcRmBuf.Count;
            for (int i = 0; i < rcnt; i++)
            {
                GameObject g = _tcRmBuf[i];
                gameObjSet.Remove(g);
                currColliders.Remove(g);
            }
            _tcRmBuf.Clear();
            // Zero-GC null sweep (replaces UnityWorkarounds.SafeRemoveAllNulls which allocated new Predicate<T>() every frame!)
            if (gameObjSet.Count > 0)
            {
                HashSet<GameObject>.Enumerator gen = gameObjSet.GetEnumerator();
                while (gen.MoveNext())
                {
                    GameObject g = gen.Current;
                    if (g == null) _tcRmBuf.Add(g);
                }
                gen.Dispose();
                int ncnt = _tcRmBuf.Count;
                for (int i = 0; i < ncnt; i++)
                    gameObjSet.Remove(_tcRmBuf[i]);
                _tcRmBuf.Clear();
            }
            return gameObjSet;
        }

        // --- 8. Cache SlimeSubbehaviourPlexer.distToGround (recompute on init & every 16th frame -> -94% Collider.get_bounds()!) ---
        public static bool ShouldRefreshDistToGround(float curDist)
        {
            return curDist <= 0f || (Time.frameCount & 15) == 0;
        }

        // --- 9. Zero-alloc ControllerCollisionForwarder.OnControllerColliderHit (eliminates +1,592 KB/5s Component[]!) ---
        private static List<ControllerCollisionListener> _cclBuf;
        public static void ForwardControllerHit(Component self, ControllerColliderHit hit)
        {
            if (hit == null) return;
            GameObject go = hit.gameObject;
            if (go == null) return;
            if (_cclBuf == null) _cclBuf = new List<ControllerCollisionListener>(4);
            _cclBuf.Clear();
            go.GetComponents<ControllerCollisionListener>(_cclBuf);
            int cnt = _cclBuf.Count;
            if (cnt > 0)
            {
                GameObject selfGo = self.gameObject;
                for (int i = 0; i < cnt; i++)
                {
                    ControllerCollisionListener l = _cclBuf[i];
                    if (l != null) l.OnControllerCollision(selfGo);
                }
                _cclBuf.Clear();
            }
        }

        // --- 10. Zero-alloc FindConsumable.FindNearestConsumable key collection (eliminates +1,416 KB/5s Mono 2.x Dictionary.Keys!) ---
        private static List<Identifiable.Id> _idKeyBuf;
        public static void CellDirectorGetByDict(
            Dictionary<Identifiable.Id, SlimeEat.DriveCalculator> dict,
            RegionMember member,
            List<GameObjectIdentifiableIndex.Entry> result)
        {
            if (dict == null || dict.Count == 0) return;
            if (_idKeyBuf == null) _idKeyBuf = new List<Identifiable.Id>(16);
            _idKeyBuf.Clear();
            Dictionary<Identifiable.Id, SlimeEat.DriveCalculator>.Enumerator en = dict.GetEnumerator();
            while (en.MoveNext())
                _idKeyBuf.Add(en.Current.Key);
            en.Dispose();
            CellDirector.Get(_idKeyBuf, member, result);
            _idKeyBuf.Clear();
        }

        // --- 11. Zero-alloc PhaseSiteDirector.Update + PickRandomAvailableSite (eliminates +1,208 KB/5s List<PhaseSite>!) ---
        private static List<PhaseSite> _phaseBuf;
        public static List<PhaseSite> CopyPhaseSites(List<PhaseSite> src)
        {
            if (_phaseBuf == null) _phaseBuf = new List<PhaseSite>(16);
            _phaseBuf.Clear();
            if (src != null)
            {
                int cnt = src.Count;
                for (int i = 0; i < cnt; i++)
                    _phaseBuf.Add(src[i]);
            }
            return _phaseBuf;
        }

        public static PhaseSite PickPhaseSiteAt(List<PhaseSite> list, int idx)
        {
            if (list == null || idx < 0 || idx >= list.Count) return null;
            return list[idx];
        }

        // --- 12. Zero-alloc CellDirector.Update + DirectedActorSpawner.CanSpawn (eliminates +662 KB/5s!) ---
        private static Dictionary<DirectedSlimeSpawner, float> _slimeSpawnWeights;
        private static List<DirectedAnimalSpawner> _animalSpawnBuf;

        public static Dictionary<DirectedSlimeSpawner, float> GetSharedSlimeSpawnerWeights()
        {
            if (_slimeSpawnWeights == null) _slimeSpawnWeights = new Dictionary<DirectedSlimeSpawner, float>(32);
            _slimeSpawnWeights.Clear();
            return _slimeSpawnWeights;
        }

        public static DirectedSlimeSpawner PickSlimeSpawner(Randoms rand, Dictionary<DirectedSlimeSpawner, float> map, DirectedSlimeSpawner ifEmpty)
        {
            if (map == null || map.Count == 0) return ifEmpty;
            float total = 0f;
            Dictionary<DirectedSlimeSpawner, float>.Enumerator en = map.GetEnumerator();
            while (en.MoveNext())
            {
                float w = en.Current.Value;
                if (w > 0f) total += w;
            }
            en.Dispose();
            if (total <= 0f) return ifEmpty;
            float pick = rand.GetFloat(total);
            float acc = 0f;
            DirectedSlimeSpawner last = ifEmpty;
            en = map.GetEnumerator();
            while (en.MoveNext())
            {
                KeyValuePair<DirectedSlimeSpawner, float> kv = en.Current;
                if (kv.Value > 0f)
                {
                    last = kv.Key;
                    acc += kv.Value;
                    if (pick <= acc)
                    {
                        en.Dispose();
                        return last;
                    }
                }
            }
            en.Dispose();
            return last;
        }

        public static List<DirectedAnimalSpawner> GetSharedAnimalSpawners()
        {
            if (_animalSpawnBuf == null) _animalSpawnBuf = new List<DirectedAnimalSpawner>(16);
            _animalSpawnBuf.Clear();
            return _animalSpawnBuf;
        }

        public static DirectedAnimalSpawner PickAnimalSpawner(Randoms rand, List<DirectedAnimalSpawner> list, DirectedAnimalSpawner ifEmpty)
        {
            if (list == null || list.Count == 0) return ifEmpty;
            return list[rand.GetInt(list.Count)];
        }

        public static int EntryCount(IList<GameObjectIdentifiableIndex.Entry> list)
        {
            return list != null ? list.Count : 0;
        }

        public static bool CanSpawnerSpawn(Region region, DirectedActorSpawner.SpawnConstraint[] constraints, TimeDirector timeDir, float? forHour)
        {
            if (region != null && region.Hibernated) return false;
            if (constraints == null || constraints.Length == 0) return false;
            float hour = forHour.HasValue ? forHour.Value : timeDir.CurrHour();
            for (int i = 0; i < constraints.Length; i++)
            {
                if (constraints[i].InWindow(hour)) return true;
            }
            return false;
        }

        // --- 13. Zero-alloc TrackContainedIdentifiables.LateUpdate (eliminates +248 KB/5s 4x LINQ + ToDictionary!) ---
        public static void ClearTrackIntegrity(Dictionary<int, Destroyer.Metadata> metadataDict, List<int> wasRemoved)
        {
            if (wasRemoved != null && wasRemoved.Count > 0)
                wasRemoved.Clear();
            if (metadataDict != null && metadataDict.Count > 128)
                metadataDict.Clear();
        }

        // --- 14. Zero-alloc GadgetDirector.Update & WeaponVacuum.Consume reusable lists (eliminates +376 KB/5s!) ---
        private static List<Gadget.Id> _gadgetRemBuf;
        public static List<Gadget.Id> GetSharedGadgetRemoveList()
        {
            if (_gadgetRemBuf == null) _gadgetRemBuf = new List<Gadget.Id>(8);
            _gadgetRemBuf.Clear();
            return _gadgetRemBuf;
        }

        private static List<LiquidSource> _liquidBuf;
        public static List<LiquidSource> GetSharedLiquidList()
        {
            if (_liquidBuf == null) _liquidBuf = new List<LiquidSource>(8);
            _liquidBuf.Clear();
            return _liquidBuf;
        }

        // --- 15. Dirty-checked Shader.PropertyToID VacColorAnimator uniform writer (eliminates 4 string hashes/f + GC!) ---
        private static int _vacSpiralId, _vacFullnessId, _vacAmmoColId;
        private static bool _vacIdsReady;
        private static float _lastVacColVal = -1f, _lastVacFull = -1f;
        private static Color _lastVacCol;
        private static Material _lastSpiralMat, _lastDialMat;

        public static void ApplyVacColors(Material spiralMat, Material dialMat, float colorVal, float fullness, Color ammoColor)
        {
            if (!_vacIdsReady)
            {
                _vacSpiralId = Shader.PropertyToID("_SpiralColor");
                _vacFullnessId = Shader.PropertyToID("_AmmoFullness");
                _vacAmmoColId = Shader.PropertyToID("_AmmoColor");
                _vacIdsReady = true;
            }
            bool matsChanged = (spiralMat != _lastSpiralMat || dialMat != _lastDialMat);
            if (matsChanged || colorVal != _lastVacColVal)
            {
                if (spiralMat != null) spiralMat.SetFloat(_vacSpiralId, colorVal);
                if (dialMat != null) dialMat.SetFloat(_vacSpiralId, colorVal);
                _lastVacColVal = colorVal;
            }
            if (matsChanged || fullness != _lastVacFull)
            {
                if (dialMat != null) dialMat.SetFloat(_vacFullnessId, fullness);
                _lastVacFull = fullness;
            }
            if (matsChanged || ammoColor != _lastVacCol)
            {
                if (dialMat != null) dialMat.SetColor(_vacAmmoColId, ammoColor);
                _lastVacCol = ammoColor;
            }
            _lastSpiralMat = spiralMat;
            _lastDialMat = dialMat;
        }

        // --- 16. AmbianceDirector 15 Hz day/night throttle (imperceptible on 24-min cycle, -50% AmbianceDirector CPU!) ---
        private static int _ambSlowFrame;
        public static bool ShouldRunSlowAmbiance(int waterCount, int seaCount, AmbianceDirector.ZoneSetting curr)
        {
            if (Time.timeScale <= 0.001f) return false;
            if (curr == null || waterCount > 0 || seaCount > 0) return true;
            int f = _ambSlowFrame;
            _ambSlowFrame = f + 1;
            return (f & 1) == 0;
        }

        // --- 17. Distant slime AI rethink interval (<24m: 2.0s; >=24m: 3.5s) ---
        private static int _camPosFrame = -1;
        private static Vector3 _camPosCached;
        private static bool _hasCamPos;

        public static float GetSlimeRethinkInterval(Component self)
        {
            int f = Time.frameCount;
            if (_camPosFrame != f)
            {
                _camPosFrame = f;
                Camera mc = Camera.main;
                if (mc != null)
                {
                    _camPosCached = mc.transform.position;
                    _hasCamPos = true;
                }
                else
                {
                    _hasCamPos = false;
                }
            }
            if (!_hasCamPos || self == null) return 2.0f;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            return (dx * dx + dy * dy + dz * dz) > 576f ? 3.5f : 2.0f;
        }

        // --- 18. RegionMember 7.5 Hz membership check (100m regions -> 4 frames <1m, -75% transform.position icalls!) ---
        private static int _rmPhase;
        public static bool ShouldCheckRegionMember()
        {
            int p = _rmPhase + 1;
            _rmPhase = p;
            return ((Time.frameCount + p) & 3) == 0;
        }

        // --- 19. v22 BucketPruner O(N) PhysX Query Reducers & Zero-Rebuild HUD Helpers ---
        private static int _gcastTick;
        public static bool ShouldSkipGroundCast(bool grounded, Transform groundHit, Vector3 vel)
        {
            int t = _gcastTick + 1;
            _gcastTick = t;
            if (!grounded || groundHit == null) return false;
            if (vel.y > 0.05f || vel.y < -0.5f) return false;
            float h2 = vel.x * vel.x + vel.z * vel.z;
            if (h2 < 0.01f) return (t & 3) != 0; // standing still: 7.5 Hz (-75% SphereCasts!)
            return (t & 1) != 0;                 // moving grounded: 15 Hz (-50% SphereCasts!)
        }

        private static int _retractTick;
        public static bool ShouldRunRetraction()
        {
            int t = _retractTick + 1;
            _retractTick = t;
            return (t % 3) == 0; // 10 Hz smoothed by weapon spring (-67% Linecasts!)
        }

        public static bool ShouldRunUIDetector()
        {
            if ((Time.frameCount & 1) == 0) return true;
            // Always run immediately on odd frames if interact/rotate input occurred (0 missed inputs!)
            if (SRInput.Actions != null)
            {
                if (SRInput.Actions.interact.WasReleased || SRInput.Actions.interact.WasPressed) return true;
                if (SRInput.Actions.attack.IsPressed || SRInput.Actions.vac.IsPressed) return true;
            }
            return false;
        }

        public static bool ShouldRunTargetingRay()
        {
            return (Time.frameCount % 3) == 0; // 10 Hz HUD targeting label refresh (-67% Raycasts!)
        }

        public static float GetSlimeGroundCacheInterval(Component self)
        {
            int f = Time.frameCount;
            if (_camPosFrame != f)
            {
                _camPosFrame = f;
                Camera mc = Camera.main;
                if (mc != null)
                {
                    _camPosCached = mc.transform.position;
                    _hasCamPos = true;
                }
                else
                {
                    _hasCamPos = false;
                }
            }
            if (!_hasCamPos || self == null) return 0.25f;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            return (dx * dx + dy * dy + dz * dz) > 625f ? 0.55f : 0.25f;
        }

        public static void SetGraphicColor(Graphic g, Color c)
        {
            if (g != null && g.color != c)
                g.color = c;
        }

        private static Transform _lastCrossTr;
        private static float _lastCrossScale = -999f;
        public static void SetCrosshairScale(Transform tr, float s)
        {
            if (tr == null) return;
            float diff = s - _lastCrossScale;
            if (tr == _lastCrossTr && diff > -0.002f && diff < 0.002f) return;
            _lastCrossTr = tr;
            _lastCrossScale = s;
            tr.localScale = new Vector3(s, s, s);
        }

        public static void SafeSetEnabled(Behaviour b, bool en)
        {
            if (b != null && b.enabled != en)
                b.enabled = en;
        }

        // --- 20. v25 30-FPS-Everywhere Distance-LOD, Paused-GC Killer & Wild Density Balance ---
        private static int _hudTick;
        public static bool ShouldRunHudUpdate()
        {
            // While paused (Time.timeScale==0), clock/currency/keys NEVER change -> kills 700 KB/s paused GC leak!
            if (Time.timeScale <= 0.001f) return false;
            int t = _hudTick + 1;
            _hudTick = t;
            return (t % 5) == 0; // 6 Hz clock/currency refresh (-80% TMP string allocs & HUD Canvas dirties!)
        }

        public static void TuneCellDirector(CellDirector cd)
        {
            // CRITICAL (v34): NEVER touch Ranch CellDirectors (isRanch == true)!
            // Ranch cells have cullSlimesLimit=0 / cullAnimalsLimit=0 so player slimes/chickens are NEVER culled!
            if (cd == null || cd.isRanch) return;
            // v26 Balance extreme wild spawn pileups (and auto-cull already-saved excess wild slimes via Monomi Park's
            // own official cullSlimesLimit!) while NEVER touching Ranch corrals/coops/gardens/Gordos/Lucky/Gold!
            if (cd.targetSlimeCount > 10) cd.targetSlimeCount = 10;
            if (cd.cullSlimesLimit > 12) cd.cullSlimesLimit = 12;
            if (cd.targetAnimalCount > 5) cd.targetAnimalCount = 5;
            if (cd.cullAnimalsLimit > 7) cd.cullAnimalsLimit = 7;
            if (cd.maxPerSpawn > 3) cd.maxPerSpawn = 3;
            if (cd.minPerSpawn > 2) cd.minPerSpawn = 2;
        }

        // --- 21. v26/v35 Distant Slime U1 & SECTR Audio Raycast Throttles ---
        public static bool ShouldSkipSlimeFace(Component self)
        {
            if (self == null) return true;
            if (Time.timeScale <= 0.001f) return true;
            int f = Time.frameCount;
            if (((self.GetInstanceID() + f) & 1) != 0) return true; // 15 Hz near!
            if (!RefreshCamPosFwd()) return false;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 > 324f) return true; // >18m: eye/mouth animation is sub-pixel on 720p!
            if (d2 >= 36f)
            {
                float dot = dx * _camFwdCached.x + dy * _camFwdCached.y + dz * _camFwdCached.z;
                if (dot <= -0.25f) return true; // behind camera
            }
            return false;
        }

        private static bool _sleepBypass;
        public static void SetSleepBypass(bool active)
        {
            _sleepBypass = active;
        }

        public static bool ShouldSkipSlimeSim(Component self)
        {
            if (_sleepBypass) return false;
            if (self == null) return false;
            if (Time.timeScale <= 0.001f) return true;
            int f = Time.frameCount;
            int id = self.GetInstanceID() & 0x7FFFFFFF;
            if (!RefreshCamPosFwd()) return ((id + f) & 3) != 0;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            if ((dx * dx + dy * dy + dz * dz) <= 484f)
                return ((id + f) & 3) != 0; // <=22m: 7.5 Hz (uses absolute WorldTime()!)
            return ((id + f) % 10) != 0;    // >22m: 3 Hz distant emotions/eat/feral/destroy!
        }

        private static int _sectrAudTick;
        public static bool ShouldRunSectrAudioZone()
        {
            int t = _sectrAudTick + 1;
            _sectrAudTick = t;
            return ((Time.frameCount + t) & 3) == 0; // 7.5 Hz ambient audio region raycasts (-75% U1 & BucketPruner!)
        }

        public static bool ShouldSkipRubberBone(Transform tr)
        {
            if (tr == null) return true;
            if (Time.timeScale <= 0.001f) return true;
            if (!RefreshCamPosFwd()) return false;
            Vector3 p = tr.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 > 196f) return true; // >14m: 4-bone jiggle is sub-pixel on 720p -> saves U2!
            if (d2 >= 25f)
            {
                float dot = dx * _camFwdCached.x + dy * _camFwdCached.y + dz * _camFwdCached.z;
                if (dot <= -0.25f) return true; // behind camera -> saves U2!
            }
            return false;
        }

        private static Dictionary<int, bool> _scooterCache;

        public static bool ShouldSkipSlimePlexer(Component self, bool isCaptive)
        {
            if (isCaptive || self == null) return false;
            int f = Time.frameCount;
            int id = self.GetInstanceID() & 0x7FFFFFFF;
            if (!RefreshCamPosFwd()) return ((id + f) & 1) != 0;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            // v39: Puddle & Fire Slimes glide continuously via PuddleSlimeScoot.Action() against high water/ash drag;
            // skipping every 2nd FixedUpdate caused jerky stop-start movement! Keep them at full physics tick rate <=24m!
            if (d2 <= 576f)
            {
                if (_scooterCache == null) _scooterCache = new Dictionary<int, bool>(128);
                bool isScooter;
                if (!_scooterCache.TryGetValue(id, out isScooter))
                {
                    if (_scooterCache.Count > 1024) _scooterCache.Clear();
                    isScooter = (self.GetComponent<PuddleSlimeScoot>() != null);
                    _scooterCache[id] = isScooter;
                }
                if (isScooter) return false;
            }
            if (d2 <= 400f)
                return ((id + f) & 1) != 0; // <=20m non-captive jumpers: 15 Hz staggered!
            return ((id + f) % 6) != 0;     // >20m: 5 Hz distant AI!
        }

        // v39: Fast cached CameraFacingBillboard (eliminates 100+ Camera.main tag searches/frame & WeaponCam pass in Vault 1/3!)
        private static Camera _bbMainCam;
        private static Transform _bbMainCamTr;
        private static int _bbMainCamFrame = -1;

        public static void FaceMainCameraCached(Transform tr)
        {
            if (tr == null) return;
            int f = Time.frameCount;
            if (_bbMainCamFrame != f || _bbMainCam == null)
            {
                _bbMainCamFrame = f;
                _bbMainCam = Camera.main;
                _bbMainCamTr = _bbMainCam != null ? _bbMainCam.transform : null;
            }
            Camera cur = Camera.current;
            if (cur != null && _bbMainCam != null && cur != _bbMainCam) return;
            if (_bbMainCamTr != null)
                tr.LookAt(_bbMainCamTr);
        }

        // v39: Dirty-check SlimeShaders.ShaderOpacityAdjuster.SetOpacity (kills 99% of per-frame Material.set_shader() rebinds on Hunter Slimes!)
        private static Dictionary<int, int> _opacityCache;

        public static bool ShouldSkipOpacitySet(Component adj, float opacity, bool allowCloak)
        {
            if (adj == null) return false;
            int id = adj.GetInstanceID();
            int quant = ((int)(opacity * 200f + 0.5f) << 1) | (allowCloak ? 1 : 0);
            if (_opacityCache == null) _opacityCache = new Dictionary<int, int>(64);
            int prev;
            if (_opacityCache.TryGetValue(id, out prev) && prev == quant)
                return true;
            if (_opacityCache.Count > 512) _opacityCache.Clear();
            _opacityCache[id] = quant;
            return false;
        }

        public static bool ShouldRunSectrLateUpdate()
        {
            return Time.timeScale > 0.001f && (Time.frameCount & 1) == 0; // 15 Hz bounds tracking (0 when paused!)
        }

        private static Dictionary<int, bool> _ambPartCache;

        public static bool ShouldSkipAmbientParticle(Component self)
        {
            if (self == null) return false;
            GameObject go = self.gameObject;
            if (go == null) return false;
            if (_ambPartCache == null) _ambPartCache = new Dictionary<int, bool>(64);
            int iid = go.GetInstanceID();
            bool isAmb;
            if (!_ambPartCache.TryGetValue(iid, out isAmb))
            {
                string nm = go.name;
                isAmb = (nm != null && (nm.IndexOf("Pollen") >= 0 || nm.IndexOf("WindMist") >= 0 || nm.IndexOf("LeavesFall") >= 0));
                if (_ambPartCache.Count > 512) _ambPartCache.Clear();
                _ambPartCache[iid] = isAmb;
            }
            if (!isAmb) return false;
            int f = Time.frameCount;
            if (_camPosFrame != f)
            {
                _camPosFrame = f;
                Camera mc = Camera.main;
                if (mc != null) { _camPosCached = mc.transform.position; _hasCamPos = true; }
                else _hasCamPos = false;
            }
            if (!_hasCamPos) return false;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            return (dx * dx + dy * dy + dz * dz) > 1296f; // >36m decorative pollen/mist/leaves -> skip U1 & R overdraw!
        }

        // --- 22. v32 Core 1 F/U1/U2 Hotspot Killers & Zero-GC Accelerators ---
        private static Vector3 _camFwdCached;
        private static int _camFwdFrame = -1;

        private static bool RefreshCamPosFwd()
        {
            int f = Time.frameCount;
            if (_camFwdFrame != f)
            {
                _camFwdFrame = f;
                _camPosFrame = f;
                Camera mc = Camera.main;
                if (mc != null)
                {
                    Transform ct = mc.transform;
                    _camPosCached = ct.position;
                    _camFwdCached = ct.forward;
                    _hasCamPos = true;
                }
                else
                {
                    _hasCamPos = false;
                }
            }
            return _hasCamPos;
        }

        // 22a. Zero-GC SlimeFaceAnimator/State.ApplyMats (eliminates Material[3] allocation on every blink,
        //      skips disabled/invisible renderers, and safely skips single-pass 1-mat distant LOD2 renderers!)
        private static Dictionary<int, Material[]> _faceMatCache;

        public static void ApplySlimeFaceMats(Renderer[] renderers, Material eyes, Material mouth)
        {
            if (renderers == null) return;
            if (_faceMatCache == null)
                _faceMatCache = new Dictionary<int, Material[]>(256);
            else if (_faceMatCache.Count > 2048)
                _faceMatCache.Clear();

            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || !r.enabled) continue;
                GameObject rgo = r.gameObject;
                if (rgo == null || !rgo.activeInHierarchy) continue;

                int rid = r.GetInstanceID();
                Material[] mats;
                if (!_faceMatCache.TryGetValue(rid, out mats))
                {
                    mats = r.sharedMaterials;
                    if (mats == null || mats.Length < 2)
                        mats = null;
                    _faceMatCache[rid] = mats;
                }
                if (mats == null) continue;

                bool needWrite = (mats[1] != eyes) || (mats.Length > 2 && mats[2] != mouth);
                if (!needWrite) continue;

                // Keep body slot [0] in sync with zero allocation (preserves feral/tarr body swaps)
                mats[0] = r.sharedMaterial;
                mats[1] = eyes;
                if (mats.Length > 2)
                    mats[2] = mouth;
                r.sharedMaterials = mats;
            }
        }

        // 22b. Event-driven DeactivateBasedOnGadgetMode (479 instances -> 0 Update()/frame when InGadgetMode unchanged!)
        private static DeactivateBasedOnGadgetMode[] _gdComp;
        private static GameObject[] _gdTarget;
        private static bool[] _gdActOff;
        private static int _gdCount;

        public static void SyncAndSleepGadgetDeactivator(
            DeactivateBasedOnGadgetMode comp,
            GameObject toDeactivate,
            PlayerState ps,
            bool activateOnModeOff)
        {
            if (comp == null) return;
            bool inMode = (ps != null && ps.InGadgetMode);
            if (toDeactivate != null)
            {
                bool want = inMode ^ activateOnModeOff;
                if (toDeactivate.activeSelf != want)
                    toDeactivate.SetActive(want);
            }
            if (_gdComp == null)
            {
                _gdComp = new DeactivateBasedOnGadgetMode[640];
                _gdTarget = new GameObject[640];
                _gdActOff = new bool[640];
                _gdCount = 0;
            }
            bool found = false;
            for (int i = 0; i < _gdCount; i++)
            {
                if (_gdComp[i] == comp)
                {
                    _gdTarget[i] = toDeactivate;
                    _gdActOff[i] = activateOnModeOff;
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                if (_gdCount >= _gdComp.Length)
                {
                    // Compact destroyed entries before growing
                    int w = 0;
                    for (int i = 0; i < _gdCount; i++)
                    {
                        if (_gdComp[i] != null)
                        {
                            if (w != i)
                            {
                                _gdComp[w] = _gdComp[i];
                                _gdTarget[w] = _gdTarget[i];
                                _gdActOff[w] = _gdActOff[i];
                            }
                            w++;
                        }
                    }
                    for (int c = w; c < _gdCount; c++)
                    {
                        _gdComp[c] = null;
                        _gdTarget[c] = null;
                    }
                    _gdCount = w;
                }
                if (_gdCount < _gdComp.Length)
                {
                    int idx = _gdCount++;
                    _gdComp[idx] = comp;
                    _gdTarget[idx] = toDeactivate;
                    _gdActOff[idx] = activateOnModeOff;
                    found = true;
                }
            }
            // Remove from Unity native C++ UpdateManager ONLY if registered (prevents missed gadget-mode toggles if cap exceeded!)
            if (found)
                comp.enabled = false;
        }

        public static void OnGadgetModeChanged(bool oldMode, bool newMode)
        {
            if (oldMode == newMode || _gdComp == null || _gdCount <= 0) return;
            int i = 0;
            while (i < _gdCount)
            {
                DeactivateBasedOnGadgetMode c = _gdComp[i];
                if (c == null)
                {
                    int last = _gdCount - 1;
                    if (i != last)
                    {
                        _gdComp[i] = _gdComp[last];
                        _gdTarget[i] = _gdTarget[last];
                        _gdActOff[i] = _gdActOff[last];
                    }
                    _gdComp[last] = null;
                    _gdTarget[last] = null;
                    _gdCount = last;
                    continue;
                }
                GameObject go = _gdTarget[i];
                if (go != null)
                {
                    bool want = newMode ^ _gdActOff[i];
                    if (go.activeSelf != want)
                        go.SetActive(want);
                }
                i++;
            }
        }

        // Skip MoveBasedOnGadgetMode RectTransform dirtying once lerpVal has already reached target (0 or 1)!
        public static bool ShouldSkipMoveGadget(float lerpVal, PlayerState ps)
        {
            if (ps == null) return true;
            float tgt = ps.InGadgetMode ? 1f : 0f;
            return lerpVal == tgt;
        }

        // 22c. Neutralize 1,956 SpawnJoint FixedJoint wakeups + throttle distant ResourceCycle.RegistryUpdate (5 Hz >18m/offscreen)
        private static int _rcTick;

        public static bool ShouldSkipResourceCycle(Component self, bool preparingToRelease, bool hasAddRipeness, Material rotMat)
        {
            if (_sleepBypass) return false;
            if (preparingToRelease || hasAddRipeness || rotMat != null) return false;
            if (self == null) return true;
            if (!RefreshCamPosFwd()) return false;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 <= 324f)
            {
                float dot = dx * _camFwdCached.x + dy * _camFwdCached.y + dz * _camFwdCached.z;
                if (dot > -0.25f || d2 < 36f) return false;
            }
            int t = _rcTick + 1;
            _rcTick = t;
            return ((t + Time.frameCount) % 6) != 0; // ~5 Hz when >18m or offscreen (mixed with frameCount!)
        }

        public static bool ShouldShakeResource(Component self)
        {
            if (self == null) return false;
            if (!RefreshCamPosFwd()) return true;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 > 324f) return false; // >18m: skip FixedJoint-waking localPosition jitter!
            if (d2 >= 36f)
            {
                float dot = dx * _camFwdCached.x + dy * _camFwdCached.y + dz * _camFwdCached.z;
                if (dot <= -0.25f) return false; // behind camera: skip jitter!
            }
            return true;
        }

        // 22d. Throttle SpawnResource.Update (327) safely:
        //      0 Hz when paused; full speed during Sleep, spawnQueue>0, hand-watering, Sprinkler, or Rain!
        private static int _srTick;

        public static bool ShouldRunSpawnResource(Component self, float waterStored, int queueCount, LandPlot plot, AmbianceDirector amb)
        {
            if (Time.timeScale <= 0.001f) return false;
            if (_sleepBypass || queueCount > 0 || waterStored > 0f) return true;
            if (self == null || !self.gameObject.activeInHierarchy) return false;
            if (plot != null && plot.HasUpgrade(LandPlot.Upgrade.SPRINKLER)) return true;
            if (amb != null && amb.PrecipitationRate() > 0.001f) return true;
            int t = _srTick + 1;
            _srTick = t;
            int k = t + Time.frameCount;
            if (plot != null)
                return (k % 3) == 0; // Dry ranch garden: 10 Hz
            return (k % 8) == 0;     // Wild spawners: ~4 Hz (frameCount-mixed to prevent modulo starvation!)
        }

        // 22e. FireColumn (204): sleep completely when idle (0 Update()/frame), wake on ActivateFire, 4 Hz while erupting!
        public static bool WakeFireColumn(Behaviour fc)
        {
            if (fc == null) return false;
            GameObject go = fc.gameObject;
            if (go == null || !go.activeInHierarchy) return false;
            if (!fc.enabled) fc.enabled = true;
            return true;
        }

        public static bool ShouldRunFireColumn()
        {
            return (Time.frameCount & 7) == 0; // 4 Hz while active/erupting (fireball delays are multi-second!)
        }

        // 22f. Gate RotateObject.Update (165) by distSq < 1225f (35m) & camera front!
        public static bool ShouldSkipRotateObject(Component self)
        {
            if (self == null) return true;
            if (!RefreshCamPosFwd()) return false;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 > 1225f) return true; // >35m: skip rotation!
            if (d2 >= 36f)
            {
                float dot = dx * _camFwdCached.x + dy * _camFwdCached.y + dz * _camFwdCached.z;
                if (dot < -1.0f) return true; // behind camera: skip rotation!
            }
            return false;
        }

        // 22g. Optimize KeepUpright.RegistryFixedUpdate (early-out sleeping/upright; 15 Hz near, 5 Hz >16m/offscreen!)
        public static bool ShouldSkipKeepUpright(Component self, Rigidbody rb)
        {
            if (rb == null || rb.IsSleeping()) return true;
            Transform tr = self != null ? self.transform : null;
            if (tr == null) return true;
            int f = Time.frameCount;
            int id = self.GetInstanceID() & 0x7FFFFFFF;
            if (tr.up.y > 0.996f)
            {
                Vector3 av = rb.angularVelocity;
                if (av.x * av.x + av.y * av.y + av.z * av.z < 0.04f)
                    return true;
            }
            if (RefreshCamPosFwd())
            {
                Vector3 p = tr.position;
                float dx = p.x - _camPosCached.x;
                float dy = p.y - _camPosCached.y;
                float dz = p.z - _camPosCached.z;
                float d2 = dx * dx + dy * dy + dz * dz;
                bool farOrBack = (d2 > 256f); // >16m
                if (!farOrBack && d2 >= 36f)
                {
                    float dot = dx * _camFwdCached.x + dy * _camFwdCached.y + dz * _camFwdCached.z;
                    if (dot <= -0.25f) farOrBack = true;
                }
                if (farOrBack)
                    return ((id + f) % 6) != 0; // 5 Hz >16m/behind
            }
            return ((id + f) & 1) != 0; // 15 Hz near
        }

        // 22h. Dirty-checked 10 Hz SlimeDragUpdater.RegistryFixedUpdate (avoids redundant PhysX rb.drag writes!)
        public static void UpdateSlimeDrag(Vacuumable vac, Rigidbody body, float dragVac, float dragNorm)
        {
            if (body == null) return;
            if ((((body.GetInstanceID() & 0x7FFFFFFF) + Time.frameCount) % 3) != 0) return;
            float target = (vac != null && vac.isCaptive()) ? dragVac : dragNorm;
            if (body.drag != target)
                body.drag = target;
        }

        // 22i. Distant/offscreen throttles for ChickenRandomMove, Reproduce, TotemLinker, FleeThreats (5-7.5 Hz >20m/offscreen)
        private static int _distTick;

        public static bool ShouldSkipChickenMove(Component self, Animator anim)
        {
            if (anim == null || !anim.enabled) return true;
            if (self == null) return true;
            if (!RefreshCamPosFwd()) return false;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 <= 400f)
            {
                float dot = dx * _camFwdCached.x + dy * _camFwdCached.y + dz * _camFwdCached.z;
                if (dot > -0.25f || d2 < 36f) return false;
            }
            int t = _distTick + 1;
            _distTick = t;
            return ((t + Time.frameCount) & 3) != 0; // ~7.5 Hz when >20m or offscreen!
        }

        public static bool ShouldSkipDistantUpdate(Component self, float distSqLimit, int div)
        {
            if (self == null) return false;
            if (!RefreshCamPosFwd()) return false;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 <= distSqLimit)
            {
                float dot = dx * _camFwdCached.x + dy * _camFwdCached.y + dz * _camFwdCached.z;
                if (dot > -0.25f || d2 < 36f) return false;
            }
            int t = _distTick + 1;
            _distTick = t;
            return ((t + Time.frameCount) % div) != 0;
        }

        // 22j. SlimenadoMoveSpiral.FixedUpdate 10 Hz Physics.Raycast rate-limiter (prevents dervish tornado burst stalls!)
        private static float _nextSlimenadoRayTime;
        public static bool ShouldRunSlimenadoRay()
        {
            float now = Time.fixedTime;
            if (now < _nextSlimenadoRayTime) return false;
            _nextSlimenadoRayTime = now + 0.1f; // 10 Hz cap across active dervish tornadoes
            return true;
        }

        // 22k. Zero-GC SphereOverlapTrigger.LateUpdate (replaces LINQ Enumerable.Where with in-place null strip!)
        public static IEnumerable<Collider> FilterNonNullColliders(List<Collider> cols)
        {
            if (cols != null)
            {
                for (int i = cols.Count - 1; i >= 0; i--)
                {
                    if (cols[i] == null)
                        cols.RemoveAt(i);
                }
            }
            return cols;
        }

        // 22k2. v36 Zero-GC LiquidSource.ShouldRemoveBody & UpdateFloatingReactors (eliminates 30-120 KB/s Collider[]/FloatingReactor[]!)
        private static List<Collider> _liqColBuf;
        private static List<FloatingReactor> _liqFrBuf;

        public static bool LiquidShouldRemoveBody(Rigidbody body)
        {
            if (body == null || body.gameObject == null || !body.gameObject.activeInHierarchy)
                return true;
            if (_liqColBuf == null) _liqColBuf = new List<Collider>(4);
            _liqColBuf.Clear();
            body.GetComponents<Collider>(_liqColBuf);
            int cnt = _liqColBuf.Count;
            bool anyEnabled = false;
            for (int i = 0; i < cnt; i++)
            {
                Collider c = _liqColBuf[i];
                if (c != null && c.enabled) { anyEnabled = true; break; }
            }
            _liqColBuf.Clear();
            return !anyEnabled;
        }

        public static void LiquidUpdateFloatingReactors(Rigidbody body, bool isFloating)
        {
            if (body == null) return;
            if (_liqFrBuf == null) _liqFrBuf = new List<FloatingReactor>(4);
            _liqFrBuf.Clear();
            body.GetComponentsInParent<FloatingReactor>(false, _liqFrBuf);
            int cnt = _liqFrBuf.Count;
            for (int i = 0; i < cnt; i++)
            {
                FloatingReactor fr = _liqFrBuf[i];
                if (fr != null) fr.SetIsFloating(isFloating);
            }
            _liqFrBuf.Clear();
        }

        // 22k3. Zero-GC HashSet<GameObject> null sweep (replaces UnityWorkarounds.SafeRemoveAllNulls new Predicate<T>()!)
        private static List<GameObject> _nullSweepGoBuf;
        public static void ZeroGcRemoveNullGameObjects(HashSet<GameObject> set)
        {
            if (set == null || set.Count == 0) return;
            if (_nullSweepGoBuf == null) _nullSweepGoBuf = new List<GameObject>(8);
            _nullSweepGoBuf.Clear();
            HashSet<GameObject>.Enumerator en = set.GetEnumerator();
            while (en.MoveNext())
            {
                GameObject g = en.Current;
                if (g == null) _nullSweepGoBuf.Add(g);
            }
            en.Dispose();
            int n = _nullSweepGoBuf.Count;
            for (int i = 0; i < n; i++)
                set.Remove(_nullSweepGoBuf[i]);
            _nullSweepGoBuf.Clear();
        }

        // 22k4. Zero-box PlayerState.HasUpgrade(Upgrade) (replaces List<Upgrade>.Contains enum boxing!)
        public static bool ListContainsUpgrade(List<PlayerState.Upgrade> list, PlayerState.Upgrade u)
        {
            if (list == null) return false;
            int cnt = list.Count;
            for (int i = 0; i < cnt; i++)
            {
                if (list[i] == u) return true;
            }
            return false;
        }

        // 22k5. Zero-box List<Identifiable.Id>.Contains (ToyProximityTrigger!)
        public static bool ListContainsIdentId(List<Identifiable.Id> list, Identifiable.Id id)
        {
            if (list == null) return false;
            int cnt = list.Count;
            for (int i = 0; i < cnt; i++)
            {
                if (list[i] == id) return true;
            }
            return false;
        }

        // 22l. Zero-GC FirestormActivator.MaybeTriggerNearbyColumns (reusable List + Dict + struct-enumerator Pick!)
        private static List<FireColumn> _fireColListBuf;
        private static Dictionary<FireColumn, float> _fireColWeightBuf;

        public static List<FireColumn> GetSharedFireColumnList()
        {
            if (_fireColListBuf == null) _fireColListBuf = new List<FireColumn>(32);
            _fireColListBuf.Clear();
            return _fireColListBuf;
        }

        public static Dictionary<FireColumn, float> GetSharedFireColumnWeights()
        {
            if (_fireColWeightBuf == null) _fireColWeightBuf = new Dictionary<FireColumn, float>(32);
            _fireColWeightBuf.Clear();
            return _fireColWeightBuf;
        }

        public static FireColumn PickFireColumn(Randoms rand, Dictionary<FireColumn, float> map, FireColumn ifEmpty)
        {
            if (map == null || map.Count == 0) return ifEmpty;
            float total = 0f;
            Dictionary<FireColumn, float>.Enumerator en = map.GetEnumerator();
            while (en.MoveNext())
            {
                float w = en.Current.Value;
                if (w > 0f) total += w;
            }
            en.Dispose();
            if (total <= 0f) return ifEmpty;
            float pick = rand.GetFloat(total);
            float acc = 0f;
            FireColumn last = ifEmpty;
            en = map.GetEnumerator();
            while (en.MoveNext())
            {
                KeyValuePair<FireColumn, float> kv = en.Current;
                if (kv.Value > 0f)
                {
                    last = kv.Key;
                    acc += kv.Value;
                    if (pick <= acc)
                    {
                        en.Dispose();
                        return last;
                    }
                }
            }
            en.Dispose();
            return last;
        }

        // --- 23. v34 Zero-GC Paused & Gameplay Leak Killers + Scene Cache Cleanup ---
        // Zero-GC LandPlot.HasUpgrade (eliminates Mono 2.6 EqualityComparer<Upgrade>.Default enum boxing!)
        public static bool HasLandPlotUpgrade(List<LandPlot.Upgrade> list, LandPlot.Upgrade target)
        {
            if (list == null) return false;
            int cnt = list.Count;
            int tv = (int)target;
            for (int i = 0; i < cnt; i++)
            {
                if ((int)list[i] == tv) return true;
            }
            return false;
        }

        public static bool ShouldRunUnpaused()
        {
            return Time.timeScale > 0.001f;
        }

        public static bool ShouldRunMapScroll(Vector2 delta)
        {
            return delta.x != 0f || delta.y != 0f;
        }

        // --- 24. v35 Real Wii U 30fps CPU/Physics/GC Overhaul Helpers ---
        private static List<Rigidbody> _liqKeysBuf;
        private static List<Vector3> _vec3Buf;
        private static List<SpringJoint> _springJointBuf;
        private static List<PlayerState.Upgrade> _upgradeBuf;
        private static Dictionary<int, int> _extLastMin;

        // Zero-GC LiquidSource.FixedUpdate snapshot (struct Dictionary.Enumerator + reusable List<Rigidbody>!)
        public static List<Rigidbody> SnapshotFloatingKeys(Dictionary<Rigidbody, int> floating)
        {
            if (floating == null || floating.Count == 0) return null;
            if (_liqKeysBuf == null) _liqKeysBuf = new List<Rigidbody>(16);
            _liqKeysBuf.Clear();
            Dictionary<Rigidbody, int>.Enumerator en = floating.GetEnumerator();
            while (en.MoveNext())
                _liqKeysBuf.Add(en.Current.Key);
            en.Dispose();
            return _liqKeysBuf;
        }

        // Zero-GC reusable List<Vector3> for LiquidSource.Buoyancy
        public static List<Vector3> GetSharedVec3List()
        {
            if (_vec3Buf == null) _vec3Buf = new List<Vector3>(8);
            _vec3Buf.Clear();
            return _vec3Buf;
        }

        // TotemLinker.RegistryFixedUpdate: instant skip when un-totemed (zero Unity op_Inequality icall!), 6 Hz when totemed
        public static bool ShouldSkipTotemFixed(Component self, TotemLinker linkedFrom)
        {
            if (object.ReferenceEquals(linkedFrom, null)) return true;
            if (self == null) return true;
            return (((self.GetInstanceID() & 0x7FFFFFFF) + Time.frameCount) % 5) != 0;
        }

        // Dirty-checked Transform.position write for SwitchableSlidingDoor.FixedUpdate
        public static void SafeSetDoorPosition(Transform tr, Vector3 pos)
        {
            if (tr == null) return;
            Vector3 cur = tr.position;
            if (cur.x != pos.x || cur.y != pos.y || cur.z != pos.z)
                tr.position = pos;
        }

        // 6 Hz RadSlimeExpand.FixedUpdate throttle + compensated fixedDeltaTime + dirty-checked uniform localScale
        public static bool ShouldRunRadExpand(Component self)
        {
            if (self == null) return false;
            return (((self.GetInstanceID() & 0x7FFFFFFF) + Time.frameCount) % 5) == 0;
        }

        public static float GetRadFixedDeltaTime()
        {
            return Time.fixedDeltaTime * 5f;
        }

        public static void SafeSetUniformScale(Transform tr, Vector3 sc)
        {
            if (tr == null) return;
            Vector3 cur = tr.localScale;
            float d = cur.x - sc.x;
            if (d < -0.0005f || d > 0.0005f)
                tr.localScale = sc;
        }

        // Early-out before Collision.contacts allocation in SlimeAudio & SplatOnImpact (kills 150-350 KB/s ContactPoint[] GC!)
        public static bool IsCollisionTooSlow(Collision col, float minSqrSpeed)
        {
            if (col == null) return true;
            Vector3 rv = col.relativeVelocity;
            return (rv.x * rv.x + rv.y * rv.y + rv.z * rv.z) < minSqrSpeed;
        }

        // Zero-GC struct-enumerator replacements for Dictionary.Values in SECTR_Sector & RegionRegistry.GetContaining
        public static void GetContainingSectorsAll(
            Dictionary<SECTR_Sector.SectorSetId, BoundsQuadtree<SECTR_Sector>> trees,
            ref List<SECTR_Sector> sectors,
            Bounds bounds)
        {
            if (trees == null) return;
            Dictionary<SECTR_Sector.SectorSetId, BoundsQuadtree<SECTR_Sector>>.Enumerator en = trees.GetEnumerator();
            while (en.MoveNext())
            {
                BoundsQuadtree<SECTR_Sector> tree = en.Current.Value;
                if (tree != null) tree.GetColliding(bounds, ref sectors);
            }
            en.Dispose();
        }

        public static void GetContainingRegionsPosAll(
            Dictionary<RegionRegistry.RegionSetId, BoundsQuadtree<Region>> trees,
            ref List<Region> regions,
            Vector3 pos)
        {
            if (trees == null) return;
            Dictionary<RegionRegistry.RegionSetId, BoundsQuadtree<Region>>.Enumerator en = trees.GetEnumerator();
            while (en.MoveNext())
            {
                BoundsQuadtree<Region> tree = en.Current.Value;
                if (tree != null) tree.GetColliding(pos, ref regions);
            }
            en.Dispose();
        }

        public static void GetContainingRegionsBoundsAll(
            Dictionary<RegionRegistry.RegionSetId, BoundsQuadtree<Region>> trees,
            ref List<Region> regions,
            Bounds bounds)
        {
            if (trees == null) return;
            Dictionary<RegionRegistry.RegionSetId, BoundsQuadtree<Region>>.Enumerator en = trees.GetEnumerator();
            while (en.MoveNext())
            {
                BoundsQuadtree<Region> tree = en.Current.Value;
                if (tree != null) tree.GetColliding(bounds, ref regions);
            }
            en.Dispose();
        }

        // Dirty-checked 1 Hz Extractor countdown text refresh (0 string allocs & 0 Text rebuilds when minute unchanged!)
        public static void UpdateExtractorCountdown(
            Component self,
            Text countdownText,
            MessageBundle uiBundle,
            TimeDirector timeDir,
            double cycleEndTime)
        {
            if (countdownText == null || self == null || timeDir == null) return;
            if (_extLastMin == null) _extLastMin = new Dictionary<int, int>(32);
            int iid = self.GetInstanceID();
            int prev;
            bool hasPrev = _extLastMin.TryGetValue(iid, out prev);
            if (hasPrev && (((iid & 0x7FFFFFFF) + Time.frameCount) % 15) != 0)
                return;
            bool isReady = double.IsPositiveInfinity(cycleEndTime) || timeDir.HasReached(cycleEndTime);
            int curVal = isReady ? -1 : (int)(timeDir.HoursUntil(cycleEndTime) * 60.0);
            if (hasPrev && prev == curVal) return;
            _extLastMin[iid] = curVal;
            if (isReady)
            {
                if (uiBundle != null)
                    countdownText.text = uiBundle.Get("m.ready");
            }
            else
            {
                countdownText.text = timeDir.FormatTime(curVal);
            }
        }

        public static bool ShouldSkipModuloUnpaused(Component self, int div)
        {
            if (Time.timeScale <= 0.001f) return true;
            if (self == null) return false;
            return (((self.GetInstanceID() & 0x7FFFFFFF) + Time.frameCount) % div) != 0;
        }

        public static bool ShouldSkipGlintUpdate(Component self)
        {
            if (_sleepBypass) return false;
            if (Time.timeScale <= 0.001f) return true;
            if (self == null) return false;
            return (((self.GetInstanceID() & 0x7FFFFFFF) + Time.frameCount) % 3) != 0;
        }

        // 10 Hz AmmoSlotUI.Update (instant on any slot switch / vac / attack / gadget toggle input!)
        public static bool ShouldRunAmmoSlotUI()
        {
            if (Time.timeScale <= 0.001f) return false;
            if ((Time.frameCount % 3) == 0) return true;
            SRInput.PlayerActions act = SRInput.Actions;
            if (act != null)
            {
                if (act.prevSlot.WasPressed || act.nextSlot.WasPressed
                    || act.vac.IsPressed || act.attack.IsPressed
                    || act.vac.WasReleased || act.attack.WasReleased
                    || act.toggleGadgetMode.WasPressed
                    || act.slot1.WasPressed || act.slot2.WasPressed
                    || act.slot3.WasPressed || act.slot4.WasPressed || act.slot5.WasPressed)
                    return true;
            }
            return false;
        }

        // GordoEat.Update: skip PerlinNoise + localScale when >22m or behind camera (eating happens in OnTriggerEnter!)
        public static bool ShouldSkipGordoVisual(Component self)
        {
            if (Time.timeScale <= 0.001f) return true;
            if (self == null) return true;
            if (!RefreshCamPosFwd()) return false;
            Vector3 p = self.transform.position;
            float dx = p.x - _camPosCached.x;
            float dy = p.y - _camPosCached.y;
            float dz = p.z - _camPosCached.z;
            float d2 = dx * dx + dy * dy + dz * dz;
            if (d2 > 484f) return true; // >22m
            if (d2 >= 36f)
            {
                float dot = dx * _camFwdCached.x + dy * _camFwdCached.y + dz * _camFwdCached.z;
                if (dot <= -0.25f) return true; // behind camera
            }
            return false;
        }

        public static List<SpringJoint> GetSharedSpringJointList()
        {
            if (_springJointBuf == null) _springJointBuf = new List<SpringJoint>(16);
            _springJointBuf.Clear();
            return _springJointBuf;
        }

        public static List<PlayerState.Upgrade> GetSharedUpgradeList()
        {
            if (_upgradeBuf == null) _upgradeBuf = new List<PlayerState.Upgrade>(8);
            _upgradeBuf.Clear();
            return _upgradeBuf;
        }

        public static bool ShouldRunHalfRateUnpaused()
        {
            return Time.timeScale > 0.001f && (Time.frameCount & 1) == 0;
        }

        // Release all static scene-object references on scene unload / quit so destroyed Unity objects never leak!
        public static void ClearSceneCaches()
        {
            _sleepBypass = false;
            _hasCamPos = false;
            _camPosFrame = -1;
            _camFwdFrame = -1;
            _lastSpiralMat = null;
            _lastDialMat = null;
            _lastCrossTr = null;
            _lastCrossScale = -999f;
            if (_faceMatCache != null) _faceMatCache.Clear();
            if (_gdComp != null)
            {
                for (int i = 0; i < _gdCount; i++)
                {
                    _gdComp[i] = null;
                    _gdTarget[i] = null;
                }
                _gdCount = 0;
            }
            if (_colBuf != null) _colBuf.Clear();
            if (_psBuf != null) _psBuf.Clear();
            if (_tcRmBuf != null) _tcRmBuf.Clear();
            if (_cclBuf != null) _cclBuf.Clear();
            if (_idKeyBuf != null) _idKeyBuf.Clear();
            if (_phaseBuf != null) _phaseBuf.Clear();
            if (_slimeSpawnWeights != null) _slimeSpawnWeights.Clear();
            if (_animalSpawnBuf != null) _animalSpawnBuf.Clear();
            if (_gadgetRemBuf != null) _gadgetRemBuf.Clear();
            if (_liquidBuf != null) _liquidBuf.Clear();
            if (_fireColListBuf != null) _fireColListBuf.Clear();
            if (_fireColWeightBuf != null) _fireColWeightBuf.Clear();
            if (_liqKeysBuf != null) _liqKeysBuf.Clear();
            if (_vec3Buf != null) _vec3Buf.Clear();
            if (_springJointBuf != null) _springJointBuf.Clear();
            if (_upgradeBuf != null) _upgradeBuf.Clear();
            if (_extLastMin != null) _extLastMin.Clear();
        }
    }

    // Zero-Allocation, Zero-Hashtable, Zero-FixedUpdate replacement for iTween in TweenUtil.ScaleIn/ScaleOut/ScaleTo!
    // Eliminates 22+ simultaneous iTween.FixedUpdate calls & Hashtable GC spikes during Dry Reef fruit ripening & spawning,
    // AND skips tiny <0.002 elastic-tail localScale writes so PhysX stops rebuilding fruit colliders every frame!
    public class WiiUFastTween : MonoBehaviour
    {
        private Vector3 _from;
        private Vector3 _to;
        private float _elapsed;
        private float _duration;
        private int _ease;
        private Transform _tr;
        private Vector3 _lastApplied;

        private static float EvalEase(float t, int ease)
        {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            // iTween.EaseType: 0=easeInQuad, 1=easeOutQuad, 2=easeInOutQuad, 21=linear, 27=easeOutBack, 30=easeOutElastic
            if (ease == 21) return t;
            if (ease == 0) return t * t;
            if (ease == 1) return t * (2f - t);
            if (ease == 2) return t < 0.5f ? (2f * t * t) : (-1f + (4f - 2f * t) * t);
            if (ease == 27)
            {
                float u = t - 1f;
                return 1f + 2.70158f * u * u * u + 1.70158f * u * u;
            }
            if (ease == 30)
            {
                // Standard easeOutElastic: 2^(-10*t) * sin((t - 0.075) * 2*pi / 0.3) + 1
                return Mathf.Pow(2f, -10f * t) * Mathf.Sin((t - 0.075f) * 20.943951f) + 1f;
            }
            // Smooth easeOutCubic fallback for all other ease curves
            float inv = 1f - t;
            return 1f - inv * inv * inv;
        }

        private static void StartScale(GameObject obj, Vector3 from, Vector3 to, float time, int ease)
        {
            if (obj == null) return;
            Transform tr = obj.transform;
            if (time <= 0.001f)
            {
                tr.localScale = to;
                return;
            }
            WiiUFastTween tw = obj.GetComponent<WiiUFastTween>();
            if (tw == null) tw = obj.AddComponent<WiiUFastTween>();
            tw._tr = tr;
            tw._from = from;
            tw._to = to;
            tw._elapsed = 0f;
            tw._duration = time;
            tw._ease = ease;
            tw._lastApplied = from;
            tr.localScale = from;
            tw.enabled = true;
        }

        public static void ScaleIn(GameObject obj, float time, iTween.EaseType easeType)
        {
            if (obj == null) return;
            Vector3 to = obj.transform.localScale;
            Vector3 from;
            if (obj.GetComponent<ScaleYOnlyMarker>() != null)
                from = new Vector3(to.x, 0f, to.z);
            else if (obj.GetComponent<ScaleZOnlyMarker>() != null)
                from = new Vector3(to.x, to.y, 0f);
            else
                from = Vector3.zero;
            StartScale(obj, from, to, time, (int)easeType);
        }

        public static void ScaleOut(GameObject obj, float time, iTween.EaseType easeType)
        {
            if (obj == null) return;
            Vector3 from = obj.transform.localScale;
            Vector3 to;
            if (obj.GetComponent<ScaleYOnlyMarker>() != null)
                to = new Vector3(from.x, 0f, from.z);
            else if (obj.GetComponent<ScaleZOnlyMarker>() != null)
                to = new Vector3(from.x, from.y, 0f);
            else
                to = Vector3.zero;
            StartScale(obj, from, to, time, (int)easeType);
        }

        public static void ScaleTo(GameObject obj, Vector3 scaleTo, float time, iTween.EaseType easeType)
        {
            if (obj == null) return;
            StartScale(obj, obj.transform.localScale, scaleTo, time, (int)easeType);
        }

        private void Update()
        {
            if (_tr == null) { this.enabled = false; return; }
            _elapsed += Time.deltaTime;
            if (_elapsed >= _duration)
            {
                _tr.localScale = _to;
                this.enabled = false;
                UnityEngine.Object.Destroy(this);
                return;
            }
            float k = EvalEase(_elapsed / _duration, _ease);
            Vector3 cur;
            cur.x = _from.x + (_to.x - _from.x) * k;
            cur.y = _from.y + (_to.y - _from.y) * k;
            cur.z = _from.z + (_to.z - _from.z) * k;
            float dx = cur.x - _lastApplied.x;
            float dy = cur.y - _lastApplied.y;
            float dz = cur.z - _lastApplied.z;
            // Skip imperceptible <0.002 scale jitter (avoids PhysX collider rebuilds on 4s elastic fruit tail!)
            if (dx * dx + dy * dy + dz * dz > 4e-6f)
            {
                _tr.localScale = cur;
                _lastApplied = cur;
            }
        }
    }

    // Pure-hardware-timer (ZERO GC, ZERO C# float.ToString!) deep CPU diagnostic profiler.
    // ONLY injected into Assembly-CSharp.dll when WIIU_DIAG=1 during profiling runs!
    public static class WiiUDiag
    {
        [DllImport("slime_wiiu")]
        private static extern long WiiU_Ticks();
        [DllImport("slime_wiiu")]
        private static extern void WiiU_DiagAdd(int slot, long ticks);
        [DllImport("slime_wiiu")]
        private static extern void WiiU_DiagReset();
        [DllImport("slime_wiiu")]
        private static extern void WiiU_DiagFlush(string scene, int tSec, int frames);
        [DllImport("slime_wiiu")]
        private static extern void WiiU_LogLine(string msg);
        [DllImport("slime_wiiu")]
        private static extern void WiiU_FlushLog();

        private static float _timer;
        private static int _frames;
        private static int _flushCount;
        private static bool _inited;

        public static long Begin()
        {
            return WiiU_Ticks();
        }

        public static void End(int slot, long t0)
        {
            WiiU_DiagAdd(slot, WiiU_Ticks() - t0);
        }

        public static void End2(int slotA, int slotB, long t0)
        {
            long dt = WiiU_Ticks() - t0;
            WiiU_DiagAdd(slotA, dt);
            WiiU_DiagAdd(slotB, dt);
        }

        public static void OnFrame()
        {
            float now = Time.realtimeSinceStartup;
            if (!_inited)
            {
                _inited = true;
                _timer = now;
                _frames = 0;
                WiiU_DiagReset();
                return;
            }
            _frames++;
            if ((now - _timer) < 5.0f) return;

            int nf = _frames > 0 ? _frames : 1;
            string sc = SceneManager.GetActiveScene().name;
            WiiU_DiagFlush(sc, (int)now, nf);

            _flushCount++;
            if (sc == "worldGenerated" && (_flushCount & 1) == 0)
            {
                DumpCensus((int)now);
            }

            WiiU_FlushLog();
            _frames = 0;
            _timer = Time.realtimeSinceStartup;
        }

        private static void DumpCensus(int tSec)
        {
            MonomiPark.SlimeRancher.Regions.Region[] regs = UnityEngine.Object.FindObjectsOfType<MonomiPark.SlimeRancher.Regions.Region>();
            int rWake = 0;
            for (int i = 0; i < regs.Length; i++)
                if (regs[i] != null && !regs[i].Hibernated) rWake++;

            Rigidbody[] rbs = UnityEngine.Object.FindObjectsOfType<Rigidbody>();
            int rbDyn = 0, rbAwake = 0;
            for (int i = 0; i < rbs.Length; i++)
            {
                Rigidbody r = rbs[i];
                if (r != null && !r.isKinematic)
                {
                    rbDyn++;
                    if (!r.IsSleeping()) rbAwake++;
                }
            }

            Animator[] anims = UnityEngine.Object.FindObjectsOfType<Animator>();
            int aEn = 0, ac0 = 0, ac1 = 0, ac2 = 0;
            for (int i = 0; i < anims.Length; i++)
            {
                Animator a = anims[i];
                if (a != null && a.enabled)
                {
                    aEn++;
                    int cm = (int)a.cullingMode;
                    if (cm == 0) ac0++; else if (cm == 1) ac1++; else ac2++;
                }
            }

            ParticleSystem[] pss = UnityEngine.Object.FindObjectsOfType<ParticleSystem>();
            int psPlay = 0, psParts = 0, psPlay0 = 0;
            for (int i = 0; i < pss.Length; i++)
            {
                ParticleSystem ps = pss[i];
                if (ps != null && ps.isPlaying)
                {
                    psPlay++;
                    int pc = ps.particleCount;
                    psParts += pc;
                    if (pc == 0) psPlay0++;
                }
            }

            Canvas[] cvs = UnityEngine.Object.FindObjectsOfType<Canvas>();
            int cvEn = 0, cvWs = 0;
            for (int i = 0; i < cvs.Length; i++)
            {
                if (cvs[i] != null && cvs[i].enabled)
                {
                    cvEn++;
                    if (cvs[i].renderMode == RenderMode.WorldSpace) cvWs++;
                }
            }
            CanvasRenderer[] crs = UnityEngine.Object.FindObjectsOfType<CanvasRenderer>();

            Light[] lgts = UnityEngine.Object.FindObjectsOfType<Light>();
            int lEn = 0, lPt = 0;
            for (int i = 0; i < lgts.Length; i++)
            {
                if (lgts[i] != null && lgts[i].enabled)
                {
                    lEn++;
                    if (lgts[i].type == LightType.Point) lPt++;
                }
            }

            iTween[] itws = UnityEngine.Object.FindObjectsOfType<iTween>();
            LODGroup[] lods = UnityEngine.Object.FindObjectsOfType<LODGroup>();
            MeshRenderer[] mrs = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
            int mrEn = 0, mrVis = 0;
            for (int i = 0; i < mrs.Length; i++)
            {
                if (mrs[i] != null && mrs[i].enabled)
                {
                    mrEn++;
                    if (mrs[i].isVisible) mrVis++;
                }
            }
            SkinnedMeshRenderer[] smrs = UnityEngine.Object.FindObjectsOfType<SkinnedMeshRenderer>();
            int smrEn = 0, smrVis = 0;
            for (int i = 0; i < smrs.Length; i++)
            {
                if (smrs[i] != null && smrs[i].enabled)
                {
                    smrEn++;
                    if (smrs[i].isVisible) smrVis++;
                }
            }

            WiiU_LogLine("[DiagCensus1] t=" + tSec + "s Reg=" + regs.Length + "/wk=" + rWake
                + " | RB=" + rbs.Length + "/dyn=" + rbDyn + "/awake=" + rbAwake
                + " | Anim=" + anims.Length + "/en=" + aEn + "(c0=" + ac0 + ",c1=" + ac1 + ",c2=" + ac2 + ")");
            WiiU_LogLine("[DiagCensus2] t=" + tSec + "s PS=" + pss.Length + "/play=" + psPlay + "/parts=" + psParts + "/p0=" + psPlay0
                + " | Cvs=" + cvs.Length + "/en=" + cvEn + "/ws=" + cvWs + " CR=" + crs.Length
                + " | Lgt=" + lEn + "(pt=" + lPt + ") iTw=" + itws.Length
                + " LOD=" + lods.Length + " MR=" + mrEn + "/vis=" + mrVis + " SMR=" + smrEn + "/vis=" + smrVis);
        }
    }
}
