using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using CS.GUI;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CookingSimMP
{
    // v0.13: a CSMP button at the top centre of the screen, so nobody needs F10 or F11 (they still work).
    //
    //  - Main menu: CSMP > Host says to load a save first (with a Load game button); CSMP > Join opens the join window.
    //  - Host's pause menu: CSMP > Host this kitchen closes the pause menu (the game resumes), then opens the host
    //    window. While hosting: Invite friends (Steam) and Stop hosting.
    //  - Client: Esc frees the mouse and shows CSMP (clients can't open the game's pause menu). CSMP > Request pause
    //    asks the host to pause, as Esc did before; Disconnect leaves; Back to game (or Esc) closes it.
    //
    // The buttons are copies of one of the game's own menu buttons (the main menu's Load button, or a pause menu
    // button), with the game's scripts taken off, on a CSMP canvas drawn above the game's menus. If no button can be
    // copied, or GameStyleMenuButtons is off in the config, plain buttons are drawn in the same place instead.
    internal sealed class CsmpMenu
    {
        private enum Place { None, MainMenu, HostPause, ClientMenu }

        private const float TopMargin = 24f;
        private const float Gap = 8f;

        private static readonly AccessTools.FieldRef<GUIMainMenu, GameObject> MainButtonsRef = MenuField<GameObject>("mainButtons");
        private static readonly AccessTools.FieldRef<GUIMainMenu, Button> LoadButtonRef = MenuField<Button>("loadButton");
        private static readonly AccessTools.FieldRef<GUIMainMenu, Button> ContinueButtonRef = MenuField<Button>("continueButton");

        internal static CsmpMenu Instance { get; private set; }

        private readonly NetSession _session;
        private readonly ManualLogSource _log;
        private readonly ConfigEntry<bool> _gameStyle;
        private readonly InputLock _input = new InputLock();

        private Place _place;
        private bool _expanded;
        private bool _clientMenuOpen;
        private int _toggledFrame = -1;
        private float _openHostAt = -1f;

        private GUIMainMenu _mainMenu;
        private float _findTimer;

        // The CSMP canvas and the copied buttons on it.
        private GameObject _root;
        private CanvasScaler _scaler;
        private readonly List<GameObject> _buttons = new List<GameObject>();
        private readonly List<string> _labels = new List<string>();
        private string _builtKey;
        private readonly HashSet<Place> _plain = new HashSet<Place>();   // Places that use the plain fallback buttons.
        private readonly HashSet<string> _logged = new HashSet<string>();

        private GUIStyle _plainStyle;

        public CsmpMenu(NetSession session, ManualLogSource log, ConfigEntry<bool> gameStyle)
        {
            Instance = this;
            _session = session;
            _log = log;
            _gameStyle = gameStyle;
            _session.Stopped += () => _expanded = false;
            if (MainButtonsRef == null || LoadButtonRef == null)
                _log.LogWarning("[Menu] Couldn't find GUIMainMenu.mainButtons or loadButton; the main menu's CSMP button may not show, and Load game won't be offered.");
        }

        private static AccessTools.FieldRef<GUIMainMenu, T> MenuField<T>(string name)
        {
            try
            {
                return AccessTools.FieldRefAccess<GUIMainMenu, T>(name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ---------- State ----------

        public void Tick(float deltaTime)
        {
            if (_openHostAt >= 0f && Time.unscaledTime >= _openHostAt)
            {
                _openHostAt = -1f;
                if (WorldSync.HostInKitchen && !_session.IsRunning)
                    ConnectWindows.Instance?.OpenHost();
            }

            if (_clientMenuOpen && (!PauseSync.IsClient || !WorldSync.InKitchen || ConnectWindows.AnyOpen))
                CloseClientMenu();
            if (_clientMenuOpen)
            {
                InputLock.FreeCursor();
                if (Input.GetKeyDown(KeyCode.Escape))
                    ToggleClientMenu();
            }

            Place place = CurrentPlace(deltaTime);
            if (place != _place)
            {
                _place = place;
                _expanded = false;
            }

            try
            {
                SyncButtons();
            }
            catch (Exception e)
            {
                // Something about the copied buttons broke; use the plain ones here from now on.
                _plain.Add(_place);
                DestroyButtons();
                LogOnce("sync" + _place, $"[Menu] The CSMP button failed ({_place}); using a plain button instead: {e}");
            }
        }

        private Place CurrentPlace(float deltaTime)
        {
            if (ConnectWindows.AnyOpen || WorldSync.Loading)
                return Place.None;
            if (PauseSync.IsClient)
                return _clientMenuOpen ? Place.ClientMenu : Place.None;
            // Connecting to a host, or a client that lost its host and hasn't stopped yet.
            if (_session.IsRunning && !_session.IsHost)
                return Place.None;
            if (GameManager.DuringGame || Player.Me != null)
                return WorldSync.HostPauseMenuOpen() ? Place.HostPause : Place.None;
            if (!_session.IsRunning && MainMenuVisible(deltaTime))
                return Place.MainMenu;
            return Place.None;
        }

        private bool MainMenuVisible(float deltaTime)
        {
            if (_mainMenu == null)
            {
                _findTimer -= deltaTime;
                if (_findTimer > 0f)
                    return false;
                _findTimer = 0.5f;
                _mainMenu = Object.FindFirstObjectByType<GUIMainMenu>();
                if (_mainMenu == null)
                    return false;
            }
            if (!_mainMenu.isActiveAndEnabled)
                return false;
            // The main buttons hide while another menu page (game modes, settings, load) is showing.
            GameObject mainButtons = MainButtonsRef != null ? MainButtonsRef(_mainMenu) : null;
            return mainButtons == null || mainButtons.activeInHierarchy;
        }

        private List<KeyValuePair<string, Action>> Options()
        {
            var list = new List<KeyValuePair<string, Action>>();
            switch (_place)
            {
                case Place.MainMenu:
                    list.Add(Option("Host", OnMainMenuHost));
                    list.Add(Option("Join", OnMainMenuJoin));
                    break;
                case Place.HostPause:
                    if (!_session.IsRunning)
                        list.Add(Option("Host this kitchen", OnPauseHost));
                    else
                    {
                        if (_session.Kind == TransportKind.Steam)
                            list.Add(Option("Invite friends", OnInvite));
                        // v0.13.1: RESYNC and the more-orders switch moved here from their IMGUI buttons.
                        if (WorldSync.Instance != null && WorldSync.Instance.CanResync)
                            list.Add(Option("Resync players", OnResync));
                        if (OrderSync.Instance != null && OrderSync.Instance.ShowMoreOrdersButton)
                            list.Add(Option(OrderSync.Instance.MoreOrdersButtonLabel, OnToggleMoreOrders));
                        list.Add(Option("Stop hosting", OnStopHosting));
                    }
                    break;
                case Place.ClientMenu:
                    list.Add(Option("Request pause", OnRequestPause));
                    list.Add(Option("Disconnect", OnDisconnect));
                    list.Add(Option("Back to game", CloseClientMenu));
                    break;
            }
            return list;
        }

        private static KeyValuePair<string, Action> Option(string label, Action action) => new KeyValuePair<string, Action>(label, action);

        // ---------- Actions ----------

        private void OnHeader() => _expanded = !_expanded;

        private void OnMainMenuHost()
        {
            _expanded = false;
            // Not in a kitchen, so the host window says to load a save first, with a Load game button.
            ConnectWindows.Instance?.OpenHost();
        }

        private void OnMainMenuJoin()
        {
            _expanded = false;
            ConnectWindows.Instance?.OpenJoin();
        }

        // The game resumes first; the host window opens a moment later. A player joining then pauses the host the
        // usual way until they've loaded in.
        private void OnPauseHost()
        {
            _expanded = false;
            try
            {
                GUIKitchen.Me?.pauseMenu?.BackToGame();
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Menu] Closing the pause menu failed: {e.Message}");
            }
            _openHostAt = Time.unscaledTime + 0.3f;
        }

        private void OnInvite() => SteamInvites.Instance?.OpenInviteDialog();

        private void OnResync()
        {
            _expanded = false;
            WorldSync.Instance?.ResyncFromMenu();
        }

        // Stays open, so the host sees the label change.
        private void OnToggleMoreOrders() => OrderSync.Instance?.ToggleMoreOrders();

        private void OnStopHosting()
        {
            _expanded = false;
            _session.Stop();
            PauseSync.Instance?.Notify("Stopped hosting");
        }

        private void OnRequestPause()
        {
            CloseClientMenu();
            PauseSync.Instance?.OnClientPauseKey();
        }

        private void OnDisconnect()
        {
            CloseClientMenu();
            _session.Stop();
        }

        // Called from the pause key patch on a client (PausePatches.TryOpenPauseMenuPrefix), and on Esc while open.
        internal void ToggleClientMenu()
        {
            // The game's pause key and Esc can both arrive in one frame; act on the first only.
            if (Time.frameCount == _toggledFrame)
                return;
            _toggledFrame = Time.frameCount;
            if (_clientMenuOpen)
                CloseClientMenu();
            else if (!ConnectWindows.AnyOpen)
            {
                _clientMenuOpen = true;
                _expanded = false;
                _input.Hold();
            }
        }

        private void CloseClientMenu()
        {
            if (!_clientMenuOpen)
                return;
            _clientMenuOpen = false;
            _expanded = false;
            _toggledFrame = Time.frameCount;
            _input.Release();
        }

        // The main menu's Load button, for the host window's "Load game" (only while the main menu is up).
        private static Button LoadButton()
        {
            CsmpMenu menu = Instance;
            if (menu == null || menu._mainMenu == null || LoadButtonRef == null || GameManager.DuringGame)
                return null;
            Button load = LoadButtonRef(menu._mainMenu);
            return load != null && load.gameObject.activeInHierarchy && load.interactable ? load : null;
        }

        internal static bool CanOpenLoadGame => LoadButton() != null;

        internal static void OpenLoadGame()
        {
            try
            {
                LoadButton()?.onClick.Invoke();
            }
            catch (Exception e)
            {
                Instance?._log.LogWarning($"[Menu] Opening Load game failed: {e.Message}");
            }
        }

        // ---------- Game-style buttons ----------

        private bool UsePlain => !_gameStyle.Value || _plain.Contains(_place);

        private void SyncButtons()
        {
            if (_place == Place.None || UsePlain)
            {
                if (_root != null)
                    _root.SetActive(false);
                return;
            }
            List<KeyValuePair<string, Action>> options = Options();
            var labels = new List<string> { "CSMP" };
            if (_expanded)
                foreach (KeyValuePair<string, Action> option in options)
                    labels.Add(option.Key);
            string key = _place + "|" + string.Join("|", labels.ToArray());
            if (key != _builtKey || _root == null || _buttons.Exists(b => b == null))
            {
                if (!Build(labels, options))
                {
                    _plain.Add(_place);
                    DestroyButtons();
                    return;
                }
                _builtKey = key;
            }
            _root.SetActive(true);
            // A game script left on the copy (or its localisation) may put the menu's own text back; keep ours.
            for (int i = 0; i < _buttons.Count && i < _labels.Count; i++)
                SetLabel(_buttons[i], _labels[i], onlyIfDifferent: true);
        }

        private bool Build(List<string> labels, List<KeyValuePair<string, Action>> options)
        {
            DestroyButtons();
            Button template = FindTemplate();
            if (template == null)
            {
                LogOnce("template" + _place, $"[Menu] No game button to copy for the CSMP button ({_place}); using a plain button.");
                return false;
            }
            if (EventSystem.current == null)
            {
                LogOnce("events" + _place, $"[Menu] No EventSystem ({_place}); using a plain CSMP button.");
                return false;
            }
            EnsureCanvas();
            CopyScaler(template);
            // The popups use the same font as the game's menu buttons.
            CsmpSkin.OfferFont(template.GetComponentInChildren<TMP_Text>(true));

            var templateRect = (RectTransform)template.transform;
            Vector2 size = templateRect.rect.size;
            if (size.x < 20f || size.y < 10f)
                size = new Vector2(360f, 64f);
            for (int i = 0; i < labels.Count; i++)
            {
                Action action = i == 0 ? (Action)OnHeader : options[i - 1].Value;
                GameObject button = CopyButton(template, labels[i], action);
                if (button == null)
                    return false;
                var rect = (RectTransform)button.transform;
                rect.anchorMin = new Vector2(0.5f, 1f);
                rect.anchorMax = new Vector2(0.5f, 1f);
                rect.pivot = new Vector2(0.5f, 1f);
                rect.sizeDelta = size;
                rect.localScale = Vector3.one;
                rect.localRotation = Quaternion.identity;
                rect.anchoredPosition = new Vector2(0f, -TopMargin - i * (size.y + Gap));
                button.SetActive(true);
                _buttons.Add(button);
                _labels.Add(labels[i]);
            }
            LogOnce("built" + _place, $"[Menu] CSMP button ready ({_place}, copied from '{template.name}').");
            return true;
        }

        private Button FindTemplate()
        {
            if (_place == Place.MainMenu)
            {
                if (_mainMenu == null)
                    return null;
                Button load = LoadButtonRef != null ? LoadButtonRef(_mainMenu) : null;
                if (load != null && load.gameObject.activeInHierarchy)
                    return load;
                Button cont = ContinueButtonRef != null ? ContinueButtonRef(_mainMenu) : null;
                if (cont != null && cont.gameObject.activeInHierarchy)
                    return cont;
                GameObject mainButtons = MainButtonsRef != null ? MainButtonsRef(_mainMenu) : null;
                if (mainButtons == null)
                    return null;
                foreach (Button button in mainButtons.GetComponentsInChildren<Button>(false))
                    return button;
                return null;
            }
            // The pause menu exists (hidden) on clients too, so its buttons are the template in the kitchen.
            GUIPauseMenu pause = GUIKitchen.Me != null ? GUIKitchen.Me.pauseMenu : null;
            if (pause == null)
                return null;
            Button first = null;
            foreach (GUIPauseMenuButton menuButton in pause.GetComponentsInChildren<GUIPauseMenuButton>(true))
            {
                Button button = menuButton.GetComponent<Button>();
                if (button == null)
                    continue;
                if (menuButton.MenuButtonType == GUIPauseMenuButtonType.Continue)
                    return button;
                if (first == null)
                    first = button;
            }
            return first;
        }

        private void EnsureCanvas()
        {
            if (_root != null)
                return;
            _root = new GameObject("CSMP Menu");
            Object.DontDestroyOnLoad(_root);
            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32000;
            _scaler = _root.AddComponent<CanvasScaler>();
            _root.AddComponent<GraphicRaycaster>();
        }

        // Same scaling as the menu the template came from, so the copy is the same size on screen.
        private void CopyScaler(Button template)
        {
            CanvasScaler source = null;
            for (Transform t = template.transform; t != null; t = t.parent)
            {
                CanvasScaler scaler = t.GetComponent<CanvasScaler>();
                if (scaler != null)
                    source = scaler;   // Keep going: the outermost one does the scaling.
            }
            if (source == null)
            {
                _scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                _scaler.referenceResolution = new Vector2(1920f, 1080f);
                _scaler.matchWidthOrHeight = 0.5f;
                return;
            }
            _scaler.uiScaleMode = source.uiScaleMode;
            _scaler.referenceResolution = source.referenceResolution;
            _scaler.screenMatchMode = source.screenMatchMode;
            _scaler.matchWidthOrHeight = source.matchWidthOrHeight;
            _scaler.scaleFactor = source.scaleFactor;
            _scaler.referencePixelsPerUnit = source.referencePixelsPerUnit;
        }

        private GameObject CopyButton(Button template, string label, Action action)
        {
            GameObject copy = Object.Instantiate(template.gameObject, _root.transform, false);
            copy.name = "CSMP " + label;
            copy.SetActive(false);
            StripGameScripts(copy);

            if (!SetLabel(copy, label, onlyIfDifferent: false))
            {
                Object.Destroy(copy);
                LogOnce("label" + _place, $"[Menu] The copied button '{template.name}' has no text to change; using a plain button.");
                return null;
            }
            Button button = copy.GetComponent<Button>();
            if (button == null)
            {
                button = copy.AddComponent<Button>();
                button.targetGraphic = copy.GetComponent<Graphic>();
            }
            button.onClick = new Button.ButtonClickedEvent();
            button.onClick.AddListener(() => Click(label, action));
            button.interactable = true;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            foreach (CanvasGroup group in copy.GetComponentsInChildren<CanvasGroup>(true))
            {
                group.alpha = 1f;
                group.interactable = true;
                group.blocksRaycasts = true;
            }
            return copy;
        }

        private void Click(string label, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                _log.LogError($"[Menu] '{label}' failed: {e}");
            }
            // Don't leave the clicked button selected (it would stay highlighted).
            if (EventSystem.current != null)
                EventSystem.current.SetSelectedGameObject(null);
        }

        // Unity and TextMesh Pro components stay (image, text, layout, the button itself); the game's own scripts
        // (localisation, sounds, menu logic, tweens) go, so the copy only does what CSMP tells it.
        private static bool IsUnityPart(Component c)
        {
            if (c is Transform)
                return true;
            string assembly = c.GetType().Assembly.GetName().Name;
            return assembly.StartsWith("UnityEngine", StringComparison.Ordinal) || assembly == "Unity.TextMeshPro";
        }

        private static void StripGameScripts(GameObject copy)
        {
            // Twice: a game script another game script requires can only go once that one has.
            // Graphics (the text, above all) are handled below, so they keep their look.
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (Component c in copy.GetComponentsInChildren<Component>(true))
                {
                    if (c != null && !IsUnityPart(c) && !(c is Selectable) && !(c is Graphic))
                        Object.DestroyImmediate(c);
                }
            }
            // v0.13.1: the game's button text is its own localised TextMesh Pro class (AutoLocalizedTextMeshProUGUI),
            // which v0.13 stripped, leaving no text. It becomes a plain TextMeshProUGUI with the same font and look,
            // so the localisation can't put the game's word back.
            foreach (Graphic graphic in copy.GetComponentsInChildren<Graphic>(true))
            {
                if (graphic == null || IsUnityPart(graphic))
                    continue;
                if (graphic is TMP_Text tmp)
                    ReplaceTmp(tmp);
                else if (graphic is Text text)
                    ReplaceText(text);
                else
                    Object.DestroyImmediate(graphic);
            }
            // A game button class (built on Unity's Button) becomes a plain Button with the same look.
            foreach (Selectable selectable in copy.GetComponentsInChildren<Selectable>(true))
            {
                if (selectable == null || IsUnityPart(selectable))
                    continue;
                GameObject host = selectable.gameObject;
                Selectable.Transition transition = selectable.transition;
                ColorBlock colors = selectable.colors;
                SpriteState sprites = selectable.spriteState;
                AnimationTriggers triggers = selectable.animationTriggers;
                Graphic target = selectable.targetGraphic;
                Object.DestroyImmediate(selectable);
                if (host.GetComponent<Selectable>() != null)
                    continue;
                Button button = host.AddComponent<Button>();
                button.transition = transition;
                button.colors = colors;
                button.spriteState = sprites;
                button.animationTriggers = triggers;
                button.targetGraphic = target;
            }
            // An animator only matters for an animated button; otherwise it may replay the menu's own animation.
            foreach (Animator animator in copy.GetComponentsInChildren<Animator>(true))
            {
                Selectable selectable = animator.GetComponent<Selectable>();
                if (selectable == null || selectable.transition != Selectable.Transition.Animation)
                    Object.DestroyImmediate(animator);
            }
        }

        private static void ReplaceTmp(TMP_Text old)
        {
            GameObject host = old.gameObject;
            TMP_FontAsset font = old.font;
            Material material = old.fontSharedMaterial;
            float size = old.fontSize;
            bool autoSize = old.enableAutoSizing;
            float sizeMin = old.fontSizeMin;
            float sizeMax = old.fontSizeMax;
            Color color = old.color;
            var alignment = old.alignment;
            var style = old.fontStyle;
            float spacing = old.characterSpacing;
            var wrapping = old.textWrappingMode;
            var overflow = old.overflowMode;
            Vector4 margin = old.margin;
            bool raycast = old.raycastTarget;
            bool rich = old.richText;
            Object.DestroyImmediate(old);
            var text = host.AddComponent<TextMeshProUGUI>();
            if (text == null)
                return;
            text.font = font;
            if (material != null)
                text.fontSharedMaterial = material;
            text.fontSize = size;
            text.enableAutoSizing = autoSize;
            text.fontSizeMin = sizeMin;
            text.fontSizeMax = sizeMax;
            text.color = color;
            text.alignment = alignment;
            text.fontStyle = style;
            text.characterSpacing = spacing;
            text.textWrappingMode = wrapping;
            text.overflowMode = overflow;
            text.margin = margin;
            text.raycastTarget = raycast;
            text.richText = rich;
        }

        private static void ReplaceText(Text old)
        {
            GameObject host = old.gameObject;
            Font font = old.font;
            int size = old.fontSize;
            FontStyle style = old.fontStyle;
            Color color = old.color;
            TextAnchor alignment = old.alignment;
            bool bestFit = old.resizeTextForBestFit;
            int bestMin = old.resizeTextMinSize;
            int bestMax = old.resizeTextMaxSize;
            HorizontalWrapMode horizontal = old.horizontalOverflow;
            VerticalWrapMode vertical = old.verticalOverflow;
            float lineSpacing = old.lineSpacing;
            Material material = old.material;
            bool raycast = old.raycastTarget;
            Object.DestroyImmediate(old);
            var text = host.AddComponent<Text>();
            if (text == null)
                return;
            text.font = font;
            text.fontSize = size;
            text.fontStyle = style;
            text.color = color;
            text.alignment = alignment;
            text.resizeTextForBestFit = bestFit;
            text.resizeTextMinSize = bestMin;
            text.resizeTextMaxSize = bestMax;
            text.horizontalOverflow = horizontal;
            text.verticalOverflow = vertical;
            text.lineSpacing = lineSpacing;
            text.material = material;
            text.raycastTarget = raycast;
        }

        private static bool SetLabel(GameObject copy, string label, bool onlyIfDifferent)
        {
            if (copy == null)
                return false;
            bool any = false;
            foreach (TMP_Text text in copy.GetComponentsInChildren<TMP_Text>(true))
            {
                if (!onlyIfDifferent || text.text != label)
                {
                    text.text = label;
                    FitToButton(text);
                }
                any = true;
            }
            foreach (Text text in copy.GetComponentsInChildren<Text>(true))
            {
                if (!onlyIfDifferent || text.text != label)
                {
                    text.text = label;
                    FitToButton(text);
                }
                any = true;
            }
            return any;
        }

        // v0.13.4: a long label ("More orders: ON (1.5x)") shrinks to fit the button instead of running off its
        // edges. The game's own size stays the largest, so short labels look the same as before.
        private static void FitToButton(TMP_Text text)
        {
            try
            {
                float largest = text.enableAutoSizing ? Mathf.Max(text.fontSizeMax, text.fontSize) : text.fontSize;
                if (largest <= 0f)
                    return;
                text.textWrappingMode = TextWrappingModes.NoWrap;
                text.fontSizeMax = largest;
                text.fontSizeMin = Mathf.Max(8f, largest * 0.4f);
                text.enableAutoSizing = true;
                text.ForceMeshUpdate();
            }
            catch (Exception)
            {
                // Keep the label as it is.
            }
        }

        private static void FitToButton(Text text)
        {
            try
            {
                int largest = text.resizeTextForBestFit ? Mathf.Max(text.resizeTextMaxSize, text.fontSize) : text.fontSize;
                if (largest <= 0)
                    return;
                text.horizontalOverflow = HorizontalWrapMode.Wrap;
                text.verticalOverflow = VerticalWrapMode.Truncate;
                text.resizeTextMaxSize = largest;
                text.resizeTextMinSize = Mathf.Max(8, Mathf.RoundToInt(largest * 0.4f));
                text.resizeTextForBestFit = true;
            }
            catch (Exception)
            {
                // Keep the label as it is.
            }
        }

        // The plain fallback's labels shrink the same way.
        private GUIStyle FittedPlain(string label, float width)
        {
            var content = new GUIContent(label);
            if (_plainStyle.CalcSize(content).x <= width)
                return _plainStyle;
            var style = new GUIStyle(_plainStyle);
            while (style.fontSize > 10 && style.CalcSize(content).x > width)
                style.fontSize -= 1;
            return style;
        }

        private void DestroyButtons()
        {
            foreach (GameObject button in _buttons)
            {
                if (button != null)
                    Object.Destroy(button);
            }
            _buttons.Clear();
            _labels.Clear();
            _builtKey = null;
        }

        private void LogOnce(string key, string text)
        {
            if (_logged.Add(key))
                _log.LogInfo(text);
        }

        // ---------- Plain fallback ----------

        public void OnGUI()
        {
            if (_place == Place.None || !UsePlain)
                return;
            // v0.13.1: Cooking Simulator style (gold, dark brown text) instead of IMGUI's grey.
            CsmpSkin.Ensure();
            if (_plainStyle == null || _plainStyle.normal.background != CsmpSkin.Button.normal.background || _plainStyle.font != CsmpSkin.Button.font)
                _plainStyle = new GUIStyle(CsmpSkin.Button) { fontSize = 24, fixedHeight = 0f };
            const float width = 300f;
            const float height = 50f;
            float x = Screen.width / 2f - width / 2f;
            float y = TopMargin;
            if (GUI.Button(new Rect(x, y, width, height), "CSMP", _plainStyle))
                OnHeader();
            if (!_expanded)
                return;
            foreach (KeyValuePair<string, Action> option in Options())
            {
                y += height + Gap;
                if (GUI.Button(new Rect(x, y, width, height), option.Key, FittedPlain(option.Key, width)))
                    Click(option.Key, option.Value);
            }
        }
    }
}
