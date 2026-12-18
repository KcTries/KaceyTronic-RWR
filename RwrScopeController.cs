using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using UnityEngine;
using UnityEngine.UI;

namespace TraditionalRWR
{
    // Builds a scope (ring + reticle) parented under the game's own
    // HUDCanvas (found via CombatHUD.iconLayer's Canvas ancestor) so it
    // renders through the same Canvas as the game's own HUD icons.
    // iconLayer itself is a tiny 100x100 box pinned to screen center, not
    // screen-sized, so we anchor against the Canvas's full-screen rect
    // instead of iconLayer's own rect.
    public class RwrScopeController : MonoBehaviour
    {
        private const int ScopeDiameter = 220;
        private const int PanelSize = ScopeDiameter + 40;

        // Off by default. Both dev tools below (WriteDebug and
        // DumpUnitDefinitionsOnce) are single-flag-gated rather than
        // physically removed, so a user can flip this live via ConfigManager
        // ("Secrets" -> "Dev Logging", see Plugin.cs) to capture a debug log
        // for troubleshooting, instead of needing a special debug build.
        public static bool DevToolsEnabled;

        // "Hide Minimap" (General, see Plugin.cs). Entirely independent of
        // the RWR scope's own build/rank state -- checked every frame
        // regardless, from the very top of Update().
        public static bool HideMinimap;
        private bool _minimapWasHiddenByUs;

        // The inverse of "Use Custom Audio" (Audio, see Plugin.cs). Read by
        // VanillaAudioTogglePatch (Harmony patches on the game's own
        // RadarWarning/ThreatList audio, entirely separate from this
        // scope's own visuals) -- defaults true so a fresh install keeps
        // the vanilla audio players are already used to; this only lets
        // them opt out once they've got the custom scope to rely on
        // instead.
        public static bool VanillaAudioEnabled = true;

        // "Use Vanilla IR Missile Warning" (Audio, see Plugin.cs). Only
        // matters while custom audio is on (VanillaAudioEnabled false): it
        // keeps the game's own IR missile alarm audible (see
        // VanillaAudioTogglePatch) and stops the custom Launch Warning from
        // firing for IR missiles.
        public static bool UseVanillaIrWarning;

        // We never call Maximize()/Minimize() or touch any map internals
        // that DynamicMap itself needs to keep running -- SpawnQueuedIcons()
        // and UpdateIcons() (called from DynamicMap's own Update()) turned
        // out to be what tracks/spawns fired-munition icons on the HUD too,
        // not just the map's own contents. Unity skips Update() entirely on
        // any GameObject that isn't active-in-hierarchy, which includes
        // every ancestor -- and DynamicMap.EnableCanvas() disables
        // DynamicMap's own GameObject directly, while hudMapAnchor
        // (Minimize() reparents DynamicMap's own transform INTO it) is an
        // ANCESTOR of DynamicMap while minimized. Disabling either one was
        // silently stopping DynamicMap's Update() loop, which is exactly
        // why munitions stopped appearing anywhere on the HUD while this
        // was on. Fixed by only ever disabling things that are CHILDREN of
        // DynamicMap (mapImage -- its own visible content) or unrelated
        // sibling components elsewhere (LowerLeftPanel's own Image), never
        // DynamicMap itself or anything it's parented under.
        // hudMapAnchor's own decorations (a light + some text, found by
        // disabling hudMapAnchor itself, back when that seemed safe) are
        // no longer hidden as a result -- they're not under DynamicMap, so
        // there's no known safe way to reach them without finding their
        // exact components the same way LowerLeftPanel's Image was found.
        private DynamicMap _minimapDynamicMapInstance;
        private Image _minimapPanelBackground;

        private void UpdateMinimapVisibility()
        {
            DynamicMap dynamicMap = SceneSingleton<DynamicMap>.i;
            if (dynamicMap == null || dynamicMap.hudMapAnchor == null || dynamicMap.mapImage == null)
            {
                return;
            }

            // Re-resolved whenever the DynamicMap singleton itself changes
            // (e.g. mission restart) rather than cached forever, so this
            // never holds onto a reference into a destroyed scene.
            if (dynamicMap != _minimapDynamicMapInstance)
            {
                _minimapDynamicMapInstance = dynamicMap;
                Transform lowerLeftPanel = dynamicMap.hudMapAnchor.parent;
                _minimapPanelBackground = lowerLeftPanel != null ? lowerLeftPanel.GetComponent<Image>() : null;
            }

            GameObject minimapContent = dynamicMap.mapImage;

            if (HideMinimap && !DynamicMap.mapMaximized)
            {
                minimapContent.SetActive(false);
                if (_minimapPanelBackground != null)
                {
                    _minimapPanelBackground.enabled = false;
                }
                _minimapWasHiddenByUs = true;
            }
            else if (_minimapWasHiddenByUs)
            {
                // Toggle turned off (or the player maximized the map) after
                // we'd been suppressing it -- restore once immediately
                // instead of leaving it stuck hidden until the game's own
                // next Minimize()/Maximize() cycle happens to touch it.
                minimapContent.SetActive(true);
                if (_minimapPanelBackground != null)
                {
                    _minimapPanelBackground.enabled = true;
                }
                _minimapWasHiddenByUs = false;
            }
        }

        // BepInEx\plugins\rwrdebug\ -- not the Desktop, since this ships to
        // other players now, not just the dev machine. A hardcoded
        // C:\Users\<dev>\Desktop\... path (the old location) would silently
        // fail to write anywhere on anyone else's PC, which would quietly
        // break the whole point of "turn Dev Logging on and send it to the
        // developer" for exactly the people who'd need it. Paths.PluginPath
        // (from BepInEx itself) always resolves correctly regardless of
        // where the game/mod is installed. The folder is created on first
        // write since File.AppendAllText/WriteAllText don't create one.
        private static readonly string DebugFilePath = Path.Combine(Paths.PluginPath, "rwrdebug", "rwrdebug.txt");
        private static readonly string UnitDefinitionsDumpPath = Path.Combine(Paths.PluginPath, "rwrdebug", "UnitDefsDump.txt");
        private bool _built;
        private float _nextLogTime;
        private RectTransform _scopeRoot;
        private bool _definitionsDumped;

        // Dev-only plain-text log, read directly off disk during
        // development instead of the BepInEx console. No-op when
        // DevToolsEnabled is off, so every call site below stays in place
        // as free documentation of what used to be traced.
        private static void WriteDebug(string message)
        {
            if (!DevToolsEnabled)
            {
                return;
            }

            try
            {
                // AppendAllText doesn't create missing directories itself --
                // CreateDirectory is a no-op if "rwrdebug" already exists.
                Directory.CreateDirectory(Path.GetDirectoryName(DebugFilePath));
                File.AppendAllText(DebugFilePath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch
            {
                // best-effort debug output only
            }
        }

        // Dev-only: one-shot reflection dump of every UnitDefinition field,
        // used to find radar-related fields without guessing names via
        // dnSpy rather than assuming names. No-op when DevToolsEnabled is
        // off.
        private void DumpUnitDefinitionsOnce()
        {
            if (!DevToolsEnabled || _definitionsDumped)
            {
                return;
            }

            UnitDefinition[] definitions = Resources.FindObjectsOfTypeAll<UnitDefinition>();
            if (definitions.Length == 0)
            {
                return;
            }

            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine($"Found {definitions.Length} UnitDefinition assets at {DateTime.Now:HH:mm:ss.fff}");
                sb.AppendLine();

                FieldInfo[] fields = typeof(UnitDefinition).GetFields(BindingFlags.Public | BindingFlags.Instance);

                foreach (UnitDefinition def in definitions)
                {
                    sb.AppendLine($"=== {def.name} ===");
                    foreach (FieldInfo field in fields)
                    {
                        object value;
                        try
                        {
                            value = field.GetValue(def);
                        }
                        catch (Exception ex)
                        {
                            value = $"<error: {ex.Message}>";
                        }

                        sb.AppendLine($"  {field.Name} ({field.FieldType.Name}) = {value}");
                    }
                    sb.AppendLine();
                }

                // Own file, not the shared debug log -- this is a large
                // one-shot snapshot, not an ongoing trace, and overwrites
                // on each dump rather than accumulating like WriteDebug does.
                Directory.CreateDirectory(Path.GetDirectoryName(UnitDefinitionsDumpPath));
                File.WriteAllText(UnitDefinitionsDumpPath, sb.ToString());
                _definitionsDumped = true;
                WriteDebug($"Dumped {definitions.Length} UnitDefinitions to {UnitDefinitionsDumpPath}");
            }
            catch (Exception ex)
            {
                WriteDebug($"EXCEPTION in DumpUnitDefinitionsOnce: {ex}");
            }
        }

        private void Update()
        {
            try
            {
                if (DevToolsEnabled && Time.unscaledTime >= _nextLogTime)
                {
                    _nextLogTime = Time.unscaledTime + 5f;
                    CombatHUD hudCheck = SceneSingleton<CombatHUD>.i;
                    WriteDebug($"Update: built={_built} hudExists={hudCheck != null} subscribed={_subscribed} contacts={_contacts.Count}");
                }

                DumpUnitDefinitionsOnce();
                UpdateMinimapVisibility();
                // Independent of scope build state -- safe even before
                // EnsureLoadedAll has ever run (each pack's own Tick handler
                // null-checks its AudioSources/clips). Currently only
                // WarThunderAudio uses this, for LaunchWarning's scheduled
                // second play.
                RWRAudioLogic.Tick();

                if (_built)
                {
                    if (_scopeRoot == null)
                    {
                        // The HUD Canvas we were parented to is gone --
                        // likely a mission restart/reload. Reset and fall
                        // through to rebuild against whatever's current.
                        WriteDebug("Scope root lost, resetting to rebuild.");
                        ResetState();
                    }
                    else
                    {
                        UpdateFunnyModeColors();
                        if (BestFontEnabled != _lastBestFontEnabled)
                        {
                            _lastBestFontEnabled = BestFontEnabled;
                            RefreshAllLabelFonts();
                        }
                        EnsureSubscribed();
                        UpdatePowerState();
                        EnsureMissileWarningSubscribed();
                        UpdateContacts();
                        UpdateArhMissileContacts();
                        UpdateWarningPanel();
                        UpdateRank0CornerIndicators();
                        UpdateRank4NotchLines();
                        CleanupStaleIrMissiles();
                        UpdateIrWarningRing(_rank0IrArcImages, 0, ref _rank0IrRingVisible);
                        UpdateIrWarningRing(_rank4IrArcImages, 4, ref _rank4IrRingVisible);
                        UpdateJamGhostContacts();
                        UpdateJamLineOfBearing();
                        UpdateSplashScreen();
                        UpdateThemedStaticElements();
                        UpdatePhosphorGlow();
                        UpdateScopePosition();
                        UpdateWarningPanelPosition();
                        return;
                    }
                }

                CombatHUD hud = SceneSingleton<CombatHUD>.i;
                if (hud == null || hud.iconLayer == null || !hud.iconLayer.gameObject.activeInHierarchy)
                {
                    return;
                }

                Canvas hudCanvas = hud.iconLayer.GetComponentInParent<Canvas>();
                if (hudCanvas == null)
                {
                    return;
                }

                BuildScope(hudCanvas.transform);
                _built = true;
                WriteDebug($"Scope built under canvas '{hudCanvas.name}'.");
            }
            catch (Exception ex)
            {
                WriteDebug($"EXCEPTION in Update: {ex}");
            }
        }

        private const float NormalRingThickness = 3f;
        private const float NormalHalfRingThickness = 1.5f;
        // Thin so labels near the outer edge (everything's quadrant-snapped
        // out there) don't get lost against a thick ring stroke.
        private const float Rank0RingThickness = 1f;

        // 8 ticks just inside the ring, pointing at center -- Rank 2's only
        // visual difference from Rank 1.
        private static readonly float[] Rank2TickBearings = { 0f, 45f, 90f, 135f, 180f, 225f, 270f, 315f };
        private const float Rank2TickLength = 8f;
        private const float Rank2TickThickness = 2f;
        private const float Rank2TickInset = 6f;

        // Ranks 0 and 4 both: a thin secondary ring just outside the main
        // ring, split into 4 quadrants (Rank 0) or 8 finer divisions (Rank
        // 4 -- sharper gear resolves direction more precisely, same reason
        // Rank 2's ticks are 8-way while Rank 0's quadrants are 4-way).
        // Hidden by default; whichever division an inbound IR (heat-
        // seeking) missile is approaching from flashes. IR missiles have no
        // radar of their own for onRadarWarning to pick up, so this is
        // driven by MissileWarning instead (same reasoning as SARH).
        private const float IrRingDiameter = ScopeDiameter + 12f;
        private const float IrRingThickness = 2f;
        private const float IrFlashInterval = 0.15f;
        // Tied to ThreatFlashColor ("Threat Secondary Color" in
        // ConfigManager) rather than a fixed hue -- same field the SARH
        // flash reads, so this also rides along with Funny Mode's rainbow
        // cycling like everything else that reads it does.
        private static Color IrWarningColor => WithOpacity(new Color(ThreatFlashColor.r, ThreatFlashColor.g, ThreatFlashColor.b, 0.95f));

        // Rank 0 corner lamps -- inset well clear of the background's own
        // rounded corners (18f radius) so they read as sitting neatly in
        // the corner rather than overlapping the curve.
        private const float Rank0IndicatorDiameter = 28f;
        private const float Rank0IndicatorThickness = 2f;
        private const float Rank0IndicatorInset = 28f;
        private const float Rank0IndicatorCornerOffset = (PanelSize / 2f) - Rank0IndicatorInset;
        // A/I and NVL only -- a fixed 3-second hold per ping (passed
        // explicitly to Rank0IndicatorColor()). R9/T9 pass 0f instead, since
        // they track a live SARH-threat state rather than a discrete ping.
        private const float Rank0IndicatorPingHoldSeconds = 3f;
        private const float Rank0IndicatorFadeSeconds = 1f;
        private static Color Rank0IndicatorActiveColor => Themed(0.9f);

        // Rank 4: dotted line from center to the ring, plus a small bar at
        // the ring, toward anything locking the player or any inbound
        // missile. Flashes yellow/orange. Redrawn every frame from a
        // SegmentPool.
        private const float Rank4NotchLineLength = ScopeDiameter / 2f;
        private const float Rank4NotchLineThickness = 1.5f;
        private const float Rank4NotchDashLength = 4f;
        private const float Rank4NotchDashGap = 3f;
        private const float Rank4NotchArcLength = 12f;
        private const float Rank4NotchArcThickness = 4f;
        private const float Rank4NotchFlashInterval = 0.15f;
        private static Color Rank4NotchColorYellow => WithOpacity(new Color(NotchPrimaryColor.r, NotchPrimaryColor.g, NotchPrimaryColor.b, 0.95f));
        private static Color Rank4NotchColorOrange => WithOpacity(new Color(NotchSecondaryColor.r, NotchSecondaryColor.g, NotchSecondaryColor.b, 0.95f));

        // Rank 3+ while jammed: thick dotted line to the jammer, ending in
        // an X on the ring. No flash. Redrawn every frame from a
        // SegmentPool.
        private const float JamLobLineLength = ScopeDiameter / 2f;
        private const float JamLobLineThickness = 3f;
        private const float JamLobDashLength = 6f;
        private const float JamLobDashGap = 4f;
        private const float JamLobXSize = 10f;
        private const float JamLobXThickness = 2.5f;
        private static Color JamLobColor => WithOpacity(new Color(JamLobBaseColor.r, JamLobBaseColor.g, JamLobBaseColor.b, 0.95f));

        // Startup splash: shown briefly whenever the player's aircraft
        // (re)spawns, with the half-range ring and center reticle hidden
        // underneath it so it doesn't compete for the same space.
        private const float SplashDisplaySeconds = 2.5f;
        private const float SplashFadeOutSeconds = 0.5f;
        // Rank 4's multi-line status reveals one line at a time at this
        // cadence, like a live boot sequence; every other rank's single
        // line just shows immediately (it's already "line 1 of 1").
        private const float SplashStatusLineIntervalSeconds = 0.6f;
        private static Color SplashTitleColor => Themed(0.95f);
        private static Color SplashSubtitleColor => Themed(0.85f);
        private static Color SplashVersionColor => Themed(0.7f);
        private static Color SplashStatusColor => Themed(0.7f);

        private class SplashContent
        {
            public string Title;
            public FontStyle TitleStyle;
            public string Subtitle;
            public string Version;
            public string[] StatusLines;
        }

        private static readonly SplashContent DefaultSplashContent = new SplashContent
        {
            Title = "Kaceytronic",
            TitleStyle = FontStyle.BoldAndItalic,
            Subtitle = "Enhanced On-Visor RWR",
            Version = "v 1.0.3",
            StatusLines = new[] { "System Booting..." },
        };

        // Per-rank overrides, keyed by RWR quality. Falls back to
        // DefaultSplashContent for anything not listed here.
        private static readonly Dictionary<int, SplashContent> SplashContentByRank = new Dictionary<int, SplashContent>
        {
            {
                0, new SplashContent
                {
                    Title = "Kaceytronic",
                    TitleStyle = FontStyle.Italic,
                    Subtitle = "On-Visor RWR",
                    Version = "v 2.1.6",
                    StatusLines = new[] { "Starting Up..." },
                }
            },
            {
                1, new SplashContent
                {
                    Title = "Kaceytronic",
                    TitleStyle = FontStyle.BoldAndItalic,
                    Subtitle = "On-Visor RWR",
                    Version = "v 1.3.1",
                    StatusLines = new[] { "Booting..." },
                }
            },
            {
                2, new SplashContent
                {
                    Title = "Kaceytronic",
                    TitleStyle = FontStyle.BoldAndItalic,
                    Subtitle = "On-Visor RWR",
                    Version = "v 1.9.5",
                    StatusLines = new string[0],
                }
            },
            {
                3, new SplashContent
                {
                    Title = "Kaceytronic",
                    TitleStyle = FontStyle.BoldAndItalic,
                    Subtitle = "Enhanced On-Visor RWR",
                    Version = "v 0.3.1",
                    StatusLines = new[] { "System Booting..." },
                }
            },
            {
                4, new SplashContent
                {
                    Title = "Kaceytronic",
                    TitleStyle = FontStyle.BoldAndItalic,
                    Subtitle = "Enhanced On-Visor RWR",
                    Version = "v 0.4.1a",
                    StatusLines = new[] { "Connected to Datalink...", "Computing... Done!", "System Booting... Done!" },
                }
            },
        };

        private SplashContent GetSplashContent()
        {
            if (SplashContentByRank.TryGetValue(_currentRwrQuality, out SplashContent content))
            {
                return content;
            }
            return DefaultSplashContent;
        }

        private RectTransform _normalOverlayRoot;
        private RectTransform _normalInnerElements;
        private RectTransform _rank0OverlayRoot;
        private RectTransform _rank0InnerElements;
        private RectTransform _rank2TicksOverlayRoot;
        // Built once, unlike contacts which get recolored every frame --
        // kept so UpdateThemedStaticElements() can retint these live when
        // the user changes RWR color/opacity in ConfigManager.
        private Image _backgroundImage;
        private Image _normalRingImage;
        private Image _normalHalfRingImage;
        private Image _normalReticleHorizontalImage;
        private Image _normalReticleVerticalImage;
        private Image _rank0RingImage;
        private Image _rank0HalfRingImage;
        private Image _rank0CrossHorizontalImage;
        private Image _rank0CrossVerticalImage;

        // Rank 0 only: four small "old style" round lamps in the panel's
        // corners -- A/I (Air Intercept, any aircraft ping), NVL (Naval,
        // any ship ping), R9 (either radar truck or the mobile radar
        // container), T9 (RadarSAM1/Boltstrike). Independent of the
        // TGT/MSL/SEEN/HI-LO warning panel -- own placement, own trigger
        // logic, own theme-colored (not threat-colored) look. Black by
        // default; each just tracks its own LastPing time and derives its
        // current color from that every frame (see UpdateRank0CornerIndicators()).
        private Image _airInterceptBorder;
        private Text _airInterceptLabel;
        private float _airInterceptLastPing = float.NegativeInfinity;
        private Image _navalBorder;
        private Text _navalLabel;
        private float _navalLastPing = float.NegativeInfinity;
        private Image _radarTruckBorder;
        private Text _radarTruckLabel;
        private float _radarTruckLastPing = float.NegativeInfinity;
        private Image _boltstrikeBorder;
        private Text _boltstrikeLabel;
        private float _boltstrikeLastPing = float.NegativeInfinity;
        // One shared arc sprite per ring (spans division 0's own slice),
        // reused across all instances of that ring via rotation. Rank 0
        // (4-way, 90 degrees/division) and Rank 4 (8-way, 45
        // degrees/division) get different sprites -- the arc's shape
        // itself differs, not just how many times it's rotated around.
        private readonly Image[] _rank0IrArcImages = new Image[4];
        private readonly Image[] _rank4IrArcImages = new Image[8];
        private RectTransform _rank4IrOverlayRoot;
        private readonly List<Image> _rank2TickImages = new List<Image>();
        private RectTransform _rank4NotchOverlayRoot;
        private readonly SegmentPool _rank4NotchPool = new SegmentPool("Rank4NotchSegment");
        private RectTransform _jamLobOverlayRoot;
        private readonly SegmentPool _jamLobPool = new SegmentPool("JamLobSegment");
        // Every dynamic contact (real, ARH missile, jam ghost) parents here
        // instead of directly under _scopeRoot, so the whole layer can be
        // hidden in one shot (e.g. during the splash).
        private RectTransform _contactsOverlayRoot;
        // Rank 1+ only: hollow diamond that tracks whichever contact
        // currently has priority (see UpdatePriorityDiamond()).
        private Image _priorityDiamondImage;
        private RectTransform _splashOverlayRoot;
        private Text _splashTitleText;
        private Text _splashSubtitleText;
        private Text _splashVersionText;
        private Text _splashStatusText;
        private string[] _splashStatusLines;
        private bool _splashActive;
        private float _splashStartTime;

        // Separate small panel, same width as the scope, with four
        // annunciator-style lights: TGT (someone's radar has you as its
        // specific target), MSL (an actual missile threat -- SARH guidance
        // or an ARH seeker's own radar ping), SEEN (a radar ping detected
        // you at all, mirroring the minimap's grey/yellow/red ping colors),
        // and a HI/LO split box (whether the current priority contact is
        // above or below the player). Built and positioned independently of
        // _scopeRoot so it can be repositioned on its own. No fill on any
        // of them -- just a border+text pair, transparent interior so the
        // panel background shows through.
        private RectTransform _warningPanelRoot;
        private Image _warningPanelBackground;
        private Image _tgtLightBorder;
        private Text _tgtLightLabel;
        private Image _mslLightBorder;
        private Text _mslLightLabel;
        private Image _seenLightBorder;
        private Text _seenLightLabel;
        // Diagonal divider is a separate, always-idle-colored static
        // element (like a fixed reticle) -- HI and LO each get their own
        // independently-colorable L-shaped border piece instead, so they
        // can light up individually without fighting over a shared frame.
        private Image _hiLoDiagonal;
        private Image _hiBorder;
        private Text _hiLabel;
        private Image _loBorder;
        private Text _loLabel;
        // Set alongside the priority diamond in UpdatePriorityDiamond() --
        // the HI/LO indicator needs the actual Unit (for its world
        // position), not just the TrackedContact the diamond itself uses.
        private Unit _priorityEmitter;

        // Compact billboard ("Use compact Billboard" in ConfigManager) --
        // an alternative layout for the same panel: an eye (SEEN in the
        // iris; TGT takes over the whole eye when it spikes) plus two
        // chevrons (HI/LO direction, overridden by a missile-style flash
        // when an actual missile threat is above/below). Built alongside
        // the full billboard at the same position, sharing its
        // _tgtLightState/_seenLightState/_priorityEmitter -- only one of
        // the two roots is ever active at a time (see UpdateWarningPanel()).
        private RectTransform _compactBillboardRoot;
        private Image _compactBillboardBackground;
        private Image _eyeOutlineImage;
        private Image _eyeIrisImage;
        private Image _hiChevronImage;
        private Image _loChevronImage;
        // SARH missile Unit references, mirroring _irMissileContacts'
        // pattern -- _sarhThreatCounts alone (keyed by source unit, not
        // missile) can't give the compact billboard's chevrons a missile's
        // actual position for the above/below check.
        private readonly HashSet<Missile> _sarhMissileContacts = new HashSet<Missile>();

        // One-shot boot self-test, independent of the scope's own splash
        // (own timing, not tied to SplashDisplaySeconds) -- retriggered
        // every respawn from EnsureSubscribed(), same as ShowSplashScreen().
        // All lights sit off (black), then each one is tested in turn (panel
        // reading order: TGT, MSL, SEEN, HI/LO together) by stepping through
        // every color it can actually display, ending back on off -- lights
        // not yet reached and lights already done both just sit off, so at
        // most one light shows a non-off color at any given moment.
        private enum WarningPanelStartupPhase { Black, TestingTgt, TestingMsl, TestingSeen, TestingHiLo, Done }
        private WarningPanelStartupPhase _startupPhase = WarningPanelStartupPhase.Done;
        private float _startupPhaseStartTime;
        private const float StartupBlackSeconds = 0.5f;
        private const float StartupColorStepSeconds = 0.35f;

        // TGT and SEEN are one-shot "spike" alerts rather than plain state
        // lights: triggered directly from OnRadarWarningReceived every time
        // a relevant ping arrives (see TriggerSpike()), not from a polled
        // state transition -- so there's no "cooldown" to wait out, a fresh
        // ping restarts the flash from scratch even mid-animation. Each
        // flashes theme/threat color a few times, holds solid threat color,
        // then hard-cuts back to the idle theme-colored look. Identical
        // shape for both, just a different active color and trigger
        // condition, so the state machine itself is shared.
        private enum SpikeLightPhase { Idle, Flashing, Holding }
        private struct SpikeLightState
        {
            public SpikeLightPhase Phase;
            public float PhaseStartTime;
        }
        private SpikeLightState _tgtLightState;
        private SpikeLightState _seenLightState;

        private void BuildScope(Transform canvasTransform)
        {
            // Own AudioSource lives on this same persistent GameObject,
            // loaded once regardless of how many times the scope itself
            // gets rebuilt across mission restarts.
            RWRAudioLogic.EnsureLoadedAll(gameObject);

            // Every ring/reticle/tick/diamond built below bakes in a color
            // via Themed()/WithOpacity() at construction time -- without
            // this, they'd bake in whatever ThemeColor etc. happened to
            // still hold (stale hardcoded defaults on the very first build,
            // or the previous mission's colors on a rebuild), since
            // UpdateFunnyModeColors() otherwise only runs from the *next*
            // Update() tick onward, one frame after BuildScope() already ran.
            UpdateFunnyModeColors();

            _scopeRoot = BuildScopeRoot(canvasTransform);
            BuildBackground(_scopeRoot);
            // Everything but the background lives under this, so the whole
            // display can be blanked with one alpha while the aircraft is
            // still waiting on the game's own cold-start boot (see
            // UpdatePowerState).
            _scopeContentRoot = BuildOverlayRoot(_scopeRoot, "Content");
            _scopeContentGroup = _scopeContentRoot.gameObject.AddComponent<CanvasGroup>();
            _scopeContentGroup.alpha = _poweredOff ? 0f : 1f;
            BuildWarningPanel(canvasTransform);
            BuildCompactBillboard(canvasTransform);

            _normalOverlayRoot = BuildOverlayRoot(_scopeContentRoot, "NormalOverlay");
            _normalRingImage = BuildRing(_normalOverlayRoot, NormalRingThickness);
            _normalInnerElements = BuildOverlayRoot(_normalOverlayRoot, "NormalInnerElements");
            _normalHalfRingImage = BuildHalfRangeRing(_normalInnerElements, NormalHalfRingThickness);
            (_normalReticleHorizontalImage, _normalReticleVerticalImage) = BuildPlaneIcon(_normalInnerElements);

            _rank0OverlayRoot = BuildOverlayRoot(_scopeContentRoot, "Rank0Overlay");
            _rank0RingImage = BuildRing(_rank0OverlayRoot, Rank0RingThickness);
            _rank0InnerElements = BuildOverlayRoot(_rank0OverlayRoot, "Rank0InnerElements");
            _rank0HalfRingImage = BuildHalfRangeRing(_rank0InnerElements, Rank0RingThickness);
            (_rank0CrossHorizontalImage, _rank0CrossVerticalImage) = BuildFullCross(_rank0InnerElements);
            BuildIrWarningRing(_rank0OverlayRoot, _rank0IrArcImages, "Rank0IrArc");
            BuildRank0CornerIndicators(_rank0OverlayRoot);

            _rank2TicksOverlayRoot = BuildOverlayRoot(_scopeContentRoot, "Rank2TicksOverlay");
            BuildRank2Ticks(_rank2TicksOverlayRoot);

            // Rank 4 lines are drawn each frame, not here -- this is just
            // the container they get parented under.
            _rank4NotchOverlayRoot = BuildOverlayRoot(_scopeContentRoot, "Rank4NotchOverlay");

            _rank4IrOverlayRoot = BuildOverlayRoot(_scopeContentRoot, "Rank4IrOverlay");
            BuildIrWarningRing(_rank4IrOverlayRoot, _rank4IrArcImages, "Rank4IrArc");

            // Also drawn each frame, not here -- just its container.
            _jamLobOverlayRoot = BuildOverlayRoot(_scopeContentRoot, "JamLobOverlay");

            _contactsOverlayRoot = BuildOverlayRoot(_scopeContentRoot, "ContactsOverlay");
            _priorityDiamondImage = BuildPriorityDiamond(_contactsOverlayRoot);
            // Right after the contacts layer, so the ARH missile lines
            // (drawn each frame, see _arhLinePool) draw on top of every
            // contact.
            _arhLineOverlayRoot = BuildOverlayRoot(_scopeContentRoot, "ArhLineOverlay");

            _splashOverlayRoot = BuildOverlayRoot(_scopeContentRoot, "SplashOverlay");
            BuildSplashScreen(_splashOverlayRoot);
            SetSplashVisible(false);

            ApplyOverlayVisibility();
        }

        private void BuildRank2Ticks(RectTransform parent)
        {
            float radius = (ScopeDiameter / 2f) - Rank2TickInset;

            foreach (float bearing in Rank2TickBearings)
            {
                GameObject tickObject = new GameObject("Rank2Tick", typeof(RectTransform), typeof(Image));
                RectTransform rect = tickObject.GetComponent<RectTransform>();
                rect.SetParent(parent, false);
                rect.anchorMin = new Vector2(0.5f, 0.5f);
                rect.anchorMax = new Vector2(0.5f, 0.5f);
                rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = new Vector2(Rank2TickThickness, Rank2TickLength);
                rect.anchoredPosition = BearingToDirection(bearing) * radius;
                rect.localRotation = Quaternion.Euler(0f, 0f, -bearing);

                Image image = tickObject.GetComponent<Image>();
                // Same cold-start treatment as the outer ring (see BuildRing).
                tickObject.AddComponent<CanvasGroup>().ignoreParentGroups = true;
                image.color = Themed(0.8f);
                image.raycastTarget = false;
                _rank2TickImages.Add(image);
            }
        }

        // Full-rect passthrough so children anchored (0.5,0.5) center on
        // the scope exactly as if parented directly to it, while still
        // letting us toggle an entire ring/reticle set on or off as a unit.
        private RectTransform BuildOverlayRoot(RectTransform parent, string name)
        {
            GameObject overlayObject = new GameObject(name, typeof(RectTransform));
            RectTransform rect = overlayObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            return rect;
        }

        // Quality-dependent overlay sets are built once and swapped by
        // visibility rather than rebuilt, since RWR quality can change
        // mid-mission (aircraft swap).
        private void ApplyOverlayVisibility()
        {
            if (_normalOverlayRoot != null)
            {
                _normalOverlayRoot.gameObject.SetActive(_currentRwrQuality != 0);
            }
            if (_rank0OverlayRoot != null)
            {
                _rank0OverlayRoot.gameObject.SetActive(_currentRwrQuality == 0);
            }
            if (_rank2TicksOverlayRoot != null)
            {
                _rank2TicksOverlayRoot.gameObject.SetActive(_currentRwrQuality == 2);
            }
            if (_rank4NotchOverlayRoot != null)
            {
                _rank4NotchOverlayRoot.gameObject.SetActive(ShouldShowNotchLine(_currentRwrQuality));
            }
        }

        // Rings/reticle/ticks are built once and never touched again
        // elsewhere, so retint them here each frame -- otherwise a live
        // color/opacity change wouldn't show up until the next respawn.
        // Outer ring (and Rank 2's ticks) read as an unlit (black) bezel while the RWR is dark
        // during a cold start, and lights up when our boot begins.
        private Color OuterRingColor => _poweredOff ? WarningLightOffColor : Themed(0.8f);

        private void UpdateThemedStaticElements()
        {
            if (_backgroundImage != null)
            {
                _backgroundImage.color = WithOpacity(BackgroundBaseColor);
            }
            if (_normalRingImage != null)
            {
                _normalRingImage.color = OuterRingColor;
            }
            if (_normalHalfRingImage != null)
            {
                _normalHalfRingImage.color = Themed(0.5f);
            }
            if (_normalReticleHorizontalImage != null)
            {
                _normalReticleHorizontalImage.color = Themed(0.9f);
            }
            if (_normalReticleVerticalImage != null)
            {
                _normalReticleVerticalImage.color = Themed(0.9f);
            }
            if (_rank0RingImage != null)
            {
                _rank0RingImage.color = OuterRingColor;
            }
            if (_rank0HalfRingImage != null)
            {
                _rank0HalfRingImage.color = Themed(0.5f);
            }
            if (_rank0CrossHorizontalImage != null)
            {
                _rank0CrossHorizontalImage.color = Themed(0.9f);
            }
            if (_rank0CrossVerticalImage != null)
            {
                _rank0CrossVerticalImage.color = Themed(0.9f);
            }
            foreach (Image tick in _rank2TickImages)
            {
                if (tick != null)
                {
                    tick.color = OuterRingColor;
                }
            }
            // Not colored here -- UpdatePriorityDiamond() now sets its color
            // every frame to match whatever contact it's currently over.
            if (_warningPanelBackground != null)
            {
                _warningPanelBackground.color = WithOpacity(BackgroundBaseColor);
            }
            if (_compactBillboardBackground != null)
            {
                _compactBillboardBackground.color = WithOpacity(BackgroundBaseColor);
            }
            // TGT/MSL/SEEN border+text, HI/LO border+label, and now the
            // HI/LO diagonal divider colors are not re-tinted here --
            // UpdateWarningPanel() (via
            // UpdateSpikeLight()/UpdateHiLoIndicator()/ApplyLightColor())
            // already recomputes them every frame from live state (the
            // divider now goes black unless HI or LO is active, matching
            // WarningLightIdleColor/WarningLightOffColor's live theme sync
            // on its own), and runs earlier in Update() than this method --
            // touching them here too would stomp that frame's animated
            // color right back to a static one.
        }

        private void BuildSplashScreen(RectTransform parent)
        {
            // Text here is just placeholder -- ShowSplashScreen() fills in
            // the real per-rank strings every time the splash appears.
            // This only establishes fonts/positions/styles once.
            _splashTitleText = CreateLabel(parent, DefaultSplashContent.Title, new Vector2(0f, 16f), 18, SplashTitleColor,
                FontStyle.BoldAndItalic, 190f, 24f);
            _splashSubtitleText = CreateLabel(parent, DefaultSplashContent.Subtitle, new Vector2(0f, -4f), 10, SplashSubtitleColor,
                FontStyle.Normal, 190f, 14f);
            _splashVersionText = CreateLabel(parent, DefaultSplashContent.Version, new Vector2(0f, -18f), 8, SplashVersionColor,
                FontStyle.Normal, 120f, 12f);
            // Tall enough to fit Rank 4's 3-line staged status without
            // clipping; single-line ranks just render centered within it.
            _splashStatusText = CreateLabel(parent, string.Empty, new Vector2(0f, -32f), 7, SplashStatusColor,
                FontStyle.Italic, 170f, 30f);
        }

        private void SetSplashVisible(bool visible)
        {
            if (_splashOverlayRoot != null)
            {
                _splashOverlayRoot.gameObject.SetActive(visible);
            }
        }

        private void SetInnerElementsVisible(bool visible)
        {
            if (_normalInnerElements != null)
            {
                _normalInnerElements.gameObject.SetActive(visible);
            }
            if (_rank0InnerElements != null)
            {
                _rank0InnerElements.gameObject.SetActive(visible);
            }
        }

        // Whenever the player's aircraft (re)spawns -- called from
        // EnsureSubscribed on every fresh subscribe, which already covers
        // both the first spawn and every respawn/aircraft swap after.
        private void ShowSplashScreen()
        {
            _splashActive = true;
            _splashStartTime = Time.unscaledTime;

            SplashContent content = GetSplashContent();
            if (_splashTitleText != null)
            {
                _splashTitleText.text = content.Title;
                _splashTitleText.fontStyle = content.TitleStyle;
            }
            if (_splashSubtitleText != null)
            {
                _splashSubtitleText.text = content.Subtitle;
            }
            _splashStatusLines = content.StatusLines;

            // Rank 4 only, rolled fresh per spawn. Rare easter egg takes
            // priority over the update-nag swap (both editing a clone, not
            // the shared static array in SplashContentByRank). Decided
            // before the version roll below, since the rare egg blanks the
            // version entirely -- its own roll still stays a separate,
            // independent Random call from the version roll, it just gets
            // final say over what the version field shows.
            bool rareEasterEggActive = false;
            if (_currentRwrQuality == 4 && _splashStatusLines.Length > 0)
            {
                if (UnityEngine.Random.value < 0.01f)
                {
                    _splashStatusLines = new[] { "Pa pa...", "Tu Tu... Tu Tu... Tu", "Wa wa!" };
                    rareEasterEggActive = true;
                }
                else if (UnityEngine.Random.value < 0.25f)
                {
                    string[] lines = (string[])_splashStatusLines.Clone();
                    lines[0] = "SW Update Required! Contact Maintainer";
                    _splashStatusLines = lines;
                }
            }

            if (_splashVersionText != null)
            {
                _splashVersionText.text = rareEasterEggActive ? string.Empty : RollSplashVersionText(content.Version);
            }

            UpdateSplashStatusText(0f);

            SetSplashVisible(true);
            SetInnerElementsVisible(false);
            SetContactsVisible(false);
            ApplySplashAlpha(1f);
        }

        private static readonly string[] JokeSplashVersions =
        {
            "Unrecognized Version -- Contact Maintainer",
            "v69.67.420",
            "v3.2.02",
        };

        // Every rank, rolled fresh per spawn: 5% chance the real version
        // string is swapped for one of three joke alternates instead.
        private static string RollSplashVersionText(string realVersion)
        {
            if (UnityEngine.Random.value < 0.05f)
            {
                return JokeSplashVersions[UnityEngine.Random.Range(0, JokeSplashVersions.Length)];
            }
            return realVersion;
        }

        // Rank 4's status reveals one line at a time (a staged boot
        // sequence); every other rank's single line is just "line 1 of 1",
        // shown immediately -- same code path either way.
        private void UpdateSplashStatusText(float age)
        {
            if (_splashStatusText == null)
            {
                return;
            }

            int totalLines = _splashStatusLines != null ? _splashStatusLines.Length : 0;
            if (totalLines == 0)
            {
                _splashStatusText.text = string.Empty;
                return;
            }

            int linesToShow = Mathf.Min(totalLines, 1 + Mathf.FloorToInt(age / SplashStatusLineIntervalSeconds));
            _splashStatusText.text = string.Join("\n", _splashStatusLines, 0, linesToShow);
        }

        // Also covers the Rank 4 notch line, jamming line-of-bearing and
        // ARH missile lines -- they all run out from center, so they'd
        // cross straight through the splash text if left showing.
        private void SetContactsVisible(bool visible)
        {
            if (_contactsOverlayRoot != null)
            {
                _contactsOverlayRoot.gameObject.SetActive(visible);
            }
            if (_arhLineOverlayRoot != null)
            {
                _arhLineOverlayRoot.gameObject.SetActive(visible);
            }
            if (_rank4NotchOverlayRoot != null)
            {
                // Only re-enable if the current rank would actually show it --
                // ApplyOverlayVisibility already gates this per-rank, so
                // hiding unconditionally is safe but re-showing must respect it.
                _rank4NotchOverlayRoot.gameObject.SetActive(visible && ShouldShowNotchLine(_currentRwrQuality));
            }
            if (_jamLobOverlayRoot != null)
            {
                _jamLobOverlayRoot.gameObject.SetActive(visible);
            }
        }

        private void UpdateSplashScreen()
        {
            if (!_splashActive)
            {
                return;
            }

            float age = Time.unscaledTime - _splashStartTime;
            float totalDuration = SplashDisplaySeconds + SplashFadeOutSeconds;

            if (age > totalDuration)
            {
                _splashActive = false;
                SetSplashVisible(false);
                SetInnerElementsVisible(true);
                SetContactsVisible(true);
                return;
            }

            UpdateSplashStatusText(age);

            float alpha = age > SplashDisplaySeconds
                ? Mathf.Clamp01(1f - ((age - SplashDisplaySeconds) / SplashFadeOutSeconds))
                : 1f;
            ApplySplashAlpha(alpha);
        }

        private void ApplySplashAlpha(float alpha)
        {
            if (_splashTitleText != null)
            {
                Color color = SplashTitleColor;
                color.a *= alpha;
                _splashTitleText.color = color;
            }
            if (_splashSubtitleText != null)
            {
                Color color = SplashSubtitleColor;
                color.a *= alpha;
                _splashSubtitleText.color = color;
            }
            if (_splashVersionText != null)
            {
                Color color = SplashVersionColor;
                color.a *= alpha;
                _splashVersionText.color = color;
            }
            if (_splashStatusText != null)
            {
                Color color = SplashStatusColor;
                color.a *= alpha;
                _splashStatusText.color = color;
            }
        }

        // Base color/alpha before ThemeOpacity is applied -- was previously
        // baked straight into the sprite's own texture (see
        // GenerateRoundedRectSprite's fillColor param), which is why the
        // opacity slider never touched it: every other shape here (rings,
        // reticle, diamond) bakes a plain white mask and drives its actual
        // color through Image.color instead, which is the only thing
        // UpdateThemedStaticElements() can retint live.
        private static readonly Color BackgroundBaseColor = new Color(0.02f, 0.05f, 0.03f, 0.5f);

        private void BuildBackground(RectTransform parent)
        {
            GameObject backgroundObject = new GameObject("Background", typeof(RectTransform), typeof(Image));
            RectTransform rect = backgroundObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;

            Image image = backgroundObject.GetComponent<Image>();
            image.sprite = CreateRoundedRectSprite(PanelSize, PanelSize, 18f, Color.white);
            image.color = WithOpacity(BackgroundBaseColor);
            image.raycastTarget = false;
            _backgroundImage = image;
        }

        // Set from Plugin.Awake() ("RWR Position" section) and live-updated
        // via UpdateScopePosition(). Defaults match the original hardcoded
        // position, so an untouched install looks unchanged.
        public static float ScopePositionX = 0f;
        public static float ScopePositionY = 446f;
        // Multiplied into the scope's own localScale alongside Dealer
        // Mode's squish (see UpdateScopePosition()) -- 1f is the original,
        // unscaled size.
        public static float ScopeScale = 1f;

        // Set from Plugin.Awake() ("Billboard Position" section) and
        // live-updated via UpdateWarningPanelPosition(). Defaults stack the
        // panel directly above the scope (ScopePositionY's default +
        // PanelSize + a small gap).
        public static float WarningPanelPositionX = 0f;
        public static float WarningPanelPositionY = 716f;
        // Shared by both billboard layouts (full and compact), same as the
        // position fields above.
        public static float BillboardScale = 1f;

        // Set from Plugin.Awake() ("General" section), live-updated in
        // ConfigManager. Panel is always built; this just toggles it active.
        public static bool ExtraPanelEnabled = true;

        // Set from Plugin.Awake() ("General" section), live-updated in
        // ConfigManager. Both billboard layouts are always built; this just
        // picks which one is currently shown/updated (see UpdateWarningPanel()).
        public static bool UseCompactBillboard = false;

        private RectTransform BuildScopeRoot(Transform parent)
        {
            GameObject rootObject = new GameObject("ScopeRoot", typeof(RectTransform));
            RectTransform rect = rootObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);

            // Bottom-left pivot so X/Y are plain screen coordinates. Default
            // (0, 446) sits flush against the left edge, just above the
            // minimap's measured top edge (y=426.4).
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.zero;
            rect.pivot = Vector2.zero;
            rect.sizeDelta = new Vector2(PanelSize, PanelSize);
            rect.anchoredPosition = new Vector2(ScopePositionX, ScopePositionY);

            return rect;
        }

        // Shared by every panel's own position-update method so Dealer Mode
        // (Secrets, see Plugin.cs) bounces all of them in sync rather than
        // just the scope -- both panels are the same width (PanelSize) and
        // share the bottom-left pivot convention, so the same scale/
        // X-compensation applies unchanged to each.
        private static void ComputeDealerModeSquish(out float scaleX, out float scaleY)
        {
            scaleX = 1f;
            scaleY = 1f;
            if (!DealerModeEnabled)
            {
                return;
            }

            // One full squish-and-release cycle per beat. Cosine-based so
            // it starts and ends each cycle at squishT=0 (full height)
            // rather than jumping straight into the squish.
            float bounceHz = DealerModeBpm / 60f;
            float squishT = (1f - Mathf.Cos(Time.unscaledTime * bounceHz * 2f * Mathf.PI)) / 2f;

            scaleY = Mathf.Lerp(1f, DealerModeMinScaleY, squishT);
            scaleX = Mathf.Lerp(1f, DealerModeMaxScaleX, squishT);
        }

        private void UpdateScopePosition()
        {
            if (_scopeRoot == null)
            {
                return;
            }

            ComputeDealerModeSquish(out float scaleX, out float scaleY);
            scaleX *= ScopeScale;
            scaleY *= ScopeScale;

            // _scopeRoot's pivot is bottom-left (see BuildScopeRoot), so
            // scaling Y already keeps the bottom edge fixed for free --
            // only the top comes down. X needs a compensating shift,
            // though (zero at scaleX=1, i.e. Dealer Mode off and
            // ScopeScale at its default), or widening would only grow the
            // panel rightward off the left edge instead of bulging out
            // symmetrically around its horizontal center. Same formula
            // whether the extra size came from Dealer Mode's squish,
            // ScopeScale, or both at once.
            float compensatedX = ScopePositionX + (PanelSize / 2f) * (1f - scaleX);

            _scopeRoot.anchoredPosition = new Vector2(compensatedX, ScopePositionY);
            _scopeRoot.localScale = new Vector3(scaleX, scaleY, 1f);
        }

        private const float WarningPanelHeight = 110f;
        private const float WarningLightWidth = 90f;
        private const float WarningLightHeight = 42f;
        private const float WarningLightGap = 6f;
        private const float WarningLightCornerRadius = 4f;
        private const float WarningLightBorderThickness = 2f;
        private const float WarningLightInsetX = 16f;
        // Left pair (TGT/MSL) stacked and vertically centered against the
        // left edge; right pair (SEEN/HI-LO) mirrors the same inset against
        // the right edge instead.
        private const float WarningLightOffsetX = -(PanelSize / 2f) + WarningLightInsetX + (WarningLightWidth / 2f);
        private const float WarningLightOffsetY = (WarningLightGap / 2f) + (WarningLightHeight / 2f);
        private const float WarningLightRightOffsetX = -WarningLightOffsetX;

        // Resting/inactive look for every indicator's border+text -- fully
        // off (black) rather than dimly lit, so a light only ever shows
        // color while its own event is actually firing.
        private static Color WarningLightOffColor => WithOpacity(Color.black);
        // Theme color, used only by the HI/LO diagonal divider -- that's a
        // static structural element (like the panel background), not an
        // indicator with its own on/off state, so it keeps the old dim
        // theme-colored look instead of going black with the rest.
        private static Color WarningLightIdleColor => Themed(0.7f);
        // SEEN's active color -- same shape as TargetedColor, but off
        // Threat Secondary instead of Threat Primary.
        private static Color SeenColor => WithOpacity(new Color(ThreatFlashColor.r, ThreatFlashColor.g, ThreatFlashColor.b, 0.95f));

        private const float TgtFlashInterval = 0.15f;
        private const int TgtFlashCount = 3;
        // Solid hold after the flashes finish, then a hard cut (no fade)
        // straight back to WarningLightOffColor.
        private const float TgtHoldSeconds = 3.5f;
        // SEEN's hold is refreshed rather than restarted by pings that
        // arrive mid-hold -- see TriggerSeenPing().
        private const float SeenHoldSeconds = 5f;

        private const float HiLoDiagonalThickness = 2f;
        // How far each border half pulls back from the diagonal centerline
        // -- see GenerateHiLoBorderHalfSprite.
        private const float HiLoGapMargin = 3f;
        // Quarter-offset into each triangular half so the label sits
        // roughly centered in its own half rather than the shared box center.
        private const float HiLoLabelOffsetX = WarningLightWidth / 4f;
        private const float HiLoLabelOffsetY = WarningLightHeight / 4f;

        // Compact billboard: eye on top of two chevrons, tall/narrow instead
        // of the full billboard's wide/short shape -- shares
        // WarningPanelPositionX/Y (same anchor corner) rather than getting
        // its own position config, since it's a layout swap for the same
        // panel, not a second independent one.
        private const float CompactBillboardWidth = 90f;
        private const float CompactBillboardHeight = 136f;
        private const float EyeOutlineWidth = 70f;
        private const float EyeOutlineHeight = 38f;
        private const float EyeOutlineThickness = 4f;
        // Half-width of the notch cut into the eye outline at its leftmost
        // and rightmost points (see GenerateEyeOutlineSprite) -- purely
        // cosmetic, gives the ring an eye-shaped read instead of a plain oval.
        private const float EyeGapHalfAngleDegrees = 12f;
        private const float EyeIrisDiameter = 20f;
        private const float ChevronWidth = 50f;
        private const float ChevronHeight = 26f;
        private const float ChevronThickness = 5f;
        private const float ChevronGap = 8f;
        private const float ChevronOffsetY = (EyeOutlineHeight / 2f) + ChevronGap + (ChevronHeight / 2f);

        private void BuildCompactBillboard(Transform canvasTransform)
        {
            GameObject rootObject = new GameObject("CompactBillboardRoot", typeof(RectTransform));
            RectTransform rect = rootObject.GetComponent<RectTransform>();
            rect.SetParent(canvasTransform, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.zero;
            rect.pivot = Vector2.zero;
            rect.sizeDelta = new Vector2(CompactBillboardWidth, CompactBillboardHeight);
            rect.anchoredPosition = new Vector2(WarningPanelPositionX, WarningPanelPositionY);
            _compactBillboardRoot = rect;

            GameObject backgroundObject = new GameObject("Background", typeof(RectTransform), typeof(Image));
            RectTransform backgroundRect = backgroundObject.GetComponent<RectTransform>();
            backgroundRect.SetParent(_compactBillboardRoot, false);
            backgroundRect.anchorMin = Vector2.zero;
            backgroundRect.anchorMax = Vector2.one;
            backgroundRect.offsetMin = Vector2.zero;
            backgroundRect.offsetMax = Vector2.zero;
            _compactBillboardBackground = backgroundObject.GetComponent<Image>();
            _compactBillboardBackground.sprite = CreateRoundedRectSprite(Mathf.RoundToInt(CompactBillboardWidth), Mathf.RoundToInt(CompactBillboardHeight), 18f, Color.white);
            _compactBillboardBackground.color = WithOpacity(BackgroundBaseColor);
            _compactBillboardBackground.raycastTarget = false;

            GameObject eyeOutlineObject = new GameObject("EyeOutline", typeof(RectTransform), typeof(Image));
            RectTransform eyeOutlineRect = eyeOutlineObject.GetComponent<RectTransform>();
            eyeOutlineRect.SetParent(_compactBillboardRoot, false);
            eyeOutlineRect.anchorMin = new Vector2(0.5f, 0.5f);
            eyeOutlineRect.anchorMax = new Vector2(0.5f, 0.5f);
            eyeOutlineRect.pivot = new Vector2(0.5f, 0.5f);
            eyeOutlineRect.sizeDelta = new Vector2(EyeOutlineWidth, EyeOutlineHeight);
            eyeOutlineRect.anchoredPosition = Vector2.zero;
            _eyeOutlineImage = eyeOutlineObject.GetComponent<Image>();
            _eyeOutlineImage.sprite = CreateEyeOutlineSprite(Mathf.RoundToInt(EyeOutlineWidth), Mathf.RoundToInt(EyeOutlineHeight), EyeOutlineThickness, EyeGapHalfAngleDegrees);
            _eyeOutlineImage.color = Themed(0.9f);
            _eyeOutlineImage.raycastTarget = false;

            GameObject irisObject = new GameObject("EyeIris", typeof(RectTransform), typeof(Image));
            RectTransform irisRect = irisObject.GetComponent<RectTransform>();
            irisRect.SetParent(_compactBillboardRoot, false);
            irisRect.anchorMin = new Vector2(0.5f, 0.5f);
            irisRect.anchorMax = new Vector2(0.5f, 0.5f);
            irisRect.pivot = new Vector2(0.5f, 0.5f);
            irisRect.sizeDelta = new Vector2(EyeIrisDiameter, EyeIrisDiameter);
            irisRect.anchoredPosition = Vector2.zero;
            _eyeIrisImage = irisObject.GetComponent<Image>();
            _eyeIrisImage.sprite = CreateFilledCircleSprite(Mathf.RoundToInt(EyeIrisDiameter));
            _eyeIrisImage.color = WarningLightOffColor;
            _eyeIrisImage.raycastTarget = false;

            _hiChevronImage = BuildChevron(_compactBillboardRoot, "HiChevron", new Vector2(0f, ChevronOffsetY), pointingUp: true);
            _loChevronImage = BuildChevron(_compactBillboardRoot, "LoChevron", new Vector2(0f, -ChevronOffsetY), pointingUp: false);
        }

        private Image BuildChevron(RectTransform parent, string name, Vector2 position, bool pointingUp)
        {
            GameObject chevronObject = new GameObject(name, typeof(RectTransform), typeof(Image));
            RectTransform rect = chevronObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(ChevronWidth, ChevronHeight);
            rect.anchoredPosition = position;
            Image image = chevronObject.GetComponent<Image>();
            image.sprite = CreateChevronSprite(Mathf.RoundToInt(ChevronWidth), Mathf.RoundToInt(ChevronHeight), ChevronThickness, pointingUp);
            image.color = WarningLightOffColor;
            image.raycastTarget = false;
            return image;
        }

        private void BuildWarningPanel(Transform canvasTransform)
        {
            GameObject rootObject = new GameObject("WarningPanelRoot", typeof(RectTransform));
            RectTransform rect = rootObject.GetComponent<RectTransform>();
            rect.SetParent(canvasTransform, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.zero;
            rect.pivot = Vector2.zero;
            rect.sizeDelta = new Vector2(PanelSize, WarningPanelHeight);
            rect.anchoredPosition = new Vector2(WarningPanelPositionX, WarningPanelPositionY);
            _warningPanelRoot = rect;

            GameObject backgroundObject = new GameObject("Background", typeof(RectTransform), typeof(Image));
            RectTransform backgroundRect = backgroundObject.GetComponent<RectTransform>();
            backgroundRect.SetParent(_warningPanelRoot, false);
            backgroundRect.anchorMin = Vector2.zero;
            backgroundRect.anchorMax = Vector2.one;
            backgroundRect.offsetMin = Vector2.zero;
            backgroundRect.offsetMax = Vector2.zero;
            _warningPanelBackground = backgroundObject.GetComponent<Image>();
            _warningPanelBackground.sprite = CreateRoundedRectSprite(PanelSize, Mathf.RoundToInt(WarningPanelHeight), 18f, Color.white);
            _warningPanelBackground.color = WithOpacity(BackgroundBaseColor);
            _warningPanelBackground.raycastTarget = false;

            (_tgtLightBorder, _tgtLightLabel) = BuildWarningLight(_warningPanelRoot, "TGT", new Vector2(WarningLightOffsetX, WarningLightOffsetY));
            (_mslLightBorder, _mslLightLabel) = BuildWarningLight(_warningPanelRoot, "MSL", new Vector2(WarningLightOffsetX, -WarningLightOffsetY));
            (_seenLightBorder, _seenLightLabel) = BuildWarningLight(_warningPanelRoot, "SEEN", new Vector2(WarningLightRightOffsetX, WarningLightOffsetY));
            BuildHiLoIndicator(_warningPanelRoot, new Vector2(WarningLightRightOffsetX, -WarningLightOffsetY));
        }

        private void BuildHiLoIndicator(RectTransform parent, Vector2 position)
        {
            GameObject diagonalObject = new GameObject("HiLoDiagonal", typeof(RectTransform), typeof(Image));
            RectTransform diagonalRect = diagonalObject.GetComponent<RectTransform>();
            diagonalRect.SetParent(parent, false);
            diagonalRect.anchorMin = new Vector2(0.5f, 0.5f);
            diagonalRect.anchorMax = new Vector2(0.5f, 0.5f);
            diagonalRect.pivot = new Vector2(0.5f, 0.5f);
            diagonalRect.sizeDelta = new Vector2(WarningLightWidth, WarningLightHeight);
            diagonalRect.anchoredPosition = position;
            _hiLoDiagonal = diagonalObject.GetComponent<Image>();
            _hiLoDiagonal.sprite = CreateHiLoDiagonalSprite(Mathf.RoundToInt(WarningLightWidth), Mathf.RoundToInt(WarningLightHeight), HiLoDiagonalThickness);
            _hiLoDiagonal.color = WarningLightOffColor;
            _hiLoDiagonal.raycastTarget = false;

            // Diagonal runs top-left to bottom-right, splitting the box
            // into a top-right triangle (HI) and bottom-left triangle (LO)
            // -- each half gets its own border piece (see
            // GenerateHiLoBorderHalfSprite) so it can light up independently,
            // and its label nudged well clear of the diagonal into its half.
            _hiBorder = BuildHiLoBorderHalf(parent, "HiBorder", position, upperRightHalf: true);
            _loBorder = BuildHiLoBorderHalf(parent, "LoBorder", position, upperRightHalf: false);

            _hiLabel = CreateLabel(parent, "HI", position + new Vector2(HiLoLabelOffsetX, HiLoLabelOffsetY), 14, WarningLightOffColor, FontStyle.Bold, WarningLightWidth / 2f, WarningLightHeight / 2f);
            _loLabel = CreateLabel(parent, "LO", position + new Vector2(-HiLoLabelOffsetX, -HiLoLabelOffsetY), 14, WarningLightOffColor, FontStyle.Bold, WarningLightWidth / 2f, WarningLightHeight / 2f);
        }

        private Image BuildHiLoBorderHalf(RectTransform parent, string name, Vector2 position, bool upperRightHalf)
        {
            GameObject borderObject = new GameObject(name, typeof(RectTransform), typeof(Image));
            RectTransform borderRect = borderObject.GetComponent<RectTransform>();
            borderRect.SetParent(parent, false);
            borderRect.anchorMin = new Vector2(0.5f, 0.5f);
            borderRect.anchorMax = new Vector2(0.5f, 0.5f);
            borderRect.pivot = new Vector2(0.5f, 0.5f);
            borderRect.sizeDelta = new Vector2(WarningLightWidth, WarningLightHeight);
            borderRect.anchoredPosition = position;
            Image borderImage = borderObject.GetComponent<Image>();
            borderImage.sprite = CreateHiLoBorderHalfSprite(Mathf.RoundToInt(WarningLightWidth), Mathf.RoundToInt(WarningLightHeight), WarningLightCornerRadius, WarningLightBorderThickness, upperRightHalf);
            borderImage.color = WarningLightOffColor;
            borderImage.raycastTarget = false;
            return borderImage;
        }

        private (Image border, Text label) BuildWarningLight(RectTransform parent, string text, Vector2 position)
        {
            GameObject borderObject = new GameObject(text + "Border", typeof(RectTransform), typeof(Image));
            RectTransform borderRect = borderObject.GetComponent<RectTransform>();
            borderRect.SetParent(parent, false);
            borderRect.anchorMin = new Vector2(0.5f, 0.5f);
            borderRect.anchorMax = new Vector2(0.5f, 0.5f);
            borderRect.pivot = new Vector2(0.5f, 0.5f);
            borderRect.sizeDelta = new Vector2(WarningLightWidth, WarningLightHeight);
            borderRect.anchoredPosition = position;
            Image borderImage = borderObject.GetComponent<Image>();
            borderImage.sprite = CreateRectFrameSprite(Mathf.RoundToInt(WarningLightWidth), Mathf.RoundToInt(WarningLightHeight), WarningLightCornerRadius, WarningLightBorderThickness);
            borderImage.color = WarningLightOffColor;
            borderImage.raycastTarget = false;

            Text label = CreateLabel(parent, text, position, 20, WarningLightOffColor, FontStyle.Bold, WarningLightWidth, WarningLightHeight);

            return (borderImage, label);
        }

        private void UpdateWarningPanelPosition()
        {
            ComputeDealerModeSquish(out float scaleX, out float scaleY);
            scaleX *= BillboardScale;
            scaleY *= BillboardScale;

            if (_warningPanelRoot != null)
            {
                float compensatedX = WarningPanelPositionX + (PanelSize / 2f) * (1f - scaleX);
                _warningPanelRoot.anchoredPosition = new Vector2(compensatedX, WarningPanelPositionY);
                _warningPanelRoot.localScale = new Vector3(scaleX, scaleY, 1f);
            }

            if (_compactBillboardRoot != null)
            {
                // Same X-compensation idea as the full panel, but around the
                // compact billboard's own (much narrower) width instead of
                // PanelSize, or the combined Dealer Mode/BillboardScale
                // scaling would bulge it off-center.
                float compensatedX = WarningPanelPositionX + (CompactBillboardWidth / 2f) * (1f - scaleX);
                _compactBillboardRoot.anchoredPosition = new Vector2(compensatedX, WarningPanelPositionY);
                _compactBillboardRoot.localScale = new Vector3(scaleX, scaleY, 1f);
            }
        }

        // --- Power state (0.35 cold-start boot) -------------------------------
        // Since 0.35, spawning landed in the cockpit runs the game's own boot
        // sequence (BootHandler): systems sit dark until the first throttle
        // input, which turns the engine on and plays the boot text. The RWR
        // follows that -- blank scope (background only) and an all-black
        // billboard until then, and our own boot (splash + billboard light
        // test) starts at the same moment the game's does. Set by
        // BootSequencePatch.
        internal static Aircraft GameBootPendingAircraft;
        internal static Aircraft GameBootStartedAircraft;

        // How long a fresh spawn waits for BootHandler.Start to claim it
        // before booting straight away (air spawns, external camera, etc.
        // never get a game boot). Covers BootHandler.Start running a frame
        // or two after we first see the new aircraft.
        private const float PowerDecisionWindowSeconds = 0.25f;

        private RectTransform _scopeContentRoot;
        private CanvasGroup _scopeContentGroup;
        private bool _poweredOff;
        private bool _powerDecisionPending;
        private float _powerDecisionDeadline;

        private bool IsAwaitingGameBoot =>
            BootHandler.IsBooting
            && GameBootPendingAircraft == _playerAircraft
            && GameBootStartedAircraft != _playerAircraft;

        // Every fresh subscribe (spawn/respawn/aircraft swap): go dark first,
        // then let UpdatePowerState decide whether to boot now or wait for
        // the game's own boot.
        // --- Phosphor glow ---------------------------------------------------
        // Attaches PhosphorGlow to every graphic under the scope's content
        // root (not the background panel). Swept on a timer rather than at
        // each creation site, so pooled elements created mid-flight (contact
        // groups, ARH/notch/jam lines) pick it up without touching every
        // builder.
        private const float GlowSweepIntervalSeconds = 0.25f;
        private readonly List<Graphic> _glowScratch = new List<Graphic>(256);
        private float _nextGlowSweepTime;
        private int _appliedGlowSettingsVersion = -1;

        private void UpdatePhosphorGlow()
        {
            if (_scopeContentRoot == null)
            {
                return;
            }

            bool settingsChanged = _appliedGlowSettingsVersion != PhosphorGlow.SettingsVersion;
            if (!settingsChanged && Time.unscaledTime < _nextGlowSweepTime)
            {
                return;
            }
            _nextGlowSweepTime = Time.unscaledTime + GlowSweepIntervalSeconds;
            _appliedGlowSettingsVersion = PhosphorGlow.SettingsVersion;

            SweepGlow(_scopeContentRoot, settingsChanged);
            // Billboards too (both layouts, whichever is showing), minus
            // their background panels -- same as the scope's, which sits
            // outside _scopeContentRoot.
            SweepGlow(_warningPanelRoot, settingsChanged);
            SweepGlow(_compactBillboardRoot, settingsChanged);
        }

        private void SweepGlow(RectTransform root, bool settingsChanged)
        {
            if (root == null)
            {
                return;
            }

            root.GetComponentsInChildren(true, _glowScratch);
            foreach (Graphic graphic in _glowScratch)
            {
                if (graphic == _warningPanelBackground || graphic == _compactBillboardBackground)
                {
                    continue;
                }

                if (!graphic.TryGetComponent(out PhosphorGlow _))
                {
                    // AddComponent dirties the mesh itself.
                    graphic.gameObject.AddComponent<PhosphorGlow>();
                }
                else if (settingsChanged)
                {
                    graphic.SetVerticesDirty();
                }
            }
            _glowScratch.Clear();
        }

        private void BeginPowerDecision()
        {
            PowerOff();
            _powerDecisionPending = true;
            _powerDecisionDeadline = Time.unscaledTime + PowerDecisionWindowSeconds;
        }

        private void UpdatePowerState()
        {
            if (!_poweredOff || _playerAircraft == null)
            {
                return;
            }

            if (IsAwaitingGameBoot)
            {
                // Claimed by the game's boot -- stay dark until throttle-up.
                _powerDecisionPending = false;
            }
            else if (!_powerDecisionPending || Time.unscaledTime >= _powerDecisionDeadline)
            {
                // Either the game's boot just started (throttle-up), its
                // BootHandler went away without one, or nothing claimed
                // this spawn within the window.
                PowerOn();
                return;
            }

            // Billboard holds in its all-black first phase while dark.
            _startupPhase = WarningPanelStartupPhase.Black;
            _startupPhaseStartTime = Time.unscaledTime;
        }

        private void PowerOff()
        {
            _poweredOff = true;
            _splashActive = false;
            SetSplashVisible(false);
            if (_scopeContentGroup != null)
            {
                _scopeContentGroup.alpha = 0f;
            }
            _startupPhase = WarningPanelStartupPhase.Black;
            _startupPhaseStartTime = Time.unscaledTime;
        }

        private void PowerOn()
        {
            _poweredOff = false;
            _powerDecisionPending = false;
            if (_scopeContentGroup != null)
            {
                _scopeContentGroup.alpha = 1f;
            }
            ShowSplashScreen();
            StartWarningPanelStartupSequence();
            WriteDebug($"RWR powered on (game boot: {GameBootStartedAircraft == _playerAircraft}).");
        }

        private void StartWarningPanelStartupSequence()
        {
            _startupPhase = WarningPanelStartupPhase.Black;
            _startupPhaseStartTime = Time.unscaledTime;
        }

        // Picks the color for whichever step `elapsedInPhase` currently
        // falls in, holding on the last step once the phase's own elapsed
        // check (in AdvanceWarningPanelStartup()) is about to advance it.
        private static Color StartupStepColor(float elapsedInPhase, Color[] steps)
        {
            int index = Mathf.Clamp(Mathf.FloorToInt(elapsedInPhase / StartupColorStepSeconds), 0, steps.Length - 1);
            return steps[index];
        }

        // Phase transitions only, no color output -- shared by both
        // billboard layouts (called once from the dispatcher regardless of
        // which one is showing), which then each render the current phase
        // onto their own elements via RenderFullBillboardStartup()/
        // RenderCompactBillboardStartup(). Returns true while the startup
        // sequence owns the panel's colors this frame (caller should skip
        // its own normal-state logic), false once it's finished.
        private bool AdvanceWarningPanelStartup()
        {
            if (_startupPhase == WarningPanelStartupPhase.Done)
            {
                return false;
            }

            float elapsed = Time.unscaledTime - _startupPhaseStartTime;

            switch (_startupPhase)
            {
                case WarningPanelStartupPhase.Black:
                    if (elapsed >= StartupBlackSeconds)
                    {
                        _startupPhase = WarningPanelStartupPhase.TestingTgt;
                        _startupPhaseStartTime = Time.unscaledTime;
                    }
                    break;
                case WarningPanelStartupPhase.TestingTgt:
                    // 2 steps: TargetedColor, WarningLightOffColor.
                    if (elapsed >= 2 * StartupColorStepSeconds)
                    {
                        _startupPhase = WarningPanelStartupPhase.TestingMsl;
                        _startupPhaseStartTime = Time.unscaledTime;
                    }
                    break;
                case WarningPanelStartupPhase.TestingMsl:
                    // 3 steps: TargetedColor, SeenColor, WarningLightOffColor.
                    if (elapsed >= 3 * StartupColorStepSeconds)
                    {
                        _startupPhase = WarningPanelStartupPhase.TestingSeen;
                        _startupPhaseStartTime = Time.unscaledTime;
                    }
                    break;
                case WarningPanelStartupPhase.TestingSeen:
                    // 2 steps: SeenColor, WarningLightOffColor.
                    if (elapsed >= 2 * StartupColorStepSeconds)
                    {
                        _startupPhase = WarningPanelStartupPhase.TestingHiLo;
                        _startupPhaseStartTime = Time.unscaledTime;
                    }
                    break;
                case WarningPanelStartupPhase.TestingHiLo:
                    // 2 steps: TargetedColor (or per-chevron equivalent),
                    // WarningLightOffColor.
                    if (elapsed >= 2 * StartupColorStepSeconds)
                    {
                        _startupPhase = WarningPanelStartupPhase.Done;
                    }
                    break;
            }

            return true;
        }

        private void RenderFullBillboardStartup()
        {
            float elapsed = Time.unscaledTime - _startupPhaseStartTime;

            switch (_startupPhase)
            {
                case WarningPanelStartupPhase.Black:
                    ApplyLightColor(_tgtLightBorder, _tgtLightLabel, WarningLightOffColor);
                    ApplyLightColor(_mslLightBorder, _mslLightLabel, WarningLightOffColor);
                    ApplyLightColor(_seenLightBorder, _seenLightLabel, WarningLightOffColor);
                    ApplyLightColor(_hiBorder, _hiLabel, WarningLightOffColor);
                    ApplyLightColor(_loBorder, _loLabel, WarningLightOffColor);
                    SetHiLoDiagonalColor(WarningLightOffColor);
                    break;

                case WarningPanelStartupPhase.TestingTgt:
                {
                    Color[] steps = { TargetedColor, WarningLightOffColor };
                    ApplyLightColor(_tgtLightBorder, _tgtLightLabel, StartupStepColor(elapsed, steps));
                    ApplyLightColor(_mslLightBorder, _mslLightLabel, WarningLightOffColor);
                    ApplyLightColor(_seenLightBorder, _seenLightLabel, WarningLightOffColor);
                    ApplyLightColor(_hiBorder, _hiLabel, WarningLightOffColor);
                    ApplyLightColor(_loBorder, _loLabel, WarningLightOffColor);
                    SetHiLoDiagonalColor(WarningLightOffColor);
                    break;
                }

                case WarningPanelStartupPhase.TestingMsl:
                {
                    Color[] steps = { TargetedColor, SeenColor, WarningLightOffColor };
                    ApplyLightColor(_tgtLightBorder, _tgtLightLabel, WarningLightOffColor);
                    ApplyLightColor(_mslLightBorder, _mslLightLabel, StartupStepColor(elapsed, steps));
                    ApplyLightColor(_seenLightBorder, _seenLightLabel, WarningLightOffColor);
                    ApplyLightColor(_hiBorder, _hiLabel, WarningLightOffColor);
                    ApplyLightColor(_loBorder, _loLabel, WarningLightOffColor);
                    SetHiLoDiagonalColor(WarningLightOffColor);
                    break;
                }

                case WarningPanelStartupPhase.TestingSeen:
                {
                    Color[] steps = { SeenColor, WarningLightOffColor };
                    ApplyLightColor(_tgtLightBorder, _tgtLightLabel, WarningLightOffColor);
                    ApplyLightColor(_mslLightBorder, _mslLightLabel, WarningLightOffColor);
                    ApplyLightColor(_seenLightBorder, _seenLightLabel, StartupStepColor(elapsed, steps));
                    ApplyLightColor(_hiBorder, _hiLabel, WarningLightOffColor);
                    ApplyLightColor(_loBorder, _loLabel, WarningLightOffColor);
                    SetHiLoDiagonalColor(WarningLightOffColor);
                    break;
                }

                case WarningPanelStartupPhase.TestingHiLo:
                {
                    Color[] steps = { TargetedColor, WarningLightOffColor };
                    Color hiLoColor = StartupStepColor(elapsed, steps);
                    ApplyLightColor(_tgtLightBorder, _tgtLightLabel, WarningLightOffColor);
                    ApplyLightColor(_mslLightBorder, _mslLightLabel, WarningLightOffColor);
                    ApplyLightColor(_seenLightBorder, _seenLightLabel, WarningLightOffColor);
                    ApplyLightColor(_hiBorder, _hiLabel, hiLoColor);
                    ApplyLightColor(_loBorder, _loLabel, hiLoColor);
                    // Diagonal tracks the same on/off step as the HI/LO
                    // borders here -- in live play it only lights up
                    // (WarningLightIdleColor, via UpdateHiLoIndicator())
                    // when HI or LO is actually active, so the test should
                    // exercise that same transition rather than just
                    // leaving it black throughout.
                    SetHiLoDiagonalColor(hiLoColor == WarningLightOffColor ? WarningLightOffColor : WarningLightIdleColor);
                    break;
                }
            }
        }

        private void SetHiLoDiagonalColor(Color color)
        {
            if (_hiLoDiagonal != null)
            {
                _hiLoDiagonal.color = color;
            }
        }

        // Same phase/timing as the full billboard, remapped onto the eye +
        // chevrons: TGT phase -> whole eye; MSL phase -> both chevrons
        // together (no dedicated compact element for MSL, and chevrons are
        // what carries missile-threat info here -- see
        // UpdateCompactBillboardContent()); SEEN phase -> whole eye again;
        // HI/LO phase -> each chevron cycling its own real "on" color
        // (yellow for HI, red for LO) instead of sharing one.
        private void RenderCompactBillboardStartup()
        {
            float elapsed = Time.unscaledTime - _startupPhaseStartTime;

            switch (_startupPhase)
            {
                case WarningPanelStartupPhase.Black:
                    _eyeOutlineImage.color = WarningLightOffColor;
                    _eyeIrisImage.color = WarningLightOffColor;
                    _hiChevronImage.color = WarningLightOffColor;
                    _loChevronImage.color = WarningLightOffColor;
                    break;

                case WarningPanelStartupPhase.TestingTgt:
                {
                    Color[] steps = { TargetedColor, WarningLightOffColor };
                    Color color = StartupStepColor(elapsed, steps);
                    _eyeOutlineImage.color = color;
                    _eyeIrisImage.color = color;
                    _hiChevronImage.color = WarningLightOffColor;
                    _loChevronImage.color = WarningLightOffColor;
                    break;
                }

                case WarningPanelStartupPhase.TestingMsl:
                {
                    Color[] steps = { TargetedColor, SeenColor, WarningLightOffColor };
                    Color color = StartupStepColor(elapsed, steps);
                    _eyeOutlineImage.color = WarningLightOffColor;
                    _eyeIrisImage.color = WarningLightOffColor;
                    _hiChevronImage.color = color;
                    _loChevronImage.color = color;
                    break;
                }

                case WarningPanelStartupPhase.TestingSeen:
                {
                    Color[] steps = { SeenColor, WarningLightOffColor };
                    Color color = StartupStepColor(elapsed, steps);
                    _eyeOutlineImage.color = color;
                    _eyeIrisImage.color = color;
                    _hiChevronImage.color = WarningLightOffColor;
                    _loChevronImage.color = WarningLightOffColor;
                    break;
                }

                case WarningPanelStartupPhase.TestingHiLo:
                {
                    Color[] hiSteps = { SeenColor, WarningLightOffColor };
                    Color[] loSteps = { TargetedColor, WarningLightOffColor };
                    _eyeOutlineImage.color = WarningLightOffColor;
                    _eyeIrisImage.color = WarningLightOffColor;
                    _hiChevronImage.color = StartupStepColor(elapsed, hiSteps);
                    _loChevronImage.color = StartupStepColor(elapsed, loSteps);
                    break;
                }
            }
        }

        // TGT: any current radar contact has the player specifically
        // targeted (the exact same signal that turns that contact's icon
        // TargetedColor on the scope) -- drives the TGT spike. SEEN: any
        // radar ping detected the player at all (mirrors the minimap's
        // grey/yellow/red ping coloring -- see OnRadarWarningReceived).
        // MSL: an actual missile threat is in effect -- a SARH launcher
        // actively guiding one (_sarhThreatCounts) or an ARH missile's own
        // seeker radar currently pinging (_arhMissileContacts, already
        // pruned to non-stale entries by UpdateArhMissileContacts() earlier
        // this same frame). HI/LO: whether the current priority contact
        // (see UpdatePriorityDiamond(), which sets _priorityEmitter) sits
        // above or below the player. All four go dark during the splash,
        // same as every other live overlay -- spike states are forced back
        // to Idle rather than left running so they don't silently keep
        // counting down underneath it.
        // Dispatcher: the full billboard (TGT/MSL/SEEN/HI-LO boxes) and the
        // compact billboard (eye + chevrons) are both always built, sharing
        // _tgtLightState/_seenLightState/_priorityEmitter so an in-progress
        // animation carries over seamlessly if the toggle changes live --
        // only one of the two ever has its content actually updated per
        // frame, chosen by UseCompactBillboard, so UpdateSpikeLight() (which
        // mutates state as a side effect) never gets called twice for the
        // same light in the same frame.
        private void UpdateWarningPanel()
        {
            if (_warningPanelRoot != null)
            {
                _warningPanelRoot.gameObject.SetActive(ExtraPanelEnabled && !UseCompactBillboard);
            }
            if (_compactBillboardRoot != null)
            {
                _compactBillboardRoot.gameObject.SetActive(ExtraPanelEnabled && UseCompactBillboard);
            }
            if (!ExtraPanelEnabled)
            {
                return;
            }

            // A genuine targeting lock or missile threat firing mid-animation
            // takes priority over the cosmetic boot sequence, regardless of
            // which billboard layout is currently displaying it -- the
            // trigger methods set _tgtLightState/_sarhThreatCounts/etc.
            // unconditionally regardless of startup state, but nothing
            // advances or displays that state until the startup sequence
            // actually finishes, so without this check a threat that
            // appears during the first ~3.65s after respawn would go unseen
            // until it's already stale. Deliberately scoped to TGT/MSL only
            // (not SEEN or HI/LO, which fire on routine radar activity/any
            // nearby contact) -- those are common enough in a populated
            // mission that including them would abort the animation almost
            // every single respawn.
            if (_startupPhase != WarningPanelStartupPhase.Done
                && (_tgtLightState.Phase != SpikeLightPhase.Idle || _sarhThreatCounts.Count > 0 || _arhMissileContacts.Count > 0))
            {
                _startupPhase = WarningPanelStartupPhase.Done;
            }

            bool startupRunning = AdvanceWarningPanelStartup();

            if (UseCompactBillboard)
            {
                if (startupRunning)
                {
                    RenderCompactBillboardStartup();
                }
                else
                {
                    UpdateCompactBillboardContent();
                }
            }
            else
            {
                if (startupRunning)
                {
                    RenderFullBillboardStartup();
                }
                else
                {
                    UpdateFullBillboardContent();
                }
            }
        }

        private void UpdateFullBillboardContent()
        {
            if (_warningPanelRoot == null)
            {
                return;
            }

            if (_splashActive)
            {
                _tgtLightState.Phase = SpikeLightPhase.Idle;
                _seenLightState.Phase = SpikeLightPhase.Idle;
                ApplyLightColor(_tgtLightBorder, _tgtLightLabel, WarningLightOffColor);
                ApplyLightColor(_mslLightBorder, _mslLightLabel, WarningLightOffColor);
                ApplyLightColor(_seenLightBorder, _seenLightLabel, WarningLightOffColor);
                ApplyLightColor(_hiBorder, _hiLabel, WarningLightOffColor);
                ApplyLightColor(_loBorder, _loLabel, WarningLightOffColor);
                return;
            }

            ApplyLightColor(_tgtLightBorder, _tgtLightLabel, UpdateSpikeLight(ref _tgtLightState, TargetedColor, TgtHoldSeconds));
            ApplyLightColor(_seenLightBorder, _seenLightLabel, UpdateSpikeLight(ref _seenLightState, SeenColor, SeenHoldSeconds));

            bool missileThreat = _sarhThreatCounts.Count > 0 || _arhMissileContacts.Count > 0;
            Color mslColor;
            if (missileThreat)
            {
                bool useColorA = Mathf.Repeat(Time.unscaledTime, SarhFlashInterval * 2f) < SarhFlashInterval;
                mslColor = useColorA ? SarhFlashColorA : SarhFlashColorB;
            }
            else
            {
                mslColor = WarningLightOffColor;
            }
            ApplyLightColor(_mslLightBorder, _mslLightLabel, mslColor);

            UpdateHiLoIndicator();
        }

        private void GetPriorityDirection(out bool above, out bool below)
        {
            above = false;
            below = false;
            if (_priorityEmitter != null && _playerAircraft != null)
            {
                float deltaY = _priorityEmitter.transform.position.y - _playerAircraft.transform.position.y;
                above = deltaY > 0f;
                below = deltaY < 0f;
            }
        }

        private void UpdateHiLoIndicator()
        {
            GetPriorityDirection(out bool priorityAbove, out bool priorityBelow);
            ApplyLightColor(_hiBorder, _hiLabel, priorityAbove ? TargetedColor : WarningLightOffColor);
            ApplyLightColor(_loBorder, _loLabel, priorityBelow ? TargetedColor : WarningLightOffColor);
            if (_hiLoDiagonal != null)
            {
                _hiLoDiagonal.color = (priorityAbove || priorityBelow) ? WarningLightIdleColor : WarningLightOffColor;
            }
        }

        // Compact billboard: an "eye" (SEEN in the iris, TGT taking over the
        // whole eye when it spikes) plus two chevrons (HI/LO direction,
        // overridden by a missile-style flash whenever an actual SARH/ARH
        // missile threat is currently above/below). No boot self-test here
        // -- that's a full-billboard-only cosmetic, not worth building a
        // second version of for a mode nobody's asked to see one on.
        private void UpdateCompactBillboardContent()
        {
            if (_eyeOutlineImage == null)
            {
                return;
            }

            if (_splashActive)
            {
                // Shared with the full billboard -- reset here too, or a
                // spike that was mid-flash when splash triggered would sit
                // frozen and could resume oddly once splash ends, since
                // this path (unlike the full one) doesn't otherwise touch
                // these fields at all.
                _tgtLightState.Phase = SpikeLightPhase.Idle;
                _seenLightState.Phase = SpikeLightPhase.Idle;
                _eyeOutlineImage.color = WarningLightOffColor;
                _eyeIrisImage.color = WarningLightOffColor;
                _hiChevronImage.color = WarningLightOffColor;
                _loChevronImage.color = WarningLightOffColor;
                return;
            }

            // TGT and SEEN both take over the entire eye (outline + iris
            // together) for the duration of their own spike -- TGT wins if
            // both happen to be active at once, since it's the more severe
            // signal. Resting look (both idle) is outline=theme green,
            // iris=off. Both state machines still have to run every frame
            // regardless of which one is currently visible, or a real ping
            // that arrives while the other one's spike is showing would
            // never get its own hold window counted correctly.
            Color tgtColor = UpdateSpikeLight(ref _tgtLightState, TargetedColor, TgtHoldSeconds);
            Color seenColor = UpdateSpikeLight(ref _seenLightState, SeenColor, SeenHoldSeconds);
            Color eyeColor;
            if (_tgtLightState.Phase != SpikeLightPhase.Idle)
            {
                eyeColor = tgtColor;
            }
            else if (_seenLightState.Phase != SpikeLightPhase.Idle)
            {
                eyeColor = seenColor;
            }
            else
            {
                eyeColor = Themed(0.9f);
            }
            _eyeOutlineImage.color = eyeColor;
            _eyeIrisImage.color = _tgtLightState.Phase != SpikeLightPhase.Idle || _seenLightState.Phase != SpikeLightPhase.Idle
                ? eyeColor
                : WarningLightOffColor;

            GetPriorityDirection(out bool priorityAbove, out bool priorityBelow);

            bool missileAbove = false;
            bool missileBelow = false;
            if (_playerAircraft != null)
            {
                foreach (Missile missile in _sarhMissileContacts)
                {
                    UpdateMissileDirectionFlags(missile, ref missileAbove, ref missileBelow);
                }
                foreach (Missile missile in _arhMissileContacts.Keys)
                {
                    UpdateMissileDirectionFlags(missile, ref missileAbove, ref missileBelow);
                }
            }

            bool useFlashColorA = Mathf.Repeat(Time.unscaledTime, SarhFlashInterval * 2f) < SarhFlashInterval;
            Color missileFlashColor = useFlashColorA ? SarhFlashColorA : SarhFlashColorB;

            if (missileAbove)
            {
                _hiChevronImage.color = missileFlashColor;
            }
            else
            {
                _hiChevronImage.color = priorityAbove ? SeenColor : WarningLightOffColor;
            }

            if (missileBelow)
            {
                _loChevronImage.color = missileFlashColor;
            }
            else
            {
                _loChevronImage.color = priorityBelow ? TargetedColor : WarningLightOffColor;
            }
        }

        private void UpdateMissileDirectionFlags(Missile missile, ref bool above, ref bool below)
        {
            if (missile == null)
            {
                return;
            }
            float deltaY = missile.transform.position.y - _playerAircraft.transform.position.y;
            if (deltaY > 0f)
            {
                above = true;
            }
            else if (deltaY < 0f)
            {
                below = true;
            }
        }

        // Called directly from OnRadarWarningReceived on every ping that
        // targets the player. Unconditionally restarts the flash phase,
        // even mid-animation, so there's no "cooldown" gap needed before it
        // can trigger again.
        private static void TriggerSpike(ref SpikeLightState state)
        {
            state.Phase = SpikeLightPhase.Flashing;
            state.PhaseStartTime = Time.unscaledTime;
        }

        // Called directly from OnRadarWarningReceived on every ping that
        // detects the player at all. Unlike TriggerSpike(), a ping doesn't
        // unconditionally restart the flash: from Idle it starts the flash
        // like normal, but a ping arriving mid-hold just refreshes the hold
        // timer (extending how long it stays lit) instead of replaying the
        // flash from scratch. A ping arriving mid-flash is left alone --
        // the in-progress flash just runs out into Holding on its own.
        private static void TriggerSeenPing(ref SpikeLightState state)
        {
            if (state.Phase == SpikeLightPhase.Idle)
            {
                state.Phase = SpikeLightPhase.Flashing;
                state.PhaseStartTime = Time.unscaledTime;
            }
            else if (state.Phase == SpikeLightPhase.Holding)
            {
                state.PhaseStartTime = Time.unscaledTime;
            }
        }

        // Just phase progression + color output -- triggering itself
        // happens in TriggerSpike()/TriggerSeenPing(), called from
        // OnRadarWarningReceived.
        private static Color UpdateSpikeLight(ref SpikeLightState state, Color activeColor, float holdSeconds)
        {
            float now = Time.unscaledTime;

            Color color;
            switch (state.Phase)
            {
                case SpikeLightPhase.Flashing:
                {
                    float elapsed = now - state.PhaseStartTime;
                    float flashDuration = TgtFlashCount * TgtFlashInterval * 2f;
                    if (elapsed >= flashDuration)
                    {
                        state.Phase = SpikeLightPhase.Holding;
                        state.PhaseStartTime = now;
                        color = activeColor;
                    }
                    else
                    {
                        bool onHalf = Mathf.Repeat(elapsed, TgtFlashInterval * 2f) < TgtFlashInterval;
                        color = onHalf ? activeColor : WarningLightOffColor;
                    }
                    break;
                }
                case SpikeLightPhase.Holding:
                {
                    if (now - state.PhaseStartTime >= holdSeconds)
                    {
                        state.Phase = SpikeLightPhase.Idle;
                    }
                    color = activeColor;
                    break;
                }
                default:
                    color = WarningLightOffColor;
                    break;
            }

            return color;
        }

        private static void ApplyLightColor(Image border, Text label, Color color)
        {
            if (border != null)
            {
                border.color = color;
            }
            if (label != null)
            {
                label.color = color;
            }
        }

        private Image BuildRing(RectTransform parent, float thickness)
        {
            GameObject ringObject = new GameObject("Ring", typeof(RectTransform), typeof(Image));
            RectTransform rect = ringObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(ScopeDiameter, ScopeDiameter);
            rect.anchoredPosition = Vector2.zero;

            Image image = ringObject.GetComponent<Image>();
            image.sprite = CreateRingSprite(ScopeDiameter, thickness);
            image.color = Themed(0.8f);
            image.raycastTarget = false;
            // Stays visible (black, see OuterRingColor) through the cold-start
            // blank, when the rest of _scopeContentRoot is faded out.
            ringObject.AddComponent<CanvasGroup>().ignoreParentGroups = true;
            return image;
        }

        private Image BuildHalfRangeRing(RectTransform parent, float thickness)
        {
            int diameter = ScopeDiameter / 2;

            GameObject ringObject = new GameObject("HalfRangeRing", typeof(RectTransform), typeof(Image));
            RectTransform rect = ringObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(diameter, diameter);
            rect.anchoredPosition = Vector2.zero;

            Image image = ringObject.GetComponent<Image>();
            image.sprite = CreateRingSprite(diameter, thickness);
            image.color = Themed(0.5f);
            image.raycastTarget = false;
            return image;
        }

        private const int PriorityDiamondSize = 28;
        private const float PriorityDiamondThickness = 2f;

        // Starts inactive -- UpdatePriorityDiamond() only activates it once
        // there's an actual contact to point at (Rank 1+).
        private Image BuildPriorityDiamond(RectTransform parent)
        {
            GameObject diamondObject = new GameObject("PriorityDiamond", typeof(RectTransform), typeof(Image));
            RectTransform rect = diamondObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(PriorityDiamondSize, PriorityDiamondSize);
            rect.anchoredPosition = Vector2.zero;

            Image image = diamondObject.GetComponent<Image>();
            image.sprite = CreateDiamondOutlineSprite(PriorityDiamondSize, PriorityDiamondThickness);
            image.color = Themed(0.9f);
            image.raycastTarget = false;
            diamondObject.SetActive(false);
            return image;
        }

        private (Image Horizontal, Image Vertical) BuildPlaneIcon(RectTransform parent)
        {
            Image horizontal = CreateCrossBar(parent, "ReticleHorizontal", new Vector2(20f, 2f));
            Image vertical = CreateCrossBar(parent, "ReticleVertical", new Vector2(2f, 20f));
            return (horizontal, vertical);
        }

        // Rank 0: the cross expands all the way out to the outer ring
        // instead of a small center reticle, visually dividing the scope
        // into the four quadrants contacts are snapped to.
        private (Image Horizontal, Image Vertical) BuildFullCross(RectTransform parent)
        {
            Image horizontal = CreateCrossBar(parent, "Rank0ReticleHorizontal", new Vector2(ScopeDiameter, 2f));
            Image vertical = CreateCrossBar(parent, "Rank0ReticleVertical", new Vector2(2f, ScopeDiameter));
            return (horizontal, vertical);
        }

        // N instances (N = arcImages.Length -- 4 for Rank 0, 8 for Rank 4)
        // of one shared arc sprite spanning a single division's own slice,
        // each rotated to cover a different division -- same
        // -degrees-per-index rotation convention as everywhere else
        // bearings get turned into a Z euler angle in this file. All start
        // inactive; UpdateIrWarningRing() activates only the division(s)
        // an inbound IR missile currently occupies.
        private void BuildIrWarningRing(RectTransform parent, Image[] arcImages, string namePrefix)
        {
            int divisionCount = arcImages.Length;
            Sprite arcSprite = CreateArcSegmentSprite(Mathf.RoundToInt(IrRingDiameter), IrRingThickness, divisionCount);

            float divisionSpan = 360f / divisionCount;
            for (int division = 0; division < divisionCount; division++)
            {
                GameObject arcObject = new GameObject(namePrefix + division, typeof(RectTransform), typeof(Image));
                RectTransform rect = arcObject.GetComponent<RectTransform>();
                rect.SetParent(parent, false);
                rect.anchorMin = new Vector2(0.5f, 0.5f);
                rect.anchorMax = new Vector2(0.5f, 0.5f);
                rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = new Vector2(IrRingDiameter, IrRingDiameter);
                rect.anchoredPosition = Vector2.zero;
                rect.localRotation = Quaternion.Euler(0f, 0f, -divisionSpan * division);

                Image image = arcObject.GetComponent<Image>();
                image.sprite = arcSprite;
                image.color = IrWarningColor;
                image.raycastTarget = false;
                arcObject.SetActive(false);

                arcImages[division] = image;
            }
        }

        private void BuildRank0CornerIndicators(RectTransform parent)
        {
            float corner = Rank0IndicatorCornerOffset;
            (_airInterceptBorder, _airInterceptLabel) = BuildRank0CornerIndicator(parent, "A/I", new Vector2(-corner, corner));
            (_navalBorder, _navalLabel) = BuildRank0CornerIndicator(parent, "NVL", new Vector2(corner, corner));
            (_radarTruckBorder, _radarTruckLabel) = BuildRank0CornerIndicator(parent, "R9", new Vector2(-corner, -corner));
            (_boltstrikeBorder, _boltstrikeLabel) = BuildRank0CornerIndicator(parent, "T9", new Vector2(corner, -corner));
        }

        private (Image border, Text label) BuildRank0CornerIndicator(RectTransform parent, string text, Vector2 position)
        {
            GameObject borderObject = new GameObject(text + "Indicator", typeof(RectTransform), typeof(Image));
            RectTransform borderRect = borderObject.GetComponent<RectTransform>();
            borderRect.SetParent(parent, false);
            borderRect.anchorMin = new Vector2(0.5f, 0.5f);
            borderRect.anchorMax = new Vector2(0.5f, 0.5f);
            borderRect.pivot = new Vector2(0.5f, 0.5f);
            borderRect.sizeDelta = new Vector2(Rank0IndicatorDiameter, Rank0IndicatorDiameter);
            borderRect.anchoredPosition = position;
            Image borderImage = borderObject.GetComponent<Image>();
            borderImage.sprite = CreateRingSprite(Mathf.RoundToInt(Rank0IndicatorDiameter), Rank0IndicatorThickness);
            borderImage.color = WarningLightOffColor;
            borderImage.raycastTarget = false;

            Text label = CreateLabel(parent, text, position, 9, WarningLightOffColor, FontStyle.Bold, Rank0IndicatorDiameter, Rank0IndicatorDiameter - 4f);

            return (borderImage, label);
        }

        private Image CreateCrossBar(RectTransform parent, string name, Vector2 size)
        {
            GameObject barObject = new GameObject(name, typeof(RectTransform), typeof(Image));
            RectTransform rect = barObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = size;
            rect.anchoredPosition = Vector2.zero;

            Image image = barObject.GetComponent<Image>();
            image.color = Themed(0.9f);
            image.raycastTarget = false;
            return image;
        }

        // Every sprite on the scope is a plain white shape (color comes from
        // Image.color) generated pixel by pixel, a few hundred thousand
        // SetPixel calls for the whole scope. The scope is rebuilt on every
        // mission load and contact symbols are built per contact, so each
        // distinct shape is generated once per game session and shared from
        // here. Static, so nothing here is ever unloaded mid-session.
        private static readonly Dictionary<string, Sprite> SpriteCache = new Dictionary<string, Sprite>();

        private static Sprite CachedSprite(string key, Func<Sprite> generate)
        {
            if (!SpriteCache.TryGetValue(key, out Sprite sprite) || sprite == null)
            {
                sprite = generate();
                SpriteCache[key] = sprite;
            }
            return sprite;
        }

        private static Sprite CreateRingSprite(int size, float thickness) =>
            CachedSprite($"Ring {size} {thickness}", () => GenerateRingSprite(size, thickness));

        private static Sprite CreateArcSegmentSprite(int size, float thickness, int divisionCount) =>
            CachedSprite($"ArcSegment {size} {thickness} {divisionCount}", () => GenerateArcSegmentSprite(size, thickness, divisionCount));

        private static Sprite CreateRoundedRectSprite(int width, int height, float cornerRadius, Color fillColor) =>
            CachedSprite($"RoundedRect {width} {height} {cornerRadius} {fillColor}", () => GenerateRoundedRectSprite(width, height, cornerRadius, fillColor));

        private static Sprite CreateRectFrameSprite(int width, int height, float cornerRadius, float thickness) =>
            CachedSprite($"RectFrame {width} {height} {cornerRadius} {thickness}", () => GenerateRectFrameSprite(width, height, cornerRadius, thickness));

        private static Sprite CreateHiLoDiagonalSprite(int width, int height, float thickness) =>
            CachedSprite($"HiLoDiagonal {width} {height} {thickness}", () => GenerateHiLoDiagonalSprite(width, height, thickness));

        private static Sprite CreateHiLoBorderHalfSprite(int width, int height, float cornerRadius, float thickness, bool upperRightHalf) =>
            CachedSprite($"HiLoBorderHalf {width} {height} {cornerRadius} {thickness} {upperRightHalf}", () => GenerateHiLoBorderHalfSprite(width, height, cornerRadius, thickness, upperRightHalf));

        private static Sprite CreateFilledCircleSprite(int diameter) =>
            CachedSprite($"FilledCircle {diameter}", () => GenerateFilledCircleSprite(diameter));

        private static Sprite CreateEyeOutlineSprite(int width, int height, float thickness, float gapHalfAngleDegrees) =>
            CachedSprite($"EyeOutline {width} {height} {thickness} {gapHalfAngleDegrees}", () => GenerateEyeOutlineSprite(width, height, thickness, gapHalfAngleDegrees));

        private static Sprite CreateChevronSprite(int width, int height, float thickness, bool pointingUp) =>
            CachedSprite($"Chevron {width} {height} {thickness} {pointingUp}", () => GenerateChevronSprite(width, height, thickness, pointingUp));

        private static Sprite CreateDomeOutlineSprite(int size, float thickness) =>
            CachedSprite($"DomeOutline {size} {thickness}", () => GenerateDomeOutlineSprite(size, thickness));

        private static Sprite CreateDiamondOutlineSprite(int size, float thickness) =>
            CachedSprite($"DiamondOutline {size} {thickness}", () => GenerateDiamondOutlineSprite(size, thickness));

        private static Sprite CreateTriangleSprite(int width, int height) =>
            CachedSprite($"Triangle {width} {height}", () => GenerateTriangleSprite(width, height));

        private static Sprite GenerateRingSprite(int size, float thickness)
        {
            Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float radius = size / 2f;
            Vector2 center = new Vector2(radius, radius);
            float innerRadius = radius - thickness;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dist = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), center);
                    float alpha = 0f;

                    if (dist <= radius && dist >= innerRadius)
                    {
                        alpha = 1f;
                        if (dist > radius - 1f)
                        {
                            alpha = Mathf.Clamp01(radius - dist);
                        }
                        if (dist < innerRadius + 1f)
                        {
                            alpha = Mathf.Min(alpha, Mathf.Clamp01(dist - innerRadius));
                        }
                    }

                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f));
        }

        // Same ring-with-anti-aliased-edges technique as GenerateRingSprite,
        // but only fills in division 0's own slice (0 to 360/divisionCount
        // degrees -- for divisionCount=4 that's quadrant 0/NE, matching
        // GetQuadrantIndex's own convention) -- the other divisions reuse
        // this same sprite rotated around rather than each getting their
        // own texture. Same Atan2(x, y) bearing convention as
        // BearingToDirection (0 degrees = up).
        private static Sprite GenerateArcSegmentSprite(int size, float thickness, int divisionCount)
        {
            float divisionSpan = 360f / divisionCount;
            Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float radius = size / 2f;
            Vector2 center = new Vector2(radius, radius);
            float innerRadius = radius - thickness;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float px = (x + 0.5f) - center.x;
                    float py = (y + 0.5f) - center.y;
                    float dist = Mathf.Sqrt(px * px + py * py);
                    float alpha = 0f;

                    if (dist <= radius && dist >= innerRadius)
                    {
                        float bearing = Mathf.Atan2(px, py) * Mathf.Rad2Deg;
                        float normalizedBearing = ((bearing % 360f) + 360f) % 360f;

                        if (normalizedBearing >= 0f && normalizedBearing < divisionSpan)
                        {
                            alpha = 1f;
                            if (dist > radius - 1f)
                            {
                                alpha = Mathf.Clamp01(radius - dist);
                            }
                            if (dist < innerRadius + 1f)
                            {
                                alpha = Mathf.Min(alpha, Mathf.Clamp01(dist - innerRadius));
                            }
                        }
                    }

                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f));
        }

        private static Sprite GenerateRoundedRectSprite(int width, int height, float cornerRadius, Color fillColor)
        {
            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float halfW = width / 2f;
            float halfH = height / 2f;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float px = (x + 0.5f) - halfW;
                    float py = (y + 0.5f) - halfH;

                    float qx = Mathf.Abs(px) - (halfW - cornerRadius);
                    float qy = Mathf.Abs(py) - (halfH - cornerRadius);

                    float outsideDist = Mathf.Sqrt(Mathf.Pow(Mathf.Max(qx, 0f), 2f) + Mathf.Pow(Mathf.Max(qy, 0f), 2f));
                    float dist = outsideDist + Mathf.Min(Mathf.Max(qx, qy), 0f) - cornerRadius;

                    float alpha = Mathf.Clamp01(0.5f - dist);
                    texture.SetPixel(x, y, new Color(fillColor.r, fillColor.g, fillColor.b, fillColor.a * alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
        }

        // Shared by GenerateRectFrameSprite and GenerateHiLoBorderHalfSprite --
        // signed distance from (px, py) (pixel center relative to the box's
        // own center) to a rounded rect's outline, converted to a border-band
        // alpha. Kept as one function so a future tweak to the border
        // formula/anti-aliasing can't update one call site and miss the other.
        private static float RoundedRectBorderAlpha(float px, float py, float halfW, float halfH, float cornerRadius, float thickness)
        {
            float qx = Mathf.Abs(px) - (halfW - cornerRadius);
            float qy = Mathf.Abs(py) - (halfH - cornerRadius);

            float outsideDist = Mathf.Sqrt(Mathf.Pow(Mathf.Max(qx, 0f), 2f) + Mathf.Pow(Mathf.Max(qy, 0f), 2f));
            float dist = outsideDist + Mathf.Min(Mathf.Max(qx, qy), 0f) - cornerRadius;

            float band = Mathf.Abs(dist) - (thickness / 2f);
            return Mathf.Clamp01(0.5f - band);
        }

        // Hollow rounded-rect outline -- same signed-distance shape as
        // GenerateRoundedRectSprite, but alpha comes from a band around the
        // zero-distance contour (|dist| within half the border thickness)
        // instead of "inside the shape", so only the border rasterizes.
        private static Sprite GenerateRectFrameSprite(int width, int height, float cornerRadius, float thickness)
        {
            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float halfW = width / 2f;
            float halfH = height / 2f;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float alpha = RoundedRectBorderAlpha((x + 0.5f) - halfW, (y + 0.5f) - halfH, halfW, halfH, cornerRadius, thickness);
                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
        }

        // The HI/LO diagonal runs top-left to bottom-right ("\"), through
        // origin point (0, height) with direction (width, -height) --
        // splitting the box into a top-right triangle (containing corner
        // (width, height)) and a bottom-left triangle (containing corner
        // (0, 0)). The signed 2D cross product of a pixel's offset from
        // that origin against the (normalized) diagonal direction is
        // negative on the top-right side and positive on the bottom-left
        // side (checked directly against both corners) -- both sprite
        // generators below share that same sign convention so the two
        // border halves and the label placement in BuildHiLoIndicator all
        // agree on which side is which.
        private static Vector2 HiLoDiagonalDirection(int width, int height)
        {
            return new Vector2(width, -height).normalized;
        }

        private static float HiLoSignedDiagonalDistance(float x, float y, int height, Vector2 diagonalDir)
        {
            float relX = x - 0f;
            float relY = y - height;
            return relX * diagonalDir.y - relY * diagonalDir.x;
        }

        // Deliberately hard-thresholded (no smoothing) and Point-filtered --
        // every other sprite in this file uses a soft/anti-aliased edge,
        // but that made this specific line read as blurry rather than
        // crisp, so it gets the opposite (aliased) treatment instead.
        private static Sprite GenerateHiLoDiagonalSprite(int width, int height, float thickness)
        {
            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            texture.filterMode = FilterMode.Point;
            texture.wrapMode = TextureWrapMode.Clamp;
            Vector2 diagonalDir = HiLoDiagonalDirection(width, height);

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float signedDist = HiLoSignedDiagonalDistance(x + 0.5f, y + 0.5f, height, diagonalDir);
                    float alpha = Mathf.Abs(signedDist) <= thickness / 2f ? 1f : 0f;
                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
        }

        // Same rounded-rect border shape as GenerateRectFrameSprite, but only
        // rasterized on whichever side of the diagonal this half owns, and
        // pulled back an extra HiLoGapMargin from the centerline so the two
        // halves don't touch -- the two halves' sprites still tile together
        // into roughly the original combined outline, just with a visible
        // gap along the shared diagonal edge instead of a seam. That edge
        // itself is deliberately NOT included here at all (see
        // GenerateHiLoDiagonalSprite) so it stays a single neutral static
        // element regardless of which half is currently lit.
        private static Sprite GenerateHiLoBorderHalfSprite(int width, int height, float cornerRadius, float thickness, bool upperRightHalf)
        {
            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float halfW = width / 2f;
            float halfH = height / 2f;
            Vector2 diagonalDir = HiLoDiagonalDirection(width, height);

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float borderAlpha = RoundedRectBorderAlpha((x + 0.5f) - halfW, (y + 0.5f) - halfH, halfW, halfH, cornerRadius, thickness);

                    float signedDist = HiLoSignedDiagonalDistance(x + 0.5f, y + 0.5f, height, diagonalDir);
                    bool included = upperRightHalf ? signedDist < -HiLoGapMargin : signedDist > HiLoGapMargin;

                    float alpha = included ? borderAlpha : 0f;
                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
        }

        // Solid filled circle -- used for the compact billboard's iris,
        // which lights up as a plain dot rather than a bordered box like
        // everything else in this file.
        private static Sprite GenerateFilledCircleSprite(int diameter)
        {
            Texture2D texture = new Texture2D(diameter, diameter, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float radius = diameter / 2f;
            Vector2 center = new Vector2(radius, radius);

            for (int y = 0; y < diameter; y++)
            {
                for (int x = 0; x < diameter; x++)
                {
                    float dist = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), center);
                    float alpha = Mathf.Clamp01(radius - dist);
                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, diameter, diameter), new Vector2(0.5f, 0.5f));
        }

        // Elliptical ring with two small gaps cut out at its leftmost and
        // rightmost points -- purely cosmetic, gives the compact billboard's
        // eye outline an actual eye-shaped read instead of a plain oval.
        // Distance-to-ellipse is the usual cheap normalized-radius
        // approximation (exact only for a circle, close enough at this size
        // for anti-aliasing purposes) rather than true Euclidean distance,
        // which has no simple closed form for an ellipse.
        private static Sprite GenerateEyeOutlineSprite(int width, int height, float thickness, float gapHalfAngleDegrees)
        {
            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float halfW = width / 2f;
            float halfH = height / 2f;
            // Inset the ellipse's own semi-axes by half the stroke
            // thickness -- otherwise the nominal ellipse (dist=0) itself
            // touches the texture edge, and the ring's outer half (out to
            // dist=+thickness/2) has nowhere left to render, clipping it.
            float a = halfW - (thickness / 2f);
            float b = halfH - (thickness / 2f);
            float minAxis = Mathf.Min(a, b);

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float px = (x + 0.5f) - halfW;
                    float py = (y + 0.5f) - halfH;

                    float normalizedRadius = Mathf.Sqrt(Mathf.Pow(px / a, 2f) + Mathf.Pow(py / b, 2f));
                    float dist = (normalizedRadius - 1f) * minAxis;
                    float band = Mathf.Abs(dist) - (thickness / 2f);
                    float alpha = Mathf.Clamp01(0.5f - band);

                    float angleDeg = Mathf.Atan2(py / b, px / a) * Mathf.Rad2Deg;
                    float normalizedAngle = ((angleDeg % 360f) + 360f) % 360f;
                    bool inGap = normalizedAngle <= gapHalfAngleDegrees || normalizedAngle >= 360f - gapHalfAngleDegrees
                        || Mathf.Abs(normalizedAngle - 180f) <= gapHalfAngleDegrees;
                    if (inGap)
                    {
                        alpha = 0f;
                    }

                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
        }

        private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / Vector2.Dot(ab, ab));
            Vector2 closest = a + t * ab;
            return Vector2.Distance(p, closest);
        }

        // Open chevron (two line segments meeting at an apex, no closed
        // base) -- pointingUp gives the "^" shape for the HI chevron,
        // otherwise the "v" shape for LO.
        private static Sprite GenerateChevronSprite(int width, int height, float thickness, bool pointingUp)
        {
            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float halfW = width / 2f;
            float halfH = height / 2f;
            // Inset every vertex by half the stroke thickness -- a vertex
            // placed exactly on the texture edge leaves the stroke's outer
            // half (and the apex's own rounded cap) nowhere to render,
            // clipping it flat instead of coming to a point.
            float insetW = halfW - (thickness / 2f);
            float insetH = halfH - (thickness / 2f);

            Vector2 apex = new Vector2(0f, pointingUp ? insetH : -insetH);
            Vector2 baseLeft = new Vector2(-insetW, pointingUp ? -insetH : insetH);
            Vector2 baseRight = new Vector2(insetW, pointingUp ? -insetH : insetH);

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    Vector2 p = new Vector2((x + 0.5f) - halfW, (y + 0.5f) - halfH);
                    float dist = Mathf.Min(DistanceToSegment(p, apex, baseLeft), DistanceToSegment(p, apex, baseRight));
                    float alpha = Mathf.Clamp01(0.5f - (dist - thickness / 2f));
                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
        }

        // --- Live contacts, driven by Aircraft.onRadarWarning ---------------------
        // Plotted on an invisible -50..+50 grid centered on the scope,
        // scaled to scope units and clamped so nothing renders past the
        // ring regardless of actual range. A contact appears the instant we
        // hear from it, regardless of detected/isTarget -- isTarget only
        // changes its color (actively targeted vs. just illuminated).

        private const float GridExtent = 50f;
        private const float MaxContactRadius = (ScopeDiameter / 2f) - 14f;
        private const float SymbolToLabelOffset = -16f;
        // The dome symbol is only an open arc (top half of its box), so its
        // visual weight sits noticeably higher than the other, more evenly
        // balanced symbols -- nudge it down to line up with them.
        private const float DomeSymbolVerticalOffset = -5f;
        private const float ShipSymbolVerticalOffset = -3f;

        // Set from Plugin.Awake() via the MaxRangeKm config entry (default
        // 50km), and live-updated if the user changes it in ConfigManager.
        public static float MaxDisplayRangeMeters = 50000f;

        // Set from Plugin.Awake() ("General" section), live-updated in
        // ConfigManager. Swaps ship designators from ShipCodeOverrides
        // (real-world-style hull codes, e.g. FFL/CVE) to
        // SimpleShipCodeOverrides (simpler class-name-based codes, e.g.
        // ARG/CSR) wherever a ship's designation is looked up.
        public static bool UseSimpleShipDesignators;

        // Set from Plugin.Awake() ("General" section), live-updated in
        // ConfigManager. Extends the notch line (normally Rank 4 only) down
        // to ranks 1-3 as well -- see ShouldShowNotchLine.
        public static bool NotchLineOnAllRanks;

        // Set from Plugin.Awake() ("RWR Appearance" section), live-updated
        // in ConfigManager. ThemeColor's own alpha is ignored -- opacity is
        // ThemeOpacity alone. Base scope elements (rings, reticle, normal
        // contacts/labels, splash text) take ThemeColor's hue via Themed();
        // status colors below keep their own hue (so recoloring the theme
        // never changes what a warning means) but still scale with
        // ThemeOpacity via WithOpacity().
        //
        // These six are the *effective* colors everything else in the file
        // reads -- recomputed once a frame by UpdateFunnyModeColors() below
        // from the User*Color fields (the real ConfigManager values Plugin.cs
        // writes to). Normally that's just a passthrough; while Funny Mode
        // is on it overwrites them with rotating rainbow values instead,
        // without disturbing what's actually saved to disk.
        public static Color ThemeColor = new Color(0.2f, 1f, 0.4f, 1f);
        public static float ThemeOpacity = 1f;
        public static Color ThreatColor = new Color(1f, 0.2f, 0.15f, 1f);
        public static Color ThreatFlashColor = new Color(1f, 0.9f, 0.1f, 1f);
        public static Color JamLobBaseColor = new Color(1f, 0.45f, 0f, 1f);
        public static Color NotchPrimaryColor = new Color(1f, 0.9f, 0.1f, 1f);
        public static Color NotchSecondaryColor = new Color(1f, 0.55f, 0.05f, 1f);

        public static Color UserThemeColor = new Color(0.2f, 1f, 0.4f, 1f);
        public static Color UserThreatColor = new Color(1f, 0.2f, 0.15f, 1f);
        public static Color UserThreatFlashColor = new Color(1f, 0.9f, 0.1f, 1f);
        public static Color UserJamLobBaseColor = new Color(1f, 0.45f, 0f, 1f);
        public static Color UserNotchPrimaryColor = new Color(1f, 0.9f, 0.1f, 1f);
        public static Color UserNotchSecondaryColor = new Color(1f, 0.55f, 0.05f, 1f);

        // "Secrets" section (see Plugin.cs), advanced-only.
        public static bool FunnyModeEnabled;
        public static bool DealerModeEnabled;
        public static int DealerModeBpm = 130;
        public static bool BestFontEnabled;
        private bool _lastBestFontEnabled;

        private const float FunnyModeCycleSeconds = 6f;
        // Peak squish: top edge comes down to half the panel's height, and
        // the panel widens noticeably (not the full 2x a strict area-
        // preserving squash would need at 0.5x height -- that looked too
        // extreme on a HUD-sized element).
        private const float DealerModeMinScaleY = 0.5f;
        private const float DealerModeMaxScaleX = 1.3f;

        // Normally just copies the real user colors through unchanged.
        // While Funny Mode is on, all six get a rotating hue instead --
        // evenly spaced 1/6 of the color wheel apart so none of them can
        // ever land on the same color at the same time.
        private static void UpdateFunnyModeColors()
        {
            if (!FunnyModeEnabled)
            {
                ThemeColor = UserThemeColor;
                ThreatColor = UserThreatColor;
                ThreatFlashColor = UserThreatFlashColor;
                JamLobBaseColor = UserJamLobBaseColor;
                NotchPrimaryColor = UserNotchPrimaryColor;
                NotchSecondaryColor = UserNotchSecondaryColor;
                return;
            }

            float t = Time.unscaledTime / FunnyModeCycleSeconds;
            ThemeColor = RainbowColor(t, 0f / 6f);
            ThreatColor = RainbowColor(t, 1f / 6f);
            ThreatFlashColor = RainbowColor(t, 2f / 6f);
            JamLobBaseColor = RainbowColor(t, 3f / 6f);
            NotchPrimaryColor = RainbowColor(t, 4f / 6f);
            NotchSecondaryColor = RainbowColor(t, 5f / 6f);
        }

        private static Color RainbowColor(float cyclePosition, float hueOffset)
        {
            Color color = Color.HSVToRGB(Mathf.Repeat(cyclePosition + hueOffset, 1f), 1f, 1f);
            color.a = 1f;
            return color;
        }

        private static Color Themed(float baseAlpha)
        {
            return new Color(ThemeColor.r, ThemeColor.g, ThemeColor.b, baseAlpha * ThemeOpacity);
        }

        private static Color WithOpacity(Color baseColor)
        {
            baseColor.a *= ThemeOpacity;
            return baseColor;
        }

        // Set from Plugin.Awake() ("RWR Quality Overrides" section), live-
        // updated in ConfigManager. FallbackRwrQuality always applies (it's
        // for aircraft with no table entry at all, e.g. from another mod --
        // not really an "override"). OverwriteRwrSettings only gates
        // AircraftRwrQualityOverrides, which only holds entries the user
        // actually set (-1 means "no override for this aircraft").
        public static bool OverwriteRwrSettings;
        public static int FallbackRwrQuality = DefaultRwrQuality;
        public static readonly Dictionary<string, int> AircraftRwrQualityOverrides = new Dictionary<string, int>();
        // Lifecycle since the last ping: bright, then a dimmed "stale"
        // hold, then a quick fade to fully gone.
        private const float ContactBrightSeconds = 5f;
        private const float ContactDarkSeconds = 5f;
        private const float ContactFadeOutSeconds = 0.5f;
        private const float ContactLifetimeSeconds = ContactBrightSeconds + ContactDarkSeconds + ContactFadeOutSeconds;
        private const float DarkenedAlphaFactor = 0.35f;

        // Rank 0 only: when each emitter was last heard. Rank 0's quadrant
        // arbitration deletes the losing contacts outright, and they get
        // re-created on their next ping -- without this, every one of those
        // re-creations played the "new contact" sound again while the
        // emitter had never actually gone away. An emitter heard within
        // ContactLifetimeSeconds (how long its icon would have lasted at
        // any other rank) plays the normal ping instead.
        private readonly Dictionary<Unit, float> _rank0LastHeard = new Dictionary<Unit, float>();
        private readonly List<Unit> _rank0LastHeardExpired = new List<Unit>();
        private static Color ContactColor => Themed(0.95f);
        private static Color TargetedColor => WithOpacity(new Color(ThreatColor.r, ThreatColor.g, ThreatColor.b, 0.95f));

        private class TrackedContact
        {
            public RectTransform Group;
            public Image[] SymbolImages;
            public Text Label;
            public float LastSeenTime;
            public Color BaseColor;
            // Explicit flag, not a BaseColor == TargetedColor comparison --
            // TargetedColor is theme-dependent now, so a stale color
            // captured on an earlier ping would stop matching (and silently
            // break) if the user changes the theme in between.
            public bool IsTargeted;

            // Rank 0 only: which quadrant this contact currently occupies,
            // and when it arrived there -- used to decide priority when
            // multiple contacts land in the same quadrant.
            public int Rank0Quadrant = -1;
            public float Rank0QuadrantEnteredTime;
        }

        private readonly Dictionary<Unit, TrackedContact> _contacts = new Dictionary<Unit, TrackedContact>();
        private Aircraft _playerAircraft;
        private bool _subscribed;

        // --- RWR quality (0=Poor .. 4=Excellent), keyed by the flown
        // aircraft's UnitDefinition.code. Determines the whole scope's
        // behavior for the current flight. Defaults to 2 ("what we have
        // now") for anything not explicitly assigned yet.
        private const int DefaultRwrQuality = 2;
        private static readonly Dictionary<string, int> AircraftRwrQuality = new Dictionary<string, int>
        {
            { "CI-22", 0 },   // Cricket
            { "VL-49", 1 },   // Tarantula
            { "UH-90", 1 },   // Ibis
            { "Q-4D", 1 },    // Hammerhead
            { "SAH-46", 2 },  // Chicane
            { "A-19", 2 },    // Brawler
            { "FS-12", 2 },   // Revoker
            { "SFB-81", 2 },  // Darkreach
            { "KR-67", 3 },   // Ifrit
            { "FS-20", 3 },   // Vortex
            { "EW-25", 4 },   // Medusa
            { "C-75", 4 },    // Mercator

            // Blueprinter addon aircraft (keyed by jsonKey, no useful code).
            { "Aryx_MiG-15", 0 },           // MiG-15 (no radar)
            { "Aryx_LightHelicopter1", 4 }, // RAH-72 Knockout (no radar)
            { "Aryx_LightFighter1", 1 },    // F-99 Shrike
            { "Aryx_F16M_KingViper", 2 },   // F-16M King Viper
            { "P_Trisurface1", 3 },         // FS-3 Ternion
            { "Aryx_CargoPlane1", 3 },      // MC-260 Chimera
            { "Aryx_Interceptor1", 4 },     // FS-41 Eclipse
            { "Aryx_PropAttacker1", 0 },    // OA-27 Cavalier
            { "Aryx_F22E_StrikeRaptor", 3 }, // F-22E Strike Raptor
            { "1509_palafighter1", 2 },     // KR-33 Agni
            { "AH31_Kukri", 2 },             // AH-31 Kukri
            { "SuperBuccaneerS1A_Local", 1 }, // SB-3 Super Buccaneer
            { "P220Primrose", 3 },            // P220 Primrose
            { "PB22Trident", 1 },             // PB-22 Trident
            { "MiG21K", 0 },                  // MiG-21K Koshchei
            { "kestrel", 2 },                 // FQ-106 Kestrel
            { "F4E_Phantom", 1 },              // F-4E Phantom

            // Playable Ships addon -- makes ship classes flyable, so they're
            // technically Aircraft here and need their own quality entries
            // like any other aircraft. See ShipTypeOverrideJsonKeys below
            // for the part that makes them still render/designate as ships.
            { "SmallKarrier", 4 },          // Cursor-class equivalent
            { "LandingKraft", 3 },          // no radar
            { "PatrolBote", 3 },
            { "Korvette1", 4 },             // Shard-class equivalent
            { "Frickate1", 4 },             // Argus-class equivalent
            { "Destroyer1_Player", 4 },     // Dynamo-class equivalent
            { "AssaultKarrier", 4 },        // Annex-class equivalent
            { "FleetKarrier", 4 },          // Hyperion-class equivalent
        };

        // These three airframes don't have a single fixed quality -- it's
        // rerolled every time you spawn in a new instance of them.
        private static readonly Dictionary<string, (int Quality, float Weight)[]> ProbabilisticRwrQuality =
            new Dictionary<string, (int, float)[]>
        {
            { "T/A-30", new (int, float)[] { (1, 0.25f), (2, 0.75f) } }, // Compass
            { "AB-4", new (int, float)[] { (3, 0.75f), (4, 0.25f) } },   // Alkyon
            { "VT-7", new (int, float)[] { (1, 0.5f), (2, 0.5f) } },     // Vagrant
        };

        private static int RollWeightedQuality((int Quality, float Weight)[] options)
        {
            float total = 0f;
            foreach ((int Quality, float Weight) option in options)
            {
                total += option.Weight;
            }

            float roll = UnityEngine.Random.value * total;
            float cumulative = 0f;
            foreach ((int Quality, float Weight) option in options)
            {
                cumulative += option.Weight;
                if (roll <= cumulative)
                {
                    return option.Quality;
                }
            }

            return options[options.Length - 1].Quality;
        }

        // For ConfigManager's per-aircraft override descriptions (Plugin.cs)
        // -- aircraftCode here is the exact dictionary key (a UnitDefinition
        // code or jsonKey), not a UnitDefinition, so this is a direct lookup
        // rather than going through TryGetByCodeOrJsonKey.
        public static string DescribeDefaultQuality(string aircraftCode)
        {
            if (ProbabilisticRwrQuality.TryGetValue(aircraftCode, out (int Quality, float Weight)[] options))
            {
                float total = 0f;
                foreach ((int Quality, float Weight) option in options)
                {
                    total += option.Weight;
                }

                StringBuilder builder = new StringBuilder("Default: ");
                for (int i = 0; i < options.Length; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(", ");
                    }
                    builder.Append(Mathf.RoundToInt(options[i].Weight / total * 100f));
                    builder.Append("% Rank ");
                    builder.Append(options[i].Quality);
                }
                builder.Append(" (rerolled every time you spawn in it).");
                return builder.ToString();
            }

            if (AircraftRwrQuality.TryGetValue(aircraftCode, out int quality))
            {
                return $"Default: Rank {quality}.";
            }

            return null;
        }

        // Base-game aircraft are keyed by their short `code` (e.g. "KR-67")
        // everywhere in this file. Some modded aircraft (e.g. Blueprinter
        // addons) don't expose a useful code, so those get keyed by
        // `jsonKey` instead (same convention already used for ships/ground
        // units) -- this checks both, code first, so a single lookup works
        // for either kind of entry without duplicating every call site.
        private static bool TryGetByCodeOrJsonKey<T>(Dictionary<string, T> dict, UnitDefinition definition, out T value)
        {
            value = default;
            if (definition == null)
            {
                return false;
            }
            if (!string.IsNullOrEmpty(definition.code) && dict.TryGetValue(definition.code, out value))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(definition.jsonKey) && dict.TryGetValue(definition.jsonKey, out value))
            {
                return true;
            }
            return false;
        }

        private int _currentRwrQuality = DefaultRwrQuality;

        // --- Missile warnings -------------------------------------------------
        // ARH (active radar homing): has its own radar, gets its own "M"
        // contact tracked separately from onRadarWarning since its
        // lifecycle comes from MissileWarning instead. SARH (semi-active):
        // no radar of its own, riding the launcher's beam in -- so instead
        // of a new contact, we flash the launcher's existing one.
        private static Color SarhFlashColorA => WithOpacity(new Color(ThreatFlashColor.r, ThreatFlashColor.g, ThreatFlashColor.b, 0.95f));
        private static Color SarhFlashColorB => WithOpacity(new Color(ThreatColor.r, ThreatColor.g, ThreatColor.b, 0.95f));
        // Fixed, not tied to ThreatFlashColor -- see the note near
        // ThemeColor (this is a fade, not a two-color flash).
        private static Color Rank0SarhPulseColor => WithOpacity(new Color(1f, 0.9f, 0.1f, 0.95f));
        private const float SarhFlashInterval = 0.15f;
        // Rank 0 can't tell color apart well enough to flash yellow/red --
        // it just pulses the existing contact's opacity, and slower.
        private const float SarhOpacityFlashInterval = 0.20f;

        private MissileWarning _missileWarningSystem;
        private bool _missileWarningSubscribed;
        private readonly Dictionary<Unit, int> _sarhThreatCounts = new Dictionary<Unit, int>();
        // Cached at ON time so OnMissileWarningEnded decrements the exact
        // same unit that got incremented, instead of re-resolving
        // GetSarhSourceUnit() a second time and hoping it still agrees. A
        // SARH seeker's radarSource can apparently drift or go stale between
        // the two events (seen mostly on ships, which can carry more than
        // one radar-bearing component) -- re-resolving would then either
        // miss the original dictionary key entirely (stuck-on threat, never
        // decremented) or decrement some other unit's count instead.
        private readonly Dictionary<Missile, Unit> _sarhSourceByMissile = new Dictionary<Missile, Unit>();
        // Rank 0 and Rank 4's IR warning rings (see UpdateIrWarningRing).
        // Just a presence set, not keyed to any per-missile state -- which
        // division(s) it implies gets recomputed fresh every frame, per
        // ring, from each missile's current position.
        private readonly HashSet<Missile> _irMissileContacts = new HashSet<Missile>();

        // ARH/SARH missiles currently being tracked for a looping pack's
        // Tracking cue (see RWRAudioLogic.NotifyTrackingActive and
        // VTOLVRAudio's header comment for why one-shot-per-ping doesn't
        // work for SARH). IR excluded -- it's not "radar guided". The two
        // seeker types key off different lifecycles, added/removed by
        // different call sites: SARH has no radar of its own, so its only
        // signal is MissileWarning ON/OFF (see OnMissileWarningReceived/
        // Ended); ARH starts on ANY radar ping at all (RegisterArhRadarPing,
        // not waiting for confirmed guidance) and ends on that ping going
        // stale (UpdateArhMissileContacts' "contact lost" cleanup), since it
        // has its own radar and a much more direct signal available.
        // Edge-triggered either way: only the transition between empty and
        // non-empty actually notifies, so multiple simultaneous inbound
        // missiles never restart/layer the loop.
        private readonly HashSet<Missile> _radarGuidedTrackingMissiles = new HashSet<Missile>();

        private void RegisterRadarGuidedTracking(Missile missile)
        {
            bool wasEmpty = _radarGuidedTrackingMissiles.Count == 0;
            if (_radarGuidedTrackingMissiles.Add(missile) && wasEmpty)
            {
                RWRAudioLogic.NotifyTrackingActive(true);
            }
        }

        // Radar sources currently giving the player a "red ping"
        // (e.isTarget, same signal/rank-gating as contact.IsTargeted -- no
        // red-on-lock at Rank 0, so this stays empty there too) but with no
        // missile launched yet -- the Targeting loop (WarThunder, F/A-18), a
        // separate concept from Tracking above. Per-emitter, not edge-
        // triggered-by-missile the way Tracking is: added/removed on every
        // ping based on that ping's own isTarget value (see
        // OnRadarWarningReceived), removed when the contact goes stale
        // (UpdateContacts' expired-contact cleanup), and removed the
        // instant a SARH launch is confirmed for that same source (the
        // "transfer to Tracking" case, handled right where
        // OnMissileWarningReceived resolves sarhSourceUnit) -- Tracking's
        // own RegisterRadarGuidedTracking call right after that naturally
        // starts the Tracking loop, so from the audio pack's perspective
        // this is just an ordinary StopTargeting followed by a
        // StartTracking, no special-cased "transfer" primitive needed.
        private readonly HashSet<Unit> _targetingLoopSources = new HashSet<Unit>();

        private void SetTargetingActive(Unit emitter, bool active)
        {
            if (active)
            {
                bool wasEmpty = _targetingLoopSources.Count == 0;
                if (_targetingLoopSources.Add(emitter) && wasEmpty)
                {
                    RWRAudioLogic.NotifyTargetingActive(true);
                }
            }
            else if (_targetingLoopSources.Remove(emitter) && _targetingLoopSources.Count == 0)
            {
                RWRAudioLogic.NotifyTargetingActive(false);
            }
        }

        private const float MissileResolveDelaySeconds = 1f;
        // Rank 3+: sharper gear resolves an ARH missile's designation faster.
        private const float FastMissileResolveDelaySeconds = 0.5f;

        private float CurrentMissileResolveDelaySeconds => _currentRwrQuality >= 3 ? FastMissileResolveDelaySeconds : MissileResolveDelaySeconds;

        private class ArhMissileContact
        {
            public RectTransform Group;
            public RectTransform SymbolTransform;
            public Image SymbolImage;
            public Text SymbolLetter;
            public Text DesignationLabel;
            public float CreationTime;
            public bool Resolved;

            // Rank 0 only: tracked so a quadrant containing an inbound ARH
            // missile is recognized as contested (closest-wins) even though
            // the missile icon itself lives outside _contacts.
            public int Rank0Quadrant = -1;

            // Icon lifecycle is now driven by radar pings (onRadarWarning),
            // not MissileWarning -- refreshed every time this missile's own
            // active seeker radar is detected, same staleness convention as
            // the general _contacts dictionary. MissileWarning only
            // controls HasMissileWarning below.
            public float LastRadarPingTime;

            // True once this specific missile is confirmed actually
            // locked onto/guiding toward the player (MissileWarning fired
            // for it), not just detected as a nearby radar emitter. Ranks
            // 0-3 hold off drawing the connecting line to center until
            // this is true, so a missile that's merely radar-searching
            // nearby (not threatening the player specifically) shows its
            // icon without implying a confirmed threat bearing. Rank 4
            // ignores this and always draws its line once the icon exists.
            public bool HasMissileWarning;
        }

        private readonly Dictionary<Missile, ArhMissileContact> _arhMissileContacts = new Dictionary<Missile, ArhMissileContact>();

        // Rank 4's triangle icon always points back at the player, so its
        // rotation is recomputed every frame. Every rank's icon also gets a
        // line to center (solid, dotted for Rank 4), redrawn every frame
        // from a SegmentPool. The lines get their own container right after
        // _contactsOverlayRoot so they draw on top of every contact (they
        // used to be re-created as its last child every frame, which had
        // the same effect).
        private const float ArhLineThickness = 1.5f;
        private const float ArhLineDashLength = 4f;
        private const float ArhLineDashGap = 3f;
        private RectTransform _arhLineOverlayRoot;
        private readonly SegmentPool _arhLinePool = new SegmentPool("ArhLineSegment");

        // Shared by every overlay that redraws a set of plain Image segments
        // (dashes and bars) every frame: the notch lines, the jamming line
        // of bearing and the ARH missile lines. Those used to Destroy and
        // re-create every segment GameObject every frame -- on the game's
        // own HUD canvas, so the whole canvas was rebuilt every frame too.
        // This keeps the segments and just repositions/re-colors what's
        // needed each frame, hiding whatever's left over.
        private sealed class SegmentPool
        {
            private readonly string _name;
            private readonly List<Image> _segments = new List<Image>();
            private int _used;

            public SegmentPool(string name)
            {
                _name = name;
            }

            public void Begin()
            {
                _used = 0;
            }

            public void Next(RectTransform parent, Vector2 size, Vector2 position, Quaternion rotation, Color color)
            {
                Image image = _used < _segments.Count ? _segments[_used] : null;
                if (image == null)
                {
                    GameObject segmentObject = new GameObject(_name, typeof(RectTransform), typeof(Image));
                    RectTransform newRect = segmentObject.GetComponent<RectTransform>();
                    newRect.SetParent(parent, false);
                    newRect.anchorMin = new Vector2(0.5f, 0.5f);
                    newRect.anchorMax = new Vector2(0.5f, 0.5f);
                    newRect.pivot = new Vector2(0.5f, 0.5f);
                    image = segmentObject.GetComponent<Image>();
                    image.raycastTarget = false;
                    if (_used < _segments.Count)
                    {
                        _segments[_used] = image;
                    }
                    else
                    {
                        _segments.Add(image);
                    }
                }

                RectTransform rect = image.rectTransform;
                rect.sizeDelta = size;
                rect.anchoredPosition = position;
                rect.localRotation = rotation;
                image.color = color;
                if (!image.gameObject.activeSelf)
                {
                    image.gameObject.SetActive(true);
                }
                _used++;
            }

            // Hides every segment not used this frame.
            public void End()
            {
                for (int i = _used; i < _segments.Count; i++)
                {
                    Image image = _segments[i];
                    if (image != null && image.gameObject.activeSelf)
                    {
                        image.gameObject.SetActive(false);
                    }
                }
            }

            // The segments themselves go away with the scope's own
            // GameObjects on a rebuild; this just forgets them.
            public void Clear()
            {
                _segments.Clear();
                _used = 0;
            }
        }

        // --- Jamming -----------------------------------------------------------
        // While an enemy is actively jamming the player (Unit.onJam), the
        // scope floods with fake contacts -- random blips with no real Unit
        // behind them, following the same visual lifecycle as genuine
        // contacts so they can't be told apart at a glance. Rank 4 filters
        // this out entirely.
        private const float JamActiveTimeoutSeconds = 2f;
        private const float JamBatchIntervalMin = 1f;
        private const float JamBatchIntervalMax = 1.5f;
        private const int JamBatchMaxContacts = 5;
        private const float JamShipChance = 0.25f;
        private const float JamAircraftChance = 0.5f;

        private float _lastJamTime = float.NegativeInfinity;
        private float _nextJamBatchTime;
        private Unit _lastJammingUnit;

        private bool IsCurrentlyJammed()
        {
            return (Time.unscaledTime - _lastJamTime) <= JamActiveTimeoutSeconds;
        }

        private class JamGhostContact
        {
            public RectTransform Group;
            public Image[] SymbolImages;
            public Text Label;
            public float SpawnTime;
            public Color BaseColor;

            // Rank 0 only: its low-tech gear can't tell a ghost apart from a
            // real contact, so ghosts compete for quadrant priority the
            // same way real contacts do. No real Unit/position though, so
            // SimulatedRangeMeters stands in for range when closest-wins.
            public int Rank0Quadrant = -1;
            public float Rank0QuadrantEnteredTime;
            public float SimulatedRangeMeters;
        }

        private readonly List<JamGhostContact> _jamGhostContacts = new List<JamGhostContact>();

        // Extra decoy aircraft designators layered on top of whatever the
        // current rank's real aircraft codes are, so jammed contacts can
        // read as something other than the handful of real airframes.
        private static readonly string[] JamAircraftDecoyCodes =
        {
            "F16", "F15", "F14", "F5", "111", "104", "B2", "B17", "P51", "T95",
            "M29", "M25", "M21", "M15", "LA7", "F4", "104", "F18", "E2K", "M2K",
            "B29", "B52", "HELP!", "S57", "S35", "F22", "F35", "C22", "H90", "V49",
            "67", "420", "69", "IDK", "UFO", "???", "CIA", "UMM",
        };

        private void OnJamReceived(Unit.JamEventArgs e)
        {
            if (_poweredOff)
            {
                return;
            }
            _lastJamTime = Time.unscaledTime;
            _lastJammingUnit = e.jammingUnit;
        }

        private List<string> GetJamAircraftDesignationPool()
        {
            Dictionary<string, string> rankDict;
            if (_currentRwrQuality == 0)
            {
                rankDict = Rank0AircraftCodeOverrides;
            }
            else if (_currentRwrQuality == 1)
            {
                rankDict = Rank1AircraftCodeOverrides;
            }
            else
            {
                rankDict = RwrCodeOverrides;
            }

            List<string> pool = new List<string>(rankDict.Values);
            pool.AddRange(JamAircraftDecoyCodes);
            return pool;
        }

        private List<string> GetJamShipDesignationPool()
        {
            if (_currentRwrQuality == 0)
            {
                return new List<string> { "SHP" };
            }
            return new List<string>(ActiveShipCodeOverrides.Values);
        }

        private List<string> GetJamGroundDesignationPool()
        {
            if (_currentRwrQuality == 0)
            {
                return new List<string> { "SAM", "SRC" };
            }
            if (_currentRwrQuality == 1)
            {
                return new List<string>(Rank1GroundCodeOverrides.Values);
            }
            return new List<string>(GroundCodeOverrides.Values);
        }

        private static string PickRandom(List<string> pool)
        {
            if (pool == null || pool.Count == 0)
            {
                return "???";
            }
            return pool[UnityEngine.Random.Range(0, pool.Count)];
        }

        private void UpdateJamGhostContacts()
        {
            bool isJammed = _currentRwrQuality != 4 && IsCurrentlyJammed();

            if (isJammed && _scopeRoot != null && Time.unscaledTime >= _nextJamBatchTime)
            {
                int count = UnityEngine.Random.Range(0, JamBatchMaxContacts + 1);
                for (int i = 0; i < count; i++)
                {
                    CreateJamGhostContact();
                }
                _nextJamBatchTime = Time.unscaledTime + UnityEngine.Random.Range(JamBatchIntervalMin, JamBatchIntervalMax);
            }

            float now = Time.unscaledTime;
            float totalLifetime = ContactBrightSeconds + ContactDarkSeconds + ContactFadeOutSeconds;

            for (int i = _jamGhostContacts.Count - 1; i >= 0; i--)
            {
                JamGhostContact ghost = _jamGhostContacts[i];
                float age = now - ghost.SpawnTime;

                if (age > totalLifetime)
                {
                    if (ghost.Group != null)
                    {
                        Destroy(ghost.Group.gameObject);
                    }
                    _jamGhostContacts.RemoveAt(i);
                    continue;
                }

                if (age > ContactBrightSeconds + ContactDarkSeconds)
                {
                    float fadeT = Mathf.Clamp01((age - ContactBrightSeconds - ContactDarkSeconds) / ContactFadeOutSeconds);
                    Color fading = ghost.BaseColor;
                    fading.a *= DarkenedAlphaFactor * (1f - fadeT);
                    SetGhostColor(ghost, fading);
                }
                else if (age > ContactBrightSeconds)
                {
                    Color dimmed = ghost.BaseColor;
                    dimmed.a *= DarkenedAlphaFactor;
                    SetGhostColor(ghost, dimmed);
                }
                else
                {
                    SetGhostColor(ghost, ghost.BaseColor);
                }
            }
        }

        private void CreateJamGhostContact()
        {
            float roll = UnityEngine.Random.value;
            float bearing = UnityEngine.Random.Range(0f, 360f);

            Vector2 gridPosition;
            int rank0Quadrant = -1;
            float simulatedRangeMeters = 0f;
            if (_currentRwrQuality == 0)
            {
                gridPosition = SnapToQuadrant(bearing);
                rank0Quadrant = GetQuadrantIndex(((bearing % 360f) + 360f) % 360f);
                simulatedRangeMeters = UnityEngine.Random.Range(0f, MaxDisplayRangeMeters);
            }
            else
            {
                gridPosition = BearingRangeToGrid(bearing, UnityEngine.Random.value);
            }

            RectTransform group = CreateContactGroup(_contactsOverlayRoot, "JamGhost", gridPosition);

            Image[] symbolImages;
            string designation;

            if (roll < JamShipChance)
            {
                symbolImages = new[] { CreateBar(group, "ShipSymbol", new Vector2(16f, 2f), new Vector2(0f, ShipSymbolVerticalOffset)) };
                designation = PickRandom(GetJamShipDesignationPool());
            }
            else if (roll < JamShipChance + JamAircraftChance)
            {
                symbolImages = BuildChevronSymbol(group, Vector2.zero);
                designation = PickRandom(GetJamAircraftDesignationPool());
            }
            else
            {
                symbolImages = new[] { BuildDomeSymbol(group, new Vector2(0f, DomeSymbolVerticalOffset)) };
                designation = PickRandom(GetJamGroundDesignationPool());
            }

            Text label = CreateLabel(group, designation, new Vector2(0f, SymbolToLabelOffset), 11, ContactColor);

            _jamGhostContacts.Add(new JamGhostContact
            {
                Group = group,
                SymbolImages = symbolImages,
                Label = label,
                SpawnTime = Time.unscaledTime,
                BaseColor = ContactColor,
                Rank0Quadrant = rank0Quadrant,
                Rank0QuadrantEnteredTime = Time.unscaledTime,
                SimulatedRangeMeters = simulatedRangeMeters,
            });
        }

        private static void SetGhostColor(JamGhostContact ghost, Color color)
        {
            foreach (Image image in ghost.SymbolImages)
            {
                image.color = color;
            }
            if (ghost.Label != null)
            {
                ghost.Label.color = color;
            }
        }

        // Rank 3+ only: unlike the Rank 4 notch line, this points straight
        // at the jammer (no 90-degree offset) -- it's a direction-finding
        // line of bearing, not an evasion heading.
        private void UpdateJamLineOfBearing()
        {
            _jamLobPool.Begin();

            bool showLob = _currentRwrQuality >= 3 && IsCurrentlyJammed();
            if (showLob && _lastJammingUnit != null && _jamLobOverlayRoot != null && _playerAircraft != null)
            {
                float bearing = GetBearingForWorldPosition(_lastJammingUnit.transform.position);
                Vector2 direction = BearingToDirection(bearing);
                Quaternion rotation = Quaternion.Euler(0f, 0f, -bearing);
                Vector2 dashSize = new Vector2(JamLobLineThickness, JamLobDashLength);

                float pitch = JamLobDashLength + JamLobDashGap;
                int dashCount = Mathf.Max(1, Mathf.FloorToInt(JamLobLineLength / pitch));

                for (int i = 0; i < dashCount; i++)
                {
                    float offset = (i * pitch) + (JamLobDashLength / 2f);
                    _jamLobPool.Next(_jamLobOverlayRoot, dashSize, direction * offset, rotation, JamLobColor);
                }

                DrawJamLobXMark(direction * JamLobLineLength);
            }

            _jamLobPool.End();
        }

        private void DrawJamLobXMark(Vector2 position)
        {
            Vector2 barSize = new Vector2(JamLobXThickness, JamLobXSize);
            for (int i = 0; i < 2; i++)
            {
                _jamLobPool.Next(_jamLobOverlayRoot, barSize, position, Quaternion.Euler(0f, 0f, i == 0 ? 45f : -45f), JamLobColor);
            }
        }

        private void EnsureSubscribed()
        {
            CombatHUD hud = SceneSingleton<CombatHUD>.i;
            if (hud == null || hud.aircraft == null)
            {
                return;
            }

            // Already subscribed to this exact aircraft instance -- nothing
            // to do. If the instance changed (respawn/aircraft swap) or our
            // reference went stale, fall through and resubscribe.
            if (_subscribed && _playerAircraft == hud.aircraft)
            {
                return;
            }

            if (_subscribed && _playerAircraft != null)
            {
                try
                {
                    _playerAircraft.onRadarWarning -= OnRadarWarningReceived;
                    _playerAircraft.onJam -= OnJamReceived;
                    _playerAircraft.onDisableUnit -= OnAircraftDisabled;
                }
                catch
                {
                    // best-effort unsubscribe from a possibly-stale instance
                }
            }

            _playerAircraft = hud.aircraft;
            _playerAircraft.onRadarWarning += OnRadarWarningReceived;
            _playerAircraft.onJam += OnJamReceived;
            _playerAircraft.onDisableUnit += OnAircraftDisabled;
            _subscribed = true;

            _currentRwrQuality = FallbackRwrQuality;
            if (OverwriteRwrSettings && TryGetByCodeOrJsonKey(AircraftRwrQualityOverrides, _playerAircraft.definition, out int overrideQuality))
            {
                // A user-set per-aircraft override always wins, even
                // over airframes that would normally roll randomly.
                _currentRwrQuality = overrideQuality;
            }
            else if (CustomRwr.TryGetDefaultRank(_playerAircraft.definition, out int customQuality))
            {
                _currentRwrQuality = customQuality;
            }
            else if (TryGetByCodeOrJsonKey(ProbabilisticRwrQuality, _playerAircraft.definition, out (int Quality, float Weight)[] options))
            {
                _currentRwrQuality = RollWeightedQuality(options);
            }
            else if (TryGetByCodeOrJsonKey(AircraftRwrQuality, _playerAircraft.definition, out int quality))
            {
                _currentRwrQuality = quality;
            }
            ApplyOverlayVisibility();
            BeginPowerDecision();

            WriteDebug($"Subscribed to onRadarWarning for aircraft '{_playerAircraft.name}', RWR quality={_currentRwrQuality}.");
        }

        // Ejection/death: the vanilla Aircraft component isn't destroyed
        // immediately, so without this its onRadarWarning/onMissileWarning
        // could keep firing into our still-attached handlers -- both custom
        // KaceyTronic audio and the vanilla audio this replaces would then
        // keep playing for an aircraft the player no longer controls.
        // Mirrors the same event vanilla's own RadarWarning/MissileWarning-
        // Light/ThreatList unsubscribe from. Contact/threat state is cleared
        // here too, not just the subscriptions -- TGT/MSL are both derived
        // live every frame from this state (see UpdateFullBillboardContent/
        // UpdateCompactBillboardContent), so a lock or missile threat still
        // "active" at the instant of death would otherwise leave them lit
        // indefinitely, since nothing else would ever naturally end it for
        // a unit that no longer exists. Guarded on identity in case this
        // fires late, after EnsureSubscribed() has already moved on to a
        // new aircraft (fast eject-and-respawn) -- a stale disable event
        // for the old one must not stomp the new one's live state.
        private void OnAircraftDisabled(Unit unit)
        {
            if (_playerAircraft == null || unit != _playerAircraft)
            {
                return;
            }

            try
            {
                _playerAircraft.onRadarWarning -= OnRadarWarningReceived;
                _playerAircraft.onJam -= OnJamReceived;
                _playerAircraft.onDisableUnit -= OnAircraftDisabled;
            }
            catch
            {
                // best-effort unsubscribe from a possibly-stale instance
            }

            if (_missileWarningSubscribed && _missileWarningSystem != null)
            {
                try
                {
                    _missileWarningSystem.onMissileWarning -= OnMissileWarningReceived;
                    _missileWarningSystem.offMissileWarning -= OnMissileWarningEnded;
                }
                catch
                {
                    // best-effort unsubscribe from a possibly-stale instance
                }
            }

            foreach (TrackedContact contact in _contacts.Values)
            {
                if (contact.Group != null)
                {
                    Destroy(contact.Group.gameObject);
                }
            }
            foreach (ArhMissileContact arhContact in _arhMissileContacts.Values)
            {
                if (arhContact.Group != null)
                {
                    Destroy(arhContact.Group.gameObject);
                }
            }
            foreach (JamGhostContact ghost in _jamGhostContacts)
            {
                if (ghost.Group != null)
                {
                    Destroy(ghost.Group.gameObject);
                }
            }

            _contacts.Clear();
            _rank0LastHeard.Clear();
            _sarhThreatCounts.Clear();
            _sarhSourceByMissile.Clear();
            _sarhMissileContacts.Clear();
            _arhMissileContacts.Clear();
            _irMissileContacts.Clear();
            _jamGhostContacts.Clear();
            _tgtLightState = default;
            _seenLightState = default;
            _lastJamTime = float.NegativeInfinity;
            _nextJamBatchTime = 0f;
            _lastJammingUnit = null;
            _priorityEmitter = null;

            if (_radarGuidedTrackingMissiles.Count > 0)
            {
                RWRAudioLogic.NotifyTrackingActive(false);
            }
            _radarGuidedTrackingMissiles.Clear();
            if (_targetingLoopSources.Count > 0)
            {
                RWRAudioLogic.NotifyTargetingActive(false);
            }
            _targetingLoopSources.Clear();

            _subscribed = false;
            _playerAircraft = null;
            _missileWarningSystem = null;
            _missileWarningSubscribed = false;
            _missileWarningCheckedAircraft = null;

            WriteDebug($"Aircraft disabled ('{unit?.name}') -- unsubscribed and cleared contact/threat state.");
        }

        private void ResetState()
        {
            if (_subscribed && _playerAircraft != null)
            {
                try
                {
                    _playerAircraft.onRadarWarning -= OnRadarWarningReceived;
                    _playerAircraft.onJam -= OnJamReceived;
                    _playerAircraft.onDisableUnit -= OnAircraftDisabled;
                }
                catch
                {
                    // best-effort unsubscribe from a possibly-stale instance
                }
            }

            if (_missileWarningSubscribed && _missileWarningSystem != null)
            {
                try
                {
                    _missileWarningSystem.onMissileWarning -= OnMissileWarningReceived;
                    _missileWarningSystem.offMissileWarning -= OnMissileWarningEnded;
                }
                catch
                {
                    // best-effort unsubscribe from a possibly-stale instance
                }
            }

            foreach (ArhMissileContact arhContact in _arhMissileContacts.Values)
            {
                if (arhContact.Group != null)
                {
                    Destroy(arhContact.Group.gameObject);
                }
            }

            foreach (JamGhostContact ghost in _jamGhostContacts)
            {
                if (ghost.Group != null)
                {
                    Destroy(ghost.Group.gameObject);
                }
            }

            _contacts.Clear();
            _rank0LastHeard.Clear();
            _sarhThreatCounts.Clear();
            _sarhSourceByMissile.Clear();
            _sarhMissileContacts.Clear();
            _arhMissileContacts.Clear();
            _irMissileContacts.Clear();
            _arhLinePool.Clear();
            _jamGhostContacts.Clear();
            _lastJamTime = float.NegativeInfinity;
            _nextJamBatchTime = 0f;
            if (_radarGuidedTrackingMissiles.Count > 0)
            {
                RWRAudioLogic.NotifyTrackingActive(false);
            }
            _radarGuidedTrackingMissiles.Clear();
            if (_targetingLoopSources.Count > 0)
            {
                RWRAudioLogic.NotifyTargetingActive(false);
            }
            _targetingLoopSources.Clear();
            _playerAircraft = null;
            _subscribed = false;
            _currentRwrQuality = DefaultRwrQuality;
            _missileWarningSystem = null;
            _missileWarningSubscribed = false;
            _missileWarningCheckedAircraft = null;
            _built = false;
            _scopeRoot = null;
            _scopeContentRoot = null;
            _scopeContentGroup = null;
            _poweredOff = false;
            _powerDecisionPending = false;
            _normalOverlayRoot = null;
            _rank0OverlayRoot = null;
            _rank2TicksOverlayRoot = null;
            _normalRingImage = null;
            _normalHalfRingImage = null;
            _normalReticleHorizontalImage = null;
            _normalReticleVerticalImage = null;
            _rank0RingImage = null;
            _rank0HalfRingImage = null;
            _rank0CrossHorizontalImage = null;
            _rank0CrossVerticalImage = null;
            Array.Clear(_rank0IrArcImages, 0, _rank0IrArcImages.Length);
            _rank0IrRingVisible = false;
            _airInterceptBorder = null;
            _airInterceptLabel = null;
            _airInterceptLastPing = float.NegativeInfinity;
            _navalBorder = null;
            _navalLabel = null;
            _navalLastPing = float.NegativeInfinity;
            _radarTruckBorder = null;
            _radarTruckLabel = null;
            _radarTruckLastPing = float.NegativeInfinity;
            _boltstrikeBorder = null;
            _boltstrikeLabel = null;
            _boltstrikeLastPing = float.NegativeInfinity;
            _rank2TickImages.Clear();
            _rank4NotchOverlayRoot = null;
            _rank4NotchPool.Clear();
            _rank4IrOverlayRoot = null;
            Array.Clear(_rank4IrArcImages, 0, _rank4IrArcImages.Length);
            _rank4IrRingVisible = false;
            _jamLobOverlayRoot = null;
            _jamLobPool.Clear();
            _lastJammingUnit = null;
            _normalInnerElements = null;
            _rank0InnerElements = null;
            _contactsOverlayRoot = null;
            _arhLineOverlayRoot = null;
            _priorityDiamondImage = null;
            _splashOverlayRoot = null;
            _splashTitleText = null;
            _splashSubtitleText = null;
            _splashVersionText = null;
            _splashStatusText = null;
            _splashStatusLines = null;
            _splashActive = false;
            _warningPanelRoot = null;
            _warningPanelBackground = null;
            _tgtLightBorder = null;
            _tgtLightLabel = null;
            _mslLightBorder = null;
            _mslLightLabel = null;
            _seenLightBorder = null;
            _seenLightLabel = null;
            _hiLoDiagonal = null;
            _hiBorder = null;
            _hiLabel = null;
            _loBorder = null;
            _loLabel = null;
            _priorityEmitter = null;
            _tgtLightState = default;
            _seenLightState = default;
            _startupPhase = WarningPanelStartupPhase.Done;
            _compactBillboardRoot = null;
            _compactBillboardBackground = null;
            _eyeOutlineImage = null;
            _eyeIrisImage = null;
            _hiChevronImage = null;
            _loChevronImage = null;
        }

        // Ground SARH launchers can borrow a nearby radar truck's radar
        // instead of carrying their own (e.g. the MSV R9 Stratolance
        // Launcher uses whichever HLT-R/MSV Radar truck is within ~200m).
        // missile.owner is the launcher there, but the launcher never emits
        // radar itself and so never becomes a contact -- flashing by owner
        // alone misses it. SARHSeeker.radarSource.attachedUnit is the unit
        // actually illuminating us (both fields private, hence reflection);
        // falls back to missile.owner for all-in-one systems like the
        // T9K41 Boltstrike, where they're the same unit anyway.
        private static readonly FieldInfo SarhRadarSourceField =
            typeof(SARHSeeker).GetField("radarSource", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo RadarAttachedUnitField =
            typeof(Radar).GetField("attachedUnit", BindingFlags.NonPublic | BindingFlags.Instance);

        private static Unit GetSarhSourceUnit(SARHSeeker seeker, Missile missile)
        {
            if (SarhRadarSourceField != null)
            {
                object radar = SarhRadarSourceField.GetValue(seeker);
                if (radar != null && RadarAttachedUnitField != null
                    && RadarAttachedUnitField.GetValue(radar) is Unit attachedUnit)
                {
                    return attachedUnit;
                }
            }
            return missile.owner;
        }

        // PERF: tracked separately from _missileWarningSystem so this can
        // skip the GetComponent call entirely once already subscribed for
        // the current aircraft, instead of paying that cost every frame.
        private Aircraft _missileWarningCheckedAircraft;

        private void EnsureMissileWarningSubscribed()
        {
            if (_playerAircraft == null)
            {
                return;
            }

            if (_missileWarningSubscribed && _missileWarningCheckedAircraft == _playerAircraft)
            {
                return;
            }

            MissileWarning missileWarning = _playerAircraft.GetComponent<MissileWarning>();
            if (missileWarning == null)
            {
                return;
            }

            if (_missileWarningSubscribed && _missileWarningSystem == missileWarning)
            {
                return;
            }

            if (_missileWarningSubscribed && _missileWarningSystem != null)
            {
                try
                {
                    _missileWarningSystem.onMissileWarning -= OnMissileWarningReceived;
                    _missileWarningSystem.offMissileWarning -= OnMissileWarningEnded;
                }
                catch
                {
                    // best-effort unsubscribe from a possibly-stale instance
                }

                // Any "off" event for a missile/launcher tracked against the
                // OLD aircraft will never arrive now that we've unsubscribed
                // from its MissileWarning -- without this, a SARH flash or
                // ARH icon from a previous life (respawn without a full
                // mission restart) could get stuck on-screen forever.
                foreach (ArhMissileContact arhContact in _arhMissileContacts.Values)
                {
                    if (arhContact.Group != null)
                    {
                        Destroy(arhContact.Group.gameObject);
                    }
                }
                _arhMissileContacts.Clear();
                _sarhThreatCounts.Clear();
                _sarhSourceByMissile.Clear();
                _sarhMissileContacts.Clear();
            }

            _missileWarningSystem = missileWarning;
            _missileWarningSystem.onMissileWarning += OnMissileWarningReceived;
            _missileWarningSystem.offMissileWarning += OnMissileWarningEnded;
            _missileWarningSubscribed = true;
            _missileWarningCheckedAircraft = _playerAircraft;
            WriteDebug($"Subscribed to MissileWarning for aircraft '{_playerAircraft.name}'.");
        }

        private void OnMissileWarningReceived(MissileWarning.OnMissileWarning e)
        {
            try
            {
                if (_poweredOff)
                {
                    return;
                }

                Missile missile = e.missile;
                if (missile == null)
                {
                    return;
                }

                // Fires once per missile here, same cadence vanilla's own
                // ThreatList used to add a missile to its alarm system at
                // (onMissileWarning), regardless of seeker type.

                // seekerMode (active/passive) only tells us whether the
                // missile's own radar is transmitting -- IR/ARAD/Optical
                // are just as "passive" as SARH is, so that alone can't
                // tell them apart. The seeker component's actual type can.
                MissileSeeker seeker = missile.GetComponent<MissileSeeker>();

                // With "Use Vanilla IR Missile Warning" on, IR missiles are
                // left to the game's own alarm instead of our Launch Warning.
                if (!VanillaAudioEnabled && !(UseVanillaIrWarning && seeker is IRSeeker))
                {
                    RWRAudioLogic.PlayLaunchWarning();
                }

                if (seeker is ARHSeeker)
                {
                    // ARH: the icon itself is now created/kept alive by
                    // radar pings (OnRadarWarningReceived), not here -- this
                    // just confirms the missile is actually locked onto/
                    // guiding toward the player, which is what unlocks the
                    // connecting line on ranks 0-3 (see UpdateArhMissileContacts).
                    // Defensive CreateArhMissileContact call in case
                    // MissileWarning somehow fires before any radar ping has
                    // -- shouldn't normally happen, but avoids a null lookup
                    // below if it does.
                    CreateArhMissileContact(missile);
                    if (_arhMissileContacts.TryGetValue(missile, out ArhMissileContact arhContact))
                    {
                        arhContact.HasMissileWarning = true;
                    }
                }
                else if (seeker is SARHSeeker sarhSeeker)
                {
                    // SARH: flash whichever unit is actually illuminating us
                    // with radar, if we have a contact for them. Reference-
                    // counted since multiple SARH missiles could be inbound
                    // from the same source at once. IR/ARAD/Optical/etc.
                    // intentionally do neither.
                    Unit sarhSourceUnit = GetSarhSourceUnit(sarhSeeker, missile);
                    if (sarhSourceUnit != null)
                    {
                        _sarhThreatCounts[sarhSourceUnit] = _sarhThreatCounts.TryGetValue(sarhSourceUnit, out int count) ? count + 1 : 1;
                        // Remembered so OnMissileWarningEnded decrements this
                        // exact unit rather than re-resolving (see field comment).
                        _sarhSourceByMissile[missile] = sarhSourceUnit;
                        // Targeting-loop packs: a confirmed SARH launch transfers
                        // this source from the Targeting loop to the
                        // Tracking loop -- RegisterRadarGuidedTracking just
                        // below starts Tracking, so this is the "stop
                        // Targeting" half of that transfer.
                        if (!VanillaAudioEnabled)
                        {
                            SetTargetingActive(sarhSourceUnit, false);
                        }
                    }
                    // The missile object itself, not the source unit -- the
                    // compact billboard's chevrons need an actual position
                    // to check above/below, which _sarhThreatCounts alone
                    // (keyed by launcher/radar, not missile) can't give.
                    _sarhMissileContacts.Add(missile);
                    // SARH has no radar of its own to ping with -- the
                    // launcher's radar is what we detect, and this
                    // onMissileWarning event is the only signal that a SARH
                    // threat exists at all, so this is the only place its
                    // tracking-loop start can key off.
                    RegisterRadarGuidedTracking(missile);
                }
                else if (seeker is IRSeeker)
                {
                    // IR (heat-seeking): no radar of its own for
                    // onRadarWarning to ever pick up, so MissileWarning is
                    // the only signal available at all, same reasoning as
                    // SARH above. Consumed by both Rank 0 and Rank 4's
                    // warning rings (UpdateIrWarningRing) -- tracked
                    // regardless of rank since a HashSet add is cheap and
                    // there's no reason to miss the ON event just because
                    // the current rank doesn't use it.
                    _irMissileContacts.Add(missile);
                }

                if (DevToolsEnabled)
                {
                    WriteDebug($"Missile warning ON: {missile.name} seekerType={(seeker != null ? seeker.GetType().Name : "null")} owner={(missile.owner != null ? missile.owner.name : "null")}");
                }
            }
            catch (Exception ex)
            {
                WriteDebug($"EXCEPTION in OnMissileWarningReceived: {ex}");
            }
        }

        private void OnMissileWarningEnded(MissileWarning.OffMissileWarning e)
        {
            try
            {
                Missile missile = e.missile;
                if (missile == null)
                {
                    return;
                }

                // Lost lock on the player specifically -- doesn't mean the
                // missile stopped radar-searching nearby, so only clear the
                // "confirmed threat" flag (hides the line again on ranks
                // 0-3) rather than destroying the contact. The icon itself
                // now lives/dies by radar-ping staleness in
                // UpdateArhMissileContacts, same as any other contact.
                if (_arhMissileContacts.TryGetValue(missile, out ArhMissileContact arhContact))
                {
                    arhContact.HasMissileWarning = false;
                }

                _irMissileContacts.Remove(missile);

                // Must decrement the exact same source unit that
                // OnMissileWarningReceived incremented, or the reference
                // count never balances -- read back the cached unit from
                // that event instead of re-resolving GetSarhSourceUnit() a
                // second time, since it can disagree with itself between the
                // two calls (see _sarhSourceByMissile's field comment).
                // Falls back to a fresh resolve only if this missile somehow
                // has no cached entry (e.g. an ON event we never saw).
                if (missile.GetComponent<MissileSeeker>() is SARHSeeker sarhSeeker)
                {
                    if (!_sarhSourceByMissile.TryGetValue(missile, out Unit sarhSourceUnit) || sarhSourceUnit == null)
                    {
                        sarhSourceUnit = GetSarhSourceUnit(sarhSeeker, missile);
                    }
                    _sarhSourceByMissile.Remove(missile);
                    _sarhMissileContacts.Remove(missile);

                    // Edge-triggered off, mirroring RegisterRadarGuidedTracking's
                    // edge-triggered on -- SARH's tracking-loop lifecycle is
                    // keyed entirely to this event (its only signal), unlike
                    // ARH's, which ends on radar-ping staleness instead (see
                    // UpdateArhMissileContacts).
                    if (_radarGuidedTrackingMissiles.Remove(missile) && _radarGuidedTrackingMissiles.Count == 0)
                    {
                        RWRAudioLogic.NotifyTrackingActive(false);
                    }

                    if (sarhSourceUnit != null && _sarhThreatCounts.TryGetValue(sarhSourceUnit, out int count))
                    {
                        if (count <= 1)
                        {
                            _sarhThreatCounts.Remove(sarhSourceUnit);
                        }
                        else
                        {
                            _sarhThreatCounts[sarhSourceUnit] = count - 1;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                WriteDebug($"EXCEPTION in OnMissileWarningEnded: {ex}");
            }
        }

        private void CreateArhMissileContact(Missile missile)
        {
            if (_scopeRoot == null || _arhMissileContacts.ContainsKey(missile))
            {
                return;
            }

            RectTransform group = CreateContactGroup(_contactsOverlayRoot, "ArhMissile_" + missile.name, ApplyTieredArhRange(ComputeGridPosition(missile.transform.position)));
            (RectTransform symbolTransform, Image symbolImage, Text symbolLetter) = BuildMissileSymbol(group, Vector2.zero, "M");

            // Rank 0 RWRs can't classify ARH missiles at all -- just the
            // red "M" icon, no designation label ever appears.
            Text label = null;
            if (_currentRwrQuality != 0)
            {
                // Starts unidentified and resolves to its real designation
                // after a short delay, like a real RWR classifying a new track.
                label = CreateLabel(group, "???", new Vector2(0f, SymbolToLabelOffset), 11, WithOpacity(new Color(ThreatColor.r, ThreatColor.g, ThreatColor.b, 0.95f)));
            }

            _arhMissileContacts[missile] = new ArhMissileContact
            {
                Group = group,
                SymbolTransform = symbolTransform,
                SymbolImage = symbolImage,
                SymbolLetter = symbolLetter,
                DesignationLabel = label,
                CreationTime = Time.unscaledTime,
                Resolved = _currentRwrQuality == 0,
                LastRadarPingTime = Time.unscaledTime,
                HasMissileWarning = false,
            };
        }

        // Called from OnRadarWarningReceived every time this missile's own
        // seeker radar is detected -- creates the contact if it doesn't
        // exist yet (first ping) and refreshes its staleness timer either
        // way, so the icon's lifecycle tracks radar visibility rather than
        // MissileWarning.
        private void RegisterArhRadarPing(Missile missile)
        {
            CreateArhMissileContact(missile);
            if (_arhMissileContacts.TryGetValue(missile, out ArhMissileContact contact))
            {
                contact.LastRadarPingTime = Time.unscaledTime;
            }

            if (!VanillaAudioEnabled)
            {
                // One-shot packs (PlayTracking) get it on every ping, same as
                // always. A looping pack instead starts its loop right here
                // -- on any ARH ping at all, not waiting for MissileWarning
                // to confirm it's guiding specifically at the player -- and
                // ends it on radar-ping staleness (contact lost), not on
                // MissileWarning ending (see UpdateArhMissileContacts' stale
                // cleanup). RegisterRadarGuidedTracking is idempotent for an
                // already-tracked missile, so calling it on every ping is
                // harmless.
                RWRAudioLogic.PlayTracking();
                RegisterRadarGuidedTracking(missile);
            }
        }

        // The three ARH missiles in the game, keyed by jsonKey since they
        // all share the generic code "MSL".
        private static readonly Dictionary<string, string> MissileCodeOverrides = new Dictionary<string, string>
        {
            { "ARH1", "98" }, // NL-98
            { "AAM4", "36" }, // AAM-36 Scimitar
            { "AAM2", "29" }, // AAM-29 Scythe
            { "Aryx_Missile_AAM45", "45" }, // AAM-45 Sabre (FS-41 Eclipse)
            { "R6", "R6" },    // R6 Longsword (Expansion 2082)
        };

        private static string GetMissileDesignation(Missile missile)
        {
            if (missile.definition != null && !string.IsNullOrEmpty(missile.definition.jsonKey)
                && MissileCodeOverrides.TryGetValue(missile.definition.jsonKey, out string code))
            {
                return code;
            }

            return "???";
        }

        private void UpdateArhMissileContacts()
        {
            _arhLinePool.Begin();
            if (_arhMissileContacts.Count == 0 || _playerAircraft == null)
            {
                _arhLinePool.End();
                return;
            }

            List<Missile> stale = null;

            foreach (KeyValuePair<Missile, ArhMissileContact> kvp in _arhMissileContacts)
            {
                Missile missile = kvp.Key;
                ArhMissileContact contact = kvp.Value;

                // Icon lifecycle now tracks radar-ping staleness (same
                // ContactBrightSeconds window the general _contacts
                // dictionary uses) rather than MissileWarning, since the
                // missile might still exist and still be radar-searching
                // after it stops threatening the player specifically.
                bool radarSilent = Time.unscaledTime - contact.LastRadarPingTime > ContactBrightSeconds;
                if (missile == null || contact.Group == null || radarSilent)
                {
                    if (contact.Group != null)
                    {
                        Destroy(contact.Group.gameObject);
                    }
                    if (stale == null)
                    {
                        stale = new List<Missile>();
                    }
                    stale.Add(missile);
                    continue;
                }

                Vector2 localPosition = GridToLocalPosition(ApplyTieredArhRange(ComputeGridPosition(missile.transform.position)));
                contact.Group.anchoredPosition = localPosition;

                // Recomputed every frame (rather than once at creation) so
                // a live RWR Opacity / Threat Color change in ConfigManager
                // shows up immediately on already-existing missile contacts.
                Color missileColor = WithOpacity(new Color(ThreatColor.r, ThreatColor.g, ThreatColor.b, 1f));
                if (contact.SymbolImage != null)
                {
                    contact.SymbolImage.color = missileColor;
                }
                if (contact.SymbolLetter != null)
                {
                    contact.SymbolLetter.color = missileColor;
                }
                if (contact.DesignationLabel != null)
                {
                    contact.DesignationLabel.color = WithOpacity(new Color(ThreatColor.r, ThreatColor.g, ThreatColor.b, 0.95f));
                }

                if (_currentRwrQuality == 0)
                {
                    contact.Rank0Quadrant = GetQuadrantForWorldPosition(missile.transform.position);
                }

                if (!contact.Resolved && Time.unscaledTime - contact.CreationTime >= CurrentMissileResolveDelaySeconds)
                {
                    contact.DesignationLabel.text = GetMissileDesignation(missile);
                    contact.Resolved = true;
                }

                // Derived from the icon's actual rendered position (not the
                // raw real-world bearing) so the line always points exactly
                // at the icon even where position gets clamped/snapped
                // (e.g. Rank 0's quadrant snap).
                float distance = localPosition.magnitude;
                if (distance > 0.01f)
                {
                    Vector2 direction = localPosition / distance;
                    float bearingDegrees = Mathf.Atan2(direction.x, direction.y) * Mathf.Rad2Deg;

                    if (_currentRwrQuality == 4 && contact.SymbolTransform != null)
                    {
                        // The triangle always points back at the player, i.e.
                        // the opposite direction from the icon to center.
                        contact.SymbolTransform.localRotation = Quaternion.Euler(0f, 0f, -(bearingDegrees + 180f));
                    }

                    // Ranks 0-3: only draw the line once this missile is a
                    // confirmed threat to the player (MissileWarning fired),
                    // not just a nearby radar-detected emitter -- the icon
                    // alone communicates "ARH missile radar active nearby,"
                    // the line specifically communicates "this one's locked
                    // onto you." Rank 4's gear is good enough to show the
                    // line unconditionally, matching its existing behavior.
                    if (_currentRwrQuality == 4 || contact.HasMissileWarning)
                    {
                        DrawArhConnectingLine(bearingDegrees, distance);
                    }
                }
            }

            _arhLinePool.End();

            if (stale != null)
            {
                foreach (Missile missile in stale)
                {
                    _arhMissileContacts.Remove(missile);

                    // ARH's tracking-loop lifecycle ends on contact lost
                    // (radar-ping staleness), not on MissileWarning ending --
                    // see RegisterArhRadarPing's comment for why it starts on
                    // any ping rather than waiting for confirmed guidance.
                    if (_radarGuidedTrackingMissiles.Remove(missile) && _radarGuidedTrackingMissiles.Count == 0)
                    {
                        RWRAudioLogic.NotifyTrackingActive(false);
                    }
                }
            }
        }

        // Solid for every rank but 4, dotted for Rank 4.
        private void DrawArhConnectingLine(float bearingDegrees, float distance)
        {
            if (_arhLineOverlayRoot == null)
            {
                return;
            }

            Color lineColor = WithOpacity(new Color(ThreatColor.r, ThreatColor.g, ThreatColor.b, 0.6f));
            Vector2 direction = BearingToDirection(bearingDegrees);
            Quaternion rotation = Quaternion.Euler(0f, 0f, -bearingDegrees);

            if (_currentRwrQuality == 4)
            {
                Vector2 dashSize = new Vector2(ArhLineThickness, ArhLineDashLength);
                float pitch = ArhLineDashLength + ArhLineDashGap;
                int dashCount = Mathf.Max(1, Mathf.FloorToInt(distance / pitch));

                for (int i = 0; i < dashCount; i++)
                {
                    float offset = (i * pitch) + (ArhLineDashLength / 2f);
                    if (offset > distance)
                    {
                        break;
                    }
                    _arhLinePool.Next(_arhLineOverlayRoot, dashSize, direction * offset, rotation, lineColor);
                }
            }
            else
            {
                _arhLinePool.Next(_arhLineOverlayRoot, new Vector2(ArhLineThickness, distance), direction * (distance / 2f), rotation, lineColor);
            }
        }

        // Normally Rank 4 only; "Enable Notch line display for every Rank"
        // (General tab) extends it down to ranks 1-3 too. Rank 0 is
        // excluded either way -- it doesn't distinguish targeted-vs-not in
        // the first place (no color coding at that quality), so there's no
        // "targeted by an emitter" signal to hang a notch line off of.
        private static bool ShouldShowNotchLine(int rwrQuality)
        {
            return rwrQuality == 4 || (NotchLineOnAllRanks && rwrQuality >= 1 && rwrQuality <= 3);
        }

        // A notch line 90 degrees off the bearing of anything locking the
        // player or any inbound missile (ARH/SARH) -- flying that heading
        // is what actually notches a Doppler-guided threat, unlike a line
        // pointing straight at it. Redrawn every frame from _rank4NotchPool.
        private void UpdateRank4NotchLines()
        {
            _rank4NotchPool.Begin();
            if (_rank4NotchOverlayRoot != null)
            {
                DrawRank4NotchLines();
            }
            _rank4NotchPool.End();
        }

        private void DrawRank4NotchLines()
        {
            // ApplyOverlayVisibility() only runs at scope build time and on
            // an actual aircraft swap -- it never re-fires when
            // NotchLineOnAllRanks changes live in ConfigManager. Without
            // this, flipping that toggle mid-flight would draw the dash/
            // arc line segments below just fine, but parent them under a
            // GameObject that's still inactive from the last time
            // visibility was computed, so they'd silently not render until
            // the next respawn. Keeping this in sync here every frame
            // covers both triggers (rank change and live config change)
            // with one check. Also has to respect the splash screen's own
            // hiding of this same overlay (SetContactsVisible(false)) --
            // this method runs every frame regardless of splash state, so
            // without the !_splashActive check here it would fight that and
            // re-show the notch line through the splash text.
            bool shouldShow = ShouldShowNotchLine(_currentRwrQuality) && !_splashActive;
            _rank4NotchOverlayRoot.gameObject.SetActive(shouldShow);

            if (!shouldShow || _playerAircraft == null)
            {
                return;
            }

            bool useYellow = Mathf.Repeat(Time.unscaledTime, Rank4NotchFlashInterval * 2f) < Rank4NotchFlashInterval;
            Color flashColor = useYellow ? Rank4NotchColorYellow : Rank4NotchColorOrange;

            foreach (KeyValuePair<Unit, TrackedContact> kvp in _contacts)
            {
                Unit emitter = kvp.Key;
                if (emitter == null)
                {
                    continue;
                }

                bool isLockingTarget = kvp.Value.IsTargeted;
                bool isSarhThreat = _sarhThreatCounts.ContainsKey(emitter);
                if (isLockingTarget || isSarhThreat)
                {
                    DrawRank4NotchLine(Rank4NotchBearing(GetBearingForWorldPosition(emitter.transform.position)), flashColor);
                }
            }

            foreach (KeyValuePair<Missile, ArhMissileContact> kvp in _arhMissileContacts)
            {
                if (kvp.Key != null)
                {
                    DrawRank4NotchLine(Rank4NotchBearing(GetBearingForWorldPosition(kvp.Key.transform.position)), flashColor);
                }
            }
        }

        private void DrawRank4NotchLine(float bearingDegrees, Color color)
        {
            Vector2 direction = BearingToDirection(bearingDegrees);
            Quaternion rotation = Quaternion.Euler(0f, 0f, -bearingDegrees);
            Vector2 dashSize = new Vector2(Rank4NotchLineThickness, Rank4NotchDashLength);

            float pitch = Rank4NotchDashLength + Rank4NotchDashGap;
            int dashCount = Mathf.Max(1, Mathf.FloorToInt(Rank4NotchLineLength / pitch));

            for (int i = 0; i < dashCount; i++)
            {
                float offset = (i * pitch) + (Rank4NotchDashLength / 2f);
                _rank4NotchPool.Next(_rank4NotchOverlayRoot, dashSize, direction * offset, rotation, color);
            }

            // Small bar at the ring where the dotted line arrives. Long-X/
            // thin-Y, the opposite axes from the dashes above (long-Y/
            // thin-X) -- so the same rotation as the dashes keeps it
            // perpendicular to them regardless of the actual bearing.
            _rank4NotchPool.Next(_rank4NotchOverlayRoot, new Vector2(Rank4NotchArcLength, Rank4NotchArcThickness),
                direction * Rank4NotchLineLength, rotation, color);
        }

        // Tracks whether each ring was left showing anything last frame, so
        // the "nothing to do" path below can skip touching its Images
        // entirely once they're already all off, instead of re-issuing
        // SetActive(false) calls every single frame regardless.
        private bool _rank0IrRingVisible;
        private bool _rank4IrRingVisible;

        // Cleans up a missile destroyed without a matching OffMissileWarning
        // ever arriving (shouldn't normally happen, but avoids leaking an
        // entry forever if it does). Split out from UpdateIrWarningRing and
        // run once per frame regardless of rank -- _irMissileContacts is
        // shared between the Rank 0 and Rank 4 rings, and tying this
        // cleanup to one specific ring's own "is it relevant this frame"
        // check would mean it never runs at all while flying anything
        // ranked 1-3.
        private void CleanupStaleIrMissiles()
        {
            if (_irMissileContacts.Count == 0)
            {
                return;
            }

            List<Missile> stale = null;
            foreach (Missile missile in _irMissileContacts)
            {
                if (missile == null)
                {
                    if (stale == null)
                    {
                        stale = new List<Missile>();
                    }
                    stale.Add(missile);
                }
            }
            if (stale != null)
            {
                foreach (Missile missile in stale)
                {
                    _irMissileContacts.Remove(missile);
                }
            }
        }

        // Scratch for UpdateIrWarningRing, reused every frame by both rings.
        private bool[] _irDivisionThreatened = new bool[8];

        // Shared by the Rank 0 (4-division) and Rank 4 (8-division) IR
        // warning rings. Recomputes which division(s) currently have an
        // inbound IR missile every frame (a missile's bearing can drift as
        // it flies, same reasoning as ArhMissileContact.Rank0Quadrant),
        // then flashes just those. Checks _splashActive directly rather
        // than relying on a separate visibility-sync call --
        // UpdateRank4NotchLines() originally didn't, and a live
        // ConfigManager toggle silently not taking effect until next
        // respawn was the bug that came from it.
        private void UpdateIrWarningRing(Image[] arcImages, int targetRank, ref bool wasVisible)
        {
            if (arcImages[0] == null)
            {
                return;
            }

            // No IR missile has an active MissileWarning at all -- by far
            // the common case -- so skip the per-division loop/SetActive
            // calls below entirely rather than paying that cost every
            // frame for nothing. Only actually touches the
            // Images once, the frame the last threat clears, rather than
            // repeating no-op SetActive(false) calls forever afterward.
            bool relevant = _currentRwrQuality == targetRank && _playerAircraft != null && !_splashActive && _irMissileContacts.Count > 0;
            if (!relevant)
            {
                if (wasVisible)
                {
                    for (int i = 0; i < arcImages.Length; i++)
                    {
                        arcImages[i].gameObject.SetActive(false);
                    }
                    wasVisible = false;
                }
                return;
            }

            wasVisible = true;

            int divisionCount = arcImages.Length;
            float divisionSpan = 360f / divisionCount;
            if (_irDivisionThreatened.Length < divisionCount)
            {
                _irDivisionThreatened = new bool[divisionCount];
            }
            bool[] divisionThreatened = _irDivisionThreatened;
            Array.Clear(divisionThreatened, 0, divisionCount);
            foreach (Missile missile in _irMissileContacts)
            {
                if (missile == null)
                {
                    continue;
                }
                float bearing = ((GetBearingForWorldPosition(missile.transform.position) % 360f) + 360f) % 360f;
                divisionThreatened[Mathf.Clamp((int)(bearing / divisionSpan), 0, divisionCount - 1)] = true;
            }

            bool flashOn = Mathf.Repeat(Time.unscaledTime, IrFlashInterval * 2f) < IrFlashInterval;
            for (int i = 0; i < divisionCount; i++)
            {
                arcImages[i].color = IrWarningColor;
                arcImages[i].gameObject.SetActive(divisionThreatened[i] && flashOn);
            }
        }

        // Solid theme color for Rank0IndicatorPingHoldSeconds after the
        // last matching ping, then a linear fade to off over
        // Rank0IndicatorFadeSeconds -- a fresh ping before the fade starts
        // just pushes LastPing forward, refreshing the hold rather than
        // restarting anything (no separate "flash" stage like TGT/SEEN).
        private static Color Rank0IndicatorColor(float lastPingTime, float holdSeconds)
        {
            float sincePing = Time.unscaledTime - lastPingTime;
            if (sincePing <= holdSeconds)
            {
                return Rank0IndicatorActiveColor;
            }

            float fadeT = (sincePing - holdSeconds) / Rank0IndicatorFadeSeconds;
            if (fadeT >= 1f)
            {
                return WarningLightOffColor;
            }

            return Color.Lerp(Rank0IndicatorActiveColor, WarningLightOffColor, fadeT);
        }

        // R9/T9 track a live state (an SARH missile currently guiding on
        // the player, sourced from one of these specific units), not a
        // discrete ping event -- unlike A/I/NVL, there's no fixed hold
        // window here (holdSeconds passed as 0f below): LastPing just gets
        // refreshed every single frame the threat is still active, so the
        // light stays solid for exactly as long as the threat does and
        // starts its 1s fade the instant that stops, instead of lingering
        // "on" for a few extra seconds after the missile's actually gone.
        // Single pass over _sarhThreatCounts checking both jsonKey sets at
        // once, rather than two separate full iterations of the same
        // dictionary every frame.
        private void RefreshGroundSarhSourcePings()
        {
            foreach (Unit unit in _sarhThreatCounts.Keys)
            {
                if (unit == null || unit.definition == null)
                {
                    continue;
                }
                string jsonKey = unit.definition.jsonKey;
                if (jsonKey == "HLT-R" || jsonKey == "Truck2-R" || jsonKey == "MC260_RadarContainer")
                {
                    _radarTruckLastPing = Time.unscaledTime;
                }
                else if (jsonKey == "RadarSAM1")
                {
                    _boltstrikeLastPing = Time.unscaledTime;
                }
            }
        }

        private void UpdateRank0CornerIndicators()
        {
            if (_airInterceptBorder == null)
            {
                return;
            }

            if (_currentRwrQuality != 0 || _splashActive)
            {
                ApplyLightColor(_airInterceptBorder, _airInterceptLabel, WarningLightOffColor);
                ApplyLightColor(_navalBorder, _navalLabel, WarningLightOffColor);
                ApplyLightColor(_radarTruckBorder, _radarTruckLabel, WarningLightOffColor);
                ApplyLightColor(_boltstrikeBorder, _boltstrikeLabel, WarningLightOffColor);
                return;
            }

            RefreshGroundSarhSourcePings();

            ApplyLightColor(_airInterceptBorder, _airInterceptLabel, Rank0IndicatorColor(_airInterceptLastPing, Rank0IndicatorPingHoldSeconds));
            ApplyLightColor(_navalBorder, _navalLabel, Rank0IndicatorColor(_navalLastPing, Rank0IndicatorPingHoldSeconds));
            ApplyLightColor(_radarTruckBorder, _radarTruckLabel, Rank0IndicatorColor(_radarTruckLastPing, 0f));
            ApplyLightColor(_boltstrikeBorder, _boltstrikeLabel, Rank0IndicatorColor(_boltstrikeLastPing, 0f));
        }

        private void OnRadarWarningReceived(Aircraft.OnRadarWarning e)
        {
            try
            {
                if (_poweredOff)
                {
                    return;
                }

                if (e.emitter == null)
                {
                    return;
                }

                if (e.emitter is Missile missileEmitter)
                {
                    // ARH missiles have their own active seeker radar, so
                    // they show up here like any other emitter -- this is
                    // now what actually drives the "M" icon's existence,
                    // not MissileWarning (which only sets HasMissileWarning,
                    // see OnMissileWarningReceived/Ended). SARH/IR/other
                    // missile types have no radar of their own to detect,
                    // so they fall straight through to the same "do
                    // nothing here" behavior as before -- SARH is still
                    // handled entirely by the MissileWarning flash logic.
                    if (missileEmitter.GetComponent<MissileSeeker>() is ARHSeeker)
                    {
                        RegisterArhRadarPing(missileEmitter);
                    }
                    return;
                }

                // Rank 0 A/I & NVL corner lamps -- tracked unconditionally
                // (like _sarhThreatCounts etc.) regardless of current rank,
                // so the state is already correct/fresh whenever the player
                // is actually at Rank 0 to see it. IsTreatedAsShip() checked
                // first, same precedence as CreateContact()'s symbol pick,
                // so a Playable Ships unit (Aircraft-typed under the hood)
                // pings NVL instead of A/I. R9/T9 aren't driven from here at
                // all -- they track live SARH-threat state instead (see
                // RefreshGroundSarhSourcePings(), called from
                // UpdateRank0CornerIndicators()), not raw radar pings.
                ContactKind emitterKind = GetContactKind(e.emitter);
                if (emitterKind == ContactKind.Ship)
                {
                    _navalLastPing = Time.unscaledTime;
                }
                else if (emitterKind == ContactKind.Air)
                {
                    _airInterceptLastPing = Time.unscaledTime;
                }

                if (_currentRwrQuality == 4 && IsCurrentlyJammed())
                {
                    // Rank 4 loses its radar picture entirely while jammed
                    // -- no new contacts, and existing ones stop refreshing
                    // (so they decay through the normal stale/fade cycle).
                    return;
                }

                bool isNewContact = !_contacts.TryGetValue(e.emitter, out TrackedContact contact);
                if (isNewContact)
                {
                    contact = CreateContact(e.emitter);
                    _contacts[e.emitter] = contact;
                    if (DevToolsEnabled)
                    {
                        WriteDebug($"New contact: {e.emitter.name} ({e.emitter.GetType().Name})");
                    }
                }

                bool announceNewContact = isNewContact;
                if (_currentRwrQuality == 0)
                {
                    if (isNewContact && _rank0LastHeard.TryGetValue(e.emitter, out float lastHeard)
                        && Time.unscaledTime - lastHeard <= ContactLifetimeSeconds)
                    {
                        announceNewContact = false;
                    }
                    _rank0LastHeard[e.emitter] = Time.unscaledTime;
                    PruneRank0LastHeard();
                }

                // Custom KaceyTronic audio replaces the vanilla RWR/missile
                // audio (RadarWarningBlipTogglePatch/VanillaAudioTogglePatch)
                // while that toggle is off -- see KaceyTronicAudio's own
                // header comment. A SARH-guiding source's ping plays the
                // Tracking cue instead of a plain Ping, same "threat takes
                // priority over the routine ping" precedence already used
                // for this contact's own coloring/sibling order elsewhere.
                if (!VanillaAudioEnabled)
                {
                    if (announceNewContact)
                    {
                        if (emitterKind == ContactKind.Air)
                        {
                            RWRAudioLogic.PlayNewAir();
                        }
                        else
                        {
                            RWRAudioLogic.PlayNewGround();
                        }
                    }
                    else if (_sarhThreatCounts.ContainsKey(e.emitter))
                    {
                        RWRAudioLogic.PlayTracking();
                    }
                    else
                    {
                        RWRAudioLogic.PlayPing();
                    }
                }

                contact.LastSeenTime = Time.unscaledTime;
                // Loadout-dependent designations (see RadarMountDesignations)
                // can change mid-contact, e.g. a radome getting shot off.
                if (!isNewContact && contact.Label != null)
                {
                    string designation = GetDesignation(e.emitter);
                    if (contact.Label.text != designation)
                    {
                        contact.Label.text = designation;
                    }
                }
                // Rank 0 can't tell a targeting radar apart from a searching
                // one -- no red-on-lock color change on the scope itself at
                // that quality. The warning panel's TGT light is a separate
                // system, though, and isn't rank-gated -- it reads e.isTarget
                // directly rather than contact.IsTargeted, so it still fires
                // at Rank 0 even though that contact's own icon stays green.
                contact.IsTargeted = _currentRwrQuality != 0 && e.isTarget;
                contact.BaseColor = contact.IsTargeted ? TargetedColor : ContactColor;
                SetContactColor(contact, contact.BaseColor);

                // The Targeting loop (WarThunder, F/A-18) -- same signal/rank-gating
                // as contact.IsTargeted right above, not raw e.isTarget (no
                // red-on-lock loop at Rank 0 either). A no-op for any pack
                // without a Targeting concept.
                if (!VanillaAudioEnabled)
                {
                    SetTargetingActive(e.emitter, contact.IsTargeted);
                }

                if (e.isTarget)
                {
                    TriggerSpike(ref _tgtLightState);
                }
                // Mirrors the minimap's own grey/yellow/red ping coloring --
                // grey (e.detected false) is untouched, yellow (detected,
                // not targeted) and red (targeted, always also detected)
                // both count as "seen" here, so SEEN and TGT can flash
                // together on the same targeting ping.
                if (e.detected)
                {
                    TriggerSeenPing(ref _seenLightState);
                }
            }
            catch (Exception ex)
            {
                WriteDebug($"EXCEPTION in OnRadarWarningReceived: {ex}");
            }
        }

        private void UpdateContacts()
        {
            if (_contacts.Count == 0 || _playerAircraft == null)
            {
                // Otherwise the diamond would stay stuck at its last
                // position after every contact fades out, since the rest of
                // this method (and the UpdatePriorityDiamond() call at the
                // end of it) never runs.
                if (_priorityDiamondImage != null)
                {
                    _priorityDiamondImage.gameObject.SetActive(false);
                }
                return;
            }

            float now = Time.unscaledTime;
            List<Unit> expired = null;

            foreach (KeyValuePair<Unit, TrackedContact> kvp in _contacts)
            {
                Unit emitter = kvp.Key;
                TrackedContact contact = kvp.Value;
                float silentFor = now - contact.LastSeenTime;

                float totalLifetime = ContactBrightSeconds + ContactDarkSeconds + ContactFadeOutSeconds;
                if (emitter == null || silentFor > totalLifetime)
                {
                    if (contact.Group != null)
                    {
                        Destroy(contact.Group.gameObject);
                    }

                    // Targeting-loop packs: a contact going stale (fading off the
                    // scope entirely) ends its Targeting loop the same way a
                    // non-red ping or a SARH launch transfer would.
                    if (!VanillaAudioEnabled)
                    {
                        SetTargetingActive(emitter, false);
                    }

                    if (expired == null)
                    {
                        expired = new List<Unit>();
                    }
                    expired.Add(emitter);
                    continue;
                }

                RepositionContact(contact, emitter);

                if (_currentRwrQuality == 0)
                {
                    int quadrant = GetQuadrantForWorldPosition(emitter.transform.position);
                    if (quadrant != contact.Rank0Quadrant)
                    {
                        contact.Rank0Quadrant = quadrant;
                        contact.Rank0QuadrantEnteredTime = now;
                    }
                }

                bool isSarhThreat = _sarhThreatCounts.ContainsKey(emitter);

                // Threat contacts (actively locking you, or a SARH launcher
                // guiding on you) render above everything else sharing
                // _contactsOverlayRoot -- sibling order is what determines
                // Unity UI draw order, so re-asserting last-sibling every
                // frame keeps them on top even as other contacts spawn in
                // after them. Applies at every rank; the flashing SARH
                // colors alternate red/yellow, but the contact stays
                // elevated for the whole threat, not just the red half.
                if (contact.IsTargeted || isSarhThreat)
                {
                    contact.Group.SetAsLastSibling();
                }

                if (_currentRwrQuality == 4 && IsCurrentlyJammed() && !isSarhThreat)
                {
                    // Blank immediately rather than waiting out the normal
                    // stale/fade cycle -- jamming denies the picture, it
                    // doesn't just interrupt updates. Actively-inbound
                    // missile threats (SARH launchers, handled above; ARH
                    // icons are a separate system entirely) still get through.
                    Color hidden = contact.BaseColor;
                    hidden.a = 0f;
                    SetContactColor(contact, hidden);
                }
                else if (isSarhThreat)
                {
                    if (_currentRwrQuality == 0)
                    {
                        // A smooth fade, not a hard toggle -- PingPong's
                        // triangle wave is the right tool here, used as a
                        // continuous 0..1 alpha rather than compared against
                        // a threshold.
                        float alphaMultiplier = Mathf.PingPong(Time.unscaledTime, SarhOpacityFlashInterval) / SarhOpacityFlashInterval;
                        Color pulsed = Rank0SarhPulseColor;
                        pulsed.a *= alphaMultiplier;
                        SetContactColor(contact, pulsed);
                    }
                    else
                    {
                        bool useColorA = Mathf.Repeat(Time.unscaledTime, SarhFlashInterval * 2f) < SarhFlashInterval;
                        SetContactColor(contact, useColorA ? SarhFlashColorA : SarhFlashColorB);
                    }
                }
                else if (silentFor > ContactBrightSeconds + ContactDarkSeconds)
                {
                    // Final quick fade from the dimmed level to fully gone.
                    float fadeT = Mathf.Clamp01((silentFor - ContactBrightSeconds - ContactDarkSeconds) / ContactFadeOutSeconds);
                    Color fading = contact.BaseColor;
                    fading.a *= DarkenedAlphaFactor * (1f - fadeT);
                    SetContactColor(contact, fading);
                }
                else if (silentFor > ContactBrightSeconds)
                {
                    // Stale hold: dimmed but steady, not yet fading.
                    Color dimmed = contact.BaseColor;
                    dimmed.a *= DarkenedAlphaFactor;
                    SetContactColor(contact, dimmed);
                }
                else
                {
                    SetContactColor(contact, contact.BaseColor);
                }
            }

            if (expired != null)
            {
                foreach (Unit emitter in expired)
                {
                    _contacts.Remove(emitter);
                }
            }

            if (_currentRwrQuality == 0)
            {
                EnforceRank0QuadrantPriority();
            }

            UpdatePriorityDiamond();
        }

        // A hollow diamond tracks whichever contact currently has
        // "priority" -- the closest actively-threatening contact (locked
        // onto the player, or a SARH launcher guiding a missile at them) if
        // any exist; otherwise the closest non-stale contact; a stale
        // (dimmed/fading) contact is only picked if it's the only thing
        // left on the scope at all. Re-run every frame so it keeps
        // following as ranges/threats change. Also sets _priorityEmitter,
        // which the warning panel's HI/LO indicator reads independently of
        // whether the diamond itself is showing.
        // The diamond icon itself is Rank 1+ only -- Rank 0's own quadrant
        // priority system already picks one contact per quadrant, and
        // everything sits at a fixed display radius there so "closest"
        // isn't meaningfully visualized on the scope. _priorityEmitter is
        // still computed at Rank 0 though (just not drawn as a diamond),
        // since HI/LO isn't rank-gated. Both the diamond and _priorityEmitter
        // are hidden/cleared entirely while jammed -- the picture is already
        // unreliable then, so highlighting a "priority" contact out of
        // ghosts/blanked data would be misleading. Reappears on its own
        // once IsCurrentlyJammed() goes false again.
        private void UpdatePriorityDiamond()
        {
            if (_priorityDiamondImage == null)
            {
                return;
            }

            if (_playerAircraft == null || IsCurrentlyJammed())
            {
                _priorityDiamondImage.gameObject.SetActive(false);
                _priorityEmitter = null;
                return;
            }

            float now = Time.unscaledTime;

            TrackedContact closestThreat = null;
            Unit closestThreatEmitter = null;
            float closestThreatDistSq = float.MaxValue;
            TrackedContact closestFresh = null;
            Unit closestFreshEmitter = null;
            float closestFreshDistSq = float.MaxValue;
            TrackedContact closestStale = null;
            Unit closestStaleEmitter = null;
            float closestStaleDistSq = float.MaxValue;

            foreach (KeyValuePair<Unit, TrackedContact> kvp in _contacts)
            {
                Unit emitter = kvp.Key;
                if (emitter == null)
                {
                    continue;
                }

                TrackedContact contact = kvp.Value;
                float distSq = (emitter.transform.position - _playerAircraft.transform.position).sqrMagnitude;

                bool isThreat = contact.IsTargeted || _sarhThreatCounts.ContainsKey(emitter);
                if (isThreat && distSq < closestThreatDistSq)
                {
                    closestThreatDistSq = distSq;
                    closestThreat = contact;
                    closestThreatEmitter = emitter;
                }

                // Mirrors UpdateContacts()'s own coloring split -- an active
                // SARH threat never dims regardless of silence time, so it's
                // never treated as stale here either.
                bool isStale = !isThreat && (now - contact.LastSeenTime) > ContactBrightSeconds;
                if (isStale)
                {
                    if (distSq < closestStaleDistSq)
                    {
                        closestStaleDistSq = distSq;
                        closestStale = contact;
                        closestStaleEmitter = emitter;
                    }
                }
                else if (distSq < closestFreshDistSq)
                {
                    closestFreshDistSq = distSq;
                    closestFresh = contact;
                    closestFreshEmitter = emitter;
                }
            }

            // Stale contacts are only picked as a last resort, when
            // there's nothing fresh or actively threatening left to
            // point at.
            TrackedContact priority = closestThreat ?? closestFresh ?? closestStale;
            Unit priorityEmitter = closestThreat != null ? closestThreatEmitter
                : closestFresh != null ? closestFreshEmitter
                : closestStaleEmitter;
            if (priority == null || priority.Group == null)
            {
                _priorityDiamondImage.gameObject.SetActive(false);
                _priorityEmitter = null;
                return;
            }

            _priorityEmitter = priorityEmitter;

            if (_currentRwrQuality < 1)
            {
                _priorityDiamondImage.gameObject.SetActive(false);
                return;
            }

            _priorityDiamondImage.gameObject.SetActive(true);
            _priorityDiamondImage.rectTransform.anchoredPosition = priority.Group.anchoredPosition;
            _priorityDiamondImage.rectTransform.SetAsLastSibling();

            // Matches whatever the contact itself was just colored this
            // frame (normal/targeted/SARH-flash/stale-dim/fade-out/jammed-
            // hidden) -- this runs after the main per-contact coloring pass
            // above, so SymbolImages[0].color already reflects this frame's
            // final color rather than duplicating that whole state machine.
            if (priority.SymbolImages != null && priority.SymbolImages.Length > 0)
            {
                _priorityDiamondImage.color = priority.SymbolImages[0].color;
            }
        }

        private void RepositionContact(TrackedContact contact, Unit emitter)
        {
            Vector2 gridPosition = ComputeGridPosition(emitter.transform.position);
            if (TieredThreatOrganizationEnabled && _currentRwrQuality != 0)
            {
                gridPosition = OverrideRangeFraction(gridPosition, RangeFractionForTier(ComputeThreatTier(emitter, contact)));
            }
            contact.Group.anchoredPosition = GridToLocalPosition(gridPosition);
        }

        private Vector2 ComputeGridPosition(Vector3 worldPosition)
        {
            Vector3 relative = worldPosition - _playerAircraft.transform.position;
            float right = Vector3.Dot(relative, _playerAircraft.transform.right);
            float forward = Vector3.Dot(relative, _playerAircraft.transform.forward);
            float bearingDegrees = Mathf.Atan2(right, forward) * Mathf.Rad2Deg;

            if (_currentRwrQuality == 0)
            {
                // Rank 0 (old Russian-style RWR): no real range/bearing
                // precision, just which of the four quadrants the threat
                // is roughly in.
                return SnapToQuadrant(bearingDegrees);
            }

            float rangeFraction = Mathf.Clamp01(relative.magnitude / MaxDisplayRangeMeters);

            return BearingRangeToGrid(bearingDegrees, rangeFraction);
        }

        // Quadrant centers (NE/SE/SW/NW), snapped to a fixed radius near
        // the outer edge so all rank-0 contacts sit in one of four spots.
        private static readonly float[] QuadrantBearings = { 45f, 135f, 225f, 315f };

        private static Vector2 SnapToQuadrant(float bearingDegrees)
        {
            float normalized = ((bearingDegrees % 360f) + 360f) % 360f;
            return BearingRangeToGrid(QuadrantBearings[GetQuadrantIndex(normalized)], 1f);
        }

        // 0=NE (0-90), 1=SE (90-180), 2=SW (180-270), 3=NW (270-360).
        private static int GetQuadrantIndex(float normalizedBearingDegrees)
        {
            return Mathf.Clamp((int)(normalizedBearingDegrees / 90f), 0, 3);
        }

        private float GetBearingForWorldPosition(Vector3 worldPosition)
        {
            Vector3 relative = worldPosition - _playerAircraft.transform.position;
            float right = Vector3.Dot(relative, _playerAircraft.transform.right);
            float forward = Vector3.Dot(relative, _playerAircraft.transform.forward);
            return Mathf.Atan2(right, forward) * Mathf.Rad2Deg;
        }

        // GetBearingForWorldPosition() is already relative to the player's
        // own nose (0 = straight ahead), so "closest to the player's
        // current heading" just means picking whichever of the two
        // perpendicular options sits closer to 0 -- i.e. whichever notch
        // heading is the smaller turn away from where the player's already
        // pointed, rather than always adding 90 and sometimes landing the
        // "ideal" notch heading behind the aircraft.
        private static float Rank4NotchBearing(float threatBearingDegrees)
        {
            float optionA = NormalizeBearing(threatBearingDegrees + 90f);
            float optionB = NormalizeBearing(threatBearingDegrees - 90f);
            return Mathf.Abs(optionA) <= Mathf.Abs(optionB) ? optionA : optionB;
        }

        // Wraps to (-180, 180].
        private static float NormalizeBearing(float bearingDegrees)
        {
            return Mathf.Repeat(bearingDegrees + 180f, 360f) - 180f;
        }

        private int GetQuadrantForWorldPosition(Vector3 worldPosition)
        {
            float normalized = ((GetBearingForWorldPosition(worldPosition) % 360f) + 360f) % 360f;
            return GetQuadrantIndex(normalized);
        }

        // Rank 0 only: everything snaps to one of four quadrant spots, so
        // only one contact is ever shown per quadrant -- normally the most
        // recent arrival wins, but if the quadrant has a SARH launcher
        // tracking the player or an inbound ARH missile, the physically
        // closest contender wins instead (recency stops mattering once
        // there's a live threat). Re-run every frame so a contact that
        // wanders into an occupied quadrant, not just a new one, still gets
        // arbitrated. ARH missile icons are never touched here -- separate
        // dictionary, always visible. Jam ghosts compete on the same terms
        // as real contacts (their SimulatedRangeMeters stands in for real
        // range), since Rank 0's gear can't tell them apart anyway.
        // Drops emitters not heard for a full contact lifetime (or since
        // destroyed). Only bothers once the table has grown a bit.
        private void PruneRank0LastHeard()
        {
            if (_rank0LastHeard.Count < 32)
            {
                return;
            }

            float now = Time.unscaledTime;
            foreach (KeyValuePair<Unit, float> entry in _rank0LastHeard)
            {
                if (entry.Key == null || now - entry.Value > ContactLifetimeSeconds)
                {
                    _rank0LastHeardExpired.Add(entry.Key);
                }
            }
            foreach (Unit emitter in _rank0LastHeardExpired)
            {
                _rank0LastHeard.Remove(emitter);
            }
            _rank0LastHeardExpired.Clear();
        }

        // Scratch for EnforceRank0QuadrantPriority, refilled per quadrant.
        private readonly List<Unit> _quadrantUnitContenders = new List<Unit>();
        private readonly List<JamGhostContact> _quadrantGhostContenders = new List<JamGhostContact>();

        private void EnforceRank0QuadrantPriority()
        {
            if (_playerAircraft == null)
            {
                return;
            }

            List<Unit> unitContenders = _quadrantUnitContenders;
            List<JamGhostContact> ghostContenders = _quadrantGhostContenders;
            for (int quadrant = 0; quadrant < 4; quadrant++)
            {
                unitContenders.Clear();
                ghostContenders.Clear();
                bool hasThreat = false;

                foreach (KeyValuePair<Unit, TrackedContact> kvp in _contacts)
                {
                    if (kvp.Value.Rank0Quadrant != quadrant)
                    {
                        continue;
                    }

                    unitContenders.Add(kvp.Key);

                    if (_sarhThreatCounts.ContainsKey(kvp.Key))
                    {
                        hasThreat = true;
                    }
                }

                foreach (JamGhostContact ghost in _jamGhostContacts)
                {
                    if (ghost.Rank0Quadrant == quadrant)
                    {
                        ghostContenders.Add(ghost);
                    }
                }

                if (unitContenders.Count + ghostContenders.Count <= 1)
                {
                    continue;
                }

                if (!hasThreat)
                {
                    foreach (ArhMissileContact missileContact in _arhMissileContacts.Values)
                    {
                        if (missileContact.Rank0Quadrant == quadrant)
                        {
                            hasThreat = true;
                            break;
                        }
                    }
                }

                Unit winnerUnit = null;
                JamGhostContact winnerGhost = null;

                if (hasThreat)
                {
                    float bestRange = float.MaxValue;
                    foreach (Unit candidate in unitContenders)
                    {
                        float range = Vector3.Distance(candidate.transform.position, _playerAircraft.transform.position);
                        if (range < bestRange)
                        {
                            bestRange = range;
                            winnerUnit = candidate;
                            winnerGhost = null;
                        }
                    }
                    foreach (JamGhostContact candidate in ghostContenders)
                    {
                        if (candidate.SimulatedRangeMeters < bestRange)
                        {
                            bestRange = candidate.SimulatedRangeMeters;
                            winnerGhost = candidate;
                            winnerUnit = null;
                        }
                    }
                }
                else
                {
                    float bestTime = float.NegativeInfinity;
                    foreach (Unit candidate in unitContenders)
                    {
                        float enteredTime = _contacts[candidate].Rank0QuadrantEnteredTime;
                        if (enteredTime > bestTime)
                        {
                            bestTime = enteredTime;
                            winnerUnit = candidate;
                            winnerGhost = null;
                        }
                    }
                    foreach (JamGhostContact candidate in ghostContenders)
                    {
                        if (candidate.Rank0QuadrantEnteredTime > bestTime)
                        {
                            bestTime = candidate.Rank0QuadrantEnteredTime;
                            winnerGhost = candidate;
                            winnerUnit = null;
                        }
                    }
                }

                foreach (Unit candidate in unitContenders)
                {
                    if (candidate == winnerUnit)
                    {
                        continue;
                    }

                    TrackedContact loser = _contacts[candidate];
                    if (loser.Group != null)
                    {
                        Destroy(loser.Group.gameObject);
                    }
                    _contacts.Remove(candidate);
                }

                foreach (JamGhostContact candidate in ghostContenders)
                {
                    if (candidate == winnerGhost)
                    {
                        continue;
                    }

                    if (candidate.Group != null)
                    {
                        Destroy(candidate.Group.gameObject);
                    }
                    _jamGhostContacts.Remove(candidate);
                }
            }
        }

        private TrackedContact CreateContact(Unit emitter)
        {
            RectTransform group = CreateContactGroup(_contactsOverlayRoot, "Contact_" + emitter.name, Vector2.zero);

            Image[] symbolImages;
            ContactKind kind = GetContactKind(emitter);
            if (kind == ContactKind.Ship)
            {
                symbolImages = new[] { CreateBar(group, "ShipSymbol", new Vector2(16f, 2f), new Vector2(0f, ShipSymbolVerticalOffset)) };
            }
            else if (kind == ContactKind.Air)
            {
                symbolImages = BuildChevronSymbol(group, Vector2.zero);
            }
            else
            {
                symbolImages = new[] { BuildDomeSymbol(group, new Vector2(0f, DomeSymbolVerticalOffset)) };
            }

            string designation = GetDesignation(emitter);
            Text label = CreateLabel(group, designation, new Vector2(0f, SymbolToLabelOffset), 11, ContactColor);

            TrackedContact contact = new TrackedContact
            {
                Group = group,
                SymbolImages = symbolImages,
                Label = label,
                LastSeenTime = Time.unscaledTime,
            };

            RepositionContact(contact, emitter);
            return contact;
        }

        // Hand-picked short RWR codes for the aircraft that actually carry
        // radar (and can therefore ever trigger onRadarWarning), keyed by
        // their real UnitDefinition.code.
        private static readonly Dictionary<string, string> RwrCodeOverrides = new Dictionary<string, string>
        {
            { "FS-20", "F20" },  // Vortex
            { "VT-7", "VT7" },   // Vagrant
            { "AB-4", "AB4" },   // Alkyon
            { "EW-25", "E25" },  // Medusa
            { "SFB-81", "B81" }, // Darkreach
            { "FS-12", "F12" },  // Revoker
            { "KR-67", "K67" },  // Ifrit

            // Blueprinter addon aircraft (jsonKey-keyed). MiG-15/RAH-72
            // omitted for lack of radar
            { "Aryx_LightFighter1", "F99" },       // F-99 Shrike
            { "Aryx_F16M_KingViper", "F16" },      // F-16M King Viper
            { "P_Trisurface1", "FS3" },            // FS-3 Ternion
            { "Aryx_CargoPlane1", "260" },         // MC-260 Chimera
            { "Aryx_Interceptor1", "F41" },        // FS-41 Eclipse
            { "Aryx_F22E_StrikeRaptor", "F22" },   // F-22E Strike Raptor
            { "1509_palafighter1", "K33" },        // KR-33 Agni
            { "AH31_Kukri", "H31" },               // AH-31 Kukri
            { "SuperBuccaneerS1A_Local", "SB3" },  // SB-3 Super Buccaneer
            { "P220Primrose", "220" },             // P220 Primrose
            { "PB22Trident", "P22" },              // PB-22 Trident
            { "MiG21K", "M21" },                   // MiG-21K Koshchei
            { "kestrel", "106" },                  // FQ-106 Kestrel
            { "F4E_Phantom", "F4E" },              // F-4E Phantom

        };

        // Ship classes all share the generic code "SHP" (or "PB"), so those
        // can't be told apart the same way -- keyed by jsonKey instead.
        // Surf Class Patrol Boat has no radar and is omitted.
        private static readonly Dictionary<string, string> ShipCodeOverrides = new Dictionary<string, string>
        {
            { "Frigate1", "FFL" },       // Argus
            { "SmallCarrier1", "CVE" },  // Cursor
            { "Corvette1", "FS" },       // Shard
            { "AssaultCarrier1", "AAS" }, // Annex
            { "Destroyer1", "DDG" },     // Dynamo
            { "FleetCarrier1", "CV" },   // Hyperion

            // Aryx Naval Expansion (NAVEX) + FS-41 Eclipse's pair of carriers.
            { "Aryx_StrikeCarrier1", "CGN" },       // Andromeda Class Cruiser
            { "Aryx_SupplyShip1", "AP" },           // Atlas Class Supply Ship
            { "Aryx_EscortCarrier1", "CVE" },       // Devotion Class Light Carrier
            { "Aryx_LightCATOBAR1", "CV" },         // Helion Class Carrier
            { "Aryx_HeavyFrigate1", "FFG" },        // Ironside Class Frigate
            { "Aryx_Supercarrier1", "CVN" },        // Penumbra Class Supercarrier (FS-41 bundle)
            { "Aryx_MissileFrigate_Styx", "PG" },   // Styx Class Missile Cutter

            // Expansion 2082 (ex QOL Mod)
            { "P_SuperCarrier1", "CVN" },           // Aethel Class Carrier
            { "P_Cruiser1", "CG" },                 // Atrox Class Cruiser
            { "P_Ekranoplan1", "GEV" },             // Kairos Class Ekranoplan (Ground Effect Vehicle)
            { "P_Corvette1", "FS" },                // Mohawk Class Corvette

            // Phoenix's Ship Expansion
            { "1509_Battleship1", "BBG" },           // Destrier Class Battleship
            { "1509_Battleship1_N" "BBG" },          // Destrier Class Battleship (Nuclear-Tipped Shells)
            { "1509_Frigate2" "FFG"},                // Rayleigh Class Frigate

            // Playable Ships addon -- same code as the vanilla class each
            // one is equivalent to. LandingKraft omitted, same reasoning as
            // Surf Class Patrol Boat above (no radar). PatrolBote isn't
            // equivalent to any existing class, so it just gets a literal
            // "PB" in both tables instead of a realistic/simple pair.
            { "SmallKarrier", "CVE" },        // Cursor-class equivalent
            { "PatrolBote", "PB" },
            { "Korvette1", "FS" },            // Shard-class equivalent
            { "Frickate1", "FFL" },           // Argus-class equivalent
            { "Destroyer1_Player", "DDG" },   // Dynamo-class equivalent
            { "AssaultKarrier", "AAS" },      // Annex-class equivalent
            { "FleetKarrier", "CV" },         // Hyperion-class equivalent
        };

        // "Use Simple Ship Designators" (General tab) alternative to
        // ShipCodeOverrides above -- same jsonKeys, simpler class-name-based
        // codes instead of realistic hull-classification codes. Also
        // incidentally disambiguates two pairs that share a hull code under
        // the real system (CVE: Cursor/Devotion Class, CV: Hyperion/Helion
        // Class).
        private static readonly Dictionary<string, string> SimpleShipCodeOverrides = new Dictionary<string, string>
        {
            { "Frigate1", "ARG" },       // Argus
            { "SmallCarrier1", "CSR" },  // Cursor
            { "Corvette1", "SHD" },      // Shard
            { "AssaultCarrier1", "ANX" }, // Annex
            { "Destroyer1", "DYN" },     // Dynamo
            { "FleetCarrier1", "HYP" },  // Hyperion

            { "Aryx_StrikeCarrier1", "AND" },       // Andromeda Class Cruiser
            { "Aryx_SupplyShip1", "ATL" },          // Atlas Class Supply Ship
            { "Aryx_EscortCarrier1", "DVO" },       // Devotion Class Light Carrier
            { "Aryx_LightCATOBAR1", "HEL" },        // Helion Class Carrier
            { "Aryx_HeavyFrigate1", "IRN" },        // Ironside Class Frigate
            { "Aryx_Supercarrier1", "PNU" },        // Penumbra Class Supercarrier (FS-41 bundle)
            { "Aryx_MissileFrigate_Styx", "STX" },  // Styx Class Missile Cutter

            { "P_SuperCarrier1", "AET" },           // Aethel Class Carrier
            { "P_Cruiser1", "ATX" },                 // Atrox Class Cruiser
            { "P_Ekranoplan1", "KAI" },             // Kairos Class Ekranoplan (Ground Effect Vehicle)
            { "P_Corvette1", "MHK" },                // Mohawk Class Corvette

            { "1509_Battleship1", "DST" },           // Destrier Class Battleship
            { "1509_Battleship1_N" "DSN" },          // Destrier Class Battleship (Nuclear-Tipped Shells)
            { "1509_Frigate2" "RAY"},                // Rayleigh Class Frigate

            { "SmallKarrier", "CSR" },        // Cursor-class equivalent
            { "PatrolBote", "PB" },
            { "Korvette1", "SHD" },           // Shard-class equivalent
            { "Frickate1", "ARG" },           // Argus-class equivalent
            { "Destroyer1_Player", "DYN" },   // Dynamo-class equivalent
            { "AssaultKarrier", "ANX" },      // Annex-class equivalent
            { "FleetKarrier", "HYP" },        // Hyperion-class equivalent
        };

        private static Dictionary<string, string> ActiveShipCodeOverrides =>
            UseSimpleShipDesignators ? SimpleShipCodeOverrides : ShipCodeOverrides;

        // Playable Ships addon makes these ship classes flyable, which
        // means the units themselves are Aircraft (so they can be piloted)
        // -- but every other RWR check (symbol shape, designation table)
        // should still treat them as ships. IsTreatedAsShip() is the single
        // choke point for that; every "emitter is Ship" check in this file
        // goes through it instead, checked before any "is Aircraft" branch.
        private static readonly HashSet<string> ShipTypeOverrideJsonKeys = new HashSet<string>
        {
            "SmallKarrier",
            "LandingKraft",
            "PatrolBote",
            "Korvette1",
            "Frickate1",
            "Destroyer1_Player",
            "AssaultKarrier",
            "FleetKarrier",
        };

        // Single choke point for "is this contact air, sea or ground" --
        // symbol, new-contact sound, Rank 0 corner lamps and the per-rank
        // designation tables all go through it. custom_rwr.txt's icontype
        // wins; otherwise ships (incl. Playable Ships units) first, then
        // anything Aircraft-typed, then everything else is ground.
        private static ContactKind GetContactKind(Unit emitter)
        {
            if (CustomRwr.TryGetKind(emitter.definition, out ContactKind kind))
            {
                return kind;
            }
            if (IsTreatedAsShip(emitter))
            {
                return ContactKind.Ship;
            }
            return emitter is Aircraft ? ContactKind.Air : ContactKind.Ground;
        }

        private static bool IsTreatedAsShip(Unit emitter)
        {
            if (emitter is Ship)
            {
                return true;
            }
            return emitter.definition != null && !string.IsNullOrEmpty(emitter.definition.jsonKey)
                && ShipTypeOverrideJsonKeys.Contains(emitter.definition.jsonKey);
        }

        // "Threat Tier Organization" (General, see Plugin.cs) -- when
        // enabled, replaces true-range contact placement on Ranks 1-4
        // (Rank 0 already has its own quadrant-snapping scheme, untouched
        // here) with a fixed radius per lethality tier, the same idea as a
        // real F-16 RWR grouping contacts by threat level rather than by
        // literal range. Bearing is always real either way -- only the
        // radial distance from center gets snapped.
        public static bool TieredThreatOrganizationEnabled;

        internal enum ThreatTier
        {
            Aware,
            Critical,
            Lethal,
        }

        // Aware sits at the same outer-edge clamp normal contacts already
        // max out at (MaxContactRadius); Critical lands exactly on the
        // half-range ring (0.5 is that ring's own radius fraction, see
        // BuildHalfRangeRing); Lethal sits just clear of the center
        // reticle's own 10px half-length.
        private const float TierAwareRangeFraction = 1f;
        private const float TierCriticalRangeFraction = 0.5f;
        private const float TierLethalRangeFraction = 0.18f;

        private static float RangeFractionForTier(ThreatTier tier)
        {
            switch (tier)
            {
                case ThreatTier.Lethal:
                    return TierLethalRangeFraction;
                case ThreatTier.Critical:
                    return TierCriticalRangeFraction;
                default:
                    return TierAwareRangeFraction;
            }
        }

        // Default/upgrade ladder: Aware -> Critical (locked onto you, or
        // flying a designated fighter airframe regardless of lock state) ->
        // Lethal (actively guiding a missile onto you) -- highest wins.
        // ARH missile icons are a separate system (see ApplyTieredArhRange)
        // and are always Lethal outright, not run through this ladder.
        private ThreatTier ComputeThreatTier(Unit emitter, TrackedContact contact)
        {
            if (_sarhThreatCounts.ContainsKey(emitter))
            {
                return ThreatTier.Lethal;
            }
            if (contact.IsTargeted || IsFighterAircraft(emitter))
            {
                return ThreatTier.Critical;
            }
            return ThreatTier.Aware;
        }

        // Keyed by code/jsonKey exactly like TryGetByCodeOrJsonKey expects
        // -- these airframes count as at least Critical tier regardless of
        // lock state.
        private static readonly Dictionary<string, bool> FighterAircraftCodes = new Dictionary<string, bool>
        {
            { "FS-12", true }, // Revoker
            { "FS-20", true }, // Vortex
            { "KR-67", true }, // Ifrit
            { "VT-7", true },  // Vagrant

            // Blueprinter addon fighters.
            { "Aryx_LightFighter1", true },     // F-99 Shrike
            { "Aryx_Interceptor1", true },      // FS-41 Eclipse
            { "Aryx_F16M_KingViper", true },    // F-16M King Viper
            { "Aryx_F22E_StrikeRaptor", true }, // F-22E Strike Raptor
            { "1509_palafighter1", true },      // KR-33 Agni
            { "kestrel", true },                 // FQ-106 Kestrel
            
        };

        private static bool IsFighterAircraft(Unit emitter)
        {
            return emitter is Aircraft && TryGetByCodeOrJsonKey(FighterAircraftCodes, emitter.definition, out _);
        }

        // Replaces gridPosition's magnitude while keeping its direction
        // (real bearing) -- shared by both the per-tier contact placement
        // and the ARH-missile-is-always-Lethal placement below.
        private static Vector2 OverrideRangeFraction(Vector2 gridPosition, float rangeFraction)
        {
            if (gridPosition == Vector2.zero)
            {
                return gridPosition;
            }
            return gridPosition.normalized * (rangeFraction * GridExtent);
        }

        // ARH missile icons are always Lethal under tiered organization --
        // an actual missile already actively pinging you with its own
        // radar isn't a judgment call the way a regular contact's tier is.
        private Vector2 ApplyTieredArhRange(Vector2 gridPosition)
        {
            if (TieredThreatOrganizationEnabled && _currentRwrQuality != 0)
            {
                return OverrideRangeFraction(gridPosition, TierLethalRangeFraction);
            }
            return gridPosition;
        }

        // Ground vehicles and buildings, also keyed by jsonKey. Note
        // radarStation1's jsonKey is lowercase-r, unlike the others.
        private static readonly Dictionary<string, string> GroundCodeOverrides = new Dictionary<string, string>
        {
            { "RadarSAM1", "T9" },      // T9K41 Boltstrike (has its own radar, unlike SAMTurret1)
            { "HLT-R", "ROW" },         // HLT Radar Truck
            { "Truck2-R", "ROW" },      // MSV Radar
            { "radarStation1", "EW" }, // Radar Station
            { "MC260_RadarContainer", "CNT" }, // MC-260 Chimera's mobile Radar Container
        };

        // Rank 0's own, cruder set of designators: only a handful of
        // aircraft get identified at all (the rest read "???"), and every
        // ship/ground radar/building is lumped into one generic label
        // rather than getting its own real code.
        private static readonly Dictionary<string, string> Rank0AircraftCodeOverrides = new Dictionary<string, string>
        {
            { "FS-20", "F+" },  // Vortex
            { "VT-7", "F" },    // Vagrant
            { "AB-4", "???" },  // Alkyon
            { "EW-25", "AEW" }, // Medusa
            { "SFB-81", "B" },  // Darkreach
            { "FS-12", "F" },   // Revoker
            { "KR-67", "???" }, // Ifrit

            // Blueprinter addon aircraft. MiG-15/RAH-72 Knockout omitted
            // -- no radar, never appear as contacts.
            { "Aryx_LightFighter1", "F" },     // F-99 Shrike
            { "Aryx_F16M_KingViper", "F" },    // F-16M King Viper
            { "P_Trisurface1", "F+" },         // FS-3 Ternion
            { "Aryx_CargoPlane1", "C" },       // MC-260 Chimera
            { "Aryx_Interceptor1", "???" },    // FS-41 Eclipse
            { "Aryx_F22E_StrikeRaptor", "F+" }, // F-22E Strike Raptor
            { "1509_palafighter1", "F" },      // KR-33 Agni
            { "AH31_Kukri", "H" },             // AH-31 Kukri
            { "SuperBuccaneerS1A_Local", "B"}, // SB-3 Super Buccaneer
            { "P220Primrose", "P" },           // P220 Primrose
            { "PB22Trident", "B" },            // PB-22 Trident
            { "MiG21K", "F" },                 // MiG-21K Koshchei
            { "kestrel", "???" },              // FQ-106 Kestrel
            { "F4E_Phantom", "F" },            // F-4E Phantom
        };

        private string GetRank0Designation(Unit emitter)
        {
            ContactKind kind = GetContactKind(emitter);
            if (kind == ContactKind.Ship)
            {
                return "SHP";
            }

            if (kind == ContactKind.Air)
            {
                if (TryGetByCodeOrJsonKey(Rank0AircraftCodeOverrides, emitter.definition, out string aircraftCode))
                {
                    return aircraftCode;
                }
                return "???";
            }

            // Ground radars and the early-warning radar station.
            if (emitter.definition != null && emitter.definition.jsonKey == "radarStation1")
            {
                return "SRC";
            }
            return "SAM";
        }

        // Rank 1: real per-ship codes and the same ground/radar-station
        // labels as the normal roster, but aircraft get their own trimmed
        // set of codes (mostly matching, except Alkyon reads UNK), and
        // the two radar trucks share a single "9" instead of "ROW".
        private static readonly Dictionary<string, string> Rank1AircraftCodeOverrides = new Dictionary<string, string>
        {
            { "FS-20", "F20" },  // Vortex
            { "VT-7", "T7" },    // Vagrant
            { "AB-4", "UNK" },   // Alkyon
            { "EW-25", "AEW" },  // Medusa
            { "SFB-81", "B81" }, // Darkreach
            { "FS-12", "F12" },  // Revoker
            { "KR-67", "K67" },  // Ifrit

            // Blueprinter addon aircraft. MiG-15/RAH-72
            // -- no radar, never appear as contacts.
            { "Aryx_LightFighter1", "F99" },       // F-99 Shrike
            { "Aryx_F16M_KingViper", "F16" },      // F-16M King Viper
            { "P_Trisurface1", "FS3" },            // FS-3 Ternion
            { "Aryx_CargoPlane1", "260" },         // MC-260 Chimera
            { "Aryx_Interceptor1", "UNK" },        // FS-41 Eclipse
            { "Aryx_F22E_StrikeRaptor", "F22" },   // F-22E Strike Raptor
            { "1509_palafighter1", "K33" },        // KR-33 Agni
            { "AH31_Kukri", "H31" },                // AH-31 Kukri 
            { "SuperBuccaneerS1A_Local", "SB3" },  // SB-3 Super Buccaneer
            { "P220Primrose", "220" },             // P220 Primrose
            { "PB22Trident", "P22" },              // PB-22 Trident
            { "MiG21K", "M21" },                   // MiG-21K Koshchei
            { "kestrel", "UNK" },                  // FQ-106 Kestrel
            { "F4E_Phantom", "F4E" },              // F-4E Phantom
        };

        private static readonly Dictionary<string, string> Rank1GroundCodeOverrides = new Dictionary<string, string>
        {
            { "RadarSAM1", "T9" },     // T9K41 Boltstrike
            { "HLT-R", "9" },          // HLT Radar Truck
            { "Truck2-R", "9" },       // MSV Radar
            { "radarStation1", "EW" }, // Radar Station
            { "MC260_RadarContainer", "CNT" }, // MC-260 Chimera's mobile Radar Container
        };

        private string GetRank1Designation(Unit emitter)
        {
            ContactKind kind = GetContactKind(emitter);
            if (kind == ContactKind.Ship)
            {
                if (emitter.definition != null && !string.IsNullOrEmpty(emitter.definition.jsonKey)
                    && ActiveShipCodeOverrides.TryGetValue(emitter.definition.jsonKey, out string shipCode))
                {
                    return shipCode;
                }
                return "UNK";
            }

            if (kind == ContactKind.Air)
            {
                if (TryGetByCodeOrJsonKey(Rank1AircraftCodeOverrides, emitter.definition, out string aircraftCode))
                {
                    return aircraftCode;
                }
                return "UNK";
            }

            if (emitter.definition != null && !string.IsNullOrEmpty(emitter.definition.jsonKey)
                && Rank1GroundCodeOverrides.TryGetValue(emitter.definition.jsonKey, out string groundCode))
            {
                return groundCode;
            }
            return "UNK";
        }

        // --- Loadout-dependent designations ----------------------------------
        // Some airframes read differently depending on which radar mount is
        // fitted to them. Keyed by aircraft code/jsonKey (same convention as
        // TryGetByCodeOrJsonKey), then by the fitted WeaponMount's jsonKey.
        // Only two radar-capable mounts exist as of 0.35: Radar_CJ1 (C-75
        // Mercator's dorsal AESA radome) and Radome1 (Medusa's radome).
        // The C-75 has no built-in radar at all, so it only ever appears on
        // the scope while its radome is fitted.
        private readonly struct RadarMountDesignation
        {
            public readonly string Rank0;
            public readonly string Rank1;
            public readonly string Normal;

            public RadarMountDesignation(string rank0, string rank1, string normal)
            {
                Rank0 = rank0;
                Rank1 = rank1;
                Normal = normal;
            }
        }

        private static readonly Dictionary<string, Dictionary<string, RadarMountDesignation>> RadarMountDesignations =
            new Dictionary<string, Dictionary<string, RadarMountDesignation>>
        {
            {
                "C-75", new Dictionary<string, RadarMountDesignation> // Mercator
                {
                    { "Radar_CJ1", new RadarMountDesignation("AEW", "C75", "C75") },
                }
            },
        };

        // Aircraft keeps its built-in radar here and swaps Unit.radar over to
        // a radar mount's own Radar while one is fitted (Radar.AttachToUnit),
        // falling back to this one if the mount is destroyed.
        private static readonly HarmonyLib.AccessTools.FieldRef<Aircraft, TargetDetector> AircraftDefaultRadarRef =
            HarmonyLib.AccessTools.FieldRefAccess<Aircraft, TargetDetector>("defaultRadar");

        // jsonKey of the radar mount currently driving this aircraft's radar,
        // or null when it's using its built-in one (or has none). Checks the
        // live radar rather than just the loadout, so a shot-off radome
        // stops counting immediately.
        private static string GetActiveRadarMountKey(Aircraft aircraft)
        {
            TargetDetector activeRadar = aircraft.radar;
            if (activeRadar == null || activeRadar == AircraftDefaultRadarRef(aircraft) || aircraft.loadout == null)
            {
                return null;
            }

            foreach (NuclearOption.SavedMission.Loadout.Mount mount in aircraft.loadout.mounts)
            {
                if (mount.WeaponMount != null && mount.WeaponMount.radar)
                {
                    return mount.WeaponMount.jsonKey;
                }
            }
            return null;
        }

        private static bool TryGetRadarMountDesignation(Unit emitter, out RadarMountDesignation designation)
        {
            designation = default;
            if (!(emitter is Aircraft aircraft) || IsTreatedAsShip(emitter)
                || !TryGetByCodeOrJsonKey(RadarMountDesignations, aircraft.definition, out Dictionary<string, RadarMountDesignation> byMount))
            {
                return false;
            }

            string mountKey = GetActiveRadarMountKey(aircraft);
            return mountKey != null && byMount.TryGetValue(mountKey, out designation);
        }

        // Only recognized aircraft/ships/ground units show a real code --
        // anything else is unidentified.
        private string GetDesignation(Unit emitter)
        {
            // User entries from custom_rwr.txt win over everything built in.
            if (CustomRwr.TryGetName(emitter.definition, _currentRwrQuality, out string customName))
            {
                return customName;
            }

            if (TryGetRadarMountDesignation(emitter, out RadarMountDesignation mountDesignation))
            {
                switch (_currentRwrQuality)
                {
                    case 0:
                        return mountDesignation.Rank0;
                    case 1:
                        return mountDesignation.Rank1;
                    default:
                        return mountDesignation.Normal;
                }
            }

            if (_currentRwrQuality == 0)
            {
                return GetRank0Designation(emitter);
            }

            if (_currentRwrQuality == 1)
            {
                return GetRank1Designation(emitter);
            }

            if (emitter.definition != null)
            {
                if (TryGetByCodeOrJsonKey(RwrCodeOverrides, emitter.definition, out string aircraftCode))
                {
                    return aircraftCode;
                }

                if (!string.IsNullOrEmpty(emitter.definition.jsonKey))
                {
                    if (ActiveShipCodeOverrides.TryGetValue(emitter.definition.jsonKey, out string shipCode))
                    {
                        return shipCode;
                    }

                    if (GroundCodeOverrides.TryGetValue(emitter.definition.jsonKey, out string groundCode))
                    {
                        return groundCode;
                    }
                }
            }

            return "???";
        }

        private static void SetContactColor(TrackedContact contact, Color color)
        {
            foreach (Image image in contact.SymbolImages)
            {
                image.color = color;
            }

            if (contact.Label != null)
            {
                contact.Label.color = color;
            }
        }

        private static Vector2 BearingToDirection(float bearingDegrees)
        {
            float rad = bearingDegrees * Mathf.Deg2Rad;
            return new Vector2(Mathf.Sin(rad), Mathf.Cos(rad));
        }

        // Convenience for plotting by bearing/range instead of raw x,y.
        // rangeFraction is 0 (center) to 1 (edge of the grid).
        private static Vector2 BearingRangeToGrid(float bearingDegrees, float rangeFraction)
        {
            return BearingToDirection(bearingDegrees) * (rangeFraction * GridExtent);
        }

        // Grid coordinates (-50..50 per axis) to scope-local units, clamped
        // so a contact can never render outside the outer ring.
        private static Vector2 GridToLocalPosition(Vector2 gridPosition)
        {
            float scale = (ScopeDiameter / 2f) / GridExtent;
            Vector2 local = gridPosition * scale;

            if (local.magnitude > MaxContactRadius)
            {
                local = local.normalized * MaxContactRadius;
            }

            return local;
        }

        private RectTransform CreateContactGroup(RectTransform parent, string name, Vector2 gridPosition)
        {
            GameObject groupObject = new GameObject(name, typeof(RectTransform));
            RectTransform rect = groupObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = Vector2.zero;
            rect.anchoredPosition = GridToLocalPosition(gridPosition);

            return rect;
        }

        private Image[] BuildChevronSymbol(RectTransform parent, Vector2 position)
        {
            GameObject chevronRoot = new GameObject("AirSymbol", typeof(RectTransform));
            RectTransform root = chevronRoot.GetComponent<RectTransform>();
            root.SetParent(parent, false);
            root.anchorMin = new Vector2(0.5f, 0.5f);
            root.anchorMax = new Vector2(0.5f, 0.5f);
            root.pivot = new Vector2(0.5f, 0.5f);
            root.sizeDelta = Vector2.zero;
            root.anchoredPosition = position;

            Image left = CreateAngledBar(root, "ChevronLeft", new Vector2(9f, 2f), new Vector2(-3f, -1.5f), 35f);
            Image right = CreateAngledBar(root, "ChevronRight", new Vector2(9f, 2f), new Vector2(3f, -1.5f), -35f);
            return new[] { left, right };
        }

        private Image BuildDomeSymbol(RectTransform parent, Vector2 position)
        {
            const int size = 18;

            GameObject domeObject = new GameObject("GroundSymbol", typeof(RectTransform), typeof(Image));
            RectTransform rect = domeObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(size, size);
            rect.anchoredPosition = position;

            Image image = domeObject.GetComponent<Image>();
            // Plain white alpha mask (shape only) -- color comes from
            // image.color below and gets overwritten every frame by the
            // contact's normal color update. Baking a color into the
            // texture instead would multiply against every later tint
            // (targeting red, dimming, SARH flash) instead of replacing it,
            // producing a muddy wrong color.
            image.sprite = CreateDomeOutlineSprite(size, 2f);
            image.color = ContactColor;
            image.raycastTarget = false;
            return image;
        }

        // ARH missile marker. Rank 4: thin unlabeled triangle always
        // pointing back at the player (rotated per-frame in
        // UpdateArhMissileContacts, hence returning its RectTransform).
        // Every other rank: hollow red circle with a red "M". Hue is fixed
        // (a threat indicator, not a themed element); UpdateArhMissileContacts
        // re-applies it every frame so live Threat Color/Opacity changes
        // show up on existing missiles.
        private (RectTransform Transform, Image Symbol, Text Letter) BuildMissileSymbol(RectTransform parent, Vector2 position, string letter)
        {
            Color missileColor = WithOpacity(new Color(ThreatColor.r, ThreatColor.g, ThreatColor.b, 1f));

            if (_currentRwrQuality == 4)
            {
                const int triangleWidth = 8;
                const int triangleHeight = 16;

                GameObject triangleObject = new GameObject("MissileSymbol", typeof(RectTransform), typeof(Image));
                RectTransform rect = triangleObject.GetComponent<RectTransform>();
                rect.SetParent(parent, false);
                rect.anchorMin = new Vector2(0.5f, 0.5f);
                rect.anchorMax = new Vector2(0.5f, 0.5f);
                rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = new Vector2(triangleWidth, triangleHeight);
                rect.anchoredPosition = position;

                Image image = triangleObject.GetComponent<Image>();
                image.sprite = CreateTriangleSprite(triangleWidth, triangleHeight);
                image.color = missileColor;
                image.raycastTarget = false;

                return (rect, image, null);
            }
            else
            {
                const int size = 18;

                GameObject circleObject = new GameObject("MissileSymbol", typeof(RectTransform), typeof(Image));
                RectTransform rect = circleObject.GetComponent<RectTransform>();
                rect.SetParent(parent, false);
                rect.anchorMin = new Vector2(0.5f, 0.5f);
                rect.anchorMax = new Vector2(0.5f, 0.5f);
                rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = new Vector2(size, size);
                rect.anchoredPosition = position;

                Image image = circleObject.GetComponent<Image>();
                image.sprite = CreateRingSprite(size, 2.5f);
                image.color = missileColor;
                image.raycastTarget = false;

                Text letterLabel = CreateLabel(parent, letter, position, 12, missileColor);
                return (rect, image, letterLabel);
            }
        }

        private Image CreateBar(RectTransform parent, string name, Vector2 size, Vector2 position)
        {
            GameObject barObject = new GameObject(name, typeof(RectTransform), typeof(Image));
            RectTransform rect = barObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = size;
            rect.anchoredPosition = position;

            Image image = barObject.GetComponent<Image>();
            image.color = ContactColor;
            image.raycastTarget = false;
            return image;
        }

        private Image CreateAngledBar(RectTransform parent, string name, Vector2 size, Vector2 offset, float angleDegrees)
        {
            GameObject barObject = new GameObject(name, typeof(RectTransform), typeof(Image));
            RectTransform rect = barObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = size;
            rect.anchoredPosition = offset;
            rect.localRotation = Quaternion.Euler(0f, 0f, angleDegrees);

            Image image = barObject.GetComponent<Image>();
            image.color = ContactColor;
            image.raycastTarget = false;
            return image;
        }

        // The game's own map grid-coordinate label font (GridLabels is
        // private on DynamicMap's public gridLabels field) -- same
        // reflection trick used in KcCruiseMissileWaypoints so the RWR's
        // text visually matches the map's own labels instead of Unity's
        // generic built-in font.
        private static readonly FieldInfo GridFontField =
            typeof(GridLabels).GetField("defaultFont", BindingFlags.NonPublic | BindingFlags.Instance);

        private Font _labelFont;

        // "Best Font" (Secrets, see Plugin.cs) overrides the map-grid font
        // with Arial -- the objectively correct typeface.
        private Font ResolveLabelFont()
        {
            if (BestFontEnabled)
            {
                Font arial = Resources.GetBuiltinResource<Font>("Arial.ttf");
                if (arial != null)
                {
                    return arial;
                }
            }

            DynamicMap map = SceneSingleton<DynamicMap>.i;
            Font gridFont = map != null && map.gridLabels != null && GridFontField != null
                ? GridFontField.GetValue(map.gridLabels) as Font
                : null;

            Font resolved = gridFont != null ? gridFont : Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (resolved == null)
            {
                resolved = Resources.GetBuiltinResource<Font>("Arial.ttf");
            }
            return resolved;
        }

        // Live toggle: existing labels were created with whatever font was
        // cached at the time, so a mid-flight flip needs to walk every Text
        // already on screen once -- cheap since it only runs the frame the
        // setting actually changes (see the _lastBestFontEnabled check in
        // Update()), not every frame. _warningPanelRoot is a separate root
        // from _scopeRoot (parented directly to the canvas, not under the
        // scope), so both need their own sweep -- missing this was exactly
        // why the warning panel's labels didn't respond to this toggle.
        private void RefreshAllLabelFonts()
        {
            _labelFont = ResolveLabelFont();
            ApplyFontToRoot(_scopeRoot);
            ApplyFontToRoot(_warningPanelRoot);
        }

        private void ApplyFontToRoot(RectTransform root)
        {
            if (root == null)
            {
                return;
            }

            Text[] labels = root.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < labels.Length; i++)
            {
                labels[i].font = _labelFont;
            }
        }

        private Text CreateLabel(RectTransform parent, string text, Vector2 position, int fontSize, Color color,
            FontStyle fontStyle = FontStyle.Normal, float width = 60f, float height = 16f)
        {
            if (_labelFont == null)
            {
                _labelFont = ResolveLabelFont();
            }

            GameObject textObject = new GameObject("Label", typeof(RectTransform), typeof(Text));
            RectTransform rect = textObject.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(width, height);
            rect.anchoredPosition = position;

            Text uiText = textObject.GetComponent<Text>();
            uiText.text = text;
            uiText.font = _labelFont;
            uiText.fontSize = fontSize;
            uiText.fontStyle = fontStyle;
            uiText.alignment = TextAnchor.MiddleCenter;
            uiText.color = color;
            uiText.raycastTarget = false;
            return uiText;
        }

        // Outline only: just the curved top arc, open at the bottom. White
        // alpha mask -- callers tint it live via Image.color.
        private static Sprite GenerateDomeOutlineSprite(int size, float thickness)
        {
            Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float radius = size / 2f;
            Vector2 center = new Vector2(radius, radius);
            float innerRadius = radius - thickness;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float px = x + 0.5f;
                    float py = y + 0.5f;
                    float dist = Vector2.Distance(new Vector2(px, py), center);
                    bool upperHalf = py >= center.y;

                    float alpha = 0f;

                    if (upperHalf && dist <= radius && dist >= innerRadius)
                    {
                        alpha = 1f;
                        if (dist > radius - 1f)
                        {
                            alpha = Mathf.Clamp01(radius - dist);
                        }
                    }

                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f));
        }

        // Hollow diamond outline -- same alpha-mask/anti-aliased-edge
        // technique as GenerateDomeOutlineSprite, just Manhattan (L1) distance
        // from center instead of Euclidean, which traces a diamond instead
        // of a circle.
        private static Sprite GenerateDiamondOutlineSprite(int size, float thickness)
        {
            Texture2D texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float radius = size / 2f;
            Vector2 center = new Vector2(radius, radius);
            float innerRadius = radius - thickness;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float px = x + 0.5f;
                    float py = y + 0.5f;
                    float dist = Mathf.Abs(px - center.x) + Mathf.Abs(py - center.y);

                    float alpha = 0f;
                    if (dist <= radius && dist >= innerRadius)
                    {
                        alpha = 1f;
                        if (dist > radius - 1f)
                        {
                            alpha = Mathf.Clamp01(radius - dist);
                        }
                    }

                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f));
        }

        // Thin arrow pointing "up" (bearing 0) -- apex at the top, full
        // width at the bottom. White alpha mask; caller tints it live and
        // rotates it per-frame to keep the apex pointed at the player.
        private static Sprite GenerateTriangleSprite(int width, int height)
        {
            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            texture.wrapMode = TextureWrapMode.Clamp;

            float halfWidth = width / 2f;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float px = x + 0.5f;
                    float py = y + 0.5f;

                    float t = py / height;
                    float allowedHalfWidth = halfWidth * (1f - t);
                    float distFromCenter = Mathf.Abs(px - halfWidth);

                    float alpha = Mathf.Clamp01(allowedHalfWidth - distFromCenter + 0.5f);
                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            texture.Apply();
            return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
        }
    }
}
