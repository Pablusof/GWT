using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;

namespace GwtCustomTanks
{
    /// <summary>
    /// Full-screen in-game connection menu displayed right inside Tank.exe at startup.
    /// Allows choosing between:
    ///   - Offline / Host mode (auto-starts local GwtEmulator.App.exe and shows the PC's Radmin VPN IP for friends)
    ///   - Radmin VPN mode (enter host's Radmin IP + nickname and connect directly with zero external launcher)
    /// </summary>
    public sealed class InGameConnectMenu : MonoBehaviour
    {
        public const int DefaultGamePort = 9801;
        public const int DefaultAuthPort = 18080;
        public const int DefaultAssetPort = 18081;

        private static InGameConnectMenu _instance;

        private ServerInfo _serverInfo;
        private bool _visible;
        private int _mode; // 0 = Offline / Host, 1 = Radmin VPN
        private string _remoteIp = "26.226.103.84";
        private string _nickname = string.Empty;
        private string _accountId = string.Empty;
        private readonly List<string> _recentIps = new List<string>();
        private string _localRadminIp = string.Empty;
        private string _localLanIp = string.Empty;
        private bool _localServerAlreadyRunning;
        private string _detectedServerExe = string.Empty;

        private bool _busy;
        private bool _cancelRequested;
        private int _connectStep; // 0=idle, 1=checkLocal, 2=waitLocalPoll, 3=probeRemote, 4=setNick
        private string _pendingHost = string.Empty;
        private string _pendingNick = string.Empty;
        private AsyncProbeResult _activeProbe;
        private float _serverStartDeadline;
        private float _step4Deadline;
        private float _nextPollAt;
        private string _statusMessage = string.Empty;
        private bool _statusIsError;
        private float _copiedToastUntil;
        private float _busyAnimStart;

        private Process _ownedServerProcess;
        private Texture2D _bgTex;
        private Texture2D _texDarkOverlay;
        private Texture2D _texCardBg;
        private Texture2D _texCardBorder;
        private Texture2D _texAccentGold;
        private Texture2D _texAccentCyan;
        private Texture2D _texTabActiveGold;
        private Texture2D _texTabActiveCyan;
        private Texture2D _texTabIdle;
        private Texture2D _texTabHover;
        private Texture2D _texInputBg;
        private Texture2D _texInputFocus;
        private Texture2D _texInfoBox;
        private Texture2D _texBtnGold;
        private Texture2D _texBtnGoldHover;
        private Texture2D _texBtnCyan;
        private Texture2D _texBtnCyanHover;
        private Texture2D _texBtnSubtle;
        private Texture2D _texBtnSubtleHover;
        private Texture2D _texBtnDanger;
        private Texture2D _texBtnDangerHover;
        private Texture2D _texErrBg;
        private Texture2D _texStatusBg;

        private Font _uiFont;
        private GUIStyle _stTitle;
        private GUIStyle _stSubtitle;
        private GUIStyle _stSectionDesc;
        private GUIStyle _stLabel;
        private GUIStyle _stIpBadge;
        private GUIStyle _stTabGold;
        private GUIStyle _stTabCyan;
        private GUIStyle _stTabIdle;
        private GUIStyle _stInput;
        private GUIStyle _stPrimaryGold;
        private GUIStyle _stPrimaryCyan;
        private GUIStyle _stSubtleBtn;
        private GUIStyle _stChipBtn;
        private GUIStyle _stDangerBtn;
        private GUIStyle _stErrorBox;
        private GUIStyle _stStatusBox;
        private GUIStyle _stFooterHint;
        private bool _stylesBuilt;

        public static void ShowMenu(ServerInfo serverInfo)
        {
            if (_instance == null)
            {
                var go = new GameObject("GwtInGameConnectMenu");
                DontDestroyOnLoad(go);
                _instance = go.AddComponent<InGameConnectMenu>();
            }
            _instance.Open(serverInfo);
        }

        public static void HideMenu()
        {
            if (_instance != null)
                _instance._visible = false;
        }

        private void Open(ServerInfo serverInfo)
        {
            _serverInfo = serverInfo;
            _visible = true;
            _busy = false;
            _cancelRequested = false;
            _statusMessage = string.Empty;
            _statusIsError = false;

            LoadConfigAndMigrate();
            DetectNetworkAndServer();
            EnsureBackgroundLoaded();
            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;
        }

        private void OnApplicationQuit()
        {
            StopOwnedServer();
            InGameDiscordRpc.Shutdown();
        }

        private void OnDestroy()
        {
            if (_instance == this)
                _instance = null;
        }

        private void StopOwnedServer()
        {
            var proc = _ownedServerProcess;
            _ownedServerProcess = null;
            if (proc == null) return;
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill();
                    proc.WaitForExit(1500);
                }
            }
            catch { }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        // ── Config load/save & one-time migration from legacy GwtLauncher settings ──
        private static string GetGameDir()
        {
            string dataPath = Application.dataPath;
            if (string.IsNullOrEmpty(dataPath)) return ".";
            return Path.GetFullPath(Path.Combine(dataPath, ".."));
        }

        private static string GetMenuConfigPath()
        {
            return Path.Combine(GetGameDir(), "gwt_menu.ini");
        }

        private void LoadConfigAndMigrate()
        {
            string cfgPath = GetMenuConfigPath();
            bool loaded = false;

            if (File.Exists(cfgPath))
            {
                try
                {
                    string[] lines = File.ReadAllLines(cfgPath, Encoding.UTF8);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string line = lines[i].Trim();
                        if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string key = line.Substring(0, eq).Trim();
                        string val = line.Substring(eq + 1).Trim();
                        if (key == "Mode")
                        {
                            int m;
                            if (int.TryParse(val, out m)) _mode = (m == 1) ? 1 : 0;
                        }
                        else if (key == "RemoteIp" && val.Length > 0)
                        {
                            _remoteIp = val;
                        }
                        else if (key == "Nickname" && val.Length > 0)
                        {
                            _nickname = val;
                        }
                        else if (key == "AccountId" && val.Length > 0)
                        {
                            _accountId = val;
                        }
                        else if (key == "RecentIps" && val.Length > 0)
                        {
                            _recentIps.Clear();
                            string[] parts = val.Split(',');
                            for (int j = 0; j < parts.Length; j++)
                            {
                                string ip = parts[j].Trim();
                                if (ip.Length > 0 && !_recentIps.Contains(ip) && _recentIps.Count < 4)
                                    _recentIps.Add(ip);
                            }
                        }
                    }
                    loaded = true;
                }
                catch { }
            }

            if (!loaded)
            {
                // Smoothly inherit Nickname, AccountId & last ServerHost from old GwtLauncher settings if present
                try
                {
                    string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    string oldPath = Path.Combine(Path.Combine(localApp, "GwtLauncher"), "settings.json");
                    if (File.Exists(oldPath))
                    {
                        string json = File.ReadAllText(oldPath, Encoding.UTF8);
                        string oldNick = ExtractJsonString(json, "Nickname");
                        string oldId = ExtractJsonString(json, "AccountId");
                        string oldHost = ExtractJsonString(json, "ServerHost");
                        if (!IsBlank(oldNick)) _nickname = oldNick.Trim();
                        if (!IsBlank(oldId)) _accountId = oldId.Trim();
                        if (!IsBlank(oldHost) && !IsLocalHost(oldHost))
                        {
                            _remoteIp = oldHost.Trim();
                            AddRecentIp(_remoteIp);
                        }
                    }
                }
                catch { }
            }

            if (IsBlank(_accountId))
            {
                var rng = new System.Random();
                _accountId = rng.Next(100000, 999999).ToString();
            }

            if (IsBlank(_nickname))
            {
                string envUser = SanitizeNick(Environment.UserName);
                _nickname = envUser.Length >= 2 ? envUser : ("Tanker_" + _accountId.Substring(Math.Max(0, _accountId.Length - 3)));
            }
        }

        private void SaveConfig()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("; Ground War Tanks - In-Game Connection Settings");
                sb.AppendLine("Mode=" + _mode);
                sb.AppendLine("RemoteIp=" + (_remoteIp ?? string.Empty).Trim());
                sb.AppendLine("Nickname=" + (_nickname ?? string.Empty).Trim());
                sb.AppendLine("AccountId=" + (_accountId ?? string.Empty).Trim());
                sb.AppendLine("RecentIps=" + string.Join(",", _recentIps.ToArray()));
                File.WriteAllText(GetMenuConfigPath(), sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        private void AddRecentIp(string ip)
        {
            if (IsBlank(ip) || IsLocalHost(ip)) return;
            ip = ip.Trim();
            _recentIps.Remove(ip);
            _recentIps.Insert(0, ip);
            while (_recentIps.Count > 3)
                _recentIps.RemoveAt(_recentIps.Count - 1);
        }

        private void DetectNetworkAndServer()
        {
            _localRadminIp = string.Empty;
            _localLanIp = string.Empty;
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    var nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    string nameDesc = ((nic.Name ?? string.Empty) + " " + (nic.Description ?? string.Empty)).ToLower();
                    bool isRadminNic = nameDesc.IndexOf("radmin", StringComparison.Ordinal) >= 0;

                    var props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address == null || ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;

                        if (isRadminNic || ip.StartsWith("26."))
                        {
                            if (IsBlank(_localRadminIp)) _localRadminIp = ip;
                        }
                        else if (IsBlank(_localLanIp))
                        {
                            _localLanIp = ip;
                        }
                    }
                }
            }
            catch { }

            _detectedServerExe = FindLocalServerExecutable();
            _localServerAlreadyRunning = ProbeTcp("127.0.0.1", DefaultGamePort, 200) && ProbeTcp("127.0.0.1", DefaultAuthPort, 200);
        }

        public static string FindLocalServerExecutable()
        {
            string gameDir = GetGameDir();
            string[] candidates = new string[]
            {
                Path.Combine(Path.Combine(gameDir, "Server"), "GwtEmulator.App.exe"),
                Path.Combine(Path.Combine(Path.Combine(Path.Combine(Path.Combine(gameDir, ".."), "GwtEmulator"), "GwtEmulator.App"), "bin"), Path.Combine(Path.Combine("Release", "net8.0"), "GwtEmulator.App.exe")),
                Path.Combine(Path.Combine(Path.Combine(Path.Combine(Path.Combine(gameDir, ".."), "GwtEmulator"), "GwtEmulator.App"), "bin"), Path.Combine(Path.Combine("Debug", "net8.0"), "GwtEmulator.App.exe")),
                Path.Combine(gameDir, "GwtEmulator.App.exe"),
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    string full = Path.GetFullPath(candidates[i]);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
            return string.Empty;
        }

        // ── Background & styling ──────────────────────────────────────────────
        private void EnsureBackgroundLoaded()
        {
            if (_bgTex != null) return;
            try
            {
                string customDir = Path.Combine(Application.dataPath, "CustomAssets");
                string[] candidates = new string[]
                {
                    Path.Combine(customDir, "menu_bg.jpg"),
                    Path.Combine(customDir, "menu_bg.png"),
                    Path.Combine(Path.Combine(Path.Combine(Path.Combine(GetGameDir(), ".."), "GwtEmulator"), "GwtLauncher"), Path.Combine("Assets", "hero_banner.jpg")),
                };
                for (int i = 0; i < candidates.Length; i++)
                {
                    string p = Path.GetFullPath(candidates[i]);
                    if (!File.Exists(p)) continue;
                    byte[] data = File.ReadAllBytes(p);
                    var tex = new Texture2D(2, 2, TextureFormat.RGB24, false);
                    if (tex.LoadImage(data))
                    {
                        tex.wrapMode = TextureWrapMode.Clamp;
                        _bgTex = tex;
                        return;
                    }
                }
            }
            catch { }
        }

        private static Texture2D MakeSolidTex(Color c)
        {
            var t = new Texture2D(2, 2, TextureFormat.ARGB32, false);
            t.SetPixel(0, 0, c);
            t.SetPixel(1, 0, c);
            t.SetPixel(0, 1, c);
            t.SetPixel(1, 1, c);
            t.Apply();
            return t;
        }

        private void EnsureStyles()
        {
            if (_stylesBuilt) return;
            _stylesBuilt = true;

            try
            {
                _uiFont = Font.CreateDynamicFontFromOSFont(new string[] { "Segoe UI", "Arial", "Tahoma" }, 15);
            }
            catch
            {
                _uiFont = GUI.skin != null ? GUI.skin.font : null;
            }

            _texDarkOverlay   = MakeSolidTex(new Color(0.03f, 0.05f, 0.08f, 0.72f));
            _texCardBg        = MakeSolidTex(new Color(0.07f, 0.09f, 0.13f, 0.94f));
            _texCardBorder    = MakeSolidTex(new Color(0.24f, 0.30f, 0.38f, 0.85f));
            _texAccentGold    = MakeSolidTex(new Color(0.95f, 0.66f, 0.18f, 1.00f));
            _texAccentCyan    = MakeSolidTex(new Color(0.18f, 0.76f, 0.92f, 1.00f));
            _texTabActiveGold = MakeSolidTex(new Color(0.24f, 0.18f, 0.08f, 0.98f));
            _texTabActiveCyan = MakeSolidTex(new Color(0.08f, 0.21f, 0.27f, 0.98f));
            _texTabIdle       = MakeSolidTex(new Color(0.11f, 0.14f, 0.19f, 0.95f));
            _texTabHover      = MakeSolidTex(new Color(0.15f, 0.19f, 0.25f, 0.98f));
            _texInputBg       = MakeSolidTex(new Color(0.04f, 0.06f, 0.09f, 0.98f));
            _texInputFocus    = MakeSolidTex(new Color(0.06f, 0.10f, 0.15f, 1.00f));
            _texInfoBox       = MakeSolidTex(new Color(0.10f, 0.13f, 0.18f, 0.90f));
            _texBtnGold       = MakeSolidTex(new Color(0.84f, 0.54f, 0.11f, 1.00f));
            _texBtnGoldHover  = MakeSolidTex(new Color(0.95f, 0.65f, 0.18f, 1.00f));
            _texBtnCyan       = MakeSolidTex(new Color(0.11f, 0.58f, 0.75f, 1.00f));
            _texBtnCyanHover  = MakeSolidTex(new Color(0.18f, 0.70f, 0.88f, 1.00f));
            _texBtnSubtle     = MakeSolidTex(new Color(0.16f, 0.20f, 0.27f, 0.95f));
            _texBtnSubtleHover= MakeSolidTex(new Color(0.23f, 0.28f, 0.37f, 1.00f));
            _texBtnDanger     = MakeSolidTex(new Color(0.30f, 0.12f, 0.14f, 0.95f));
            _texBtnDangerHover= MakeSolidTex(new Color(0.45f, 0.16f, 0.18f, 1.00f));
            _texErrBg         = MakeSolidTex(new Color(0.32f, 0.09f, 0.10f, 0.95f));
            _texStatusBg      = MakeSolidTex(new Color(0.09f, 0.18f, 0.26f, 0.95f));

            _stTitle = new GUIStyle(GUI.skin.label);
            _stTitle.font = _uiFont;
            _stTitle.fontSize = 25;
            _stTitle.fontStyle = FontStyle.Bold;
            _stTitle.alignment = TextAnchor.MiddleCenter;
            _stTitle.normal.textColor = new Color(0.98f, 0.95f, 0.86f, 1f);

            _stSubtitle = new GUIStyle(GUI.skin.label);
            _stSubtitle.font = _uiFont;
            _stSubtitle.fontSize = 12;
            _stSubtitle.alignment = TextAnchor.MiddleCenter;
            _stSubtitle.normal.textColor = new Color(0.62f, 0.70f, 0.80f, 1f);

            _stSectionDesc = new GUIStyle(GUI.skin.label);
            _stSectionDesc.font = _uiFont;
            _stSectionDesc.fontSize = 13;
            _stSectionDesc.wordWrap = true;
            _stSectionDesc.alignment = TextAnchor.MiddleLeft;
            _stSectionDesc.normal.textColor = new Color(0.78f, 0.84f, 0.91f, 1f);
            _stSectionDesc.padding = new RectOffset(10, 10, 6, 6);

            _stLabel = new GUIStyle(GUI.skin.label);
            _stLabel.font = _uiFont;
            _stLabel.fontSize = 13;
            _stLabel.fontStyle = FontStyle.Bold;
            _stLabel.alignment = TextAnchor.MiddleLeft;
            _stLabel.normal.textColor = new Color(0.84f, 0.88f, 0.94f, 1f);

            _stIpBadge = new GUIStyle(GUI.skin.label);
            _stIpBadge.font = _uiFont;
            _stIpBadge.fontSize = 15;
            _stIpBadge.fontStyle = FontStyle.Bold;
            _stIpBadge.alignment = TextAnchor.MiddleLeft;
            _stIpBadge.normal.textColor = new Color(0.38f, 0.89f, 1.0f, 1f);

            _stTabGold = MakeButtonStyle(_texTabActiveGold, _texTabActiveGold, new Color(1.0f, 0.82f, 0.42f, 1f), 14, true);
            _stTabCyan = MakeButtonStyle(_texTabActiveCyan, _texTabActiveCyan, new Color(0.45f, 0.91f, 1.0f, 1f), 14, true);
            _stTabIdle = MakeButtonStyle(_texTabIdle, _texTabHover, new Color(0.70f, 0.76f, 0.84f, 1f), 14, true);

            _stInput = new GUIStyle(GUI.skin.textField);
            _stInput.font = _uiFont;
            _stInput.fontSize = 16;
            _stInput.alignment = TextAnchor.MiddleLeft;
            _stInput.normal.background = _texInputBg;
            _stInput.hover.background = _texInputBg;
            _stInput.focused.background = _texInputFocus;
            _stInput.active.background = _texInputFocus;
            _stInput.normal.textColor = Color.white;
            _stInput.focused.textColor = Color.white;
            _stInput.hover.textColor = Color.white;
            _stInput.padding = new RectOffset(12, 12, 6, 6);

            _stPrimaryGold = MakeButtonStyle(_texBtnGold, _texBtnGoldHover, new Color(0.08f, 0.06f, 0.03f, 1f), 16, true);
            _stPrimaryCyan = MakeButtonStyle(_texBtnCyan, _texBtnCyanHover, Color.white, 16, true);
            _stSubtleBtn   = MakeButtonStyle(_texBtnSubtle, _texBtnSubtleHover, new Color(0.90f, 0.94f, 0.98f, 1f), 13, true);
            _stChipBtn     = MakeButtonStyle(_texBtnSubtle, _texBtnSubtleHover, new Color(0.55f, 0.88f, 1.0f, 1f), 12, false);
            _stDangerBtn   = MakeButtonStyle(_texBtnDanger, _texBtnDangerHover, new Color(1.0f, 0.80f, 0.80f, 1f), 13, true);

            _stErrorBox = new GUIStyle(GUI.skin.box);
            _stErrorBox.font = _uiFont;
            _stErrorBox.fontSize = 13;
            _stErrorBox.wordWrap = true;
            _stErrorBox.alignment = TextAnchor.MiddleLeft;
            _stErrorBox.normal.background = _texErrBg;
            _stErrorBox.normal.textColor = new Color(1.0f, 0.82f, 0.82f, 1f);
            _stErrorBox.padding = new RectOffset(10, 10, 6, 6);

            _stStatusBox = new GUIStyle(GUI.skin.box);
            _stStatusBox.font = _uiFont;
            _stStatusBox.fontSize = 13;
            _stStatusBox.wordWrap = true;
            _stStatusBox.alignment = TextAnchor.MiddleLeft;
            _stStatusBox.normal.background = _texStatusBg;
            _stStatusBox.normal.textColor = new Color(0.75f, 0.93f, 1.0f, 1f);
            _stStatusBox.padding = new RectOffset(10, 10, 6, 6);

            _stFooterHint = new GUIStyle(GUI.skin.label);
            _stFooterHint.font = _uiFont;
            _stFooterHint.fontSize = 12;
            _stFooterHint.alignment = TextAnchor.MiddleLeft;
            _stFooterHint.normal.textColor = new Color(0.54f, 0.62f, 0.72f, 1f);
        }

        private GUIStyle MakeButtonStyle(Texture2D normalBg, Texture2D hoverBg, Color textColor, int fontSize, bool bold)
        {
            var st = new GUIStyle(GUI.skin.button);
            st.font = _uiFont;
            st.fontSize = fontSize;
            st.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            st.alignment = TextAnchor.MiddleCenter;
            st.normal.background = normalBg;
            st.hover.background = hoverBg;
            st.active.background = hoverBg;
            st.focused.background = normalBg;
            st.normal.textColor = textColor;
            st.hover.textColor = textColor;
            st.active.textColor = textColor;
            st.focused.textColor = textColor;
            return st;
        }

        // ── OnGUI rendering ───────────────────────────────────────────────────
        private void OnGUI()
        {
            if (!_visible) return;
            EnsureStyles();

            GUI.depth = -1000;

            // Keyboard shortcuts (Enter = connect, Esc = quit)
            Event ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown)
            {
                if ((ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter) && !_busy)
                {
                    ev.Use();
                    BeginConnect();
                }
                else if (ev.keyCode == KeyCode.Escape)
                {
                    ev.Use();
                    if (_busy)
                        _cancelRequested = true;
                    else
                        QuitGame();
                }
            }

            // 1. Full-bleed background wallpaper (aspect-fill) + dark vignette overlay
            if (_bgTex != null)
            {
                float sw = Screen.width;
                float sh = Screen.height;
                float imgAspect = (float)_bgTex.width / Math.Max(1, _bgTex.height);
                float scrAspect = sw / Math.Max(1f, sh);
                Rect bgRect;
                if (scrAspect > imgAspect)
                {
                    float h = sw / imgAspect;
                    bgRect = new Rect(0f, (sh - h) * 0.5f, sw, h);
                }
                else
                {
                    float w = sh * imgAspect;
                    bgRect = new Rect((sw - w) * 0.5f, 0f, w, sh);
                }
                GUI.DrawTexture(bgRect, _bgTex, ScaleMode.StretchToFill);
            }
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _texDarkOverlay);

            // 2. Resolution-independent scaling (reference 1280x720)
            float scale = Mathf.Clamp(Mathf.Min(Screen.width / 1280f, Screen.height / 720f), 0.78f, 1.55f);
            float vw = Screen.width / scale;
            float vh = Screen.height / scale;

            Matrix4x4 prevMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));

            try
            {
                float cardW = 580f;
                float cardH = 500f;
                float cx = (vw - cardW) * 0.5f;
                float cy = (vh - cardH) * 0.5f;

                // Outer border & card background
                GUI.DrawTexture(new Rect(cx - 2f, cy - 2f, cardW + 4f, cardH + 4f), _texCardBorder);
                GUI.DrawTexture(new Rect(cx, cy, cardW, cardH), _texCardBg);

                // Top accent bar (amber for Offline/Host, cyan for Radmin)
                GUI.DrawTexture(new Rect(cx, cy, cardW, 4f), _mode == 0 ? _texAccentGold : _texAccentCyan);

                float pad = 28f;
                float innerW = cardW - pad * 2f;
                float y = cy + 20f;

                // Header
                GUI.Label(new Rect(cx + pad, y, innerW, 34f), "GROUND WAR: TANKS", _stTitle);
                y += 32f;
                GUI.Label(new Rect(cx + pad, y, innerW, 20f), "ВЫБОР РЕЖИМА ИГРЫ  •  ОФФЛАЙН ИЛИ RADMIN VPN", _stSubtitle);
                y += 30f;

                // Mode Tabs
                float tabGap = 10f;
                float tabW = (innerW - tabGap) * 0.5f;
                float tabH = 42f;

                GUI.enabled = !_busy;
                if (GUI.Button(new Rect(cx + pad, y, tabW, tabH), "ОФФЛАЙН / ХОСТ", _mode == 0 ? _stTabGold : _stTabIdle))
                {
                    _mode = 0;
                    _statusMessage = string.Empty;
                    _statusIsError = false;
                }
                if (_mode == 0)
                    GUI.DrawTexture(new Rect(cx + pad, y + tabH - 3f, tabW, 3f), _texAccentGold);

                if (GUI.Button(new Rect(cx + pad + tabW + tabGap, y, tabW, tabH), "ПО RADMIN VPN", _mode == 1 ? _stTabCyan : _stTabIdle))
                {
                    _mode = 1;
                    _statusMessage = string.Empty;
                    _statusIsError = false;
                }
                if (_mode == 1)
                    GUI.DrawTexture(new Rect(cx + pad + tabW + tabGap, y + tabH - 3f, tabW, 3f), _texAccentCyan);

                y += tabH + 16f;

                // Mode-specific body
                if (_mode == 0)
                {
                    // Description box
                    Rect descRect = new Rect(cx + pad, y, innerW, 56f);
                    GUI.DrawTexture(descRect, _texInfoBox);
                    GUI.Label(descRect,
                        "Запускает локальный сервер на твоём ПК. Можно играть одному с ботами или дать свой Radmin IP друзьям — они подключатся прямо к тебе.",
                        _stSectionDesc);
                    y += 68f;

                    // Radmin VPN IP Box for hosting
                    Rect ipInfoRect = new Rect(cx + pad, y, innerW, 54f);
                    GUI.DrawTexture(ipInfoRect, _texInfoBox);
                    string shownIp = !IsBlank(_localRadminIp) ? _localRadminIp : _localLanIp;
                    if (!IsBlank(shownIp))
                    {
                        string ipHeader = !IsBlank(_localRadminIp) ? "Твой Radmin IP (отправь другу):" : "Твой локальный IP:";
                        GUI.Label(new Rect(cx + pad + 10f, y + 4f, innerW - 140f, 20f), ipHeader, _stFooterHint);
                        GUI.Label(new Rect(cx + pad + 10f, y + 24f, innerW - 140f, 26f), shownIp, _stIpBadge);

                        string copyCaption = (Time.realtimeSinceStartup < _copiedToastUntil) ? "Скопировано!" : "Копировать IP";
                        if (GUI.Button(new Rect(cx + pad + innerW - 126f, y + 11f, 116f, 32f), copyCaption, _stSubtleBtn))
                        {
                            GUIUtility.systemCopyBuffer = shownIp;
                            _copiedToastUntil = Time.realtimeSinceStartup + 2.0f;
                        }
                    }
                    else
                    {
                        GUI.Label(new Rect(cx + pad + 10f, y + 8f, innerW - 20f, 38f),
                            "Radmin VPN не обнаружен — игра запустится в локальном оффлайн-режиме (127.0.0.1).",
                            _stSectionDesc);
                    }
                    y += 66f;

                    // Nickname
                    GUI.Label(new Rect(cx + pad, y, innerW, 22f), "Никнейм в игре:", _stLabel);
                    y += 24f;
                    GUI.SetNextControlName("NickInput");
                    _nickname = GUI.TextField(new Rect(cx + pad, y, innerW, 38f), _nickname ?? string.Empty, 18, _stInput);
                    y += 48f;
                }
                else
                {
                    // Description box
                    Rect descRect = new Rect(cx + pad, y, innerW, 48f);
                    GUI.DrawTexture(descRect, _texInfoBox);
                    GUI.Label(descRect,
                        "Впиши Radmin VPN IP игрока, который хостит игру (хост должен зайти в режиме «Оффлайн / Хост»).",
                        _stSectionDesc);
                    y += 58f;

                    // Host IP input + Paste button
                    GUI.Label(new Rect(cx + pad, y, innerW, 22f), "IP-адрес хоста (Radmin VPN):", _stLabel);
                    y += 24f;
                    float pasteW = 104f;
                    GUI.SetNextControlName("IpInput");
                    _remoteIp = GUI.TextField(new Rect(cx + pad, y, innerW - pasteW - 8f, 38f), _remoteIp ?? string.Empty, 64, _stInput);
                    if (GUI.Button(new Rect(cx + pad + innerW - pasteW, y, pasteW, 38f), "Вставить", _stSubtleBtn))
                    {
                        string clip = NormalizeHostInput(GUIUtility.systemCopyBuffer);
                        if (!IsBlank(clip)) _remoteIp = clip;
                    }
                    y += 44f;

                    // Recent IP chips
                    if (_recentIps.Count > 0)
                    {
                        float chipX = cx + pad;
                        GUI.Label(new Rect(chipX, y + 2f, 68f, 22f), "Недавние:", _stFooterHint);
                        chipX += 70f;
                        for (int i = 0; i < _recentIps.Count; i++)
                        {
                            string rec = _recentIps[i];
                            float cw = Mathf.Clamp(rec.Length * 8.2f + 16f, 90f, 145f);
                            if (chipX + cw <= cx + pad + innerW)
                            {
                                if (GUI.Button(new Rect(chipX, y, cw, 24f), rec, _stChipBtn))
                                    _remoteIp = rec;
                                chipX += cw + 6f;
                            }
                        }
                    }
                    y += 30f;

                    // Nickname
                    GUI.Label(new Rect(cx + pad, y, innerW, 22f), "Никнейм в игре:", _stLabel);
                    y += 24f;
                    GUI.SetNextControlName("NickInput");
                    _nickname = GUI.TextField(new Rect(cx + pad, y, innerW, 38f), _nickname ?? string.Empty, 18, _stInput);
                    y += 46f;
                }

                // Status / Error area
                float statusY = cy + cardH - 156f;
                if (!IsBlank(_statusMessage))
                {
                    string msg = _statusMessage;
                    if (_busy && !_statusIsError)
                    {
                        int dots = ((int)((Time.realtimeSinceStartup - _busyAnimStart) * 2.5f)) % 4;
                        msg = msg + new string('.', dots);
                    }
                    GUI.Box(new Rect(cx + pad, statusY, innerW, 44f), msg, _statusIsError ? _stErrorBox : _stStatusBox);
                }

                // Primary CTA button
                float btnY = cy + cardH - 102f;
                GUI.enabled = !_busy;
                if (_mode == 0)
                {
                    string cta = _busy ? "ЗАПУСК..." : "ИГРАТЬ (ОФФЛАЙН / ХОСТ)";
                    if (GUI.Button(new Rect(cx + pad, btnY, _busy ? (innerW - 112f) : innerW, 46f), cta, _stPrimaryGold))
                        BeginConnect();
                }
                else
                {
                    string cta = _busy ? "ПОДКЛЮЧЕНИЕ..." : "ПОДКЛЮЧИТЬСЯ ПО RADMIN";
                    if (GUI.Button(new Rect(cx + pad, btnY, _busy ? (innerW - 112f) : innerW, 46f), cta, _stPrimaryCyan))
                        BeginConnect();
                }

                if (_busy)
                {
                    GUI.enabled = true;
                    if (GUI.Button(new Rect(cx + pad + innerW - 104f, btnY, 104f, 46f), "Отмена", _stDangerBtn))
                        _cancelRequested = true;
                }

                // Footer
                GUI.enabled = true;
                float footY = cy + cardH - 44f;
                string srvHint = (_mode == 0)
                    ? (_localServerAlreadyRunning ? "Сервер: уже запущен" : (!IsBlank(_detectedServerExe) ? "Сервер: автозапуск готов" : "Сервер: не найден"))
                    : "Порты: 9801 / 18080 / 18081";
                GUI.Label(new Rect(cx + pad, footY, innerW - 120f, 28f), "Enter — старт   •   " + srvHint, _stFooterHint);

                if (GUI.Button(new Rect(cx + pad + innerW - 110f, footY - 2f, 110f, 30f), "Выход", _stDangerBtn))
                    QuitGame();
            }
            finally
            {
                GUI.enabled = true;
                GUI.matrix = prevMatrix;
            }
        }

        private void QuitGame()
        {
            StopOwnedServer();
            InGameDiscordRpc.Shutdown();
            Application.Quit();
        }

        // ── Connect flow (non-blocking Update() state machine + background socket thread; zero iterator attrs) ──
        private void BeginConnect()
        {
            if (_busy) return;

            string cleanNick = SanitizeNick(_nickname);
            if (cleanNick.Length < 2)
            {
                SetError("Никнейм должен содержать минимум 2 символа.");
                return;
            }
            _nickname = cleanNick;

            string targetHost;
            if (_mode == 0)
            {
                targetHost = "127.0.0.1";
            }
            else
            {
                targetHost = NormalizeHostInput(_remoteIp);
                if (IsBlank(targetHost) || targetHost.IndexOf(' ') >= 0)
                {
                    SetError("Впиши корректный IP-адрес хоста из Radmin VPN (например, 26.226.103.84).");
                    return;
                }
                _remoteIp = targetHost;
            }

            _busy = true;
            _cancelRequested = false;
            _busyAnimStart = Time.realtimeSinceStartup;
            _pendingHost = targetHost;
            _pendingNick = cleanNick;
            _activeProbe = null;

            if (_mode == 0)
            {
                SetStatus("Проверка локального сервера");
                _activeProbe = StartTcpProbe("127.0.0.1", DefaultGamePort, DefaultAuthPort, 450);
                _connectStep = 1;
            }
            else
            {
                SetStatus("Подключение к " + targetHost);
                _activeProbe = StartTcpProbe(targetHost, DefaultGamePort, DefaultAuthPort, 4000);
                _connectStep = 3;
            }
        }

        private sealed class AsyncProbeResult
        {
            public volatile bool Done;
            public volatile bool Ok;
            public volatile string Stage = string.Empty;
            public string Error = string.Empty;
        }

        private void Update()
        {
            if (!_busy || _connectStep == 0) return;

            if (_cancelRequested)
            {
                if (_connectStep == 2) StopOwnedServer();
                _busy = false;
                _connectStep = 0;
                _activeProbe = null;
                SetError("Подключение отменено.");
                return;
            }

            if (_connectStep == 1)
            {
                if (_activeProbe == null || !_activeProbe.Done) return;
                if (_activeProbe.Ok)
                {
                    _localServerAlreadyRunning = true;
                    StartNickSyncStep();
                    return;
                }

                string exePath = FindLocalServerExecutable();
                if (IsBlank(exePath))
                {
                    _busy = false;
                    _connectStep = 0;
                    SetError("Не найден локальный сервер GwtEmulator.App.exe! Положи папку Server рядом с Tank.exe или выбери режим «По Radmin VPN».");
                    return;
                }

                SetStatus("Запуск локального сервера");
                try
                {
                    var psi = new ProcessStartInfo();
                    psi.FileName = exePath;
                    psi.WorkingDirectory = Path.GetDirectoryName(exePath) ?? GetGameDir();
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    _ownedServerProcess = Process.Start(psi);
                }
                catch (Exception ex)
                {
                    _busy = false;
                    _connectStep = 0;
                    SetError("Не удалось запустить локальный сервер: " + ex.Message);
                    return;
                }

                _serverStartDeadline = Time.realtimeSinceStartup + 22f;
                _nextPollAt = Time.realtimeSinceStartup + 0.35f;
                _activeProbe = null;
                _connectStep = 2;
                return;
            }

            if (_connectStep == 2)
            {
                if (_ownedServerProcess != null && _ownedServerProcess.HasExited)
                {
                    int code = _ownedServerProcess.ExitCode;
                    StopOwnedServer();
                    _busy = false;
                    _connectStep = 0;
                    SetError("Локальный сервер завершился с ошибкой (код " + code + "). Проверь server.log.");
                    return;
                }

                if (_activeProbe != null)
                {
                    if (!_activeProbe.Done) return;
                    if (_activeProbe.Ok)
                    {
                        _localServerAlreadyRunning = true;
                        StartNickSyncStep();
                        return;
                    }
                    _activeProbe = null;
                    _nextPollAt = Time.realtimeSinceStartup + 0.25f;
                }

                if (Time.realtimeSinceStartup >= _serverStartDeadline)
                {
                    StopOwnedServer();
                    _busy = false;
                    _connectStep = 0;
                    SetError("Локальный сервер не успел запуститься за 22 сек. Проверь, не заняты ли порты 9801/18080.");
                    return;
                }

                if (Time.realtimeSinceStartup >= _nextPollAt)
                    _activeProbe = StartTcpProbe("127.0.0.1", DefaultGamePort, DefaultAuthPort, 300);
                return;
            }

            if (_connectStep == 3)
            {
                if (_activeProbe == null || !_activeProbe.Done) return;
                if (!_activeProbe.Ok)
                {
                    _busy = false;
                    _connectStep = 0;
                    SetError("Сервер " + _pendingHost + " не отвечает (порты 9801/18080). Проверь IP в Radmin VPN и что хост уже запустил игру в режиме «Оффлайн / Хост».");
                    return;
                }
                AddRecentIp(_pendingHost);
                StartNickSyncStep();
                return;
            }

            if (_connectStep == 4)
            {
                if (_activeProbe == null)
                {
                    _busy = false;
                    _connectStep = 0;
                    SetError("Внутренняя ошибка входа (probe == null).");
                    return;
                }
                if (!_activeProbe.Done)
                {
                    if (Time.realtimeSinceStartup >= _step4Deadline)
                    {
                        string st = string.IsNullOrEmpty(_activeProbe.Stage) ? "unknown" : _activeProbe.Stage;
                        _busy = false;
                        _connectStep = 0;
                        _activeProbe = null;
                        SetError("Таймаут авторизации на " + _pendingHost + ":" + DefaultAuthPort + " (этап: " + st + "). Проверь, что порт 18080 не занят другой программой.");
                    }
                    return;
                }
                if (!_activeProbe.Ok)
                {
                    string err = _activeProbe.Error;
                    _busy = false;
                    _connectStep = 0;
                    SetError(err);
                    return;
                }
                FinishAndTriggerNativeLogin();
            }
        }

        private void StartNickSyncStep()
        {
            SetStatus("Вход под ником " + _pendingNick);
            try
            {
                _activeProbe = StartSetNickRequest(_pendingHost, DefaultAuthPort, _accountId, _pendingNick);
                _step4Deadline = Time.realtimeSinceStartup + 6.5f;
                _connectStep = 4;
            }
            catch (Exception ex)
            {
                _busy = false;
                _connectStep = 0;
                _activeProbe = null;
                SetError("Ошибка запуска авторизации: " + ex.Message);
            }
        }

        private void FinishAndTriggerNativeLogin()
        {
            SaveConfig();
            ApplyEndpointToServerInfo(_serverInfo, _pendingHost, DefaultGamePort, DefaultAuthPort, DefaultAssetPort);
            TryWriteClientConfigTk(_pendingHost, DefaultGamePort, DefaultAuthPort, DefaultAssetPort);

            _busy = false;
            _connectStep = 0;
            _activeProbe = null;
            _visible = false;

            try
            {
                _serverInfo.inGameAuthorization = false;
                _serverInfo.MailruAuthToken = string.Empty;
                GUITools.ShowLoginToHallLoading();

                object platform = _serverInfo.GetPlatform();
                if (platform == null)
                {
                    _serverInfo.InitPlatform();
                    platform = _serverInfo.GetPlatform();
                }

                string authArgs = "--sz_pers_id=" + _accountId + " --sz_token=gwt mpop=gwt soc_auth=gwt partner_id=1";
                if (platform != null)
                {
                    MethodInfo mi = platform.GetType().GetMethod("Init", new Type[] { typeof(string) });
                    if (object.ReferenceEquals(mi, null))
                        throw new Exception("Platform.Init(string) not found on " + platform.GetType().FullName);
                    mi.Invoke(platform, new object[] { authArgs });
                }
                else
                {
                    throw new Exception("Platform is null");
                }
            }
            catch (Exception ex)
            {
                UILoaing.CloseUiloading();
                _visible = true;
                SetError("Ошибка входа: " + ex.Message);
            }
        }

        public static void ApplyEndpointToServerInfo(ServerInfo info, string host, int gamePort, int authPort, int assetPort)
        {
            if (info == null) return;
            FieldInfo fi = typeof(ServerInfo).GetField("_configDatasDic", BindingFlags.Instance | BindingFlags.NonPublic);
            if (object.ReferenceEquals(fi, null)) return;
            var dic = fi.GetValue(info) as Dictionary<string, string>;
            if (dic == null) return;

            dic["Platform_Platform"] = "mailru";
            dic["GameServer_GameIP"] = host;
            dic["GameServer_Port"] = gamePort.ToString();
            dic["AssetServer_AssetIP"] = host + ":" + assetPort;
            dic["AuthorizeServer_AuthorizeIP"] = "http://" + host + ":" + authPort;
        }

        private static void TryWriteClientConfigTk(string host, int gamePort, int authPort, int assetPort)
        {
            try
            {
                string path = Path.Combine(GetGameDir(), "ClientConfig.tk");
                string content =
                    ";;-----------------------------------------------------\r\n" +
                    ";;Client configuration\r\n" +
                    ";;Platform:gamebox/mailru\r\n" +
                    ";;-----------------------------------------------------\r\n" +
                    "[Platform]\r\n" +
                    "Platform=mailru\r\n\r\n" +
                    "[GameServer]\r\n" +
                    "GameIP=" + host + "\r\n" +
                    "Port=" + gamePort + "\r\n\r\n" +
                    "[AssetServer]\r\n" +
                    "AssetIP=" + host + ":" + assetPort + "\r\n\r\n" +
                    "[StatisticalServer]\r\n" +
                    ";;StatisticalIP=http://prod.tanks.mail.ru/pub/client_log.php\r\n\r\n" +
                    "[AuthorizeServer]\r\n" +
                    "AuthorizeIP=http://" + host + ":" + authPort + "\r\n\r\n" +
                    "[RechargeServer]\r\n" +
                    "RechargeIP=http://tanks.mail.ru/user/bank\r\n\r\n" +
                    "[DebugNetwork]\r\n" +
                    "Debug=1\r\n" +
                    "DebugNetwork_Debug=1\r\n" +
                    "DebugNetwork_Socket=0\r\n" +
                    "DebugNetwork_ErrorHandling=0\r\n";
                File.WriteAllText(path, content, Encoding.ASCII);
            }
            catch { }
        }

        private static AsyncProbeResult StartTcpProbe(string host, int port1, int port2, int timeoutMs)
        {
            var res = new AsyncProbeResult();
            var t = new Thread(delegate()
            {
                try
                {
                    bool ok1 = ProbeTcp(host, port1, timeoutMs);
                    bool ok2 = ok1 && ProbeTcp(host, port2, timeoutMs);
                    res.Ok = ok2;
                }
                catch
                {
                    res.Ok = false;
                }
                finally
                {
                    res.Done = true;
                }
            });
            t.IsBackground = true;
            t.Start();
            return res;
        }

        private static bool ProbeTcp(string host, int port, int timeoutMs)
        {
            TcpClient tcp = null;
            try
            {
                tcp = new TcpClient();
                IAsyncResult ar = tcp.BeginConnect(host, port, null, null);
                bool signaled = ar.AsyncWaitHandle.WaitOne(timeoutMs, false);
                if (!signaled) return false;
                tcp.EndConnect(ar);
                return tcp.Connected;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (tcp != null)
                {
                    try { tcp.Close(); } catch { }
                }
            }
        }

        private static string UrlEncodeUtf8(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                bool safe = (b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z')
                    || (b >= '0' && b <= '9') || b == '-' || b == '_' || b == '.' || b == '~';
                if (safe)
                    sb.Append((char)b);
                else
                    sb.Append('%').Append(b.ToString("X2"));
            }
            return sb.ToString();
        }

        private static int ParseContentLength(string headers)
        {
            if (string.IsNullOrEmpty(headers)) return -1;
            string[] lines = headers.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i].Trim();
                if (ln.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    int val;
                    if (int.TryParse(ln.Substring(15).Trim(), out val) && val >= 0)
                        return val;
                }
            }
            return -1;
        }

        private static int FindHeaderEnd(byte[] data, int length, out int sepLen)
        {
            sepLen = 0;
            for (int i = 0; i <= length - 4; i++)
            {
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                {
                    sepLen = 4;
                    return i;
                }
            }
            for (int i = 0; i <= length - 2; i++)
            {
                if (data[i] == 10 && data[i + 1] == 10)
                {
                    sepLen = 2;
                    return i;
                }
            }
            return -1;
        }

        private static AsyncProbeResult StartSetNickRequest(string host, int authPort, string persId, string nick)
        {
            var res = new AsyncProbeResult();
            res.Stage = "init";
            // Pure raw Socket/TcpClient HTTP/1.1 GET:
            // - Zero Mono 2.0 WebRequest / machine.config dependency (works in Cyrillic paths)
            // - Zero Windows HTTP proxy interference
            // - Strict wall-clock Stopwatch + Socket.Poll timeout (cannot hang even if Mono ignores ReceiveTimeout)
            // - Stops reading immediately once Content-Length bytes arrive (does not wait for TCP FIN/EOF)
            string pathAndQuery = "/TK/set_nick?persId=" + UrlEncodeUtf8(persId) + "&nick=" + UrlEncodeUtf8(nick);
            var t = new Thread(delegate()
            {
                TcpClient tcp = null;
                try
                {
                    var sw = Stopwatch.StartNew();
                    res.Stage = "connect";
                    tcp = new TcpClient();
                    IAsyncResult ar = tcp.BeginConnect(host, authPort, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(4000, false))
                        throw new Exception("таймаут подключения");
                    tcp.EndConnect(ar);

                    Socket sock = tcp.Client;
                    sock.ReceiveTimeout = 4000;
                    sock.SendTimeout = 4000;

                    res.Stage = "send";
                    string reqText =
                        "GET " + pathAndQuery + " HTTP/1.1\r\n" +
                        "Host: " + host + ":" + authPort + "\r\n" +
                        "Connection: close\r\n\r\n";
                    byte[] reqBytes = Encoding.ASCII.GetBytes(reqText);
                    int sent = 0;
                    while (sent < reqBytes.Length)
                    {
                        if (sw.ElapsedMilliseconds > 4500)
                            throw new Exception("таймаут отправки запроса");
                        int n = sock.Send(reqBytes, sent, reqBytes.Length - sent, SocketFlags.None);
                        if (n <= 0) throw new Exception("соединение закрыто при отправке");
                        sent += n;
                    }

                    res.Stage = "read";
                    var ms = new MemoryStream();
                    byte[] buf = new byte[2048];
                    int headerEnd = -1;
                    int headerSepLen = 0;
                    int contentLength = -1;

                    while (sw.ElapsedMilliseconds < 4500)
                    {
                        bool readable = sock.Poll(150 * 1000, SelectMode.SelectRead);
                        if (!readable) continue;

                        int n = sock.Receive(buf, 0, buf.Length, SocketFlags.None);
                        if (n <= 0) break; // EOF

                        ms.Write(buf, 0, n);
                        byte[] cur = ms.GetBuffer();
                        int curLen = (int)ms.Length;

                        if (headerEnd < 0)
                        {
                            headerEnd = FindHeaderEnd(cur, curLen, out headerSepLen);
                            if (headerEnd >= 0)
                            {
                                string hdrText = Encoding.ASCII.GetString(cur, 0, headerEnd);
                                contentLength = ParseContentLength(hdrText);
                            }
                        }

                        if (headerEnd >= 0 && contentLength >= 0)
                        {
                            int bodyBytes = curLen - (headerEnd + headerSepLen);
                            if (bodyBytes >= contentLength)
                                break;
                        }
                    }

                    res.Stage = "parse";
                    byte[] allBytes = ms.ToArray();
                    if (allBytes.Length == 0)
                        throw new Exception("пустой ответ от сервера (таймаут чтения)");

                    string raw = Encoding.UTF8.GetString(allBytes);
                    string statusLine = raw;
                    int nl = raw.IndexOf('\n');
                    if (nl >= 0) statusLine = raw.Substring(0, nl).Trim();

                    string body = string.Empty;
                    int sep = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (sep >= 0)
                    {
                        body = raw.Substring(sep + 4).Trim();
                    }
                    else
                    {
                        sep = raw.IndexOf("\n\n", StringComparison.Ordinal);
                        if (sep >= 0) body = raw.Substring(sep + 2).Trim();
                    }

                    if (statusLine.IndexOf(" 200", StringComparison.Ordinal) < 0)
                        throw new Exception(statusLine);

                    if (body.StartsWith("ERR:", StringComparison.OrdinalIgnoreCase))
                    {
                        res.Ok = false;
                        res.Error = body.Substring(4).Trim();
                    }
                    else
                    {
                        res.Ok = true;
                    }
                }
                catch (Exception ex)
                {
                    res.Ok = false;
                    res.Error = "Ошибка авторизации на " + host + ":" + authPort + " [" + res.Stage + "] (" + ex.Message + ")";
                }
                finally
                {
                    if (tcp != null)
                    {
                        try { tcp.Close(); } catch { }
                    }
                    res.Done = true;
                }
            });
            t.IsBackground = true;
            t.Start();
            return res;
        }

        private void SetStatus(string msg)
        {
            _statusMessage = msg;
            _statusIsError = false;
        }

        private void SetError(string msg)
        {
            _statusMessage = msg;
            _statusIsError = true;
        }

        // ── String helpers (CLR 2.0 safe) ─────────────────────────────────────
        private static bool IsBlank(string s)
        {
            return string.IsNullOrEmpty(s) || s.Trim().Length == 0;
        }

        private static bool IsLocalHost(string s)
        {
            if (IsBlank(s)) return true;
            string low = s.Trim().ToLower();
            return low == "127.0.0.1" || low == "localhost" || low == "0.0.0.0";
        }

        public static string NormalizeHostInput(string raw)
        {
            if (IsBlank(raw)) return string.Empty;
            string s = raw.Trim();
            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);
            else if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(8);
            int slash = s.IndexOf('/');
            if (slash >= 0) s = s.Substring(0, slash);
            int colon = s.IndexOf(':');
            if (colon >= 0) s = s.Substring(0, colon);
            return s.Trim();
        }

        public static string SanitizeNick(string raw)
        {
            if (IsBlank(raw)) return string.Empty;
            string s = raw.Trim();
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsControl(c)) continue;
                if (c == '\'' || c == '"' || c == '(' || c == ')' || c == ',' || c == ';' ||
                    c == '&' || c == '=' || c == '?' || c == '/' || c == '<' || c == '>')
                    continue;
                sb.Append(c);
            }
            string clean = sb.ToString().Trim();
            return clean.Length > 18 ? clean.Substring(0, 18) : clean;
        }

        private static string ExtractJsonString(string json, string key)
        {
            if (IsBlank(json)) return string.Empty;
            string needle = "\"" + key + "\"";
            int idx = json.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return string.Empty;
            int colon = json.IndexOf(':', idx + needle.Length);
            if (colon < 0) return string.Empty;
            int q1 = json.IndexOf('"', colon + 1);
            if (q1 < 0) return string.Empty;
            var sb = new StringBuilder();
            for (int i = q1 + 1; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '\\' && i + 1 < json.Length)
                {
                    char next = json[++i];
                    if (next == '"' || next == '\\' || next == '/') sb.Append(next);
                    else if (next == 'u' && i + 4 < json.Length)
                    {
                        string hex = json.Substring(i + 1, 4);
                        int code;
                        if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out code))
                            sb.Append((char)code);
                        i += 4;
                    }
                    continue;
                }
                if (c == '"') break;
                sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
