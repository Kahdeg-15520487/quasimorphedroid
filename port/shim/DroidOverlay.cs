using System;
using System.Collections.Generic;
using MGSC;
using UnityEngine;
using UnityEngine.UI;

namespace QuasimorphDroid
{
    /// <summary>
    /// On-screen gamepad overlay.
    ///
    /// Every control is a Rewired controller element of <see cref="DroidVirtualGamepad"/>: two
    /// sticks (4 axes), the d-pad, six face buttons, four shoulders, three centre buttons and two
    /// stick clicks. The game sees them through its own controller support
    /// (<c>MGSC.InputController</c> in Controller mode), so no key or mouse state is synthesised
    /// anywhere - the overlay only writes axis and button values.
    ///
    /// Touches that land on no control are not claimed. uGUI consumes them natively in
    /// KeyboardAndMouse mode only: in Controller mode the game covers its own buttons, and
    /// <see cref="OverlayOwnsMouse"/> keeps a finger from acting as a mouse click.
    ///
    /// Buttons are anchored to Screen.safeArea and scale with the screen height, so the layout holds
    /// up on a 16:9 phone and on a 21:9 one alike.
    /// </summary>
    /// <remarks>
    /// Runs before everything else (-10000) so the finger state is written before the game Update
    /// reads it. Rewired has already polled its input for that frame, so a new pad state reaches
    /// the game on its next poll, one frame later.
    /// </remarks>
    [DefaultExecutionOrder(-10000)]
    public sealed partial class DroidOverlay : MonoBehaviour
    {
        enum Anchor { Left, Right, Center }

        enum Shape { Round, Pill, Dpad }

        sealed class Btn
        {
            public string Label;
            public int ButtonIndex = -1;      // index into DroidVirtualGamepad.ButtonActions
            public Rect DesignRect;
            public Anchor Anchor = Anchor.Left;
            public Shape Shape = Shape.Pill;
            public Color Tint = new Color(0.08f, 0.10f, 0.13f, 0.42f);
            public int Finger = -1;
            public int MinUntilFrame;         // a tap can start and end inside one frame; hold it a bit
            public float MinUntilTime;
        }

        sealed class Stick
        {
            public int XAxis;                 // DroidVirtualGamepad axis indices
            public int YAxis;
            public Anchor Anchor;
            public float CenterX, CenterY;    // design units, measured from the anchor edge / bottom
            public float Radius;
            public int Finger = -1;
            public Vector2 Origin;            // OnGUI space, fixed while a finger owns the stick
            public Vector2 Knob;              // unity space, for drawing
        }

        const float DesignH = 800f;      // the height the design numbers are written for

        readonly List<Btn> _buttons = new List<Btn>();
        readonly List<Stick> _sticks = new List<Stick>();
        // fingers that own a control during their life: they must never also reach a second control
        readonly HashSet<int> _claimed = new HashSet<int>();
        // fingers already down when the title screen closes: ignored until they lift
        readonly HashSet<int> _ignoredFingers = new HashSet<int>();
        // outside-pad touches temporarily put the game in KeyboardAndMouse mode so uGUI and drag get them
        readonly HashSet<int> _passThroughFingers = new HashSet<int>();
        bool _passThroughMode;
        MGSC.InputController.InputMode _passThroughRestoreMode;

        Texture2D _white, _circle, _ring, _pill;
        GUIStyle _style, _small, _fpsStyle, _fpsShadow;
#if THOR_DUAL
        GUIStyle _thorToggleStyle;
#endif
        GUIStyle _modBtnStyle, _modLblStyle, _modTitleStyle, _modFieldStyle;
        float _scale = 1f;
        int _builtW, _builtH;
        Rect _safe;
        bool _layoutReady;

        bool _modStateLogged;
        float _modLogTried;
        RectTransform _modButton;
        Vector2 _modButtonPinnedPos;
        bool _modButtonPinned;
        int _modButtonAttempts;
        int _modButtonState = -1;       // -1 unknown, 0 clear, 1 clipped
        float _unclipTried;
        bool _modsOpen;
        string _modsQuery = "";
        TouchScreenKeyboard _modsKbd;
#if STEAM_LOGIN
        // Steam login gate (mono arm64m steam build)
        bool _loginModePassword;
        string _loginAccount = "";
        string _loginPassword = "";
        string _loginCode = "";
        TouchScreenKeyboard _loginKbd;
        int _loginKbdField = -1;               // 0 account, 1 password, 2 guard code
        // Steam-style sign-in dialog styles/textures (built in EnsureLoginStyles)
        GUIStyle _lgBlue, _lgGrey, _lgWhite, _lgPh, _lgSmall, _lgSmallLeft, _lgErr, _lgBrand, _lgBrandR;
        GUIStyle _lgBtnText, _lgLink, _lgCheck, _lgVersion;
        Texture2D _lgGradPrimary;
        bool _lgHelpOpen;
        readonly List<Behaviour> _frozenModes = new List<Behaviour>();
        float _freezeScanAt;
        bool _freezeErrLogged;
        Texture2D _qrTex;
        int _qrTexSize;
        string _qrTexBits;
        bool _wasBlocked = true;
        // "Cloud Conflict" dialog (Steam Cloud sync finds both sides changed)
        GUIStyle _ccTitle, _ccBody, _ccCardTitle, _ccCardSub, _ccNote, _ccCancel, _ccBang;
        Texture2D _ccCloud, _ccDrive;
        // launch sequence screens: splash, save reconciliation, mod download progress
        GUIStyle _lfTitle, _lfSub, _lfBody, _lfSmallLeft, _lfSmallCenter, _lfErr, _lfPct, _lfBtn, _lfVer;
        GUIStyle _lfBrand, _lfBrandShadow, _lfSplashSub;
        Texture2D _lfBackdrop;
#endif
        float _fps;
        int _frames;
        float _fpsTimer;

        // ------------------------------------------------------------------ lifecycle

        void Awake()
        {
            DroidLog.CaptureUnityLog();
            DroidLog.Write("overlay awake; screen " + Screen.width + "x" + Screen.height
                           + " safeArea " + Screen.safeArea);
            BuildLayout();
        }

        void Start()
        {
            DroidLog.Write("persistentDataPath = " + Application.persistentDataPath);
        }

        void OnDestroy()
        {
            ReleaseTooltip();
            DroidLog.Write("overlay destroyed");
        }

        // ------------------------------------------------------------------ layout

        void BuildLayout()
        {
            _builtW = Screen.width;
            _builtH = Screen.height;
            _safe = Screen.safeArea;
            if (_safe.width <= 0f || _safe.height <= 0f)
                _safe = new Rect(0f, 0f, _builtW, _builtH);

            _scale = Mathf.Clamp(_builtH / DesignH, 0.45f, 2.5f) * DroidSettings.GamepadScale;
            _fpsStyle = null; _fpsShadow = null;
            _style = null; _small = null;      // fonts follow the scale
            _tooltipRowStyle = null;
#if THOR_DUAL
            _thorToggleStyle = null;
#endif
#if STEAM_LOGIN
            _lgBlue = null; _lgGrey = null; _lgWhite = null; _lgPh = null; _lgSmall = null; _lgSmallLeft = null;
            _lgErr = null; _lgBrand = null; _lgBrandR = null; _lgBtnText = null; _lgLink = null; _lgCheck = null; _lgVersion = null;
            _ccTitle = null; _ccBody = null; _ccCardTitle = null; _ccCardSub = null; _ccNote = null; _ccCancel = null; _ccBang = null;
            _lfTitle = null; _lfSub = null; _lfBody = null; _lfSmallLeft = null; _lfSmallCenter = null; _lfErr = null; _lfPct = null;
            _lfBtn = null; _lfVer = null; _lfBrand = null; _lfBrandShadow = null; _lfSplashSub = null;
#endif

            BuildGamepad();
            _layoutReady = true;
        }

        const float FaceCell = 84f, PadCell = 58f;
        const float StickRadius = 100f;
        const float ShoulderW = 118f, ShoulderH = 54f;
        const float CenterW = 96f, CenterH = 46f;
        const float ClickW = 64f, ClickH = 64f;

        // Xbox face colours (the game's default controller family is Xbox)
        static readonly Color ColA = new Color(0.36f, 0.70f, 0.34f, 0.60f);
        static readonly Color ColB = new Color(0.84f, 0.34f, 0.30f, 0.60f);
        static readonly Color ColX = new Color(0.30f, 0.53f, 0.88f, 0.60f);
        static readonly Color ColY = new Color(0.90f, 0.77f, 0.25f, 0.62f);
        static readonly Color ColNeutral = new Color(0.08f, 0.10f, 0.13f, 0.42f);

        void BuildGamepad()
        {
            _buttons.Clear();
            _sticks.Clear();

            // analog sticks: left thumb moves, right thumb aims / looks / scrolls
            _sticks.Add(new Stick
            {
                XAxis = DroidVirtualGamepad.StickLeftX,
                YAxis = DroidVirtualGamepad.StickLeftY,
                Anchor = Anchor.Left,
                CenterX = 150f, CenterY = 175f,
                Radius = StickRadius
            });
            _sticks.Add(new Stick
            {
                XAxis = DroidVirtualGamepad.StickRightX,
                YAxis = DroidVirtualGamepad.StickRightY,
                Anchor = Anchor.Right,
                CenterX = 150f, CenterY = 175f,
                Radius = StickRadius
            });

            // d-pad: a cross on the left, above the move stick
            const float dx = 150f, dy = 420f, off = 62f, s = PadCell;
            AddButton("▲", ControllerAction.DPadUp, Anchor.Left, dx - s * 0.5f, dy + off - s * 0.5f, s, s, Shape.Dpad);
            AddButton("▼", ControllerAction.DPadDown, Anchor.Left, dx - s * 0.5f, dy - off - s * 0.5f, s, s, Shape.Dpad);
            AddButton("◀", ControllerAction.DPadLeft, Anchor.Left, dx - off - s * 0.5f, dy - s * 0.5f, s, s, Shape.Dpad);
            AddButton("▶", ControllerAction.DPadRight, Anchor.Left, dx + off - s * 0.5f, dy - s * 0.5f, s, s, Shape.Dpad);

            // face buttons: ABXY diamond on the right, above the aim stick. The game's bindings use
            // only BottomRow1/2 (A/B) and TopRow1/2 (Y/X); BottomRow3/TopRow3 are not bound.
            const float fx = 150f, fy = 420f, fw = FaceCell, fh = FaceCell, fo = 92f;
            // The game's HotkeyIcon sprites name the four face actions: ActionTopRow1 = X (top),
            // ActionTopRow2 = Y (left), ActionBottomRow1 = A (bottom), ActionBottomRow2 = B (right).
            // Keep the overlay's labels on the same sides as those glyphs (a prompt saying X means
            // ActionTopRow1, which sits on the top face button here). Anchor.Right mirrors x, so the
            // visually left button (Y) takes the larger design x and B the smaller one.
            AddButton("A", ControllerAction.ActionBottomRow1, Anchor.Right, fx - fw * 0.5f, fy - fo - fh * 0.5f, fw, fh, Shape.Round, ColA);
            AddButton("B", ControllerAction.ActionBottomRow2, Anchor.Right, fx - fo - fw * 0.5f, fy - fh * 0.5f, fw, fh, Shape.Round, ColB);
            AddButton("X", ControllerAction.ActionTopRow1, Anchor.Right, fx - fw * 0.5f, fy + fo - fh * 0.5f, fw, fh, Shape.Round, ColX);
            AddButton("Y", ControllerAction.ActionTopRow2, Anchor.Right, fx + fo - fw * 0.5f, fy - fh * 0.5f, fw, fh, Shape.Round, ColY);

            // shoulders + back/start: top strip, clear of the game's own corner buttons
            AddButton("LT", ControllerAction.LeftShoulder2, Anchor.Left, 16f, 640f, ShoulderW, ShoulderH, Shape.Pill);
            AddButton("LB", ControllerAction.LeftShoulder1, Anchor.Left, 142f, 640f, ShoulderW, ShoulderH, Shape.Pill);
            AddButton("RT", ControllerAction.RightShoulder2, Anchor.Right, 16f, 640f, ShoulderW, ShoulderH, Shape.Pill);
            AddButton("RB", ControllerAction.RightShoulder1, Anchor.Right, 142f, 640f, ShoulderW, ShoulderH, Shape.Pill);
            AddButton("Back", ControllerAction.Center1, Anchor.Center, -104f, 644f, CenterW, CenterH, Shape.Pill);
            AddButton("Start", ControllerAction.Center2, Anchor.Center, 8f, 644f, CenterW, CenterH, Shape.Pill);

            // stick clicks, outboard of each stick
            AddButton("L3", ControllerAction.LeftStickButton, Anchor.Left, 300f - ClickW * 0.5f, 90f - ClickH * 0.5f, ClickW, ClickH, Shape.Round);
            AddButton("R3", ControllerAction.RightStickButton, Anchor.Right, 300f - ClickW * 0.5f, 90f - ClickH * 0.5f, ClickW, ClickH, Shape.Round);
        }

        void AddButton(string label, ControllerAction action, Anchor anchor, float x, float y, float w, float h,
                       Shape shape, Color? tint = null)
        {
            _buttons.Add(new Btn
            {
                Label = label,
                ButtonIndex = Array.IndexOf(DroidVirtualGamepad.ButtonActions, action),
                Anchor = anchor,
                DesignRect = new Rect(x, y, w, h),
                Shape = shape,
                Tint = tint ?? ColNeutral
            });
        }

        Rect ScreenRect(Btn b)
        {
            var d = b.DesignRect;
            float w = d.width * _scale, h = d.height * _scale;
            float left = _safe.x;
            float right = _safe.x + _safe.width;
            float bottomGui = Screen.height - _safe.y;

            float x;
            switch (b.Anchor)
            {
                case Anchor.Right: x = right - (d.x + d.width) * _scale; break;
                case Anchor.Center: x = (left + right) * 0.5f + d.x * _scale; break;
                default: x = left + d.x * _scale; break;
            }
            // d.y is in design units and h is already in pixels: both must be scaled together
            // (d.y + h was mixing them and pushed every control down by (scale-1)*height).
            float y = bottomGui - (d.y + d.height) * _scale;
            if (_raidPanel && b.Shape == Shape.Dpad)
            {
                // Keep the four directions off the item grids, the body parts and the vest's quick
                // slots, which are centred at the bottom and come closer on a narrow display.
                int slot = b.Label == "◀" ? 0 : b.Label == "▲" ? 1 : b.Label == "▼" ? 2 : 3;
                x = left + (Mathf.Clamp(_safe.width * .5f / _scale - 316f, 200f, 340f) + slot * 62f) * _scale;
                y = bottomGui - 86f * _scale;
            }
            if (_spaceControls || _raidPanel)
            {
                bool itemPanel = _cargoOpen || _raidPanel;
                if (b.Shape == Shape.Pill)
                {
                    // One top row, clear of the time panel and technology title.
                    float mid = (left + right) * .5f, half = _safe.width * .5f / _scale;
                    // In a raid it parts in the middle for the status effects, as far as the weapon
                    // panel and the enemy counter allow.
                    float part = _raidPanel ? Mathf.Max(0f, half - 629f) : 0f;
                    // Displays of 3:2 and 4:3 have no room for six beside the panels in the corners.
                    bool twoRows = half < 625f && !itemPanel && !_shuttleMap;
                    if (b.Anchor == Anchor.Left) x = mid - (twoRows ? 223f : 380f + part - d.x) * _scale;
                    else if (b.Anchor == Anchor.Right)
                        x = mid + (twoRows ? 105f : 380f + part - d.x - d.width) * _scale;
                    else x += (d.x < 0f ? -part : part) * _scale;
                    y = Screen.height - _safe.yMax + (6f + (ShoulderH - d.height) * .5f) * _scale;
                    if (twoRows && (b.Label == "LT" || b.Label == "RT")) y += 60f * _scale;
                    if (_shuttleMap)
                    {
                        // The shuttle's mode switches take that place. LT, the one in use, goes above the d-pad.
                        x = left + SpaceInset + 150f * _scale - w * .5f;
                        y = bottomGui - 580f * _scale;
                    }
                }
                else if (b.Label == "R3")
                    y = bottomGui - 205f * _scale;
                else if (!itemPanel && b.Anchor == Anchor.Right)
                    y += 11f * _scale;     // X clear of the third row of stations
                if (itemPanel)
                {
                    // Up to 16:9 B would reach into the last column of the cargo grid.
                    if (_cargoOpen && b.Anchor == Anchor.Right && b.Shape == Shape.Round
                        && _safe.width < 1500f * _scale) x += 12f * _scale;
                    // The bottom strip is clear of the docked tooltip. In the Arsenal R3 stays off the
                    // trash slot there; in a raid the game's own button fills the corner.
                    if (b.Label == "R3" && _cargoOpen) x = right - 150f * _scale - w * .5f;
                    if (b.Label == "L3") x = (left + right) * .5f - 264f * _scale;
                    if (b.Label == "L3" || b.Label == "R3") y = bottomGui - 70f * _scale;
                }
                if (b.Anchor == Anchor.Left && b.Shape != Shape.Pill) x += SpaceInset;
            }
            return new Rect(x, y, w, h);
        }

        Rect StickBase(Stick s)
        {
            float r = s.Radius * _scale;
            var c = StickCenter(s);
            return new Rect(c.x - r, c.y - r, r * 2f, r * 2f);
        }

        /// <summary>Stick centre in OnGUI space (origin top-left).</summary>
        Vector2 StickCenter(Stick s)
        {
            // The layout can move while a thumb rests on the stick (opening a ship module). Measured
            // from the new centre, that thumb would read as a full push sideways.
            if (s.Finger >= 0) return s.Origin;
            float cx = s.Anchor == Anchor.Right
                ? (_safe.x + _safe.width) - s.CenterX * _scale
                : _safe.x + s.CenterX * _scale + SpaceInset;
            float cy = (Screen.height - _safe.y) - s.CenterY * _scale;
            return new Vector2(cx, cy);
        }

        /// <summary>Same centre in Unity screen space (origin bottom-left), for the touch math.</summary>
        Vector2 StickCenterUnity(Stick s)
        {
            var gui = StickCenter(s);
            return new Vector2(gui.x, Screen.height - gui.y);
        }

        // ------------------------------------------------------------------ frame

        partial void AdjustCanvasTarget(ref float target);
        partial void PollScaleLab();

        void Update()
        {
            // drive the on-device Workshop downloader's HTTP jobs + soft keyboard
            DroidHttp.Pump();
            DroidPlatform.TickControllerChange();
            McmCompat.Tick();
            DroidSettings.Tick();
            E2eProbe.Tick();
            E2eInput.Tick();
            PollModsKeyboard();
#if STEAM_LOGIN
            SteamAuth.PumpMainThread();
            LaunchFlow.Tick();
            TickLoginGate();
            SteamCloud.Tick();
            SteamWorkshop.TickSubscriptions();
#endif
            // stand in for Steam Workshop discovery: offers the mod folders (and ends Bootstrap's
            // 10 s "Awaiting Steam Workshop response" wait on the first launch frames). In the
            // steam build this happens only after the launch sequence (login -> cloud saves ->
            // subscribed mods) so the mods downloaded there load in this same launch; the game
            // clock is held at 0 meanwhile (LaunchFlow).
#if STEAM_LOGIN
            if (!PortMods.Injected && LaunchFlow.Current == LaunchFlow.Stage.Ready) PortMods.Tick();
#else
            if (!PortMods.Injected) PortMods.Tick();
#endif
            // retry until the main menu is actually shown: the game's ModdingButton only exists and
            // is active from then on (before that, MainMenuScreen is instantiated but inactive)
            MaybeUnclipModdingButton();
            if (!_modStateLogged && Time.realtimeSinceStartup > 25f &&
                Time.realtimeSinceStartup - _modLogTried > 5f)
            {
                _modLogTried = Time.realtimeSinceStartup;
                _modStateLogged = PortMods.LogState();
            }

            if (!_layoutReady || Screen.width != _builtW || Screen.height != _builtH)
                BuildLayout();

            EnsureFontPresetFix();
            PollScaleLab();
            CheckMainMenu();
#if THOR_DUAL
            ThorSecondScreen.Tick();
            HandleThorToggleTouch();
#endif

#if STEAM_LOGIN
            if (LaunchFlow.GameBlocked)
            {
                // the launch screens / conflict dialog own all input: no virtual pad, game frozen (TickLoginGate)
                if (DroidPlatform.OnScreenGamepad) DroidVirtualGamepad.Release();
                OverlayOwnsMouse = false;
            }
            else
#endif
            if (DroidPlatform.OnScreenGamepad && !E2eInput.Active) HandleTouches();
            else UpdateOverlayMouseOwnership(Input.touchCount);
            UpdateFps();
        }

        /// <summary>True while Unity's touch-to-legacy-mouse emulation (Android's first/primary touch)
        /// is on one of the overlay's own controls. The game's DragController reads
        /// Input.GetMouseButton* directly and, in Controller mode, RaycastSlotUnderCursor() returns
        /// UI.Navigation.Selected - so a D-pad/button touch was seen as a mouse click on the selected
        /// slot and started dragging the cargo item. The patched DragController skips its legacy
        /// mouse handlers while this is set. That includes a tap that misses every control (the d-pad
        /// row has gaps); only in KeyboardAndMouse mode do such touches keep working natively.</summary>
        public static bool OverlayOwnsMouse { get; private set; }

        bool IsOverlayFinger(int fingerId)
        {
            if (fingerId < 0) return false;
            if (_claimed.Contains(fingerId)) return true;
            for (int i = 0; i < _sticks.Count; i++) if (_sticks[i].Finger == fingerId) return true;
            for (int i = 0; i < _buttons.Count; i++) if (_buttons[i].Finger == fingerId) return true;
            return false;
        }

        static bool _lastOverlayMouseLogged;
        void UpdateOverlayMouseOwnership(int count)
        {
            UpdatePassThrough(count);
            OverlayOwnsMouse = false;
            var input = MGSC.SingletonMonoBehaviour<MGSC.InputController>.Instance;
            if (count > 0 && input != null && input.Mode != MGSC.InputController.InputMode.KeyboardAndMouse)
            {
                OverlayOwnsMouse = true;
            }
            else if (count > 0)
            {
                Vector2 mouse = Input.mousePosition;
                int bestId = -1;
                float bestDist = float.MaxValue;
                for (int i = 0; i < count; i++)
                {
                    var t = Input.GetTouch(i);
                    float d = (t.position - mouse).sqrMagnitude;
                    if (d < bestDist) { bestDist = d; bestId = t.fingerId; }
                }
                if (IsOverlayFinger(bestId))
                {
                    OverlayOwnsMouse = true;
                }
                // Some drivers keep the first finger as the mouse source even when mousePosition lags a
                // frame behind; an exact overlay match above is preferred, this only covers coordinate drift.
                else if (bestDist > 4f && IsOverlayFinger(Input.GetTouch(0).fingerId))
                {
                    OverlayOwnsMouse = true;
                }
            }
            if (OverlayOwnsMouse != _lastOverlayMouseLogged)
            {
                _lastOverlayMouseLogged = OverlayOwnsMouse;
                DroidLog.Write("input: overlay owns legacy mouse = " + OverlayOwnsMouse + " (touches " + count + ")");
            }
        }

        /// <summary>
        /// A touch that began outside the pad is game-UI input (menu tap, inventory drag). In
        /// Controller mode the game's cursor blocker would swallow it, so put the game in
        /// KeyboardAndMouse mode for as long as that finger lives; its own mode selection returns
        /// to Controller when the gamepad is used again, or we restore the saved mode on lift.
        /// </summary>
        void UpdatePassThrough(int count)
        {
            var input = MGSC.SingletonMonoBehaviour<MGSC.InputController>.Instance;
            var live = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                var t = Input.GetTouch(i);
                live.Add(t.fingerId);
                if (t.phase != TouchPhase.Began || IsOverlayFinger(t.fingerId)
                    || _ignoredFingers.Contains(t.fingerId)) continue;
                _passThroughFingers.Add(t.fingerId);
                if (input != null && input.Mode != MGSC.InputController.InputMode.KeyboardAndMouse
                    && !_passThroughMode)
                {
                    _passThroughRestoreMode = input.Mode;
                    _passThroughMode = true;
                    input.ChangeWorkMode(MGSC.InputController.InputMode.KeyboardAndMouse);
                    DroidLog.Write("input: touch outside pad -> KeyboardAndMouse (restore "
                                   + _passThroughRestoreMode + ")");
                }
            }
            if (_passThroughFingers.Count > 0)
                _passThroughFingers.RemoveWhere(id => !live.Contains(id));
            if (_passThroughMode && _passThroughFingers.Count == 0)
            {
                if (input != null && input.Mode == MGSC.InputController.InputMode.KeyboardAndMouse)
                    input.ChangeWorkMode(_passThroughRestoreMode);
                DroidLog.Write("input: touch passthrough ended -> " + _passThroughRestoreMode);
                _passThroughMode = false;
            }
        }

        void HandleTouches()
        {
            if (!DroidPlatform.OnScreenGamepad) { OverlayOwnsMouse = false; return; }
            var live = new HashSet<int>();
            _claimed.Clear();
            for (int i = 0; i < _sticks.Count; i++)
                if (_sticks[i].Finger >= 0) _claimed.Add(_sticks[i].Finger);
            for (int i = 0; i < _buttons.Count; i++)
                if (_buttons[i].Finger >= 0) _claimed.Add(_buttons[i].Finger);
            int count = Input.touchCount;

            for (int i = 0; i < count; i++)
            {
                var t = Input.GetTouch(i);
                live.Add(t.fingerId);
                // At low frame rates an id can be reused before its old touch is seen to end.
                if (t.phase == TouchPhase.Began)
                {
                    _ignoredFingers.Remove(t.fingerId);
                    DropFinger(t.fingerId);
                }
                if (_ignoredFingers.Contains(t.fingerId)) continue;

                if (DriveStick(t)) continue;
                if (PressButton(t)) continue;
                // anything else stays with the game: uGUI reads the touch itself
            }

            for (int i = 0; i < _sticks.Count; i++)
            {
                var s = _sticks[i];
                if (s.Finger >= 0 && !live.Contains(s.Finger)) ReleaseStick(s);
            }

            for (int i = 0; i < _buttons.Count; i++)
            {
                var b = _buttons[i];
                if (b.Finger >= 0 && !live.Contains(b.Finger)) b.Finger = -1;
            }
            _ignoredFingers.RemoveWhere(id => !live.Contains(id));
            UpdateOverlayMouseOwnership(count);

            // Always re-evaluate: a tap can start and end between two frames (the emulator runs at
            // ~1 fps), and the min-hold keeps the button down for a couple of frames so the game's
            // edge detection (IsKeyDown) still sees it. Release() here would drop it instantly.
            ApplyButtonStates();
        }

        static void ReleaseStick(Stick s)
        {
            s.Finger = -1;
            DroidVirtualGamepad.SetAxis(s.XAxis, 0f);
            DroidVirtualGamepad.SetAxis(s.YAxis, 0f);
        }

        void DropFinger(int fingerId)
        {
            for (int i = 0; i < _sticks.Count; i++)
                if (_sticks[i].Finger == fingerId) ReleaseStick(_sticks[i]);
            for (int i = 0; i < _buttons.Count; i++)
                if (_buttons[i].Finger == fingerId) _buttons[i].Finger = -1;
            _claimed.Remove(fingerId);
        }

        /// <summary>A finger inside a stick's grab zone owns that stick for as long as it lives. The
        /// zone is wider than the drawn ring: in that margin a button wins (A sits just above the aim
        /// stick, R3 just below it).</summary>
        bool DriveStick(Touch t)
        {
            for (int i = 0; i < _sticks.Count; i++)
            {
                var s = _sticks[i];
                if (s.Finger >= 0)
                {
                    if (s.Finger == t.fingerId)
                    {
                        _claimed.Add(t.fingerId);
                        UpdateStick(s, t.position);
                        return true;
                    }
                    continue;
                }
                if (t.phase != TouchPhase.Began || _claimed.Contains(t.fingerId)) continue;
                Vector2 center = StickCenterUnity(s);
                float distance = (t.position - center).magnitude, radius = s.Radius * _scale;
                if (distance > radius * 1.35f) continue;
                // Around the ring a button goes first. So do the game's own buttons below it in space:
                // a tap on START TRAVEL must not move the selection to another destination.
                if (distance > radius && (ButtonAt(t.position) != null
                    || _spaceControls && t.position.y < center.y - radius)) continue;

                s.Origin = StickCenter(s);
                s.Finger = t.fingerId;
                _claimed.Add(t.fingerId);
                UpdateStick(s, t.position);
                return true;
            }
            return false;
        }

        // Controls that do nothing on the current screen and would cover part of it: the vest's quick
        // slots, the map's START TRAVEL button, or the trade shuttle's mode switches.
        bool Hidden(Btn b) => b.Label == "L3" ? _raidPanel || _spaceControls && !_cargoOpen
                                              : _shuttleMap && b.Shape == Shape.Pill && b.Label != "LT";

        Btn ButtonAt(Vector2 unity)
        {
            var p = ToGui(unity);
            for (int i = 0; i < _buttons.Count; i++)
                if (!Hidden(_buttons[i]) && ScreenRect(_buttons[i]).Contains(p)) return _buttons[i];
            return null;
        }

        void UpdateStick(Stick s, Vector2 unity)
        {
            var baseUnity = StickCenterUnity(s);
            float radius = s.Radius * _scale;

            var delta = unity - baseUnity;
            if (delta.magnitude > radius) delta = delta.normalized * radius;
            s.Knob = baseUnity + delta;

            const float deadZone = 0.15f;
            float mag = delta.magnitude / Mathf.Max(1f, radius);
            if (mag <= deadZone)
            {
                DroidVirtualGamepad.SetAxis(s.XAxis, 0f);
                DroidVirtualGamepad.SetAxis(s.YAxis, 0f);
                return;
            }
            float scaled = (mag - deadZone) / (1f - deadZone);
            var dir = delta.normalized;
            DroidVirtualGamepad.SetAxis(s.XAxis, dir.x * scaled);
            DroidVirtualGamepad.SetAxis(s.YAxis, dir.y * scaled);
        }

        bool PressButton(Touch t)
        {
            int fingerId = t.fingerId;
            Btn b = ButtonAt(t.position);
            bool owned = _claimed.Contains(fingerId);
            if (owned)
            {
                // A thumb rolls across the d-pad without lifting: hand over to the key under it.
                // Holding both would cancel out between Up and Down, which are neighbours in the row.
                if (b == null || b.Finger >= 0 || b.Shape != Shape.Dpad) return true;
                for (int i = 0; i < _buttons.Count; i++)
                {
                    if (_buttons[i].Finger != fingerId) continue;
                    if (_buttons[i].Shape != Shape.Dpad) return true;
                    _buttons[i].Finger = -1;
                }
            }
            // A finger that began elsewhere never takes a control by sliding onto it; only the
            // frame its touch begins may acquire a new (non-d-pad-roll) control.
            else if (t.phase != TouchPhase.Began) return false;
            if (b == null || b.Finger >= 0) return false;

            b.Finger = fingerId;
            _claimed.Add(fingerId);
            // one frame only: the overlay runs first (-10000), but the game sees the press on its
            // next Rewired poll, one frame later. A longer hold leaks across a screen change (the
            // title's "press any button" would confirm the next menu's item).
            b.MinUntilFrame = Time.frameCount;
            b.MinUntilTime = 0f;
            return true;
        }

        int _center3Index = -1;
        bool _dbgCenter3;
        bool _onTitle;
        MGSC.PressAnyKeyScreen _titleScreen;
        bool _titleButtonsActive;
        float _titleCheckAt;
        bool _onMainMenu;
        float _mainMenuCheckAt;

        /// <summary>True while the game's main menu screen (Start Game / Settings / ...) is actually on
        /// screen - not the title screen, not the save-slot/difficulty pages, not in game.</summary>
        bool CheckMainMenu()
        {
            if (Time.unscaledTime < _mainMenuCheckAt) return _onMainMenu;
            _mainMenuCheckAt = Time.unscaledTime + 0.25f;
            try
            {
                var s = Resources.FindObjectsOfTypeAll<MGSC.MainMenuScreen>();
                bool was = _onMainMenu;
                _onMainMenu = false;
                for (int i = 0; i < s.Length; i++)
                    if (s[i] != null && s[i].gameObject.activeInHierarchy) { _onMainMenu = true; break; }
                if (was != _onMainMenu) DroidLog.Write("mainmenu: onMainMenu=" + _onMainMenu + " (screens=" + s.Length + ")");
            }
            catch { _onMainMenu = false; }
            return _onMainMenu;
        }

        /// <summary>
        /// The title screen ("PRESS ANY BUTTON") accepts any gamepad button, and the game's own main
        /// menu then evaluates the same press as Confirm on whatever it has selected - which is EXIT
        /// when the mode was not yet Controller at its OnEnable (Select(startGameBtn) is ignored in
        /// KeyboardAndMouse mode), opening the exit dialog straight away. While the title screen is
        /// up with automatic detection on, keep the game's input mode in Controller (so the menu
        /// selects START GAME) and route the press to Center3, which no keybinding uses, so it still
        /// counts as "any button" but is not Confirm. A saved fixed mode (automatic detection off)
        /// is left alone.
        /// </summary>
        bool CheckTitle()
        {
            if (_onTitle)
            {
                if (_titleScreen != null && _titleScreen.gameObject.activeInHierarchy) return true;
                _onTitle = false;
                _titleScreen = null;
                DroidLog.Write("title: onTitle=False");
                return false;
            }
            if (Time.unscaledTime < _titleCheckAt) return false;
            _titleCheckAt = Time.unscaledTime + 0.2f;
            try
            {
                var s = Resources.FindObjectsOfTypeAll<MGSC.PressAnyKeyScreen>();
                _onTitle = false;
                _titleScreen = null;
                for (int i = 0; i < s.Length; i++)
                    if (s[i] != null && s[i].gameObject.activeInHierarchy)
                    {
                        _onTitle = true;
                        _titleScreen = s[i];
                        break;
                    }
                if (_onTitle)
                {
                    var ic = MGSC.SingletonMonoBehaviour<MGSC.InputController>.Instance;
                    var gs = MGSC.SingletonMonoBehaviour<MGSC.GameSettings>.Instance;
                    if (ic != null && gs != null && gs.AutoDetectControlsMode
                        && ic.Mode != MGSC.InputController.InputMode.Controller)
                    {
                        ic.ChangeWorkMode(MGSC.InputController.InputMode.Controller);
                        DroidLog.Write("title: mode -> Controller (auto-detect)");
                    }
                    DroidLog.Write("title: onTitle=True (screens=" + s.Length + ")");
                }
            }
            catch (Exception e)
            {
                _onTitle = false;
                _titleScreen = null;
                DroidLog.Write("title check failed: " + e.GetType().Name + ": " + e.Message);
            }
            return _onTitle;
        }

        /// <summary>The title closed while these fingers were still down: release their controls
        /// and ignore them until they lift, so the held press does not confirm the next menu item
        /// (or leave Center3 pressed, which would swallow controller rebinding input).</summary>
        void ReleaseTitleFingers()
        {
            for (int i = 0; i < _sticks.Count; i++)
            {
                var s = _sticks[i];
                if (s.Finger >= 0)
                {
                    _ignoredFingers.Add(s.Finger);
                    ReleaseStick(s);
                }
            }
            for (int i = 0; i < _buttons.Count; i++)
            {
                var b = _buttons[i];
                if (b.Finger >= 0) _ignoredFingers.Add(b.Finger);
                b.Finger = -1;
                b.MinUntilFrame = 0;
                b.MinUntilTime = 0f;
            }
            for (int i = 0; i < Input.touchCount; i++)
                _ignoredFingers.Add(Input.GetTouch(i).fingerId);
            _claimed.Clear();
        }

        void ApplyButtonStates()
        {
            if (!DroidPlatform.OnScreenGamepad) return;
            int frame = Time.frameCount;
            float now = Time.unscaledTime;
            bool title = CheckTitle();
            if (_titleButtonsActive && !title) ReleaseTitleFingers();
            _titleButtonsActive = title;
            if (_center3Index < 0)
                _center3Index = Array.IndexOf(DroidVirtualGamepad.ButtonActions, ControllerAction.Center3);
            bool anyDown = false;
            for (int i = 0; i < _buttons.Count; i++)
            {
                var b = _buttons[i];
                if (b.ButtonIndex < 0) continue;
                bool down = b.Finger >= 0 || frame <= b.MinUntilFrame || now < b.MinUntilTime;
                if (title)
                {
                    anyDown |= down;
                    DroidVirtualGamepad.SetButton(b.ButtonIndex, false);
                }
                else
                {
                    DroidVirtualGamepad.SetButton(b.ButtonIndex, down);
                }
            }
            if (title && _center3Index >= 0)
            {
                if (anyDown != _dbgCenter3) { _dbgCenter3 = anyDown; DroidLog.Write("title: anyButton press -> Center3 = " + anyDown); }
                DroidVirtualGamepad.SetButton(_center3Index, anyDown);
            }
            else if (!title && _center3Index >= 0)
            {
                if (_dbgCenter3) { _dbgCenter3 = false; DroidLog.Write("title: anyButton release -> Center3 = False"); }
                DroidVirtualGamepad.SetButton(_center3Index, false);
            }
        }

        static Vector2 ToGui(Vector2 unity) => new Vector2(unity.x, Screen.height - unity.y);

        // ------------------------------------------------------------------ uGUI scaling

        bool _fontPresetFixed;
        float _fontPresetCheckAt;

        /// <summary>
        /// The game's built-in Large Text preset slightly expands localized text for small screens,
        /// but some Context.None entries ship ExpandedFontSize == 0, which makes labels (e.g. the
        /// Space HUD questline list) vanish when LargeText is enabled. Repair those entries as soon
        /// as the font preset keeper exists, before views are built.
        /// </summary>
        void EnsureFontPresetFix()
        {
            if (_fontPresetFixed) return;
            if (Time.unscaledTime < _fontPresetCheckAt) return;
            _fontPresetCheckAt = Time.unscaledTime + 0.25f;
            try
            {
                var keeper = MGSC.SingletonMonoBehaviour<MGSC.LocalizationFontKeeper>.Instance;
                if (keeper == null || keeper.FontPresets == null) return;
                var sb = new System.Text.StringBuilder();
                for (int p = 0; p < keeper.FontPresets.Count; p++)
                {
                    var preset = keeper.FontPresets[p];
                    if (preset == null) continue;
                    var styles = preset.ContextStyles;
                    if (styles == null) continue;
                    for (int i = 0; i < styles.Count; i++)
                    {
                        var st = styles[i];
                        sb.Append(st.Context).Append(':').Append(st.FontSize).Append('/').Append(st.ExpandedFontSize).Append(' ');
                        if (st.Context == MGSC.TextContext.None)
                        {
                            // Questline/HUD labels using context None are fixed-size rows; expanding them
                            // clips the whole text (e.g. Space HUD quest list). Keep those at original size.
                            if (st.ExpandedFontSize != st.FontSize) { st.ExpandedFontSize = st.FontSize; styles[i] = st; }
                        }
                        else if (st.FontSize > 0 && st.ExpandedFontSize <= 0)
                        {
                            st.ExpandedFontSize = Mathf.Max(st.FontSize + 1, Mathf.RoundToInt(st.FontSize * 1.15f));
                            styles[i] = st;
                        }
                    }
                }
                _fontPresetFixed = true;
                DroidLog.Write("font presets: " + sb);
            }
            catch (Exception e)
            {
                _fontPresetFixed = true;
                DroidLog.Write("font preset fix failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        CanvasScaler _scaledCanvas;
        Vector2 _baseResolution;
        bool _spaceControls, _leftPanel, _arsenalOpen, _cargoOpen, _shuttleMap;
        MagnumModuleWindow _moduleWindow;
        QDropdown _shuttleFilter;

        // Keep the pad in the gap between the module list and the tech tree.
        float SpaceInset => _leftPanel ? Mathf.Clamp(_safe.width * .25f - 150f * _scale,
            Screen.height * .30f, Screen.height * .46f) : 0f;

        // The ship overview has no sidebar. Moving the pad there hides module markers.
        bool ModuleSidebarOpen()
        {
            if (_moduleWindow == null)
                _moduleWindow = UI.Get<SpaceshipScreen>().GetComponentInChildren<MagnumModuleWindow>(true);
            return _moduleWindow != null && _moduleWindow.isActiveAndEnabled;
        }

        static bool WindowAboveMapOrShip()
        {
            var views = UI.GetActiveViews();     // the top one first
            return views.Count > 0 && !(views[0] is StarmapScreen || views[0] is SpaceshipScreen);
        }

        // Sending the trade shuttle opens the map with its mode switches along the top edge.
        bool ShuttleMapOpen()
        {
            if (_shuttleFilter == null)
                _shuttleFilter = UI.Get<StarmapScreen>().GetComponentInChildren<QDropdown>(true);
            return _shuttleFilter != null && _shuttleFilter.isActiveAndEnabled;
        }

        /// <summary>
        /// Pick the pad layout and the canvas multiplier for the current screen. Ask whether a screen
        /// is showing, not whether it is on top: item menus, confirmations and dialogues open above it,
        /// and the pad must not jump onto them.
        /// </summary>
        float SpaceScale(float aspect)
        {
            _raidHealth = UI.IsShowing<HealthScreen>();
            _raidPanel = _raidHealth || UI.IsShowing<InventoryScreen>();
            _arsenalOpen = UI.IsShowing<ArsenalScreen>();
            // The implant screen has the arsenal's cargo grid and buttons.
            _cargoOpen = _arsenalOpen || UI.IsShowing<AugmentationScreen>();
            bool map = UI.IsShowing<StarmapScreen>();
            bool ship = UI.IsShowing<SpaceshipScreen>() || UI.IsShowing<MagnumModuleTechTreeWindow>();
            // On tablets the gap beside the list is too small to clear the window that opens there.
            _leftPanel = !_cargoOpen && (map || ship && ModuleSidebarOpen())
                         && (aspect > 1.7f || !WindowAboveMapOrShip());
            _shuttleMap = map && ShuttleMapOpen();
            _spaceControls = _cargoOpen || map || ship || UI.IsShowing<SpaceHudScreen>();
            TrackTooltip(_spaceControls || _raidPanel || DroidPlatform.OnScreenGamepad);
            if (_raidPanel || !_spaceControls) return 1f;
            // The arsenal tooltip extends beyond its grid. Leave room on its right.
            if (_cargoOpen) return Mathf.Clamp(aspect / 2f, 1f, 1.15f);
            return Mathf.Clamp(aspect / 1.8f, 1f, 1.25f);
        }
        bool _uiScaleWarned;

        // After the game's updates and before the canvas renders, so a screen is never drawn at the
        // scale of the one before it.
        void LateUpdate() => MaybeFixUiScaling();

        static void SetReference(CanvasScaler scaler, Vector2 resolution)
        {
            if (scaler.referenceResolution == resolution) return;
            scaler.referenceResolution = resolution;
            // UI.LateUpdate runs next and saves the focused element as a pixel position. At the old
            // scale, closing a dialogue would bring the cursor back to a different element.
            Canvas.ForceUpdateCanvases();
        }

        /// <summary>
        /// Match height first so wide displays do not crop tall panels.
        /// Apply the active screen's multiplier relative to the original canvas.
        /// </summary>
        void MaybeFixUiScaling()
        {
            try
            {
                float aspect = Screen.width / (float)Screen.height;
                if (MGSC.SingletonMonoBehaviour<UI>.Instance == null) return;     // UI not up yet
                Canvas canvas = UI.Canvas;
                if (canvas == null) return;
                float multiplier = SpaceScale(aspect);
                if (aspect <= 4f / 3f)
                {
                    // Narrow displays keep the game's own scale; only the pad layout applies.
                    if (_scaledCanvas != null) SetReference(_scaledCanvas, _baseResolution);
                    return;
                }
                AdjustCanvasTarget(ref multiplier);
                float target = Screen.height / 480f * multiplier;

                var scaler = canvas.GetComponent<CanvasScaler>();
                if (scaler != null && scaler.isActiveAndEnabled
                    && scaler.uiScaleMode == CanvasScaler.ScaleMode.ScaleWithScreenSize)
                {
                    if (_scaledCanvas != scaler)
                    {
                        DroidLog.Write("ui scaler on UI canvas: mwh " + scaler.matchWidthOrHeight + " ref "
                                       + scaler.referenceResolution + " on " + Screen.width + "x" + Screen.height
                                       + " -> match height (scaleFactor " + canvas.scaleFactor.ToString("0.###")
                                       + " -> " + target.ToString("0.###") + ")");
                        _scaledCanvas = scaler;
                        _baseResolution = scaler.referenceResolution;
                    }
                    // The game's UIScaleFixer turns this off again whenever the surface size changes.
                    if (scaler.matchWidthOrHeight != 1f) scaler.matchWidthOrHeight = 1f;
                    SetReference(scaler, _baseResolution / multiplier);
                    return;
                }

                // no usable scaler: pin the factor ourselves (the game does not overwrite it then)
                if (Mathf.Abs(canvas.scaleFactor - target) > 0.01f)
                {
                    DroidLog.Write("ui scaler: pinning canvas scaleFactor " + canvas.scaleFactor.ToString("0.###")
                                   + " -> " + target.ToString("0.###") + " on " + Screen.width + "x" + Screen.height);
                    canvas.scaleFactor = target;
                }
            }
            catch (Exception e)
            {
                if (!_uiScaleWarned)
                {
                    _uiScaleWarned = true;
                    DroidLog.Write("ui scaler fix failed: " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        // ------------------------------------------------------------------ fps

        void UpdateFps()
        {
            _frames++;
            _fpsTimer += Time.unscaledDeltaTime;
            if (_fpsTimer >= 1f)
            {
                _fps = _frames / _fpsTimer;
                _frames = 0;
                _fpsTimer = 0f;
            }
        }

        // ------------------------------------------------------------------ drawing

        void EnsureResources()
        {
            if (_white == null)
            {
                _white = new Texture2D(1, 1);
                _white.SetPixel(0, 0, Color.white);
                _white.Apply();
                _white.hideFlags = HideFlags.HideAndDontSave;
            }
            if (_circle == null) _circle = MakeDisc(96, false);
            if (_ring == null) _ring = MakeDisc(96, true);
            if (_pill == null) _pill = MakePill(128, 64);

            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = Mathf.RoundToInt(20 * _scale),
                    fontStyle = FontStyle.Bold,
                    clipping = TextClipping.Clip
                };
                _style.normal.textColor = Color.white;
            }
            if (_small == null)
            {
                _small = new GUIStyle(GUI.skin.label)
                {
                    fontSize = Mathf.RoundToInt(13 * _scale)
                };
                _small.normal.textColor = new Color(1f, 1f, 1f, 0.7f);
            }
        }

        static Texture2D MakeDisc(int size, bool ring)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            float r = size * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - r + 0.5f, dy = y - r + 0.5f;
                    float d = Mathf.Sqrt(dx * dx + dy * dy) / r;
                    float a;
                    if (ring) a = Mathf.Clamp01(1f - Mathf.Abs(d - 0.92f) / 0.08f);
                    else a = Mathf.Clamp01((1f - d) / 0.12f);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            }
            tex.Apply();
            tex.hideFlags = HideFlags.HideAndDontSave;
            return tex;
        }

        /// <summary>A rounded-rectangle (capsule) mask for the pill-shaped shoulders / Back / Start.</summary>
        static Texture2D MakePill(int w, int h)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            float r = h * 0.5f;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float xc = Mathf.Clamp(px, r, w - r);
                    float d = Mathf.Sqrt((px - xc) * (px - xc) + (py - h * 0.5f) * (py - h * 0.5f));
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01((r - d) / 1.5f)));
                }
            }
            tex.Apply();
            tex.hideFlags = HideFlags.HideAndDontSave;
            return tex;
        }

        void OnGUI()
        {
            EnsureResources();
            GUI.depth = -1000;

#if STEAM_LOGIN
            // Pre-game launch sequence: splash -> Steam sign-in (if needed) -> Steam Cloud save
            // reconciliation (cloud conflict dialog on top of it) -> subscribed mods progress.
            if (LaunchFlow.Current != LaunchFlow.Stage.Ready)
            {
                if (SteamCloud.HasConflict) { DrawLaunchBackdrop(); DrawCloudConflict(); return; }
                if (LaunchFlow.Current == LaunchFlow.Stage.Splash) { DrawSplashScreen(); return; }
                if (LaunchFlow.Current == LaunchFlow.Stage.Login) { DrawLoginGate(); return; }
                if (LaunchFlow.Current == LaunchFlow.Stage.Cloud) { DrawCloudReconcile(); return; }
                if (LaunchFlow.Current == LaunchFlow.Stage.Mods) { DrawModsProgress(); return; }
                return;
            }
            // Steam Cloud conflict dialog found by a periodic sync while playing (game frozen behind it).
            if (SteamCloud.HasConflict)
            {
                DrawCloudConflict();
                return;
            }
#endif

            // A connected physical controller is driven by Rewired's own Android input source; the
            // touch gamepad must not be drawn (and must not take touches) at the same time.
            if (!string.IsNullOrEmpty(DroidPlatform.ControllerNotice))
                GUI.Label(new Rect(0f, 84f * _scale, Screen.width, 28f * _scale), DroidPlatform.ControllerNotice, _small);
            if (DroidPlatform.OnScreenGamepad)
            {
                for (int i = 0; i < _sticks.Count; i++) DrawStick(_sticks[i]);

                // d-pad cross background: the four arm hit rects plus the centre square form a plus
                float dcx = 0f, dcy = 0f; int dn = 0;
                for (int i = 0; i < _buttons.Count; i++)
                {
                    var b = _buttons[i];
                    if (b.Shape != Shape.Dpad) continue;
                    var r = ScreenRect(b);
                    Blit(r, new Color(0.08f, 0.10f, 0.13f, 0.40f));
                    dcx += r.center.x; dcy += r.center.y; dn++;
                }
                if (dn > 0 && !_raidPanel)      // the raid row has no centre
                {
                    dcx /= dn; dcy /= dn;
                    float cs = PadCell * _scale;
                    Blit(new Rect(dcx - cs * 0.5f, dcy - cs * 0.5f, cs, cs), new Color(0.08f, 0.10f, 0.13f, 0.40f));
                }

                for (int i = 0; i < _buttons.Count; i++)
                    if (!Hidden(_buttons[i])) DrawButton(_buttons[i]);
            }

            DrawHudText();
#if THOR_DUAL
            DrawThorOptionsToggle();
#endif
#if !STEAM_LOGIN
            DrawModsUi();
#endif
            DrawTooltipSizeRow();
        }

#if STEAM_LOGIN
        // ------------------------------------------------------------------ steam login gate

        void TickLoginGate()
        {
            bool blocked = LaunchFlow.GameBlocked;
            if (blocked)
            {
                if (Time.unscaledTime >= _freezeScanAt)
                {
                    _freezeScanAt = Time.unscaledTime + 0.25f;
                    FreezeGame(true);
                }
                PollLoginKeyboard();
            }
            else
            {
                if (_wasBlocked || _frozenModes.Count > 0) FreezeGame(false);
                if (_wasBlocked)
                {
                    _loginPassword = "";
                    _loginCode = "";
                    _loginModePassword = false;
                    if (_loginKbd != null)
                    {
                        try { _loginKbd.active = false; } catch { }
                        _loginKbd = null;
                        _loginKbdField = -1;
                    }
                }
            }
            _wasBlocked = blocked;
        }

        /// <summary>
        /// Freeze the game while the login gate is up: the four game-mode MonoBehaviours are what run
        /// the game loop and UI.Process (all input is read from their Update), and the uGUI
        /// EventSystem's input module is what turns touches into button clicks. Disabling them stops
        /// both; TitleInputPressed/AnyKeyboardKeyPressed/DroidVirtualGamepad also check
        /// SteamAuth.Blocked themselves. Everything disabled here is re-enabled after login.
        /// </summary>
        void FreezeGame(bool freeze)
        {
            try
            {
                if (freeze)
                {
                    foreach (var m in Resources.FindObjectsOfTypeAll<MGSC.MainMenuGameMode>()) DisableBehaviour(m);
                    foreach (var m in Resources.FindObjectsOfTypeAll<MGSC.SpaceGameMode>()) DisableBehaviour(m);
                    foreach (var m in Resources.FindObjectsOfTypeAll<MGSC.DungeonGameMode>()) DisableBehaviour(m);
                    foreach (var m in Resources.FindObjectsOfTypeAll<MGSC.EndgameMode>()) DisableBehaviour(m);
                    var es = UnityEngine.EventSystems.EventSystem.current;
                    if (es != null)
                    {
                        DisableBehaviour(es);
                        var im = es.GetComponent<UnityEngine.EventSystems.BaseInputModule>();
                        if (im != null) DisableBehaviour(im);
                    }
                }
                else
                {
                    for (int i = 0; i < _frozenModes.Count; i++)
                    {
                        var b = _frozenModes[i];
                        if (b != null) b.enabled = true;
                    }
                    _frozenModes.Clear();
                }
            }
            catch (Exception e)
            {
                if (!_freezeErrLogged)
                {
                    _freezeErrLogged = true;
                    DroidLog.Write("steam gate: freeze: " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        void DisableBehaviour(Behaviour b)
        {
            if (b == null || !b.enabled) return;
            b.enabled = false;
            if (!_frozenModes.Contains(b)) _frozenModes.Add(b);
        }

        void PollLoginKeyboard()
        {
            if (_loginKbd == null) return;
            try
            {
                string t = _loginKbd.text;
                // While the keyboard is up mirror its text exactly (so clearing a field works); once it
                // closes accept only non-empty text, so a Back-dismissed keyboard cannot wipe a value.
                if (t != null && (t.Length > 0 || _loginKbd.active))
                {
                    if (_loginKbdField == 0) _loginAccount = t;
                    else if (_loginKbdField == 1) _loginPassword = t;
                    else if (_loginKbdField == 2) _loginCode = t;
                }
                if (!_loginKbd.active) { _loginKbd = null; _loginKbdField = -1; }
            }
            catch (Exception e)
            {
                DroidLog.Write("login kbd: " + e.Message);
                _loginKbd = null;
                _loginKbdField = -1;
            }
        }

        void OpenLoginKbd(int field)
        {
            try
            {
                string text = field == 0 ? _loginAccount : field == 1 ? _loginPassword : _loginCode;
                _loginKbd = TouchScreenKeyboard.Open(text ?? "", TouchScreenKeyboardType.Default, false, false, field == 1);
                _loginKbdField = field;
            }
            catch (Exception e) { DroidLog.Write("login kbd open: " + e.Message); }
        }

        // palette: the dark Steam client sign-in dialog
        static readonly Color ColCard = new Color(0.106f, 0.122f, 0.137f, 1f);      // #1b1f23
        static readonly Color ColCardLine = new Color(0.16f, 0.19f, 0.22f, 1f);
        static readonly Color ColField = new Color(0.196f, 0.220f, 0.259f, 1f);     // #323842
        static readonly Color ColFieldLine = new Color(0.36f, 0.40f, 0.45f, 1f);
        static readonly Color ColBlue = new Color(0.400f, 0.753f, 0.957f, 1f);      // #66c0f4
        static readonly Color ColGrey = new Color(0.561f, 0.596f, 0.627f, 1f);      // #8f98a0
        static readonly Color ColText = new Color(0.93f, 0.95f, 0.97f, 1f);
        static readonly Color ColErr = new Color(1f, 0.42f, 0.36f, 1f);

        void EnsureLoginStyles()
        {
            if (_lgBlue != null) return;
            float s = _scale;
            _lgBlue = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(12.5f * s), fontStyle = FontStyle.Bold };
            _lgBlue.normal.textColor = ColBlue;
            _lgGrey = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(12f * s) };
            _lgGrey.normal.textColor = ColGrey;
            _lgWhite = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(17 * s), alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };
            _lgWhite.normal.textColor = ColText;
            _lgPh = new GUIStyle(_lgWhite);
            _lgPh.normal.textColor = new Color(0.50f, 0.55f, 0.60f, 1f);
            _lgSmall = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(13 * s), wordWrap = true, alignment = TextAnchor.UpperCenter };
            _lgSmall.normal.textColor = ColGrey;
            _lgSmallLeft = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(13 * s), wordWrap = true };
            _lgSmallLeft.normal.textColor = ColGrey;
            _lgErr = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(13.5f * s), wordWrap = true, alignment = TextAnchor.LowerCenter };
            _lgErr.normal.textColor = ColErr;
            _lgBrand = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(25 * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            _lgBrand.normal.textColor = ColText;
            _lgBrandR = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(9 * s) };
            _lgBrandR.normal.textColor = ColText;
            _lgBtnText = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(16 * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _lgBtnText.normal.textColor = Color.white;
            _lgLink = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(13 * s), alignment = TextAnchor.MiddleCenter };
            _lgLink.normal.textColor = ColGrey;
            _lgLink.hover.textColor = ColBlue;
            _lgLink.active.textColor = Color.white;
            _lgCheck = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(13.5f * s), alignment = TextAnchor.MiddleLeft };
            _lgCheck.normal.textColor = new Color(0.78f, 0.82f, 0.86f, 1f);
            _lgVersion = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(11 * s), alignment = TextAnchor.MiddleRight };
            _lgVersion.normal.textColor = new Color(1f, 1f, 1f, 0.35f);
            if (_lgGradPrimary == null)
            {
                var tex = new Texture2D(1, 64, TextureFormat.RGBA32, false);
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.hideFlags = HideFlags.HideAndDontSave;
                Color top = new Color(0.435f, 0.745f, 1f, 1f);      // light blue top
                Color bot = new Color(0.235f, 0.435f, 0.890f, 1f);  // deeper blue bottom
                for (int y = 0; y < 64; y++)
                    tex.SetPixel(0, y, Color.Lerp(bot, top, y / 63f));
                tex.Apply();
                _lgGradPrimary = tex;
            }
        }

        void DrawLoginGate()
        {
            EnsureLoginStyles();
            float s = _scale;
            // pre-game screen: opaque launch backdrop (the game is still at bootstrap behind it)
            DrawLaunchBackdrop();

            float cw = Mathf.Min(Screen.width * 0.93f, 900f * s);
            float ch = Mathf.Min(Screen.height * 0.93f, 500f * s);
            var card = new Rect((Screen.width - cw) * 0.5f, (Screen.height - ch) * 0.5f, cw, ch);
            Blit(card, ColCard);
            float bw1 = Mathf.Max(1f, 1.5f * s);
            Blit(new Rect(card.x, card.y, card.width, bw1), new Color(0.26f, 0.31f, 0.36f, 1f));
            Blit(new Rect(card.x, card.yMax - bw1, card.width, bw1), new Color(0.05f, 0.06f, 0.07f, 1f));
            Blit(new Rect(card.x, card.y, bw1, card.height), ColCardLine);
            Blit(new Rect(card.xMax - bw1, card.y, bw1, card.height), ColCardLine);

            float pad = 30f * s;
            DrawSteamBrand(card.x + pad + 6f * s, card.y + 22f * s, s);

            float colTop = card.y + 94f * s;
            float leftX = card.x + 36f * s;
            float leftW = card.width * 0.44f;
            float rightX = card.x + card.width * 0.515f;
            float rightW = card.xMax - 30f * s - rightX;
            Blit(new Rect(rightX - 18f * s, colTop - 10f * s, Mathf.Max(1f, 1f * s), card.height - (colTop - card.y) - 20f * s),
                new Color(0.17f, 0.20f, 0.23f, 1f));

            DrawLoginLeft(leftX, colTop, leftW, s);
            DrawLoginRight(rightX, colTop, rightW, card.yMax - 26f * s, s);

            if (!string.IsNullOrEmpty(SteamAuth.Error))
            {
                float ew = card.width - 60f * s;
                float eh = Mathf.Max(20f * s, _lgErr.CalcHeight(new GUIContent(SteamAuth.Error), ew));
                GUI.Label(new Rect(card.x + 30f * s, card.yMax - 14f * s - eh, ew, eh), SteamAuth.Error, _lgErr);
            }

            GUI.Label(new Rect(Screen.width - 420f * s, Screen.height - 24f * s, 410f * s, 18f * s),
                "port " + PortVersion.Text, _lgVersion);
        }

        /// <summary>The Steam disc + wordmark of the real sign-in dialog (drawn, no image assets).</summary>
        void DrawSteamBrand(float x, float y, float s)
        {
            float d = 46f * s;
            var disc = new Rect(x, y, d, d);
            Color ink = new Color(0.93f, 0.95f, 0.97f, 1f);
            var old = GUI.color;
            GUI.color = ink;
            GUI.DrawTexture(disc, _circle);
            GUI.color = old;
            Vector2 c = new Vector2(disc.center.x, disc.center.y);
            Vector2 c1 = c + new Vector2(5.5f * s, -5.5f * s);
            Vector2 c2 = c + new Vector2(-5.5f * s, 6.5f * s);
            float ang = Mathf.Atan2(c2.y - c1.y, c2.x - c1.x) * Mathf.Rad2Deg;
            float len = Vector2.Distance(c1, c2);
            var oldM = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(new Vector3(c1.x, c1.y, 0), Quaternion.Euler(0, 0, ang), Vector3.one);
            Blit(new Rect(0f, -2.6f * s, len, 5.2f * s), ColCard);
            GUI.matrix = oldM;
            // the two crank circles (cut-outs in the card colour)
            old = GUI.color;
            GUI.color = ColCard;
            float ring1 = 22f * s;
            GUI.DrawTexture(new Rect(c1.x - ring1 * 0.5f, c1.y - ring1 * 0.5f, ring1, ring1), _ring);
            float ring2 = 15f * s;
            GUI.DrawTexture(new Rect(c2.x - ring2 * 0.5f, c2.y - ring2 * 0.5f, ring2, ring2), _ring);
            GUI.color = old;

            // wordmark, letter by letter for the wide Steam look
            float tx = x + d + 14f * s;
            float ty = y + 4f * s;
            foreach (char ch in "STEAM")
            {
                string g = ch.ToString();
                var sz = _lgBrand.CalcSize(new GUIContent(g));
                GUI.Label(new Rect(tx, ty, sz.x + 6f * s, 38f * s), g, _lgBrand);
                tx += sz.x + 3f * s;
            }
            GUI.Label(new Rect(tx + 2f * s, ty + 2f * s, 20f * s, 16f * s), "\u00AE", _lgBrandR);
        }

        void DrawLoginLeft(float x, float y, float w, float s)
        {
            float yy = y;
            bool checking = SteamAuth.Checking;
            if (SteamAuth.NeedCode)
            {
                GUI.Label(new Rect(x, yy, w, 20f * s), "STEAM GUARD", _lgBlue);
                yy += 24f * s;
                GUI.Label(new Rect(x, yy, w, 40f * s), SteamAuth.CodeHint, _lgSmallLeft);
                yy += 46f * s;
                if (LoginField(new Rect(x, yy, w, 40f * s), _loginCode, false)) OpenLoginKbd(2);
                yy += 48f * s;
                float sbw = Mathf.Min(w * 0.72f, 300f * s);
                if (SteamButton(new Rect(x + (w - sbw) * 0.5f, yy, sbw, 40f * s), "SUBMIT", true, string.IsNullOrEmpty(_loginCode)))
                {
                    if (!string.IsNullOrEmpty(_loginCode)) SteamAuth.SubmitGuardCode(_loginCode);
                }
                yy += 48f * s;
                if (!string.IsNullOrEmpty(SteamAuth.Status))
                {
                    GUI.Label(new Rect(x, yy, w, 34f * s), SteamAuth.Status, _lgSmall);
                    yy += 26f * s;
                }
                if (!checking && SteamLink(new Rect(x, yy, w, 22f * s), "Use the QR code instead"))
                {
                    _loginCode = "";
                    _loginModePassword = false;
                    SteamAuth.SwitchToQr();
                }
                return;
            }

            GUI.Label(new Rect(x, yy, w, 20f * s), "SIGN IN WITH ACCOUNT NAME", _lgBlue);
            yy += 23f * s;
            if (LoginField(new Rect(x, yy, w, 40f * s), _loginAccount, false)) OpenLoginKbd(0);
            yy += 44f * s;
            GUI.Label(new Rect(x, yy, w, 18f * s), "PASSWORD", _lgGrey);
            yy += 20f * s;
            if (LoginField(new Rect(x, yy, w, 40f * s), _loginPassword, true)) OpenLoginKbd(1);
            yy += 44f * s;

            // remember me
            var box = new Rect(x, yy + 2f * s, 18f * s, 18f * s);
            DrawCheckbox(box, SteamAuth.RememberMe, s);
            GUI.Label(new Rect(box.xMax + 9f * s, yy + 1f * s, 220f * s, 22f * s), "Remember me", _lgCheck);
            if (GUI.Button(new Rect(x, yy, 200f * s, 24f * s), "", GUIStyle.none))
                SteamAuth.RememberMe = !SteamAuth.RememberMe;
            yy += 30f * s;

            float bw = Mathf.Min(w * 0.72f, 300f * s);
            bool canSignIn = !checking && !string.IsNullOrEmpty(_loginAccount) && !string.IsNullOrEmpty(_loginPassword);
            if (SteamButton(new Rect(x + (w - bw) * 0.5f, yy, bw, 42f * s), "SIGN IN", true, !canSignIn))
            {
                if (canSignIn)
                {
                    _loginModePassword = true;
                    SteamAuth.StartPassword(_loginAccount, _loginPassword);
                }
            }
            yy += 50f * s;
            if (!string.IsNullOrEmpty(SteamAuth.Status) && _loginModePassword)
            {
                GUI.Label(new Rect(x, yy, w, 36f * s), SteamAuth.Status, _lgSmall);
                yy += 26f * s;
            }
            if (SteamLink(new Rect(x, yy, w, 22f * s), "Help, I can't sign in"))
                _lgHelpOpen = !_lgHelpOpen;
            yy += 24f * s;
            if (_lgHelpOpen)
            {
                GUI.Label(new Rect(x, yy, w, 70f * s),
                    "Use the QR code with the Steam Mobile App, or type your Steam account name and password above. If Steam asks for a Steam Guard code, enter the one from your email or mobile app. Forgotten passwords can be reset at help.steampowered.com.",
                    _lgSmallLeft);
            }
        }

        void DrawLoginRight(float x, float y, float w, float bottom, float s)
        {
            float yy = y;
            GUI.Label(new Rect(x, yy, w, 20f * s), "OR SIGN IN WITH QR", _lgBlue);
            yy += 22f * s;
            if (SteamAuth.Checking)
            {
                GUI.Label(new Rect(x, yy + 54f * s, w, 44f * s), "Checking your Steam sign-in...", _lgSmall);
                return;
            }
            var qr = SteamAuth.Qr;
            float qsize = Mathf.Min(w - 16f * s, 230f * s);
            float qx = x + (w - qsize) * 0.5f;
            if (qr != null && !SteamAuth.NeedCode)
            {
                float border = 10f * s;
                Blit(new Rect(qx, yy, qsize + border * 2f, qsize + border * 2f), Color.white);
                var tex = QrTexture(qr);
                if (tex != null)
                    GUI.DrawTexture(new Rect(qx + border, yy + border, qsize, qsize), tex, ScaleMode.ScaleToFit, false);
                yy += qsize + border * 2f + 12f * s;
                GUI.Label(new Rect(x, yy, w, 40f * s), "Use the Steam Mobile App to sign in via QR code", _lgSmall);
                yy += 38f * s;
                if (SteamLink(new Rect(x, yy, w, 22f * s), "Refresh QR code")) SteamAuth.StartQr();
            }
            else
            {
                GUI.Label(new Rect(x, yy + 76f * s, w, 44f * s), "QR sign-in is not active", _lgSmall);
                yy += 156f * s;
                if (SteamLink(new Rect(x, yy, w, 24f * s), "Show QR code"))
                {
                    _loginCode = "";
                    _loginModePassword = false;
                    SteamAuth.SwitchToQr();
                }
            }
        }

        /// <summary>
        /// A tap-to-type form field (draws like Steam's dark input box). Deliberately not GUI.TextField:
        /// on Android the IMGUI text field opens its own keyboard and clears the value when that
        /// keyboard is dismissed with Back, which fights the TouchScreenKeyboard PollLoginKeyboard drives.
        /// </summary>
        bool LoginField(Rect r, string value, bool mask)
        {
            bool empty = string.IsNullOrEmpty(value);
            Blit(r, ColField);
            float line = Mathf.Max(1f, 1f * _scale);
            Blit(new Rect(r.x, r.y, r.width, line), new Color(0.08f, 0.10f, 0.12f, 1f));
            Blit(new Rect(r.x, r.yMax - line, r.width, line), ColFieldLine);
            string shown;
            if (empty) shown = "(tap to type)";
            else if (mask) shown = new string('\u2022', Mathf.Min(value.Length, 32));
            else shown = value;
            var old = GUI.color;
            var style = empty ? _lgPh : _lgWhite;
            var inner = new Rect(r.x + 10f * _scale, r.y, r.width - 16f * _scale, r.height);
            GUI.Label(inner, shown, style);
            GUI.color = old;
            return GUI.Button(r, GUIContent.none, GUIStyle.none);
        }

        bool SteamButton(Rect r, string text, bool primary, bool disabled)
        {
            bool hover = !disabled && r.Contains(Event.current.mousePosition);
            if (primary)
            {
                var old = GUI.color;
                GUI.color = hover ? Color.white : new Color(0.93f, 0.95f, 0.99f, 1f);
                GUI.DrawTexture(r, _lgGradPrimary, ScaleMode.StretchToFill, false);
                GUI.color = old;
            }
            else
            {
                Blit(r, hover ? new Color(0.24f, 0.28f, 0.33f, 1f) : new Color(0.18f, 0.21f, 0.25f, 1f));
            }
            GUI.Label(r, text, _lgBtnText);
            if (disabled) return false;
            return GUI.Button(r, GUIContent.none, GUIStyle.none);
        }

        bool SteamLink(Rect r, string text)
        {
            return GUI.Button(r, text, _lgLink);
        }

        void DrawCheckbox(Rect box, bool on, float s)
        {
            Blit(box, new Color(0.20f, 0.23f, 0.27f, 1f));
            float line = Mathf.Max(1f, 1f * s);
            Blit(new Rect(box.x, box.y, box.width, line), new Color(0.36f, 0.41f, 0.46f, 1f));
            Blit(new Rect(box.x, box.yMax - line, box.width, line), new Color(0.08f, 0.10f, 0.12f, 1f));
            if (!on) return;
            Vector2 c = new Vector2(box.center.x, box.center.y);
            var oldM = GUI.matrix;
            Color tick = new Color(0.95f, 0.97f, 1f, 1f);
            // short stroke (-6,0) -> (-1,5) and long stroke (-1,5) -> (7,-5), in the box's centre space
            GUI.matrix = Matrix4x4.TRS(new Vector3(c.x - 3.5f * s, c.y + 2.5f * s, 0), Quaternion.Euler(0, 0, 45f), Vector3.one);
            Blit(new Rect(-3.6f * s, -1.2f * s, 7.2f * s, 2.4f * s), tick);
            GUI.matrix = Matrix4x4.TRS(new Vector3(c.x + 3f * s, c.y, 0), Quaternion.Euler(0, 0, -51.3f), Vector3.one);
            Blit(new Rect(-6.4f * s, -1.2f * s, 12.8f * s, 2.4f * s), tick);
            GUI.matrix = oldM;
        }

        Texture2D QrTexture(SteamAuth.QrData qr)
        {
            if (_qrTex != null && _qrTexSize == qr.Size && _qrTexBits == qr.Bits) return _qrTex;
            if (_qrTex != null)
            {
                try { UnityEngine.Object.Destroy(_qrTex); } catch { }
                _qrTex = null;
            }
            try
            {
                int quiet = 4;
                int n = qr.Size + quiet * 2;
                var tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
                tex.filterMode = FilterMode.Point;
                tex.wrapMode = TextureWrapMode.Clamp;
                var px = new Color32[n * n];
                for (int row = 0; row < n; row++)
                {
                    int qy = row - quiet;
                    int py = n - 1 - row;             // texture row 0 is the bottom
                    for (int col = 0; col < n; col++)
                    {
                        int qx = col - quiet;
                        bool dark = false;
                        if (qx >= 0 && qx < qr.Size && qy >= 0 && qy < qr.Size)
                            dark = qr.Bits[qy * qr.Size + qx] == '1';
                        px[py * n + col] = dark ? new Color32(0, 0, 0, 255) : new Color32(255, 255, 255, 255);
                    }
                }
                tex.SetPixels32(px);
                tex.Apply();
                tex.hideFlags = HideFlags.HideAndDontSave;
                _qrTex = tex;
                _qrTexSize = qr.Size;
                _qrTexBits = qr.Bits;
            }
            catch (Exception e)
            {
                DroidLog.Write("steam gate: qr texture: " + e.Message);
            }
            return _qrTex;
        }

        // ------------------------------------------------------------------ launch sequence screens (steam build)

        void EnsureLaunchStyles()
        {
            if (_lfTitle != null) return;
            float s = _scale;
            _lfTitle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(27 * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };
            _lfTitle.normal.textColor = ColText;
            _lfSub = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(14 * s), alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };
            _lfSub.normal.textColor = ColGrey;
            _lfBody = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(15.5f * s), wordWrap = true, alignment = TextAnchor.UpperLeft };
            _lfBody.normal.textColor = new Color(0.86f, 0.90f, 0.94f, 1f);
            _lfSmallLeft = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(12.5f * s), alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };
            _lfSmallLeft.normal.textColor = ColGrey;
            _lfSmallCenter = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(13 * s), alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip };
            _lfSmallCenter.normal.textColor = ColGrey;
            _lfErr = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(14f * s), wordWrap = true, alignment = TextAnchor.UpperLeft };
            _lfErr.normal.textColor = ColErr;
            _lfPct = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(12.5f * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            _lfPct.normal.textColor = ColBlue;
            _lfBtn = new GUIStyle(GUI.skin.button) { fontSize = Mathf.RoundToInt(13.5f * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip };
            _lfVer = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(11 * s), alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip };
            _lfVer.normal.textColor = new Color(0.56f, 0.60f, 0.63f, 0.9f);
            _lfBrand = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(58 * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip };
            _lfBrand.normal.textColor = new Color(0.94f, 0.96f, 0.98f, 1f);
            _lfBrandShadow = new GUIStyle(_lfBrand);
            _lfBrandShadow.normal.textColor = new Color(0f, 0f, 0f, 0.65f);
            _lfSplashSub = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(13 * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, clipping = TextClipping.Clip };
            _lfSplashSub.normal.textColor = ColBlue;
            if (_lfBackdrop == null) _lfBackdrop = MakeVerticalGradient(new Color(0.032f, 0.046f, 0.066f, 1f), new Color(0.008f, 0.011f, 0.016f, 1f));
        }

        static Texture2D MakeVerticalGradient(Color top, Color bottom)
        {
            var tex = new Texture2D(4, 64, TextureFormat.RGBA32, false);
            for (int y = 0; y < 64; y++)
            {
                Color c = Color.Lerp(bottom, top, y / 63f);
                for (int x = 0; x < 4; x++) tex.SetPixel(x, y, c);
            }
            tex.Apply();
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.hideFlags = HideFlags.HideAndDontSave;
            return tex;
        }

        /// <summary>Opaque dark backdrop shared by the pre-game screens (the game is at its bootstrap behind).</summary>
        void DrawLaunchBackdrop()
        {
            EnsureLaunchStyles();
            var old = GUI.color;
            GUI.color = Color.white;
            GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), _lfBackdrop, ScaleMode.StretchToFill, false);
            GUI.color = old;
            float gw = Mathf.Min(Screen.width, Screen.height) * 1.35f;
            var glow = new Rect((Screen.width - gw) * 0.5f, (Screen.height - gw * 0.70f) * 0.5f, gw, gw * 0.70f);
            GUI.color = new Color(0.30f, 0.55f, 0.90f, 0.07f);
            GUI.DrawTexture(glow, _circle, ScaleMode.StretchToFill, true);
            GUI.color = old;
        }

        /// <summary>A thin progress bar: determinate fill when progress &gt; 0, otherwise a sliding segment while busy.</summary>
        void DrawLaunchBar(Rect bar, float progress, bool busy, float time)
        {
            float s = _scale;
            Blit(bar, new Color(0.055f, 0.075f, 0.100f, 1f));
            float inset = Mathf.Max(1.5f, 1.5f * s);
            var inner = new Rect(bar.x + inset, bar.y + inset, Mathf.Max(0f, bar.width - 2f * inset), Mathf.Max(0f, bar.height - 2f * inset));
            if (inner.width <= 0f || inner.height <= 0f) return;
            progress = Mathf.Clamp01(progress);
            if (progress > 0f)
            {
                Blit(new Rect(inner.x, inner.y, inner.width * progress, inner.height), ColBlue);
                return;
            }
            if (!busy) return;
            float seg = Mathf.Min(inner.width, Mathf.Max(inner.width * 0.26f, 80f * s));
            float travel = inner.width + seg;
            float x = inner.x - seg + travel * Mathf.Repeat(time * 0.55f, 1f);
            float x0 = Mathf.Max(inner.x, x), x1 = Mathf.Min(inner.x + inner.width, x + seg);
            if (x1 > x0)
                Blit(new Rect(x0, inner.y, x1 - x0, inner.height), new Color(ColBlue.r, ColBlue.g, ColBlue.b, 0.85f));
        }

        void DrawSplashScreen()
        {
            EnsureLaunchStyles();
            DrawLaunchBackdrop();
            float s = _scale;
            float cx = Screen.width * 0.5f, cy = Screen.height * 0.43f;

            float gw = Mathf.Min(Screen.width, Screen.height) * 1.5f;
            var old = GUI.color;
            GUI.color = new Color(0.25f, 0.50f, 0.85f, 0.10f);
            GUI.DrawTexture(new Rect(cx - gw * 0.5f, cy - gw * 0.30f, gw, gw * 0.60f), _circle, ScaleMode.StretchToFill, true);
            GUI.color = old;

            var title = new Rect(0f, cy - 70f * s, Screen.width, 82f * s);
            GUI.Label(new Rect(title.x + 3f * s, title.y + 3f * s, title.width, title.height), "QUASIMORPH", _lfBrandShadow);
            GUI.Label(title, "QUASIMORPH", _lfBrand);
            GUI.Label(new Rect(0f, cy + 16f * s, Screen.width, 24f * s), "A N D R O I D   P O R T   ·   S T E A M", _lfSplashSub);
            float lw = 220f * s;
            Blit(new Rect(cx - lw * 0.5f, cy + 52f * s, lw, Mathf.Max(1.5f, 2f * s)), new Color(0.40f, 0.75f, 0.96f, 0.9f));

            int dots = 1 + ((int)(Time.unscaledTime * 2.2f) % 3);
            GUI.Label(new Rect(0f, cy + 72f * s, Screen.width, 24f * s), "Starting" + new string('.', dots), _lfSmallCenter);
            GUI.Label(new Rect(0f, Screen.height - 36f * s, Screen.width, 20f * s), "port " + PortVersion.Text, _lfVer);
        }

        void DrawCloudReconcile()
        {
            EnsureLaunchStyles();
            DrawLaunchBackdrop();
            float s = _scale, now = Time.unscaledTime;
            float pw = Mathf.Min(Screen.width * 0.93f, 820f * s);
            float ph = Mathf.Min(Screen.height * 0.93f, 400f * s);
            var panel = new Rect((Screen.width - pw) * 0.5f, (Screen.height - ph) * 0.5f, pw, ph);
            Blit(panel, new Color(0.118f, 0.165f, 0.220f, 1f));
            Blit(new Rect(panel.x, panel.y, panel.width, Mathf.Max(1f, 1.5f * s)), new Color(0.24f, 0.32f, 0.42f, 1f));

            float pad = 34f * s;
            float x = panel.x + pad, w = panel.width - 2f * pad, y = panel.y + pad;
            var old = GUI.color;
            GUI.color = Color.white;
            if (_ccCloud == null) _ccCloud = MakeCloudIcon();
            GUI.DrawTexture(new Rect(x, y, 54f * s, 54f * s), _ccCloud, ScaleMode.ScaleToFit, true);
            GUI.color = old;
            GUI.Label(new Rect(x + 68f * s, y - 2f * s, w - 68f * s, 38f * s), "STEAM CLOUD", _lfTitle);
            GUI.Label(new Rect(x + 68f * s, y + 34f * s, w - 68f * s, 22f * s), "Reconciling saved games", _lfSub);
            y += 86f * s;

            if (!string.IsNullOrEmpty(SteamAuth.AccountName))
            {
                GUI.Label(new Rect(x, y, w, 20f * s), "Signed in as " + SteamAuth.AccountName, _lfSmallLeft);
                y += 28f * s;
            }

            bool err = false;
            string status;
            if (!SteamAuth.Verified)
            {
                status = "Verifying your Steam account and game ownership...";
            }
            else if (!LaunchFlow.CloudStarted)
            {
                status = "Checking saved games...";
            }
            else if (SteamCloud.Busy)
            {
                status = string.IsNullOrEmpty(SteamCloud.Status) ? "Syncing saved games..." : SteamCloud.Status;
            }
            else if (SteamCloud.LastOk)
            {
                status = "Saved games are up to date.";
            }
            else
            {
                status = string.IsNullOrEmpty(SteamCloud.LastResult) ? "Steam Cloud could not be reached." : SteamCloud.LastResult;
                err = true;
            }
            GUI.Label(new Rect(x, y, w, 66f * s), status, err ? _lfErr : _lfBody);

            bool busy = SteamAuth.Verified && SteamCloud.Busy;
            float prog = busy ? SteamCloud.Progress : (SteamCloud.LastOk ? 1f : 0f);
            var bar = new Rect(x, panel.yMax - pad - 12f * s, w, Mathf.Max(5f, 7f * s));
            DrawLaunchBar(bar, prog, busy, now);
            if (busy && prog > 0f)
                GUI.Label(new Rect(x, bar.y - 25f * s, w, 20f * s), Mathf.RoundToInt(Mathf.Clamp01(prog) * 100f) + "%", _lfPct);
        }

        void DrawModsProgress()
        {
            EnsureLaunchStyles();
            DrawLaunchBackdrop();
            float s = _scale, now = Time.unscaledTime;
            float pw = Mathf.Min(Screen.width * 0.93f, 820f * s);
            float ph = Mathf.Min(Screen.height * 0.93f, 420f * s);
            var panel = new Rect((Screen.width - pw) * 0.5f, (Screen.height - ph) * 0.5f, pw, ph);
            Blit(panel, new Color(0.118f, 0.165f, 0.220f, 1f));
            Blit(new Rect(panel.x, panel.y, panel.width, Mathf.Max(1f, 1.5f * s)), new Color(0.24f, 0.32f, 0.42f, 1f));

            float pad = 34f * s;
            float x = panel.x + pad, w = panel.width - 2f * pad, y = panel.y + pad;
            var old = GUI.color;
            GUI.color = Color.white;
            if (_ccDrive == null) _ccDrive = MakeDriveIcon();
            GUI.DrawTexture(new Rect(x, y, 54f * s, 54f * s), _ccDrive, ScaleMode.ScaleToFit, true);
            GUI.color = old;
            GUI.Label(new Rect(x + 68f * s, y - 2f * s, w - 68f * s, 38f * s), "STEAM WORKSHOP", _lfTitle);
            GUI.Label(new Rect(x + 68f * s, y + 34f * s, w - 68f * s, 22f * s), "Updating subscribed mods", _lfSub);
            y += 86f * s;

            bool busy = SteamWorkshop.SyncBusy;
            bool hasResult = SteamWorkshop.SyncResult != null;
            bool doneOk = !busy && hasResult && SteamWorkshop.SyncResultOk;
            bool failed = !busy && hasResult && !SteamWorkshop.SyncResultOk;

            string status;
            if (busy) status = string.IsNullOrEmpty(SteamWorkshop.SyncStatus) ? "Checking subscriptions..." : SteamWorkshop.SyncStatus;
            else if (doneOk) status = string.IsNullOrEmpty(SteamWorkshop.SyncSummary) ? "Subscribed mods are up to date." : SteamWorkshop.SyncSummary;
            else if (failed) status = SteamWorkshop.SyncResult;
            else status = "Checking subscriptions...";
            if (failed) GUI.Label(new Rect(x, y, w, 84f * s), status, _lfErr);
            else GUI.Label(new Rect(x, y, w, 84f * s), status, _lfBody);
            if (doneOk)
                GUI.Label(new Rect(x, y + 70f * s, w, 20f * s), "Starting the game...", _lfSmallLeft);

            if (failed)
            {
                // retry / continue anyway (bottom right)
                float bh = 40f * s, bwRetry = 120f * s, bwCont = 210f * s, gap = 12f * s;
                var cont = new Rect(panel.xMax - pad - bwCont, panel.yMax - pad - bh, bwCont, bh);
                var retry = new Rect(cont.x - gap - bwRetry, cont.y, bwRetry, bh);
                var oldc = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.30f, 0.60f, 0.92f, 1f);
                bool doRetry = GUI.Button(retry, "RETRY", _lfBtn);
                GUI.backgroundColor = new Color(0.72f, 0.76f, 0.80f, 1f);
                bool doCont = GUI.Button(cont, "CONTINUE ANYWAY", _lfBtn);
                GUI.backgroundColor = oldc;
                if (doRetry) LaunchFlow.RetryMods();
                else if (doCont) LaunchFlow.ContinueMods();
            }
            else
            {
                float prog = busy ? SteamWorkshop.SyncProgress : (doneOk ? 1f : 0f);
                var bar = new Rect(x, panel.yMax - pad - 12f * s, w, Mathf.Max(5f, 7f * s));
                DrawLaunchBar(bar, prog, busy, now);
                if (busy && prog > 0f)
                    GUI.Label(new Rect(x, bar.y - 25f * s, w, 20f * s), Mathf.RoundToInt(Mathf.Clamp01(prog) * 100f) + "%", _lfPct);
            }
        }

        // ------------------------------------------------------------------ Steam Cloud conflict dialog

        void EnsureConflictStyles()
        {
            if (_ccTitle != null) return;
            float s = _scale;
            _ccTitle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(28 * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            _ccTitle.normal.textColor = new Color(0.93f, 0.95f, 0.97f, 1f);
            _ccBody = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(15 * s), wordWrap = true };
            _ccBody.normal.textColor = new Color(0.80f, 0.86f, 0.91f, 1f);
            _ccCardTitle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(18 * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            _ccCardTitle.normal.textColor = new Color(0.93f, 0.95f, 0.97f, 1f);
            _ccCardSub = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(14.5f * s), alignment = TextAnchor.MiddleLeft };
            _ccCardSub.normal.textColor = new Color(0.66f, 0.75f, 0.83f, 1f);
            _ccNote = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(13f * s), wordWrap = true, alignment = TextAnchor.MiddleLeft };
            _ccNote.normal.textColor = new Color(0.66f, 0.75f, 0.83f, 1f);
            _ccCancel = new GUIStyle(GUI.skin.button) { fontSize = Mathf.RoundToInt(15 * s) };
            _ccBang = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(21 * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _ccBang.normal.textColor = new Color(0.118f, 0.165f, 0.220f, 1f);
            if (_ccCloud == null) _ccCloud = MakeCloudIcon();
            if (_ccDrive == null) _ccDrive = MakeDriveIcon();
        }

        static string ConflictTime(long unix)
        {
            if (unix <= 0) return "(unknown)";
            var dt = DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime;
            return dt.ToString("dddd, MMMM d, yyyy 'at' h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        }

        void DrawCloudConflict()
        {
            EnsureConflictStyles();
            float s = _scale;
            Blit(new Rect(0, 0, Screen.width, Screen.height), new Color(0.016f, 0.024f, 0.035f, 0.88f));

            float pw = Mathf.Min(Screen.width * 0.93f, 940f * s);
            float ph = Mathf.Min(Screen.height * 0.93f, 560f * s);
            var panel = new Rect((Screen.width - pw) * 0.5f, (Screen.height - ph) * 0.5f, pw, ph);
            Blit(panel, new Color(0.118f, 0.165f, 0.220f, 1f));
            float pad = 32f * s;
            float x = panel.x + pad, w = panel.width - 2 * pad, y = panel.y + pad;

            // header: white disc with "!" + CLOUD CONFLICT
            float ic = 36f * s;
            var icRect = new Rect(x, y + 2f * s, ic, ic);
            var oldc = GUI.color;
            GUI.color = new Color(0.93f, 0.95f, 0.97f, 1f);
            GUI.DrawTexture(icRect, _circle);
            GUI.color = oldc;
            GUI.Label(icRect, "!", _ccBang);
            GUI.Label(new Rect(x + ic + 14f * s, y - 2f * s, w - ic - 14f * s, 44f * s), "CLOUD CONFLICT", _ccTitle);
            y += 54f * s;

            GUI.Label(new Rect(x, y, w, 72f * s),
                "Your local Quasimorph save data conflicts with what is stored in the Steam Cloud. Whichever save data you choose to keep will be synced to this device and the cloud. The option you choose not to keep will be overwritten.",
                _ccBody);
            y += 82f * s;

            float cardH = 100f * s;
            if (ConflictCard(new Rect(x, y, w, cardH), true)) SteamCloud.ResolveConflictCloud();
            y += cardH + 18f * s;
            if (ConflictCard(new Rect(x, y, w, cardH), false)) SteamCloud.ResolveConflictLocal();
            y += cardH + 22f * s;

            float cw = 122f * s, ch = 38f * s;
            if (GUI.Button(new Rect(x + w - cw, panel.yMax - pad - ch, cw, ch), "Cancel", _ccCancel))
                SteamCloud.CancelConflict();
            GUI.Label(new Rect(x, panel.yMax - pad - 56f * s, w - cw - 18f * s, 54f * s),
                "Cancel skips cloud sync for now; it will retry automatically.", _ccNote);
        }

        bool ConflictCard(Rect r, bool cloud)
        {
            float s = _scale;
            bool hover = r.Contains(Event.current.mousePosition);
            Blit(r, hover ? new Color(0.215f, 0.300f, 0.400f, 1f) : new Color(0.180f, 0.255f, 0.350f, 1f));
            float line = Mathf.Max(1f, 1f * s);
            Blit(new Rect(r.x, r.y, r.width, line), new Color(0.30f, 0.40f, 0.50f, 1f));
            Blit(new Rect(r.x, r.yMax - line, r.width, line), new Color(0.10f, 0.14f, 0.19f, 1f));

            float isz = 56f * s;
            var ir = new Rect(r.x + 22f * s, r.y + (r.height - isz) * 0.5f, isz, isz);
            var oldc = GUI.color;
            GUI.color = new Color(0.93f, 0.95f, 0.97f, 1f);
            if (cloud) { var t = _ccCloud; if (t != null) GUI.DrawTexture(ir, t, ScaleMode.ScaleToFit, true); }
            else { var t = _ccDrive; if (t != null) GUI.DrawTexture(ir, t, ScaleMode.ScaleToFit, true); }
            GUI.color = oldc;
            float tx = ir.xMax + 18f * s, tw = r.xMax - tx - 12f * s;
            GUI.Label(new Rect(tx, r.y + 22f * s, tw, 28f * s), cloud ? "Cloud Save" : "Local Save", _ccCardTitle);
            long t2 = cloud ? SteamCloud.ConflictCloudTime : SteamCloud.ConflictLocalTime;
            GUI.Label(new Rect(tx, r.y + 52f * s, tw, 24f * s), "Modified " + ConflictTime(t2), _ccCardSub);
            return GUI.Button(r, GUIContent.none, GUIStyle.none);
        }

        // ---- icons (procedural: white shapes with transparent cut-outs)

        static bool InDisc(float x, float y, float cx, float cy, float r)
        {
            float dx = x - cx, dy = y - cy;
            return dx * dx + dy * dy <= r * r;
        }

        static bool InEllipse(float x, float y, float cx, float cy, float rx, float ry)
        {
            float dx = (x - cx) / rx, dy = (y - cy) / ry;
            return dx * dx + dy * dy <= 1f;
        }

        Texture2D MakeCloudIcon()
        {
            int n = 96;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
            var px = new Color32[n * n];
            for (int row = 0; row < n; row++)
            {
                float y = (row + 0.5f) / n;              // 0 bottom .. 1 top
                for (int col = 0; col < n; col++)
                {
                    float x = (col + 0.5f) / n;
                    bool body = InEllipse(x, y, 0.5f, 0.38f, 0.44f, 0.20f)
                                || InDisc(x, y, 0.28f, 0.48f, 0.15f)
                                || InDisc(x, y, 0.50f, 0.58f, 0.19f)
                                || InDisc(x, y, 0.72f, 0.48f, 0.15f)
                                || (x >= 0.08f && x <= 0.92f && y >= 0.24f && y <= 0.44f);
                    bool arrow = (y >= 0.28f && y <= 0.54f && x >= 0.445f && x <= 0.555f)
                                 || (y >= 0.54f && y <= 0.74f && Mathf.Abs(x - 0.5f) <= (0.74f - y) * 0.9f);
                    bool on = body && !arrow;
                    px[row * n + col] = on ? new Color32(255, 255, 255, 255) : new Color32(255, 255, 255, 0);
                }
            }
            tex.SetPixels32(px);
            tex.Apply();
            tex.filterMode = FilterMode.Bilinear;
            tex.hideFlags = HideFlags.HideAndDontSave;
            return tex;
        }

        Texture2D MakeDriveIcon()
        {
            int w = 128, h = 92;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var px = new Color32[w * h];
            const float x0 = 0.04f, x1 = 0.96f, y0 = 0.06f, y1 = 0.94f, rad = 0.24f;
            for (int row = 0; row < h; row++)
            {
                float y = (row + 0.5f) / h;
                for (int col = 0; col < w; col++)
                {
                    float x = (col + 0.5f) / w;
                    float qx = Mathf.Clamp(x, x0 + rad * (h / (float)w), x1 - rad * (h / (float)w));
                    float qy = Mathf.Clamp(y, y0 + rad, y1 - rad);
                    float dx = (x - qx) * (w / (float)h), dy = y - qy;
                    bool body = Mathf.Sqrt(dx * dx + dy * dy) <= rad + 1e-4f;
                    bool slot = (x >= 0.16f && x <= 0.84f && y >= 0.30f && y <= 0.40f);
                    bool dot = InDisc(x, y, 0.80f, 0.22f, 0.055f * (w / (float)h));
                    bool notch = (x >= 0.14f && x <= 0.44f && y >= 0.15f && y <= 0.23f);
                    bool on = body && !slot && !dot && !notch;
                    px[row * w + col] = on ? new Color32(255, 255, 255, 255) : new Color32(255, 255, 255, 0);
                }
            }
            tex.SetPixels32(px);
            tex.Apply();
            tex.filterMode = FilterMode.Bilinear;
            tex.hideFlags = HideFlags.HideAndDontSave;
            return tex;
        }
#endif

        // ------------------------------------------------------------------ workshop downloader

        void PollModsKeyboard()
        {
            if (_modsKbd == null) return;
            try
            {
                if (_modsKbd.active)
                {
                    var t = _modsKbd.text;
                    if (t != null) _modsQuery = t;
                }
                else
                {
                    var t = _modsKbd.text;
                    if (t != null) _modsQuery = t;
                    _modsKbd = null;
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("mods kbd: " + e.Message);
                _modsKbd = null;
            }
        }

        void DrawModsUi()
        {
            // Keep the top shoulder row free of the optional downloader: on 16:9 it covers RT.
            if ((_spaceControls || _raidPanel) && !_modsOpen) return;
            // toggle button, left of the port version stamp (top-right HUD corner)
            var toggle = new Rect(Screen.width - 480 * _scale, 4 * _scale, 140 * _scale, 30 * _scale);
            if (GUI.Button(toggle, "GET MODS"))
            {
                _modsOpen = !_modsOpen;
                if (_modsOpen && string.IsNullOrEmpty(_modsQuery)) _modsQuery = "";
            }

            if (!_modsOpen) return;

            float s = _scale;
            var panel = new Rect((Screen.width - 780 * s) * 0.5f, (Screen.height - 580 * s) * 0.5f,
                780 * s, 580 * s);
            Blit(panel, new Color(0.05f, 0.07f, 0.09f, 0.94f));
            float pad = 16 * s;
            float x = panel.x + pad;
            float w = panel.width - 2 * pad;
            float y = panel.y + pad;

            if (_modBtnStyle == null)
            {
                _modBtnStyle = new GUIStyle(GUI.skin.button) { fontSize = Mathf.RoundToInt(15 * s) };
                _modLblStyle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(15 * s), wordWrap = true };
                _modLblStyle.normal.textColor = Color.white;
                _modTitleStyle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(18 * s), fontStyle = FontStyle.Bold };
                _modTitleStyle.normal.textColor = Color.white;
                _modFieldStyle = new GUIStyle(GUI.skin.textField) { fontSize = Mathf.RoundToInt(15 * s) };
            }

            GUI.Label(new Rect(x, y, w, 26 * s), "Download from the Steam Workshop", _modTitleStyle);
            y += 32 * s;
#if STEAM_LOGIN
            if (SteamAuth.LoggedIn)
            {
                GUI.Label(new Rect(x, y + 2 * s, w - 150 * s, 20 * s), "Steam account: " + SteamAuth.AccountName, _modLblStyle);
                y += 24 * s;
                GUI.Label(new Rect(x, y + 2 * s, w - 150 * s, 20 * s), "Steam Cloud: " + SteamCloud.StatusLine(), _modLblStyle);
                if (GUI.Button(new Rect(x + w - 140 * s, y, 140 * s, 26 * s), "Sync cloud", _modBtnStyle))
                    SteamCloud.StartSync("manual");
                y += 30 * s;
                GUI.Label(new Rect(x, y + 2 * s, w - 150 * s, 20 * s),
                    "Subscribed mods: " + SteamWorkshop.SubscriptionStatusLine(), _modLblStyle);
                if (GUI.Button(new Rect(x + w - 140 * s, y, 140 * s, 26 * s), "Sync mods", _modBtnStyle))
                    SteamWorkshop.StartSubscriptionSync();
                y += 32 * s;
                if (SteamWorkshop.SyncBusy)
                {
                    var sbar = new Rect(x, y, w, 14 * s);
                    Blit(sbar, new Color(0.2f, 0.22f, 0.25f, 1f));
                    float sp = Mathf.Clamp01(SteamWorkshop.SyncProgress);
                    if (sp > 0f) Blit(new Rect(x, y, w * sp, 14 * s), new Color(0.35f, 0.85f, 0.50f, 1f));
                    y += 18 * s;
                    GUI.Label(new Rect(x, y, w, 20 * s), SteamWorkshop.SyncStatus, _modLblStyle);
                    y += 26 * s;
                }
                else if (!string.IsNullOrEmpty(SteamWorkshop.SyncResult))
                {
                    var old = GUI.color;
                    GUI.color = SteamWorkshop.SyncResultOk ? new Color(0.6f, 1f, 0.6f, 1f) : new Color(1f, 0.55f, 0.5f, 1f);
                    float rh = Mathf.Max(20 * s, _modLblStyle.CalcHeight(new GUIContent(SteamWorkshop.SyncResult), w));
                    GUI.Label(new Rect(x, y, w, rh), SteamWorkshop.SyncResult, _modLblStyle);
                    GUI.color = old;
                    y += rh + 4 * s;
                }
            }
#endif

            if (!SteamWorkshop.Busy)
            {
                GUI.Label(new Rect(x, y, w, 22 * s),
                    "Paste a steamcommunity.com/sharedfiles/filedetails/?id=... link or the item id:", _modLblStyle);
                y += 26 * s;
                float kbW = 130 * s;
                _modsQuery = GUI.TextField(new Rect(x, y, w - kbW - 8 * s, 30 * s), _modsQuery, _modFieldStyle);
                if (GUI.Button(new Rect(x + w - kbW, y, kbW, 30 * s), "Type", _modBtnStyle))
                {
                    try { _modsKbd = TouchScreenKeyboard.Open(_modsQuery ?? "", TouchScreenKeyboardType.Default, false, false, false); }
                    catch (Exception e) { DroidLog.Write("mods kbd open: " + e.Message); }
                }
                y += 40 * s;
                float bw = 150 * s;
                if (GUI.Button(new Rect(x, y, bw, 34 * s), "Download", _modBtnStyle))
                    SteamWorkshop.Start(_modsQuery ?? "");
                if (GUI.Button(new Rect(x + bw + 8 * s, y, bw, 34 * s), "Close", _modBtnStyle))
                    _modsOpen = false;
            }
            else
            {
                GUI.Label(new Rect(x, y, w, 22 * s), "Downloading: " + SteamWorkshop.ItemTitle, _modLblStyle);
                y += 28 * s;
                var bar = new Rect(x, y, w, 18 * s);
                Blit(bar, new Color(0.2f, 0.22f, 0.25f, 1f));
                float p = Mathf.Clamp01(SteamWorkshop.Progress);
                if (p > 0f) Blit(new Rect(x, y, w * p, 18 * s), new Color(0.35f, 0.85f, 0.50f, 1f));
                y += 26 * s;
                GUI.Label(new Rect(x, y, w, 22 * s), SteamWorkshop.Status, _modLblStyle);
                y += 28 * s;
                GUI.Label(new Rect(x, y, w, 22 * s), Mathf.RoundToInt(p * 100f) + "%", _modLblStyle);
            }

            if (!SteamWorkshop.Busy && SteamWorkshop.Result != null)
            {
                y = panel.y + panel.height - 120 * s;
                var old = GUI.color;
                GUI.color = SteamWorkshop.ResultOk ? new Color(0.6f, 1f, 0.6f, 1f) : new Color(1f, 0.55f, 0.5f, 1f);
                GUI.Label(new Rect(x, y, w, 70 * s), SteamWorkshop.Result, _modLblStyle);
                GUI.color = old;
                if (SteamWorkshop.ResultOk && GUI.Button(new Rect(x, panel.y + panel.height - 40 * s, 170 * s, 32 * s), "Quit game", _modBtnStyle))
                {
                    DroidLog.Write("workshop: quitting for restart");
                    Application.Quit();
                }
            }
        }

        void DrawButton(Btn b)
        {
            var r = ScreenRect(b);
            bool down = b.Finger >= 0;
            var old = GUI.color;

            if (b.Shape == Shape.Round)
            {
                GUI.color = down ? new Color(0.35f, 0.90f, 0.50f, 0.90f) : b.Tint;
                GUI.DrawTexture(r, _circle);
                GUI.color = new Color(1f, 1f, 1f, down ? 0.95f : 0.55f);
                GUI.DrawTexture(r, _ring);
                GUI.color = old;
                GUI.Label(r, b.Label, _style);
                return;
            }

            if (b.Shape == Shape.Pill)
            {
                GUI.color = down ? new Color(0.35f, 0.90f, 0.50f, 0.85f) : b.Tint;
                GUI.DrawTexture(r, _pill);
                GUI.color = new Color(1f, 1f, 1f, down ? 0.95f : 0.35f);
                GUI.DrawTexture(r, _pill);
                GUI.color = old;
                GUI.Label(r, b.Label, _style);
                return;
            }

            // D-pad arm: the plus background was drawn in OnGUI; a pressed arm gets a highlight
            if (down)
            {
                Blit(r, new Color(0.30f, 0.80f, 0.45f, 0.80f));
            }
            GUI.Label(r, b.Label, _style);
        }

        void DrawStick(Stick s)
        {
            var baseRect = StickBase(s);
            float d = baseRect.width;
            var old = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, s.Finger >= 0 ? 0.45f : 0.22f);
            GUI.DrawTexture(baseRect, _ring);

            // the knob is only known while a finger owns the stick; otherwise sit it at the centre
            Vector2 knobUnity = s.Finger >= 0 ? s.Knob : StickCenterUnity(s);
            var knob = new Vector2(knobUnity.x, Screen.height - knobUnity.y);   // OnGUI space
            float knobSize = 84f * _scale;
            GUI.color = new Color(1f, 0.85f, 0.35f, s.Finger >= 0 ? 0.55f : 0.30f);
            GUI.DrawTexture(new Rect(knob.x - knobSize * 0.5f, knob.y - knobSize * 0.5f, knobSize, knobSize), _circle);
            GUI.color = old;
        }

        void DrawHudText()
        {
#if !STEAM_LOGIN
            DrawFps();
            var stamp = "port " + PortVersion.Text;
            if (!_raidPanel)     // RT is there
                GUI.Label(new Rect(Screen.width - 330 * _scale, 6 * _scale, 322 * _scale, 24 * _scale), stamp, _small);
#else
            // Steam account label, cloud status/button and sign-out: only on the main menu.
            if (SteamAuth.LoggedIn && CheckMainMenu())
            {
                GUI.Label(new Rect(Screen.width - 640 * _scale, 34 * _scale, 300 * _scale, 22 * _scale),
                    "Steam: " + SteamAuth.AccountName, _small);
                if (GUI.Button(new Rect(Screen.width - 480 * _scale, 30 * _scale, 132 * _scale, 30 * _scale), "SYNC CLOUD"))
                    SteamCloud.StartSync("manual");
                GUI.Label(new Rect(Screen.width - 640 * _scale, 58 * _scale, 430 * _scale, 22 * _scale),
                    SteamCloud.StatusLine(), _small);
                if (GUI.Button(new Rect(Screen.width - 340 * _scale, 30 * _scale, 132 * _scale, 30 * _scale), "SIGN OUT"))
                {
                    DroidLog.Write("steam: sign out pressed");
                    SteamAuth.SignOut();
                    _modsOpen = false;
                }
            }
#endif
        }

#if THOR_DUAL
        /// <summary>Tap on the Options toggle works even with a physical controller connected (the
        /// on-screen pad / HandleTouches is off in that case); runs once per frame so a touch-down
        /// flips the setting once. The game's own uGUI still sees the touch, so the row sits in the
        /// empty top-centre margin of the Options screen.</summary>
        void HandleThorToggleTouch()
        {
            if (!ThorSecondScreen.HasDisplay || !ThorSecondScreen.OptionsOpen) return;
            int count = Input.touchCount;
            if (count <= 0) return;
            var rect = ThorSecondScreen.OptionsToggleRect(_scale);
            for (int i = 0; i < count; i++)
            {
                var t = Input.GetTouch(i);
                if (t.phase == TouchPhase.Began && rect.Contains(ToGui(t.position)))
                {
                    ThorSecondScreen.Toggle();
                    break;
                }
            }
        }

        /// <summary>Touchable toggle drawn in the Options screen: auto-shows the AYN Thor companion
        /// panel on the bottom display when a second display exists; touch the row to flip it.</summary>
        void DrawThorOptionsToggle()
        {
            if (!ThorSecondScreen.HasDisplay || !ThorSecondScreen.OptionsOpen) return;
            if (_thorToggleStyle == null)
            {
                _thorToggleStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = Mathf.RoundToInt(13f * _scale),
                    alignment = TextAnchor.MiddleCenter,
                    fontStyle = FontStyle.Bold
                };
            }
            bool on = ThorSecondScreen.Enabled;
            var r = ThorSecondScreen.OptionsToggleRect(_scale);
            var old = GUI.color;
            GUI.color = new Color(0.02f, 0.04f, 0.05f, 0.92f);
            GUI.DrawTexture(new Rect(r.x - 2f * _scale, r.y - 2f * _scale, r.width + 4f * _scale, r.height + 4f * _scale), _white);
            GUI.color = on ? new Color(0.10f, 0.26f, 0.19f, 0.96f) : new Color(0.18f, 0.13f, 0.11f, 0.96f);
            GUI.DrawTexture(r, _white);
            GUI.color = old;
            _thorToggleStyle.normal.textColor = on ? new Color(0.55f, 1f, 0.72f, 1f) : new Color(1f, 0.72f, 0.55f, 1f);
            GUI.Label(r, "AYN THOR 2ND SCREEN: " + (on ? "ON" : "OFF"), _thorToggleStyle);
            int errs = ThorSecondScreen.ErrorCount;
            if (errs > 0)
            {
                // Beside the toggle: the tooltip sizes are below it.
                var sr = new Rect(r.x - r.width - 6f * _scale, r.y, r.width, 34f * _scale);
                GUI.color = new Color(0.02f, 0.04f, 0.05f, 0.92f);
                GUI.DrawTexture(sr, _white);
                GUI.color = old;
                GUI.Label(new Rect(sr.x + 6f * _scale, sr.y + 1f * _scale, sr.width - 12f * _scale, 15f * _scale),
                    "COMPANION: " + errs + " ERROR" + (errs == 1 ? "" : "S") + " — SEE companion-errors.txt", _thorToggleStyle);
                var smallStyle = new GUIStyle(_thorToggleStyle) { fontSize = Mathf.RoundToInt(10f * _scale), fontStyle = FontStyle.Normal };
                smallStyle.normal.textColor = new Color(1f, 0.82f, 0.62f, 1f);
                GUI.Label(new Rect(sr.x + 6f * _scale, sr.y + 16f * _scale, sr.width - 12f * _scale, 16f * _scale),
                    ThorSecondScreen.DiagnosticsSummary, smallStyle);
            }
        }
#endif

        /// <summary>
        /// The game's own modding button (InstalledModsPanel on "ModdingButton", a child of the main
        /// menu) is anchored 20/28 units from the top-right corner, i.e. ~42/59 px on a 2340-wide
        /// screen. A phone with rounded corners clips that area, so the button is there but invisible
        /// and untappable; emulators have square corners and show it. Nudge it inside the screen's
        /// corner margin whenever the main menu is up. The menu can build a fresh button on each
        /// return, so the moved RectTransform is remembered and a new one is moved again. Nothing is
        /// added - only the game's button is moved.
        /// </summary>
        void MaybeUnclipModdingButton()
        {
            if (Time.realtimeSinceStartup < 8f) return;
            float now = Time.realtimeSinceStartup;
            if (now - _unclipTried < 5f) return;
            _unclipTried = now;
            try
            {
                var panels = Resources.FindObjectsOfTypeAll<MGSC.InstalledModsPanel>();
                if (panels.Length == 0) return;
                // Measure only the SHOWN button. Deactivated copies sit off-screen by design (their
                // RectTransform reports screen=-20,-28), so measuring them yields a nonsense "clipped"
                // verdict - the button we would then move is an invisible one, and the visible button
                // stays in the rounded corner. That was the bug.
                RectTransform live = null;
                foreach (var p0 in panels)
                {
                    var rt0 = p0.gameObject.activeInHierarchy ? p0.transform as RectTransform : null;
                    if (rt0 != null) { live = rt0; break; }
                }
                if (live == null) return;      // the main menu is not up yet; LogState reports it

                bool newButton = !ReferenceEquals(live, _modButton);
                if (newButton)
                {
                    _modButton = live;
                    _modButtonPinned = false;
                    _modButtonAttempts = 0;
                    _modButtonState = -1;
                }
                else if (_modButtonPinned)
                {
                    // If the game re-lays the pinned button out, pin it again; otherwise leave it.
                    if (live.anchorMin == new Vector2(0f, 1f)
                        && live.anchorMax == new Vector2(0f, 1f)
                        && live.pivot == new Vector2(0f, 1f)
                        && (live.anchoredPosition - _modButtonPinnedPos).sqrMagnitude < 0.01f)
                        return;
                    DroidLog.Write("mods: button '" + live.name + "' was laid out again - moving it back");
                    _modButtonPinned = false;
                    _modButtonState = -1;
                    _modButtonAttempts = 0;
                }

                Vector2 center = RectTransformUtility.WorldToScreenPoint(null, live.position);
                float w = live.rect.width * live.lossyScale.x, h = live.rect.height * live.lossyScale.y;
                float minInset = Mathf.Max(28f * _scale, 0.055f * Mathf.Min(Screen.width, Screen.height));
                float rightGap = Screen.width - center.x - w * 0.5f;
                float topGap = Screen.height - center.y - h * 0.5f;   // Screen.height origin: bottom
                bool clipped = rightGap < minInset || topGap < minInset;
                int state = clipped ? 1 : 0;
                if (state != _modButtonState)
                {
                    DroidLog.Write(string.Format(
                        "mods: button '{0}' screen={1:F0},{2:F0} gaps={3:F0}/{4:F0} minInset={5:F0} -> {6}",
                        live.name, center.x, center.y, rightGap, topGap, minInset,
                        clipped ? "clipped, moving it" : "already clear"));
                    _modButtonState = state;
                    _modButtonAttempts = 0;
                }
                if (!clipped) return;

                // Two attempts, because the game owns this transform: if it re-lays the button out every
                // frame, anchoredPosition alone is not enough and it goes back to the corner anyway.
                int attempt = ++_modButtonAttempts;
                if (attempt == 1)
                {
                    // The corner already holds the game-editor and full-version buttons, so a small
                    // nudge only lands on those: put it to the left of them.
                    Vector2 safe = new Vector2(-190f, -26f);       // design units from the top-right
                    live.anchoredPosition = safe;
                    DroidLog.Write(string.Format(
                        "mods: moving the game's modding button off the corner: was {0:F0},{1:F0} px, now anchored {2} ({3}x{4})",
                        center.x, center.y, safe, Screen.width, Screen.height));
                }
                else
                {
                    // Pinned to the top-left of the canvas instead: immune to whatever anchoring the
                    // game uses, and clear of everything in the top-right.
                    _modButtonPinnedPos = new Vector2(12f * _scale, -12f * _scale);
                    live.anchorMin = live.anchorMax = new Vector2(0f, 1f);
                    live.pivot = new Vector2(0f, 1f);
                    live.anchoredPosition = _modButtonPinnedPos;
                    _modButtonPinned = true;
                    DroidLog.Write("mods: button '" + live.name + "' still clipped - pinned to the top-left of the canvas");
                }
            }
            catch (Exception e) { DroidLog.Write("mods: unclip failed: " + e); }
        }

        /// <summary>Frames per second, top-left corner, coloured by how playable it is.</summary>
        void DrawFps()
        {
            if (_fpsStyle == null)
            {
                _fpsStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = Mathf.RoundToInt(18 * _scale),
                    fontStyle = FontStyle.Bold
                };
                _fpsShadow = new GUIStyle(_fpsStyle);
                _fpsShadow.normal.textColor = new Color(0f, 0f, 0f, 0.85f);
            }

            float fps = _fps;
            _fpsStyle.normal.textColor = fps >= 30f ? new Color(0.55f, 1f, 0.6f)
                                        : fps >= 15f ? new Color(1f, 0.88f, 0.4f)
                                                     : new Color(1f, 0.45f, 0.4f);

            var text = string.Format("{0:0} fps", fps);
            // Phones with rounded corners clip the very corner of the screen (the emulator does not,
            // so this only shows up on the device): keep the counter clear of it.
            var r = new Rect(64 * _scale, 34 * _scale, 200 * _scale, 26 * _scale);
            if (_leftPanel) r.y = Screen.height - _safe.yMax + 5f * _scale;
            // one pixel of shadow so it stays readable over the bright planet / title screen
            GUI.Label(new Rect(r.x + 1.5f, r.y + 1.5f, r.width, r.height), text, _fpsShadow);
            GUI.Label(r, text, _fpsStyle);
        }

        void Blit(Rect r, Color c)
        {
            var old = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, _white);
            GUI.color = old;
        }
    }
}