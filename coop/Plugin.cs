using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RatopiaCoop
{
    [BepInPlugin(PLUGIN_GUID, PLUGIN_NAME, PLUGIN_VERSION)]
    [BepInDependency(UNITBRAIN_GUID, BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PLUGIN_GUID = "com.ratopia.coop";
        public const string PLUGIN_NAME = "Ratopia LAN Co-op Mod";
        public const string PLUGIN_VERSION = "1.2.1";
        public const string UNITBRAIN_GUID = "com.ratopiacoop.unitbrain";

        public static Plugin Instance { get; private set; } = null!;
        public static BepInEx.Logging.ManualLogSource Log => Instance.Logger;
        private Harmony? _harmony;
        private bool _missingUnitBrain;

        // Windows Win32 API for Console initialization
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AllocConsole();

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int SW_SHOW = 5;
        private int _pluginFrameCount;

        private void Awake()
        {
            Instance = this;

            // 1. Force open the Windows debug console (no-op on macOS/Linux)
            InitConsole();

            Print($"{PLUGIN_NAME} v{PLUGIN_VERSION} initializing...");
            Print($"[Plugin] Platform: {Application.platform} (Windows-specific console/hotkeys: {(PlatformUtil.IsWindows ? "enabled" : "disabled")})");

            // Protect Plugin GameObject from scene unloads
            try
            {
                gameObject.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(gameObject);
            }
            catch { }

            // 2. Verify required dependency (RatopiaUnitBrain) BEFORE touching subsystems or Harmony patches
            if (!IsUnitBrainAvailable(out string unitBrainStatus))
            {
                _missingUnitBrain = true;
                string errMsg =
                    $"[Plugin] [ERROR] Required mod 'RatopiaUnitBrain' ({UNITBRAIN_GUID}) is missing! ({unitBrainStatus}) " +
                    "RatopiaCoop has been disabled for this session. Install RatopiaUnitBrain.dll into BepInEx/plugins/RatopiaUnitBrain/.";
                Log.LogError(errMsg);
                try
                {
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine("================================================================================");
                    Console.WriteLine("  [ERROR] MISSING REQUIRED MOD: RatopiaUnitBrain (com.ratopiacoop.unitbrain)");
                    Console.WriteLine($"  Details: {unitBrainStatus}");
                    Console.WriteLine("  RatopiaCoop co-op features are DISABLED. Singleplayer remains safe.");
                    Console.WriteLine("  Install RatopiaUnitBrain.dll to: BepInEx/plugins/RatopiaUnitBrain/");
                    Console.WriteLine("================================================================================");
                    Console.ResetColor();
                }
                catch { }

                try
                {
                    gameObject.AddComponent<MissingUnitBrainOverlay>();
                }
                catch (Exception ex)
                {
                    Log.LogError($"[Plugin] Failed to attach MissingUnitBrainOverlay: {ex}");
                }
                return;
            }

            Print($"[Plugin] Dependency verified: RatopiaUnitBrain ({unitBrainStatus}).");

            // 3. Initialize co-op subsystems & Harmony patches (NoInlining prevents Mono JIT from loading UnitBrain-dependent types if missing)
            InitializeCoopSystemsAndPatches();
        }

        private static bool IsUnitBrainAvailable(out string status)
        {
            if (!Chainloader.PluginInfos.TryGetValue(UNITBRAIN_GUID, out var pluginInfo))
            {
                status = $"BepInEx Chainloader has no loaded plugin with GUID '{UNITBRAIN_GUID}'.";
                return false;
            }

            bool assemblyLoaded = false;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "RatopiaUnitBrain", StringComparison.OrdinalIgnoreCase))
                {
                    assemblyLoaded = true;
                    break;
                }
            }

            if (!assemblyLoaded)
            {
                status = "Assembly 'RatopiaUnitBrain' is not loaded in AppDomain.";
                return false;
            }

            status = $"v{pluginInfo.Metadata.Version}";
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InitializeCoopSystemsAndPatches()
        {
            // Attach All Co-op Subsystems to persistent core GameObject with HideAndDontSave
            EnsureCoreRoot();

            // Register SceneLoaded listener
            SceneManager.sceneLoaded += (scene, mode) =>
            {
                Print($"[Plugin] SceneLoaded: '{scene.name}' (mode: {mode})");
            };

            // Apply Harmony Patches class-by-class with Safe Error Isolation
            _harmony = new Harmony(PLUGIN_GUID);
            int patchFailures = 0;
            foreach (var type in AccessTools.GetTypesFromAssembly(typeof(Plugin).Assembly))
            {
                try
                {
                    if (type.GetCustomAttributes(typeof(HarmonyPatch), inherit: true).Length == 0) continue;
                    _harmony.CreateClassProcessor(type).Patch();
                }
                catch (Exception ex)
                {
                    patchFailures++;
                    Print($"[Plugin] [ERROR] Failed to patch {type.FullName}: {ex}");
                }
            }
            if (patchFailures == 0)
                Print("[Plugin] All Harmony patches applied successfully!");
            else
                Print($"[Plugin] [WARN] Harmony patching completed with {patchFailures} class failure(s).");

            Print("================================================================================");
            Print($"[Plugin] {PLUGIN_NAME} READY!");
            Print("  Menu is OPEN by default on screen.");
            Print(PlatformUtil.IsMacOS
                ? "  Hotkeys: [Fn+F9] or [Ctrl/Cmd+Shift+M]; the on-screen banner is clickable."
                : "  Hotkeys: [F10], [F11], [F9], [~ Tilde / Ё], [Insert], [F2]");
            Print("  Or click the [Open / Close Co-op Menu] button at the top of the screen.");
            Print("================================================================================");
        }

        private static GameObject? _coreRoot;

        public static void EnsureCoreRoot()
        {
            if (_coreRoot != null) return;

            try
            {
                _coreRoot = new GameObject("RatopiaCoop_Core");
                _coreRoot.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(_coreRoot);

                _coreRoot.AddComponent<Network.CoopNetManager>();
                _coreRoot.AddComponent<Sync.SaveTransferManager>();
                _coreRoot.AddComponent<Sync.QueenSyncManager>();
                _coreRoot.AddComponent<Sync.WorldSyncManager>();
                _coreRoot.AddComponent<Sync.OrderSyncManager>();
                _coreRoot.AddComponent<Sync.CitizenSyncManager>();
                _coreRoot.AddComponent<Sync.CombatSyncManager>();
                _coreRoot.AddComponent<Sync.EconomySyncManager>();
                _coreRoot.AddComponent<Sync.ItemSyncManager>();
                _coreRoot.AddComponent<Sync.ChatManager>();
                _coreRoot.AddComponent<UI.CoopGUI>();

                Print("[Plugin] All 12 co-op subsystems instantiated on immortal HideAndDontSave GameObject!");
            }
            catch (Exception ex)
            {
                Print($"[Plugin] [ERROR] Failed to attach subsystems: {ex}");
            }
        }

        private void OnEnable()
        {
            Print("[Plugin] OnEnable() called!");
        }

        private void OnDisable()
        {
            Print("[Plugin] [WARN] OnDisable() called!");
        }

        private void Start()
        {
            Print("[Plugin] Start() reached! Unity engine main loop is actively executing.");
        }

        private void Update()
        {
            if (_missingUnitBrain) return;

            _pluginFrameCount++;
            if (_pluginFrameCount % 300 == 0) // Heartbeat every ~5 seconds
            {
                string sceneName = SceneManager.GetActiveScene().name;
                bool isVisible = UI.CoopGUI.Instance != null && UI.CoopGUI.Instance.IsMenuVisible;
                Print($"[Plugin] Heartbeat: frame {_pluginFrameCount} | Scene: '{sceneName}' | Menu Visible: {isVisible}");
            }
        }

        private void InitConsole()
        {
            // AllocConsole/GetConsoleWindow/ShowWindow are Win32-only. On macOS
            // the game is started through run_bepinex.sh, so stdout goes to the
            // launching terminal and BepInEx/LogOutput.log is the canonical log.
            if (PlatformUtil.IsWindows)
            {
                try
                {
                    if (AllocConsole())
                    {
                        var stdOut = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                        Console.SetOut(stdOut);
                        Console.SetError(stdOut);

                        IntPtr handle = GetConsoleWindow();
                        if (handle != IntPtr.Zero)
                        {
                            ShowWindow(handle, SW_SHOW);
                        }
                    }
                }
                catch
                {
                    // No console available (launched from a launcher/service).
                }
            }

            try
            {
                if (PlatformUtil.IsWindows)
                {
                    Console.ForegroundColor = ConsoleColor.Cyan;
                }

                Console.WriteLine("================================================================================");
                Console.WriteLine($"  RATOPIA LAN CO-OP MOD v{PLUGIN_VERSION} - DEBUG CONSOLE ({Application.platform})");
                Console.WriteLine("  Hotkeys: [F10]  [F11]  [F9]  [` Tilde / Ё]  [Insert]  [F2]");
                if (PlatformUtil.IsMacOS)
                {
                    Console.WriteLine("  macOS: use Fn+F9 or Ctrl/Cmd+Shift+M; the on-screen banner is clickable.");
                }
                Console.WriteLine("  Persistent Header: Click '[Open / Close Co-op Menu]' on screen anytime");
                Console.WriteLine("================================================================================");

                if (PlatformUtil.IsWindows)
                {
                    Console.ResetColor();
                }
            }
            catch
            {
                // Console may be unavailable when the game is launched from Finder.
            }
        }

        public static void Print(string message)
        {
            Log.LogInfo(message);
            try
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
            }
            catch { }
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }
    }

    internal sealed class MissingUnitBrainOverlay : MonoBehaviour
    {
        private const string RELEASES_URL = "https://github.com/kortonit-coop-dev/ratopia-coop/releases/latest";
        private const int VK_F9 = 0x78;
        private const float DEBOUNCE_COOLDOWN = 0.35f;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private bool _visible = true;
        private float _lastToggleTime;
        private Texture2D? _bgTex;
        private Texture2D? _borderTex;
        private GUIStyle? _panelStyle;
        private GUIStyle? _titleStyle;
        private GUIStyle? _bodyStyle;
        private GUIStyle? _btnStyle;

        private void Update()
        {
            if ((GetAsyncKeyState(VK_F9) & 0x8000) != 0 && Time.realtimeSinceStartup - _lastToggleTime >= DEBOUNCE_COOLDOWN)
            {
                _lastToggleTime = Time.realtimeSinceStartup;
                _visible = !_visible;
            }
        }

        private void EnsureStyles()
        {
            if (_bgTex == null)
            {
                _bgTex = new Texture2D(1, 1);
                _bgTex.SetPixel(0, 0, new Color(0.10f, 0.09f, 0.12f, 0.95f));
                _bgTex.Apply();
            }

            if (_borderTex == null)
            {
                _borderTex = new Texture2D(1, 1);
                _borderTex.SetPixel(0, 0, new Color(0.90f, 0.25f, 0.25f, 1.0f));
                _borderTex.Apply();
            }

            if (_panelStyle == null)
            {
                _panelStyle = new GUIStyle
                {
                    normal = { background = _bgTex },
                    padding = new RectOffset(18, 18, 16, 16)
                };
            }

            if (_titleStyle == null)
            {
                _titleStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 16,
                    fontStyle = FontStyle.Bold,
                    wordWrap = true,
                    normal = { textColor = new Color(1.0f, 0.38f, 0.38f) }
                };
            }

            if (_bodyStyle == null)
            {
                _bodyStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 13,
                    richText = true,
                    wordWrap = true,
                    normal = { textColor = Color.white }
                };
            }

            if (_btnStyle == null)
            {
                _btnStyle = new GUIStyle(GUI.skin.button)
                {
                    fontSize = 13,
                    fontStyle = FontStyle.Bold
                };
            }
        }

        private void OnGUI()
        {
            if (!_visible) return;

            EnsureStyles();

            const float width = 560f;
            const float height = 275f;
            Rect boxRect = new Rect((Screen.width - width) * 0.5f, 40f, width, height);

            if (_borderTex != null)
            {
                GUI.DrawTexture(new Rect(boxRect.x - 2f, boxRect.y - 2f, boxRect.width + 4f, boxRect.height + 4f), _borderTex);
            }

            GUILayout.BeginArea(boxRect, _panelStyle);
            GUILayout.Label("RATOPIA CO-OP: НЕ НАЙДЕН МОД RatopiaUnitBrain", _titleStyle);
            GUILayout.Space(8);
            GUILayout.Label(
                "<b>Сетевой режим отключён</b>, так как не установлен обязательный мод " +
                "<color=#ffd933>RatopiaUnitBrain</color> (com.ratopiacoop.unitbrain).\n\n" +
                "Скачайте архив <b>RatopiaUnitBrain-Only</b> или <b>RatopiaCoop-Plugins-Only</b> со страницы GitHub Releases " +
                "и распакуйте в папку игры так, чтобы существовал файл:\n" +
                "<color=#88e5ff>Ratopia/BepInEx/plugins/RatopiaUnitBrain/RatopiaUnitBrain.dll</color>\n\n" +
                "<i>Одиночная игра продолжает работать в обычном режиме. Нажмите [F9], чтобы скрыть/показать это окно.</i>",
                _bodyStyle);

            GUILayout.FlexibleSpace();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Открыть GitHub Releases", _btnStyle, GUILayout.Height(30)))
            {
                Application.OpenURL(RELEASES_URL);
            }
            GUILayout.Space(10);
            if (GUILayout.Button("Закрыть (играть в одиночку)", _btnStyle, GUILayout.Height(30)))
            {
                _visible = false;
            }
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }
    }
}
