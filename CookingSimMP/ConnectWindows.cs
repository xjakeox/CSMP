using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using BepInEx.Configuration;
using UnityEngine;

namespace CookingSimMP
{
    // F10 opens a "start hosting?" window; F11 opens a window to enter the host. Both free the mouse and block the
    // game's clicks while open. v0.13: the CSMP buttons on the main menu and the pause menu open them too
    // (CsmpMenu); the keys stay as shortcuts.
    //
    // v0.12: both windows have two tabs. Steam (the default) hosts through Steam: the host's window shows their Steam
    // ID with a Copy button, and the friend pastes it. Direct IP is the old way: the host's addresses and port, and the
    // friend types one (LAN, Tailscale, port forwarding, or two copies on one PC).
    //
    // When connecting fails or the connection is lost, an error window says why (v0.10), with Try again (back to
    // the join window) where that makes sense.
    internal sealed class ConnectWindows
    {
        private enum Window { None, Host, Join, Error }

        private const float Width = 580f;

        private readonly NetSession _session;
        private readonly ConfigEntry<string> _hostAddress;
        private readonly ConfigEntry<int> _port;
        private readonly ConfigEntry<TransportKind> _connection;
        private readonly ConfigEntry<string> _hostSteamId;

        private Window _open;
        private string _joinText = "";
        private string _error;
        private List<string> _addresses = new List<string>();
        private bool _focusField;
        private string _errorTitle;
        private string _errorText;
        private bool _errorCanRetry;
        private string _steamProblem;         // Why Steam can't be used right now, or null.
        private ulong _ownSteamId;
        private float _copiedAt = -10f;        // When "Copy Steam ID" was last clicked, for the "Copied" label.

        // Frees the mouse and blocks the game's clicks while a window is open.
        private readonly InputLock _input = new InputLock();

        private GUIStyle _windowStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _fieldStyle;
        private GUIStyle _buttonStyle;
        private GUIStyle _idStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _tabStyle;

        internal static bool AnyOpen;

        internal static ConnectWindows Instance { get; private set; }

        public ConnectWindows(NetSession session, ConfigEntry<string> hostAddress, ConfigEntry<int> port,
            ConfigEntry<TransportKind> connection, ConfigEntry<string> hostSteamId)
        {
            _session = session;
            _hostAddress = hostAddress;
            _port = port;
            _connection = connection;
            _hostSteamId = hostSteamId;
            _session.ConnectProblem += ShowError;
            Instance = this;
        }

        // A connection problem goes on screen; it replaces the host or join window if one is open.
        private void ShowError(string title, string text, bool canRetry)
        {
            _errorTitle = title;
            _errorText = text;
            _errorCanRetry = canRetry;
            if (_open == Window.None)
            {
                AnyOpen = true;
                _input.Hold();
            }
            _open = Window.Error;
        }

        public void Tick()
        {
            if (_open == Window.None)
            {
                if (Input.GetKeyDown(KeyCode.F10))
                    Open(Window.Host);
                else if (Input.GetKeyDown(KeyCode.F11))
                    Open(Window.Join);
                return;
            }
            // The game re-locks the cursor on its own (focus changes, windows closing); keep it free.
            InputLock.FreeCursor();
        }

        // v0.13: the CSMP buttons on the main menu and pause menu open the same windows as F10 and F11.
        public void OpenHost()
        {
            if (_open == Window.None)
                Open(Window.Host);
        }

        public void OpenJoin()
        {
            if (_open == Window.None)
                Open(Window.Join);
        }

        private void Open(Window window)
        {
            // StartHost and Join already explain why they can't run while connected.
            if (_session.IsRunning)
            {
                // v0.12: F10 while hosting through Steam opens the Steam overlay's invite list.
                if (window == Window.Host && _session.IsHost && _session.Kind == TransportKind.Steam)
                {
                    SteamInvites.Instance?.OpenInviteDialog();
                    return;
                }
                if (window == Window.Host)
                    _session.StartHost(_port.Value);
                else
                    _session.Join(_hostAddress.Value, _port.Value);
                return;
            }
            _open = window;
            _error = null;
            RefreshSteam();
            if (window == Window.Host)
                _addresses = LocalAddresses();
            else
                ResetJoinText();
            AnyOpen = true;
            _input.Hold();
        }

        private bool Steam => _connection.Value == TransportKind.Steam;

        private void RefreshSteam()
        {
            _steamProblem = SteamTransport.Unavailable();
            _ownSteamId = SteamTransport.LocalSteamId();
        }

        // The join field starts with whatever was joined last on the selected tab.
        private void ResetJoinText()
        {
            _joinText = Steam ? _hostSteamId.Value : _hostAddress.Value;
            _error = null;
            _focusField = true;
        }

        private void SwitchTo(TransportKind kind)
        {
            if (_connection.Value == kind)
                return;
            _connection.Value = kind;
            if (_open == Window.Join)
                ResetJoinText();
        }

        private void Close()
        {
            _open = Window.None;
            AnyOpen = false;
            _input.Release();
        }

        // ---------- Actions ----------

        private void StartHosting(bool invite = false)
        {
            Close();
            if (Steam)
            {
                _session.StartSteamHost();
                if (invite)
                    SteamInvites.Instance?.OpenInviteDialog();
            }
            else
                _session.StartHost(_port.Value);
        }

        private void TryJoin()
        {
            if (Steam)
            {
                if (_steamProblem != null)
                {
                    _error = _steamProblem;
                    return;
                }
                if (!TryParseSteamId(_joinText, out ulong steamId, out _error))
                    return;
                _hostSteamId.Value = steamId.ToString();
                Close();
                _session.JoinSteam(steamId);
                return;
            }
            if (!TryParseAddress(_joinText, _port.Value, out string address, out int port, out _error))
                return;
            _hostAddress.Value = _joinText.Trim();
            Close();
            _session.Join(address, port);
        }

        // Accepts a SteamID64 (17 digits, starting 7656), alone or inside a steamcommunity.com/profiles/... link.
        internal static bool TryParseSteamId(string text, out ulong steamId, out string error)
        {
            steamId = 0;
            error = null;
            string trimmed = (text ?? "").Trim();
            Match match = Regex.Match(trimmed, @"(?<!\d)7656\d{13}(?!\d)");
            if (match.Success && ulong.TryParse(match.Value, out steamId))
                return true;
            error = trimmed.IndexOf("steamcommunity.com/id/", StringComparison.OrdinalIgnoreCase) >= 0
                ? "That profile link uses a custom name. Ask the host for the 17-digit Steam ID shown in their Host window."
                : "Paste the host's Steam ID: the 17-digit number starting with 7656 shown in their Host window.";
            return false;
        }

        // Accepts "address" (configured port) or "address:port".
        internal static bool TryParseAddress(string text, int defaultPort, out string address, out int port, out string error)
        {
            address = (text ?? "").Trim();
            port = defaultPort;
            error = null;
            int colon = address.LastIndexOf(':');
            if (colon >= 0 && address.IndexOf(':') == colon)
            {
                if (!int.TryParse(address.Substring(colon + 1), out port) || port < 1 || port > 65535)
                {
                    error = "The port after ':' must be a number from 1 to 65535.";
                    return false;
                }
                address = address.Substring(0, colon).Trim();
            }
            if (address.Length == 0 || address.IndexOf(' ') >= 0)
            {
                error = "Type the host's IP address, for example 100.101.102.103 or 192.168.1.20:9050.";
                return false;
            }
            return true;
        }

        // IPv4 addresses of this PC's active network adapters, Tailscale first.
        private static List<string> LocalAddresses()
        {
            var tailscale = new List<string>();
            var lan = new List<string>();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;
                    foreach (UnicastIPAddressInformation info in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (info.Address.AddressFamily != AddressFamily.InterNetwork)
                            continue;
                        byte[] b = info.Address.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254)
                            continue;   // Self-assigned; nobody can reach it.
                        // Tailscale hands out addresses in 100.64.0.0/10.
                        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                            tailscale.Add($"{info.Address}  (Tailscale / VPN)");
                        else
                            lan.Add($"{info.Address}  (same network)");
                    }
                }
            }
            catch (Exception)
            {
                // Some adapters throw on query; show what we have.
            }
            tailscale.AddRange(lan);
            return tailscale;
        }

        // ---------- Drawing ----------

        public void OnGUI()
        {
            if (_open == Window.None)
                return;
            InitStyles();

            Event e = Event.current;
            if (e.type == EventType.KeyDown)
            {
                if (e.keyCode == KeyCode.Escape)
                {
                    Close();
                    e.Use();
                    return;
                }
                if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)
                {
                    e.Use();
                    if (_open == Window.Error)
                        Close();
                    else if (_open == Window.Host && WorldSync.HostInKitchen && !(Steam && _steamProblem != null))
                        StartHosting();
                    else if (_open == Window.Host)
                        Close();
                    else
                        TryJoin();
                    return;
                }
            }

            float height = Mathf.Min(MeasureHeight(Width - 48f), Screen.height - 40f);
            var rect = new Rect(Screen.width / 2f - Width / 2f, Screen.height / 2f - height / 2f, Width, height);
            GUI.Box(rect, GUIContent.none, _windowStyle);
            GUILayout.BeginArea(new Rect(rect.x + 24f, rect.y + 18f, rect.width - 48f, rect.height - 36f));
            if (_open == Window.Host)
                DrawHost();
            else if (_open == Window.Error)
                DrawError();
            else
                DrawJoin();
            GUILayout.EndArea();
        }

        // ---------- Texts (shared by drawing and measuring) ----------

        private const string LoadFirstText = "Hosting shares the kitchen you're playing. Load a save (or start a new game). Once you're in your kitchen, press Esc and click CSMP at the top of the pause menu, then Host this kitchen. F10 works too.";
        private const string SteamHostText = "Friends join through Steam with your Steam ID. No VPN or port forwarding needed.";
        private const string SteamSendText = "Send it to them, or use Host and invite. Steam friends can also click Join Game on you in their friends list.";
        private string DirectHostText => $"Others can join your game with one of these addresses and port {_port.Value}:";
        private string DirectInternetText => $"Over the internet, use your public IP. That needs UDP port {_port.Value} forwarded on your router.";
        private string JoinPromptText => Steam
            ? _steamProblem ?? "You'll load into the host's kitchen. Paste the host's Steam ID (shown in their Host window):"
            : $"You'll load into the host's kitchen. Host's IP address (add :port if it isn't {_port.Value}):";

        // v0.13.1: the window is as tall as what it shows (the game's font wraps more than IMGUI's, and v0.13.1's
        // fixed heights cut off the Direct IP host window's buttons).
        private float MeasureHeight(float innerWidth)
        {
            const float gap = 8f;                         // GUILayout's spacing around each element.
            float rowHeight = CsmpSkin.Button.fixedHeight + gap;
            float Text(string text, GUIStyle style) => style.CalcHeight(new GUIContent(text ?? ""), innerWidth) + gap;

            float h = 0f;
            string title = _open == Window.Error ? _errorTitle ?? "Connection problem"
                : _open == Window.Join ? "Join a game"
                : WorldSync.HostInKitchen ? "Start hosting?" : "Load a save first";
            h += Text(title, _titleStyle);
            if (_open == Window.Error)
                h += Text(_errorText, _labelStyle);
            else if (_open == Window.Join)
            {
                h += rowHeight + 6f;                      // Tabs and the space under them.
                h += Text(JoinPromptText, _labelStyle);
                h += Math.Max(CsmpSkin.Field.fixedHeight, CsmpSkin.Button.fixedHeight) + gap;
                if (!string.IsNullOrEmpty(_error))
                    h += Text(_error, _labelStyle);
            }
            else if (!WorldSync.HostInKitchen)
                h += Text(LoadFirstText, _labelStyle);
            else
            {
                h += rowHeight + 6f;
                if (Steam && _steamProblem != null)
                    h += Text(_steamProblem, _labelStyle);
                else if (Steam)
                {
                    h += Text(SteamHostText, _labelStyle);
                    h += Math.Max(rowHeight, Text("0", _idStyle));
                    h += Text(SteamSendText, _labelStyle);
                }
                else
                {
                    h += Text(DirectHostText, _labelStyle);
                    if (_addresses.Count == 0)
                        h += Text("   (no network adapters found)", _labelStyle);
                    foreach (string address in _addresses)
                        h += Text("   " + address, _labelStyle);
                    h += Text(DirectInternetText, _labelStyle);
                }
            }
            h += 12f + rowHeight;                         // Space above the button row, and the row.
            return h + 36f + 12f;                         // The window's top and bottom margins, plus a little room.
        }

        private void DrawHost()
        {
            // Joining players load the host's world, so hosting starts from inside a kitchen.
            if (!WorldSync.HostInKitchen)
            {
                GUILayout.Label("Load a save first", _titleStyle);
                GUILayout.Label(LoadFirstText, _labelStyle);
                GUILayout.FlexibleSpace();
                GUILayout.BeginHorizontal();
                GUILayout.FlexibleSpace();
                // v0.13: from the main menu, open the game's own Load Game screen.
                if (CsmpMenu.CanOpenLoadGame && GUILayout.Button("Load game", _buttonStyle, GUILayout.Width(170f)))
                {
                    Close();
                    CsmpMenu.OpenLoadGame();
                    return;
                }
                if (GUILayout.Button("OK", _buttonStyle, GUILayout.Width(130f)))
                    Close();
                GUILayout.EndHorizontal();
                return;
            }
            GUILayout.Label("Start hosting?", _titleStyle);
            DrawTabs();
            bool canHost = true;
            if (Steam)
            {
                if (_steamProblem != null)
                {
                    GUILayout.Label(_steamProblem, _labelStyle);
                    canHost = false;
                }
                else
                {
                    GUILayout.Label(SteamHostText, _labelStyle);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("   " + _ownSteamId, _idStyle);
                    if (GUILayout.Button(Time.realtimeSinceStartup - _copiedAt < 2f ? "Copied" : "Copy Steam ID", _buttonStyle, GUILayout.Width(200f)))
                    {
                        GUIUtility.systemCopyBuffer = _ownSteamId.ToString();
                        _copiedAt = Time.realtimeSinceStartup;
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.Label(SteamSendText, _labelStyle);
                }
            }
            else
            {
                GUILayout.Label(DirectHostText, _labelStyle);
                if (_addresses.Count == 0)
                    GUILayout.Label("   (no network adapters found)", _labelStyle);
                foreach (string address in _addresses)
                    GUILayout.Label("   " + address, _labelStyle);
                GUILayout.Label(DirectInternetText, _labelStyle);
            }
            GUILayout.FlexibleSpace();
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            GUI.enabled = canHost;
            if (Steam && GUILayout.Button("Host and invite", _buttonStyle, GUILayout.Width(210f)))
                StartHosting(invite: true);
            if (GUILayout.Button("Host", _buttonStyle, GUILayout.Width(130f)))
                StartHosting();
            GUI.enabled = true;
            if (GUILayout.Button("Cancel", _buttonStyle, GUILayout.Width(130f)))
                Close();
            GUILayout.EndHorizontal();
        }

        private void DrawError()
        {
            GUILayout.Label(_errorTitle ?? "Connection problem", _titleStyle);
            GUILayout.Label(_errorText ?? "", _labelStyle);
            GUILayout.FlexibleSpace();
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            // Joining happens from the main menu, so Try again only shows there (and when it isn't hosting).
            if (_errorCanRetry && !_session.IsRunning && !GameManager.DuringGame
                && GUILayout.Button("Try again", _buttonStyle, GUILayout.Width(150f)))
            {
                _open = Window.Join;
                RefreshSteam();
                ResetJoinText();
            }
            if (GUILayout.Button("OK", _buttonStyle, GUILayout.Width(130f)))
                Close();
            GUILayout.EndHorizontal();
        }

        private void DrawJoin()
        {
            GUILayout.Label("Join a game", _titleStyle);
            DrawTabs();
            GUILayout.Label(JoinPromptText, _labelStyle);
            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("csmp_join_ip");
            _joinText = GUILayout.TextField(_joinText, 128, _fieldStyle);
            if (Steam && GUILayout.Button("Paste", _buttonStyle, GUILayout.Width(110f)))
            {
                _joinText = (GUIUtility.systemCopyBuffer ?? "").Trim();
                _error = null;
            }
            GUILayout.EndHorizontal();
            if (_focusField)
            {
                GUI.FocusControl("csmp_join_ip");
                _focusField = false;
            }
            if (!string.IsNullOrEmpty(_error))
                GUILayout.Label(_error, _labelStyle);
            GUILayout.FlexibleSpace();
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Connect", _buttonStyle, GUILayout.Width(140f)))
                TryJoin();
            if (GUILayout.Button("Cancel", _buttonStyle, GUILayout.Width(130f)))
                Close();
            GUILayout.EndHorizontal();
        }

        // Steam | Direct IP. The choice is saved (Connection in the config).
        private void DrawTabs()
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Toggle(Steam, "Steam", _tabStyle, GUILayout.Width(160f)) && !Steam)
                SwitchTo(TransportKind.Steam);
            if (GUILayout.Toggle(!Steam, "Direct IP", _tabStyle, GUILayout.Width(160f)) && Steam)
                SwitchTo(TransportKind.Direct);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(6f);
        }

        private void InitStyles()
        {
            // v0.13.1: Cooking Simulator style (gold buttons, dark panel, the game's font once it's known).
            CsmpSkin.Ensure();
            _windowStyle = CsmpSkin.Window;
            _labelStyle = CsmpSkin.Label;
            _fieldStyle = CsmpSkin.Field;
            _buttonStyle = CsmpSkin.Button;
            _idStyle = CsmpSkin.Big;
            _titleStyle = CsmpSkin.Title;
            _tabStyle = CsmpSkin.Tab;
        }
    }
}
