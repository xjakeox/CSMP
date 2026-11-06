using System;
using System.Collections.Generic;
using BepInEx.Logging;
using CS.GUI.ScreenUI;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace CookingSimMP
{
    // v0.13: the host decorates the kitchen on the computer, and every client sees the same kitchen.
    //
    //  - Walls, floor, ceiling and beams: the host sends what's installed (DecorationState) as soon as a change is in,
    //    and each client installs the same decoration with the game's own Install (same fade).
    //  - Events tab (special decorations, e.g. Halloween or None): an event can bring its own items, so the host
    //    resyncs (every client reloads the host's world) once the host leaves the computer.
    //  - Every client also gets the host's decorations when it's in the kitchen (ClientReady), which puts right
    //    anything its own load changed (an event the game added to its copy on load, for example).
    //  - Only the host decorates: a client's Buy and Install buttons say "Only the host can change the kitchen".
    internal sealed class DecorationSync
    {
        private const float CheckInterval = 0.5f;
        private const float ApplyTimeout = 15f;

        internal static DecorationSync Instance;

        private readonly NetSession _session;
        private readonly ManualLogSource _log;
        private readonly Harmony _harmony = new Harmony(Plugin.PluginGuid + ".decorations");

        // Host.
        private Dictionary<KitchenDecoration.DecorationType, int> _sent;   // What clients last got, or null.
        private float _checkTimer;
        private bool _resyncPending;

        // Client.
        private static bool _applying;     // Installing the host's decoration; let Install through.
        private bool _chainRunning;
        private float _chainStarted;
        private List<KeyValuePair<KitchenDecoration.DecorationType, int>> _queuedState;

        public DecorationSync(NetSession session, ManualLogSource log)
        {
            Instance = this;
            _session = session;
            _log = log;
            _session.MessageReceived += OnMessage;
            _session.Stopped += OnStopped;

            Patch(typeof(ScreenGUIDecoration), nameof(ScreenGUIDecoration.BuyAction), Type.EmptyTypes, nameof(DecorationPatches.ClientButtonPrefix));
            Patch(typeof(ScreenGUIDecoration), nameof(ScreenGUIDecoration.InstallDecorationAction), Type.EmptyTypes, nameof(DecorationPatches.ClientButtonPrefix));
            Patch(typeof(KitchenSceneDecoration), nameof(KitchenSceneDecoration.Install), new[] { typeof(int), typeof(Action) }, nameof(DecorationPatches.InstallPrefix));
            Patch(typeof(KitchenSpecialDecorationManager), nameof(KitchenSpecialDecorationManager.Install), new[] { typeof(int), typeof(Action) }, nameof(DecorationPatches.InstallPrefix));
        }

        private void Patch(Type type, string method, Type[] args, string prefix)
        {
            try
            {
                var original = AccessTools.Method(type, method, args);
                if (original == null)
                {
                    _log.LogError($"[Decor] Couldn't find {type.Name}.{method}; that part of decoration syncing is off.");
                    return;
                }
                _harmony.Patch(original, prefix: new HarmonyMethod(typeof(DecorationPatches), prefix));
            }
            catch (Exception e)
            {
                _log.LogError($"[Decor] Patching {type.Name}.{method} failed; that part of decoration syncing is off: {e}");
            }
        }

        internal static bool Applying => _applying;

        private void OnStopped()
        {
            _sent = null;
            _resyncPending = false;
            _chainRunning = false;
            _queuedState = null;
        }

        // ---------- Host ----------

        public void Tick(float deltaTime)
        {
            if (_chainRunning && Time.unscaledTime - _chainStarted > ApplyTimeout)
                FinishChain();

            if (!_session.IsRunning || !_session.IsHost || !WorldSync.InKitchen || KitchenSceneSetter.Me == null)
            {
                // A new kitchen starts a new baseline; anything decorated before hosting is in the save already.
                _sent = null;
                _resyncPending = false;
                return;
            }
            _checkTimer -= deltaTime;
            if (_checkTimer > 0f)
                return;
            _checkTimer = CheckInterval;

            Dictionary<KitchenDecoration.DecorationType, int> now = Current();
            if (_sent == null)
            {
                _sent = now;
                return;
            }
            bool special = false;
            bool other = false;
            foreach (KeyValuePair<KitchenDecoration.DecorationType, int> entry in now)
            {
                if (_sent.TryGetValue(entry.Key, out int was) && was == entry.Value)
                    continue;
                _log.LogInfo($"[Decor] The host installed {entry.Key} decoration {entry.Value}.");
                if (entry.Key == KitchenDecoration.DecorationType.Special)
                    special = true;
                else
                    other = true;
            }
            _sent = now;

            if (!_session.IsConnected)
            {
                _resyncPending = false;
                return;
            }
            if (other)
                SendState(-1, now);
            if (special && !_resyncPending)
            {
                _resyncPending = true;
                PauseSync.Instance?.Notify("Kitchen event changed. The other players will reload your world when you leave the computer.", 6f);
            }
            if (_resyncPending && !ComputerOpen() && WorldSync.Instance != null && WorldSync.Instance.ResyncNow())
            {
                _resyncPending = false;
                _log.LogInfo("[Decor] The kitchen event changed; resyncing so every player has the same event and its items.");
            }
        }

        private static bool ComputerOpen() => ScreenGUI.Me != null && ScreenGUI.Me.IsActive;

        // Installed decoration ID by slot (wall 0-2, floor, ceiling, beams, special/event).
        private static Dictionary<KitchenDecoration.DecorationType, int> Current()
        {
            var now = new Dictionary<KitchenDecoration.DecorationType, int>();
            foreach (KitchenDecoration decoration in KitchenSceneSetter.Me.KitchenDecoration)
            {
                if (decoration == null || now.ContainsKey(decoration.type))
                    continue;
                try
                {
                    now[decoration.type] = decoration.CurrentID;
                }
                catch (Exception)
                {
                    // Not set up yet (no levels); try again next check.
                }
            }
            return now;
        }

        private void SendState(int toPeer, Dictionary<KitchenDecoration.DecorationType, int> state)
        {
            NetDataWriter writer = _session.BeginMessage(MessageType.DecorationState);
            writer.Put((byte)state.Count);
            foreach (KeyValuePair<KitchenDecoration.DecorationType, int> entry in state)
            {
                writer.Put((byte)entry.Key);
                writer.Put(entry.Value);
            }
            if (toPeer < 0)
                _session.SendToAll(DeliveryMethod.ReliableOrdered);
            else
                _session.SendTo(toPeer, DeliveryMethod.ReliableOrdered);
        }

        // ---------- Messages ----------

        private void OnMessage(int peerId, MessageType type, NetDataReader reader)
        {
            switch (type)
            {
                // A client is in the kitchen (the same message asks ItemSync for the item table; nothing is read here).
                case MessageType.ClientReady:
                    if (_session.IsHost && WorldSync.InKitchen && KitchenSceneSetter.Me != null)
                        SendState(peerId, Current());
                    break;
                case MessageType.DecorationState:
                    if (_session.IsHost)
                        break;
                    int count = reader.GetByte();
                    var state = new List<KeyValuePair<KitchenDecoration.DecorationType, int>>(count);
                    for (int i = 0; i < count; i++)
                    {
                        var slot = (KitchenDecoration.DecorationType)reader.GetByte();
                        state.Add(new KeyValuePair<KitchenDecoration.DecorationType, int>(slot, reader.GetInt()));
                    }
                    Apply(state);
                    break;
            }
        }

        // ---------- Client ----------

        private void Apply(List<KeyValuePair<KitchenDecoration.DecorationType, int>> state)
        {
            if (!WorldSync.InKitchen || KitchenSceneSetter.Me == null)
                return;
            // One install at a time: each one fades and redraws the whole kitchen.
            if (_chainRunning)
            {
                _queuedState = state;
                return;
            }
            var todo = new Queue<KeyValuePair<KitchenDecoration, int>>();
            foreach (KeyValuePair<KitchenDecoration.DecorationType, int> entry in state)
            {
                KitchenDecoration decoration = Find(entry.Key);
                if (decoration == null)
                {
                    _log.LogWarning($"[Decor] This kitchen has no {entry.Key} decoration slot; the host can press RESYNC.");
                    continue;
                }
                int current;
                try
                {
                    current = decoration.CurrentID;
                }
                catch (Exception)
                {
                    current = int.MinValue;
                }
                if (current == entry.Value)
                    continue;
                if (!decoration.GetIDs().Contains(entry.Value))
                {
                    _log.LogWarning($"[Decor] The host's {entry.Key} decoration {entry.Value} isn't in this copy's list; the host can press RESYNC.");
                    continue;
                }
                todo.Enqueue(new KeyValuePair<KitchenDecoration, int>(decoration, entry.Value));
            }
            if (todo.Count == 0)
                return;
            _chainRunning = true;
            _chainStarted = Time.unscaledTime;
            InstallNext(todo);
        }

        private static KitchenDecoration Find(KitchenDecoration.DecorationType slot)
        {
            foreach (KitchenDecoration decoration in KitchenSceneSetter.Me.KitchenDecoration)
            {
                if (decoration != null && decoration.type == slot)
                    return decoration;
            }
            return null;
        }

        private void InstallNext(Queue<KeyValuePair<KitchenDecoration, int>> todo)
        {
            if (!_chainRunning)
                return;   // Timed out or disconnected meanwhile.
            while (todo.Count > 0)
            {
                KeyValuePair<KitchenDecoration, int> next = todo.Dequeue();
                if (next.Key == null)
                    continue;
                _log.LogInfo($"[Decor] Installing the host's {next.Key.type} decoration {next.Value}.");
                _applying = true;
                try
                {
                    next.Key.Install(next.Value, () => InstallNext(todo));
                    return;
                }
                catch (Exception e)
                {
                    _log.LogError($"[Decor] Installing {next.Key.type} decoration {next.Value} failed: {e}");
                }
                finally
                {
                    _applying = false;
                }
            }
            FinishChain();
        }

        private void FinishChain()
        {
            _chainRunning = false;
            List<KeyValuePair<KitchenDecoration.DecorationType, int>> queued = _queuedState;
            _queuedState = null;
            if (queued != null)
                Apply(queued);
        }
    }

    // Harmony entry points. Each never lets an exception reach the game.
    internal static class DecorationPatches
    {
        // A client's Buy and Install buttons on the computer's decoration screen do nothing but say why.
        public static bool ClientButtonPrefix()
        {
            try
            {
                if (!PauseSync.IsClient)
                    return true;
                PauseSync.Instance?.Notify("Only the host can change the kitchen");
                return false;
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Decor] patch error: " + e);
                return true;
            }
        }

        // On a client, only the host's decorations get installed (anything else would put the copies out of step).
        public static bool InstallPrefix()
        {
            try
            {
                return !PauseSync.IsClient || DecorationSync.Applying;
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Decor] patch error: " + e);
                return true;
            }
        }
    }
}
