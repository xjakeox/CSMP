using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using Pizza;
using UnityEngine;
using WIUtils;
using Object = UnityEngine.Object;

namespace CookingSimMP
{
    // The Pizza DLC's shared game state (v0.14), all owned by the host:
    //  - Orders: only the host starts, rerolls and ends orders. A client's bell, reroll and serve go to the host as
    //    requests, and the host sends its order list (with times, history and prestige) to every client.
    //  - The oven's fuel: the host's value wins; firewood a client adds is added on the host too.
    //  - The pizza day clock (career): the host's time and phase; a client never moves to the next phase by itself and
    //    asks the host instead (like the TV skip in the base game).
    // Pizza items, bemars and baking are in PizzaSync.cs (ItemSync).
    internal sealed class PizzaGameSync
    {
        private const float OrdersCheckInterval = 0.5f;
        private const float OrdersResendInterval = 3f;
        private const float OvenInterval = 1f;
        private const float ClockInterval = 1f;
        private const float TimeAcceleration = 20f;   // PizzaTimeManager.TIME_ACCELERATION: game seconds per real second.

        private enum Request : byte
        {
            Bell = 1,
            Reroll = 2,
            Serve = 3,
            AddFuel = 4,
        }

        internal static PizzaGameSync Instance;

        private static bool _applying;   // Applying the host's state here: let the patched methods run.

        private readonly NetSession _session;
        private readonly ManualLogSource _log;
        private readonly Harmony _harmony = new Harmony(Plugin.PluginGuid + ".pizza");

        private float _ordersTimer, _ordersResendTimer, _ovenTimer, _clockTimer;
        private string _ordersSig;
        private float _ovenSent = -1f;
        private PizzaDayPhase _phaseSent;
        private bool _sendNow;

        private static readonly AccessTools.FieldRef<OrdersManager, List<PizzaOrder>> CurrentOrdersRef = Ref<OrdersManager, List<PizzaOrder>>("currentOrders");
        private static readonly AccessTools.FieldRef<OrdersManager, List<PizzaOrder>> HistoryRef = Ref<OrdersManager, List<PizzaOrder>>("ordersHistory");
        private static readonly AccessTools.FieldRef<OrdersManager, int> GlobalIdCounterRef = Ref<OrdersManager, int>("globalIdCounter");
        private static readonly AccessTools.FieldRef<OrdersManager, int> LastOrderDrawnRef = Ref<OrdersManager, int>("lastOrderDrawn");
        private static readonly FieldInfo OrderStartedField = AccessTools.Field(typeof(OrdersManager), "OrderStarted");
        private static readonly FieldInfo OrderEndedField = AccessTools.Field(typeof(OrdersManager), "OrderEnded");
        private static readonly AccessTools.FieldRef<PizzaOrderTimeManager, List<PizzaOrder>> TimedOrdersRef = Ref<PizzaOrderTimeManager, List<PizzaOrder>>("orders");
        private static readonly AccessTools.FieldRef<PizzaCheckoutWindow, PizzaPlate> CheckoutPlateRef = Ref<PizzaCheckoutWindow, PizzaPlate>("currentPizzaPlate");
        private static readonly AccessTools.FieldRef<PizzaCheckoutWindow, PizzaBase> CheckoutPizzaRef = Ref<PizzaCheckoutWindow, PizzaBase>("currentPizza");
        private static readonly AccessTools.FieldRef<PizzaCheckoutWindow, PizzaOrder> CheckoutOrderRef = Ref<PizzaCheckoutWindow, PizzaOrder>("currentPizzaOrder");
        private static readonly FieldInfo CheckedOutField = AccessTools.Field(typeof(PizzaCheckoutWindow), "PizzaCheckedOut");
        private static readonly AccessTools.FieldRef<PizzaTimeManager, float> ElapsedRef = Ref<PizzaTimeManager, float>("elapsedTimeSinceDayStart");
        private static readonly AccessTools.FieldRef<PizzaTimeManager, float> DayLengthRef = Ref<PizzaTimeManager, float>("pizzaDayTime");
        private static readonly MethodInfo SetDateTime = AccessTools.PropertySetter(typeof(DateTimeTimeManager), nameof(DateTimeTimeManager.CurrentDateTime));
        private static readonly MethodInfo UpdateEventsMethod = AccessTools.Method(typeof(TimeManager), "UpdateEvents", new[] { typeof(TimeSpan) });
        private static readonly AccessTools.FieldRef<MoveBetweenTransforms, bool> MoverMovingRef = Ref<MoveBetweenTransforms, bool>("isMoving");
        private static readonly AccessTools.FieldRef<MoveBetweenTransforms, int> MoverIndexRef = Ref<MoveBetweenTransforms, int>("currentPositionIndex");
        private static readonly MethodInfo MoverMoveTo = AccessTools.Method(typeof(MoveBetweenTransforms), "MoveToPosition", new[] { typeof(int) });
        private static bool _applyingMover;
        private bool _ordersSeen;   // v0.14.2: the client has had the host's orders once since joining.
        private readonly List<KeyValuePair<MoveBetweenTransforms, int>> _moverPending = new List<KeyValuePair<MoveBetweenTransforms, int>>();
        private float _moverWaited;

        private static readonly MethodInfo SetPhase = AccessTools.PropertySetter(typeof(PizzaDayFlowManager), nameof(PizzaDayFlowManager.Phase));

        private static AccessTools.FieldRef<T, F> Ref<T, F>(string name) where T : class
        {
            try
            {
                return AccessTools.FieldRefAccess<T, F>(name);
            }
            catch (Exception e)
            {
                Debug.LogError($"[CookingSimMP] [Pizza] Couldn't find {typeof(T).Name}.{name}: {e.Message}");
                return null;
            }
        }

        public PizzaGameSync(NetSession session, ManualLogSource log)
        {
            Instance = this;
            _session = session;
            _log = log;
            _session.MessageReceived += OnMessage;
            _session.PeerJoined += _ => _sendNow = true;
            _session.Stopped += Reset;
            _session.WorldReset += Reset;

            Patch(typeof(Bell), nameof(Bell.OnLeftClick), null, nameof(BellPrefix));
            Patch(typeof(OrdersManager), nameof(OrdersManager.RerollOrder), null, nameof(RerollPrefix));
            Patch(typeof(OrdersManager), nameof(OrdersManager.StartOrder),
                new[] { typeof(PizzaOrderTemplate), typeof(List<int>), typeof(List<int>), typeof(List<int>), typeof(bool) }, nameof(StartOrderPrefix));
            Patch(typeof(PizzaCheckoutWindow), "EndOrder", null, nameof(CheckoutEndOrderPrefix));
            Patch(typeof(PizzaOven), nameof(PizzaOven.AddFuel), null, null, nameof(AddFuelPostfix));
            Patch(typeof(PizzaTimeManager), nameof(PizzaTimeManager.UpdateDayTime), null, nameof(UpdateDayTimePrefix));
            Patch(typeof(PizzaDayFlowManager), nameof(PizzaDayFlowManager.NextPhase), null, nameof(NextPhasePrefix));
            Patch(typeof(MoveBetweenTransforms), "MoveToPosition", new[] { typeof(int) }, nameof(MoverPrefix), nameof(MoverPostfix));
            Patch(typeof(PizzaDoughMachine), nameof(PizzaDoughMachine.BeginProcessOfCreatingDough), null, nameof(DoughMachinePrefix), nameof(MixPostfix));
            Patch(typeof(PizzaDoughMachine), nameof(PizzaDoughMachine.BeginProcessOfCleaningMixerContainer), null, nameof(DoughMachinePrefix), nameof(CleanPostfix));
            Patch(typeof(VirtualDrawer), "LoadNextDrawerPreset", null, null, nameof(PresetPostfix));
            Patch(typeof(VirtualDrawer), "LoadPreviousDrawerPreset", null, null, nameof(PresetPostfix));
        }

        private void Patch(Type type, string method, Type[] args, string prefix, string postfix = null)
        {
            try
            {
                MethodInfo target = args == null ? AccessTools.Method(type, method) : AccessTools.Method(type, method, args);
                if (target == null)
                    throw new MissingMethodException(type.Name, method);
                _harmony.Patch(target,
                    prefix: prefix == null ? null : new HarmonyMethod(typeof(PizzaGameSync), prefix),
                    postfix: postfix == null ? null : new HarmonyMethod(typeof(PizzaGameSync), postfix));
            }
            catch (Exception e)
            {
                _log.LogError($"[Pizza] Patching {type.Name}.{method} failed; that part of the Pizza DLC isn't synced: {e}");
            }
        }

        private void Reset()
        {
            _ordersSeen = false;
            _ordersSig = null;
            _ovenSent = -1f;
            _sendNow = false;
        }

        private static PizzaService Service => Game.CurrentPizzaGameService;

        private static bool IsSandbox => Singleton<GameManager>.Me != null && Singleton<GameManager>.Me.GameState.HasFlag(GameState.Sandbox);

        private bool Active => _session.IsConnected && WorldSync.InKitchen && ItemSync.PizzaMode && Service != null;

        private bool ClientFollows => Active && !_session.IsHost;

        private bool ClockActive => Active && !IsSandbox && Service.PizzaTime != null && Service.PizzaDayFlow != null;

        // ---------- Host ----------

        public void Tick(float deltaTime)
        {
            RetryMovers(deltaTime);
            if (!Active || !_session.IsHost)
                return;
            bool now = _sendNow;
            _sendNow = false;

            _ordersTimer += deltaTime;
            _ordersResendTimer += deltaTime;
            if (now || _ordersTimer >= OrdersCheckInterval)
            {
                _ordersTimer = 0f;
                string sig = OrdersSignature();
                if (now || sig != _ordersSig || _ordersResendTimer >= OrdersResendInterval)
                {
                    _ordersSig = sig;
                    _ordersResendTimer = 0f;
                    SendOrders();
                }
            }

            _ovenTimer += deltaTime;
            if (now || _ovenTimer >= OvenInterval)
            {
                _ovenTimer = 0f;
                PizzaOven oven = Object.FindObjectOfType<PizzaOven>();
                if (oven != null && (now || Mathf.Abs(oven.CurrentFuel - _ovenSent) > 0.01f || _ovenSent < 0f))
                {
                    _ovenSent = oven.CurrentFuel;
                    _session.BeginMessage(MessageType.PizzaOven).Put(oven.CurrentFuel);
                    _session.SendToAll(DeliveryMethod.ReliableOrdered);
                }
            }

            if (ClockActive)
            {
                _clockTimer += deltaTime;
                PizzaDayPhase phase = Service.PizzaDayFlow.Phase;
                if (now || phase != _phaseSent || _clockTimer >= ClockInterval)
                {
                    _clockTimer = 0f;
                    _phaseSent = phase;
                    PizzaTimeManager time = Service.PizzaTime;
                    NetDataWriter w = _session.BeginMessage(MessageType.PizzaClock);
                    w.Put(ElapsedRef != null ? ElapsedRef(time) : 0f);
                    w.Put(time.CurrentDateTime.Ticks);
                    w.Put((byte)phase);
                    w.Put(Service.PizzaDayFlow.DuringNextDayCoroutine);
                    _session.SendToAll(DeliveryMethod.ReliableOrdered);
                }
            }
        }

        private string OrdersSignature()
        {
            OrdersManager om = Service.OrdersManager;
            if (om == null)
                return string.Empty;
            var parts = new List<string>();
            foreach (PizzaOrder o in om.CurrentOrders)
                parts.Add(o.GlobalId.ToString());
            int prestige = Service.PlayerStats != null ? Service.PlayerStats.Prestige : 0;
            return string.Join(",", parts) + "|" + om.OrdersHistory.Count + "|" + prestige;
        }

        private void SendOrders()
        {
            OrdersManager om = Service.OrdersManager;
            if (om == null)
                return;
            var save = (OrdersManager.OrdersManagerSave)new OrdersManager.OrdersManagerSave().Set(om);
            NetDataWriter w = _session.BeginMessage(MessageType.PizzaOrders);
            w.PutBytesWithLength(ItemSync.PackState(save));
            w.Put(Service.PlayerStats != null ? Service.PlayerStats.Prestige : 0);
            _session.SendToAll(DeliveryMethod.ReliableOrdered);
        }

        // ---------- Messages ----------

        private void OnMessage(int peerId, MessageType type, NetDataReader reader)
        {
            switch (type)
            {
                case MessageType.PizzaOrders:
                    if (ClientFollows)
                        ApplyOrders(reader);
                    break;
                case MessageType.PizzaOven:
                    if (ClientFollows)
                        ApplyOven(reader.GetFloat());
                    break;
                case MessageType.PizzaClock:
                    if (ClientFollows && ClockActive)
                        ApplyClock(reader);
                    break;
                case MessageType.MoverMove:
                    if (_session.IsConnected && WorldSync.InKitchen)
                        OnMoverMove(reader);
                    break;
                case MessageType.DoughMachine:
                    if (_session.IsConnected && WorldSync.InKitchen)
                        OnDoughMachine(reader);
                    break;
                case MessageType.DrawerPreset:
                    if (_session.IsConnected && WorldSync.InKitchen)
                        OnDrawerPreset(reader);
                    break;
                case MessageType.PizzaRequest:
                    if (_session.IsHost && Active)
                        OnRequest(peerId, reader);
                    break;
            }
        }

        private void ApplyOrders(NetDataReader reader)
        {
            byte[] data = reader.GetBytesWithLength();
            int prestige = reader.GetInt();
            OrdersManager om = Service.OrdersManager;
            if (om == null || CurrentOrdersRef == null)
                return;
            OrdersManager.OrdersManagerSave save;
            try
            {
                save = ItemSync.UnpackState<OrdersManager.OrdersManagerSave>(data);
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Couldn't read the host's orders: {e.Message}");
                return;
            }
            if (save == null)
                return;

            List<PizzaOrder> local = CurrentOrdersRef(om);
            var incoming = new Dictionary<int, PizzaOrder>();
            foreach (PizzaOrder o in save.currentOrders)
                incoming[o.GlobalId] = o;
            List<PizzaOrder> timed = TemporalSingleton<PizzaOrderTimeManager>.Me != null && TimedOrdersRef != null
                ? TimedOrdersRef(TemporalSingleton<PizzaOrderTimeManager>.Me) : null;

            _applying = true;
            try
            {
                int ended = 0, started = 0;
                // Ended on the host (served, failed or rerolled away).
                for (int i = local.Count - 1; i >= 0; i--)
                {
                    PizzaOrder o = local[i];
                    if (incoming.ContainsKey(o.GlobalId))
                        continue;
                    local.RemoveAt(i);
                    timed?.Remove(o);
                    Raise(OrderEndedField, om, o);
                    ended++;
                    _log.LogInfo($"[Pizza] Order {o.GlobalId} ended on the host.");
                }
                // Kept: the host's time is the true one. New: add it like StartOrder does.
                foreach (PizzaOrder o in save.currentOrders)
                {
                    PizzaOrder mine = local.Find(x => x.GlobalId == o.GlobalId);
                    if (mine != null)
                    {
                        mine.TimeFromStartInSeconds = o.TimeFromStartInSeconds;
                        continue;
                    }
                    local.Add(o);
                    Raise(OrderStartedField, om, o);
                    started++;
                    if (timed != null && !timed.Contains(o))
                        timed.Add(o);
                    _log.LogInfo($"[Pizza] Order {o.GlobalId} (recipe order {o.ID}) started on the host.");
                }
                // v0.14.2: pop up "new order" on the phone like StartOrder does on the host. Not for the orders already
                // there when we joined, and not for a reroll (StartOrder skips it then too; a reroll swaps one order
                // for another in the same update).
                if (started > 0 && ended == 0 && _ordersSeen)
                {
                    try
                    {
                        Game.KitchenServices.MobileNotifications.Notify<global::Pizza.GUI.PhoneUI.OrdersView>();
                    }
                    catch (Exception e)
                    {
                        _log.LogWarning($"[Pizza] Showing the new-order notification failed: {e.Message}");
                    }
                }
                _ordersSeen = true;
                if (HistoryRef != null && save.ordersHistory != null)
                    HistoryRef(om) = save.ordersHistory;
                if (GlobalIdCounterRef != null)
                    GlobalIdCounterRef(om) = save.globalIdCounter;
                if (LastOrderDrawnRef != null)
                    LastOrderDrawnRef(om) = save.lastOrderDrawn;

                PizzaPlayerStats stats = Service.PlayerStats;
                if (stats != null && stats.Prestige != prestige)
                    stats.AddPrestige(prestige - stats.Prestige);
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Applying the host's orders failed: {e}");
            }
            finally
            {
                _applying = false;
            }
        }

        private static void Raise(FieldInfo eventField, object owner, params object[] args)
        {
            if (eventField?.GetValue(owner) is Delegate handler)
                handler.DynamicInvoke(args);
        }

        private void ApplyOven(float fuel)
        {
            PizzaOven oven = Object.FindObjectOfType<PizzaOven>();
            if (oven == null || Mathf.Abs(oven.CurrentFuel - fuel) < 0.01f)
                return;
            _applying = true;
            try
            {
                oven.SetFuel(fuel);
            }
            finally
            {
                _applying = false;
            }
        }

        private void ApplyClock(NetDataReader reader)
        {
            float elapsed = reader.GetFloat();
            long ticks = reader.GetLong();
            var phase = (PizzaDayPhase)reader.GetByte();
            reader.GetBool();   // Host ending its day: CareerSync handles the next day.
            PizzaTimeManager time = Service.PizzaTime;
            PizzaDayFlowManager flow = Service.PizzaDayFlow;
            _applying = true;
            try
            {
                if (ElapsedRef != null)
                    ElapsedRef(time) = elapsed;
                SetDateTime?.Invoke(time, new object[] { new DateTime(ticks) });
                UpdateEventsMethod?.Invoke(time, new object[] { time.CurrentDateTime.TimeOfDay });
                if (flow.Phase != phase && SetPhase != null)
                {
                    SetPhase.Invoke(flow, new object[] { phase });
                    _log.LogInfo($"[Pizza] The host's day moved to {phase}.");
                }
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Applying the host's pizza clock failed: {e.Message}");
            }
            finally
            {
                _applying = false;
            }
        }

        // ---------- Sliding drawers (v0.14.1) ----------

        // MoveBetweenTransforms slides an object between fixed spots: the GN container (bemar) drawer that goes
        // through the wall between the prep table and the decoration stand. Each move is sent with the object's path.
        private static void MoverPrefix(MoveBetweenTransforms __instance, out bool __state)
        {
            __state = MoverMovingRef != null && MoverMovingRef(__instance);
        }

        private static void MoverPostfix(MoveBetweenTransforms __instance, int positionIndex, bool __state)
        {
            try
            {
                PizzaGameSync sync = Instance;
                if (_applyingMover || sync == null || MoverMovingRef == null || __state || !MoverMovingRef(__instance))
                    return;   // Not started by this call (already moving, or a bad index).
                if (!sync._session.IsConnected || !WorldSync.InKitchen)
                    return;
                NetDataWriter w = sync._session.BeginMessage(MessageType.MoverMove);
                w.Put(ItemSync.PathOf(__instance.transform));
                w.Put(positionIndex);
                sync._session.SendToAll(DeliveryMethod.ReliableOrdered);
                sync._log.LogInfo($"[Pizza] Moved {__instance.gameObject.name} to position {positionIndex}; told the other players.");
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] drawer patch error: " + e);
            }
        }

        private void OnMoverMove(NetDataReader reader)
        {
            string path = reader.GetString(1024);
            int index = reader.GetInt();
            Transform t = ItemSync.FindByPath(path);
            MoveBetweenTransforms mover = t != null ? t.GetComponent<MoveBetweenTransforms>() : null;
            if (mover == null)
            {
                _log.LogWarning($"[Pizza] Couldn't find the drawer the other player moved ({path}).");
                return;
            }
            _moverPending.RemoveAll(p => p.Key == mover);
            _moverPending.Add(new KeyValuePair<MoveBetweenTransforms, int>(mover, index));
            _moverWaited = 0f;
            RetryMovers(0f);
        }

        // A drawer still sliding here can't start another move, so wait for it.
        private void RetryMovers(float deltaTime)
        {
            if (_moverPending.Count == 0)
                return;
            _moverWaited += deltaTime;
            for (int i = _moverPending.Count - 1; i >= 0; i--)
            {
                MoveBetweenTransforms mover = _moverPending[i].Key;
                int index = _moverPending[i].Value;
                if (mover == null || _moverWaited > 5f)
                {
                    _moverPending.RemoveAt(i);
                    continue;
                }
                if (MoverMovingRef != null && MoverMovingRef(mover))
                    continue;
                _moverPending.RemoveAt(i);
                if (MoverIndexRef != null && MoverIndexRef(mover) == index)
                    continue;
                _applyingMover = true;
                try
                {
                    MoverMoveTo?.Invoke(mover, new object[] { index });
                }
                catch (Exception e)
                {
                    _log.LogWarning($"[Pizza] Moving {mover.gameObject.name} failed: {e.Message}");
                }
                finally
                {
                    _applyingMover = false;
                }
            }
        }

        // ---------- Dough mixer start and cleaning (v0.14.2) ----------

        // The mixer's start and clear buttons are click-only switches (their mode never changes), so the switch sync
        // doesn't send them. Send the machine action itself instead, only when it actually started here.
        private enum DoughAction : byte
        {
            Mix = 1,
            Clean = 2,
        }

        private static bool _applyingDough;

        private static void DoughMachinePrefix(PizzaDoughMachine __instance, out PizzaDoughMachineState __state)
        {
            __state = __instance.MachineState;
        }

        private static void MixPostfix(PizzaDoughMachine __instance, PizzaDoughMachineState __state) =>
            SendDoughAction(__instance, __state, PizzaDoughMachineState.Mixing, DoughAction.Mix);

        private static void CleanPostfix(PizzaDoughMachine __instance, PizzaDoughMachineState __state) =>
            SendDoughAction(__instance, __state, PizzaDoughMachineState.Cleaning, DoughAction.Clean);

        private static void SendDoughAction(PizzaDoughMachine machine, PizzaDoughMachineState before, PizzaDoughMachineState flag, DoughAction action)
        {
            try
            {
                PizzaGameSync sync = Instance;
                if (_applyingDough || sync == null || !sync._session.IsConnected || !WorldSync.InKitchen)
                    return;
                if (before.HasFlag(flag) || !machine.MachineState.HasFlag(flag))
                    return;   // Didn't start here (couldn't, or already running).
                NetDataWriter w = sync._session.BeginMessage(MessageType.DoughMachine);
                w.Put(ItemSync.PathOf(machine.transform));
                w.Put((byte)action);
                sync._session.SendToAll(DeliveryMethod.ReliableOrdered);
                sync._log.LogInfo($"[Pizza] Started the dough machine ({action}); told the other players.");
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] dough machine patch error: " + e);
            }
        }

        private void OnDoughMachine(NetDataReader reader)
        {
            string path = reader.GetString(1024);
            var action = (DoughAction)reader.GetByte();
            Transform t = ItemSync.FindByPath(path);
            PizzaDoughMachine machine = t != null ? t.GetComponent<PizzaDoughMachine>() : null;
            if (machine == null)
                machine = Object.FindObjectOfType<PizzaDoughMachine>();
            if (machine == null)
            {
                _log.LogWarning($"[Pizza] Couldn't find the dough machine the other player started ({path}).");
                return;
            }
            PizzaDoughMachineState flag = action == DoughAction.Mix ? PizzaDoughMachineState.Mixing : PizzaDoughMachineState.Cleaning;
            if (machine.MachineState.HasFlag(flag))
                return;   // Both pressed it; it's already running here. Only the host's dough counts either way.
            _applyingDough = true;
            try
            {
                if (action == DoughAction.Mix)
                {
                    machine.SetupDoughIngredients();
                    machine.BeginProcessOfCreatingDough();
                }
                else
                    machine.BeginProcessOfCleaningMixerContainer();
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Starting the dough machine ({action}) failed: {e.Message}");
            }
            finally
            {
                _applyingDough = false;
            }
            if (machine.MachineState.HasFlag(flag))
                _log.LogInfo($"[Pizza] The other player started the dough machine ({action}); started it here too.");
            else
                _log.LogWarning($"[Pizza] The other player started the dough machine ({action}), but it can't start here (state {machine.MachineState}); it may look different on this screen.");
        }

        // ---------- GN drawer presets, C/Z (v0.14.2) ----------

        private static readonly AccessTools.FieldRef<BemarsDrawer, VirtualDrawer> VirtualDrawerRef = Ref<BemarsDrawer, VirtualDrawer>("virtualDrawer");
        private static readonly MethodInfo NextPreset = AccessTools.Method(typeof(VirtualDrawer), "LoadNextDrawerPreset");
        private static readonly AccessTools.FieldRef<CS.GUI.GUIHoverWindow, global::Pizza.GUI.Hovers.BemarDrawerHover> DrawerHoverRef =
            Ref<CS.GUI.GUIHoverWindow, global::Pizza.GUI.Hovers.BemarDrawerHover>("pizzaBemarDrawerHover");
        private static bool _applyingPreset;

        // v0.14.3: when this copy last switched the GN drawer preset (by key or from the other player). PizzaSync
        // doesn't send the bemar moves that follow from it.
        internal static float LastPresetSwitch = -10f;

        private static void PresetPostfix(VirtualDrawer __instance)
        {
            LastPresetSwitch = Time.unscaledTime;
            try
            {
                PizzaGameSync sync = Instance;
                if (_applyingPreset || sync == null || !sync._session.IsConnected || !WorldSync.InKitchen)
                    return;
                NetDataWriter w = sync._session.BeginMessage(MessageType.DrawerPreset);
                w.Put(__instance.CurrentPresetID);
                sync._session.SendToAll(DeliveryMethod.ReliableOrdered);
                sync._log.LogInfo($"[Pizza] Switched the GN drawer to preset {__instance.CurrentPresetID}; told the other players.");
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] drawer preset patch error: " + e);
            }
        }

        private void OnDrawerPreset(NetDataReader reader)
        {
            int preset = reader.GetInt();
            BemarsDrawer drawer = Game.KitchenServices?.ObjectContainer?.GetObject<BemarsDrawer>() ?? Object.FindObjectOfType<BemarsDrawer>();
            VirtualDrawer virtualDrawer = drawer != null && VirtualDrawerRef != null ? VirtualDrawerRef(drawer) : null;
            if (virtualDrawer == null || NextPreset == null)
            {
                _log.LogWarning("[Pizza] Couldn't find the GN drawer to switch its preset.");
                return;
            }
            int count = virtualDrawer.DrawerPresets?.Count ?? 0;
            if (preset < 0 || preset >= count)
                return;
            // v0.14.3: each preset change pops up the drawer's hover window (BemarDrawerHover.UpdateHover), so a
            // switch made by the other player left it open here until this player hovered the drawer and left it.
            global::Pizza.GUI.Hovers.BemarDrawerHover hover = DrawerHoverRef != null && CS.GUI.GUIKitchen.Me != null && CS.GUI.GUIKitchen.Me.hoverWindow != null
                ? DrawerHoverRef(CS.GUI.GUIKitchen.Me.hoverWindow) : null;
            bool hoverWasShown = hover != null && hover.IsShown;
            _applyingPreset = true;
            try
            {
                // Step forward the way C/Z does until it matches; usually one step.
                for (int i = 0; i < count && virtualDrawer.CurrentPresetID != preset; i++)
                    NextPreset.Invoke(virtualDrawer, null);
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Switching the GN drawer preset failed: {e.Message}");
            }
            finally
            {
                _applyingPreset = false;
            }
            try
            {
                bool hoveringDrawer = Game.KitchenServices?.KitchenInput?.CurrentHovered is BemarsFrame;
                if (hover != null && !hoverWasShown && !hoveringDrawer && hover.IsShown)
                    hover.Hide();
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Closing the GN drawer's pop-up failed: {e.Message}");
            }
        }

        // ---------- Requests (host) ----------

        private void SendRequest(Request request, Action<NetDataWriter> write = null)
        {
            NetDataWriter w = _session.BeginMessage(MessageType.PizzaRequest);
            w.Put((byte)request);
            write?.Invoke(w);
            _session.SendToAll(DeliveryMethod.ReliableOrdered);
        }

        private void OnRequest(int peerId, NetDataReader reader)
        {
            var request = (Request)reader.GetByte();
            OrdersManager om = Service.OrdersManager;
            switch (request)
            {
                case Request.Bell:
                {
                    Bell bell = Object.FindObjectOfType<Bell>();
                    if (bell != null)
                    {
                        bell.OnLeftClick();
                        _log.LogInfo($"[Pizza] Peer {peerId} rang the order bell.");
                    }
                    break;
                }
                case Request.Reroll:
                {
                    int globalId = reader.GetInt();
                    PizzaOrder order = FindOrder(om, globalId);
                    if (order != null && om.RerollOrder(order, out PizzaOrder newOrder))
                        _log.LogInfo($"[Pizza] Peer {peerId} rerolled order {globalId} into {newOrder?.GlobalId}.");
                    else
                        _log.LogInfo($"[Pizza] Peer {peerId} asked to reroll order {globalId}; it couldn't be rerolled here.");
                    break;
                }
                case Request.Serve:
                {
                    int globalId = reader.GetInt();
                    int pizzaId = reader.GetInt();
                    PizzaOrder order = FindOrder(om, globalId);
                    PizzaBase pizza = null;
                    if (ItemSync.Instance != null && ItemSync.Instance.TryGetItem(pizzaId, out IMovable m))
                        pizza = m as PizzaBase;
                    if (order == null || om == null)
                    {
                        _log.LogWarning($"[Pizza] Peer {peerId} served order {globalId}, which isn't open here.");
                        break;
                    }
                    // The client's cash already came through MoneySync; the order, its score and prestige count here.
                    if (om.EndOrder(order, pizza))
                    {
                        Service.PlayerStats?.AddPrestige(Game.Configurations.Pizza.Constants.PizzaOrdersConstants.PrestigeForOrder);
                        PizzaCheckoutWindow window = Object.FindObjectOfType<PizzaCheckoutWindow>();
                        try
                        {
                            if (window != null)
                                Raise(CheckedOutField, window, order, pizza);
                        }
                        catch (Exception e)
                        {
                            _log.LogWarning($"[Pizza] Telling the game about the client's served pizza failed: {e.Message}");
                        }
                        _log.LogInfo($"[Pizza] Peer {peerId} served order {globalId} (pizza {pizzaId}{(pizza == null ? ", not found here" : string.Empty)}).");
                    }
                    break;
                }
                case Request.AddFuel:
                {
                    float count = reader.GetFloat();
                    PizzaOven oven = Object.FindObjectOfType<PizzaOven>();
                    if (oven != null)
                    {
                        _applying = true;
                        try
                        {
                            oven.AddFuel(count);
                        }
                        finally
                        {
                            _applying = false;
                        }
                        _sendNow = true;
                        _log.LogInfo($"[Pizza] Peer {peerId} added {count} fuel to the oven.");
                    }
                    break;
                }
            }
        }

        private static PizzaOrder FindOrder(OrdersManager om, int globalId)
        {
            if (om == null)
                return null;
            foreach (PizzaOrder o in om.CurrentOrders)
            {
                if (o.GlobalId == globalId)
                    return o;
            }
            return null;
        }

        // ---------- Harmony (client) ----------

        private static bool ClientIntercepts => !_applying && Instance != null && Instance.ClientFollows;

        // The bell starts a new order: the host rings its own bell.
        private static bool BellPrefix(Bell __instance)
        {
            try
            {
                if (!ClientIntercepts)
                    return true;
                Instance.SendRequest(Request.Bell);
                PauseSync.Instance?.Notify("Asked the host for a new order");
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] bell patch error: " + e);
            }
            return false;
        }

        private static bool RerollPrefix(PizzaOrder order, ref PizzaOrder newOrder, ref bool __result)
        {
            try
            {
                if (!ClientIntercepts)
                    return true;
                newOrder = null;
                __result = false;
                if (order != null)
                    Instance.SendRequest(Request.Reroll, w => w.Put(order.GlobalId));
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] reroll patch error: " + e);
            }
            return false;
        }

        // Only the host starts orders; they reach clients with its order list.
        private static bool StartOrderPrefix(ref PizzaOrder __result)
        {
            if (!ClientIntercepts)
                return true;
            __result = null;
            return false;
        }

        // A client served a pizza: the host ends the order too (the client's own EndOrder still runs here).
        private static void CheckoutEndOrderPrefix(PizzaCheckoutWindow __instance)
        {
            try
            {
                if (!ClientIntercepts || CheckoutOrderRef == null)
                    return;
                PizzaOrder order = CheckoutOrderRef(__instance);
                if (order == null)
                    return;
                PizzaBase pizza = CheckoutPizzaRef != null ? CheckoutPizzaRef(__instance) : null;
                int pizzaId = -1;
                if (pizza != null && ItemSync.Instance != null)
                    ItemSync.Instance.TryGetNetId(pizza, out pizzaId);
                Instance.SendRequest(Request.Serve, w =>
                {
                    w.Put(order.GlobalId);
                    w.Put(pizzaId);
                });
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] checkout patch error: " + e);
            }
        }

        // Firewood fed to the client's oven: add it to the host's oven too (burning calls AddFuel with less than 0).
        private static void AddFuelPostfix(float count)
        {
            try
            {
                if (count <= 0f || !ClientIntercepts)
                    return;
                Instance.SendRequest(Request.AddFuel, w => w.Put(count));
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] fuel patch error: " + e);
            }
        }

        // Client, career: the clock runs on between the host's messages but never ends the phase by itself.
        private static bool UpdateDayTimePrefix(PizzaTimeManager __instance, float timeInRealSecondsSinceLastCheck)
        {
            try
            {
                PizzaGameSync sync = Instance;
                if (_applying || sync == null || !sync.ClientFollows || !sync.ClockActive)
                    return true;
                PizzaDayPhase phase = Service.PizzaDayFlow.Phase;
                if (phase == PizzaDayPhase.FreeTime)
                    return false;
                if (ElapsedRef != null && DayLengthRef != null && phase == PizzaDayPhase.PizzaTime)
                    ElapsedRef(__instance) = Mathf.Min(ElapsedRef(__instance) + timeInRealSecondsSinceLastCheck, DayLengthRef(__instance) - 0.01f);
                SetDateTime?.Invoke(__instance, new object[] { __instance.CurrentDateTime.AddSeconds(timeInRealSecondsSinceLastCheck * TimeAcceleration) });
                UpdateEventsMethod?.Invoke(__instance, new object[] { __instance.CurrentDateTime.TimeOfDay });
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] clock patch error: " + e);
            }
            return false;
        }

        // Client: moving to the next phase (or ending the day) is the host's call.
        private static bool NextPhasePrefix()
        {
            try
            {
                if (!ClientIntercepts)
                    return true;
                ClockSync.Instance?.RequestSkip();
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] phase patch error: " + e);
            }
            return false;
        }
    }
}
