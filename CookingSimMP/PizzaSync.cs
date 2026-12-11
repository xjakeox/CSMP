using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using Pizza;
using Pizza.Decoration;
using Pizza.Saves;
using UnityEngine;
using WIUtils;
using Object = UnityEngine.Object;

namespace CookingSimMP
{
    // Pizza DLC items (v0.14): dough balls and pizzas, and the bemars (ingredient trays) on the decoration stands.
    //
    // The game makes dough and pizzas on the fly (the dough machine, splitting a dough ball, rolling a pizza), not by
    // buying, so ItemSync's purchase path never sees them. Here:
    //  - New dough and pizzas get an ID and are sent with the game's own save of them (PizzaSave / PizzaDoughSave,
    //    with the pizza's height map), and the other copy builds the same item from it.
    //  - A dough ball or pizza that disappears (rolled into a pizza, merged, burnt up, served) is removed on the other
    //    copy too.
    //  - Where each one sits (a peel, the oven, a decoration spot, a plate, a table, a hand, loose) is checked ten
    //    times a second and sent when it changes, because peels and the oven move pizzas without the player's hand.
    //  - After decorating, the whole pizza (sauce, cheese, toppings, height map) is sent again and the other copy
    //    rebuilds its pizza from it.
    //  - The host sends how baked each pizza is; bemar contents are sent by whoever changed them.
    internal sealed partial class ItemSync
    {
        private const float PlaceInterval = 0.1f;     // How often pizza positions are checked.
        private const float HeatInterval = 0.5f;      // Host: how often baking progress is sent.
        private const float BemarInterval = 0.25f;    // How often bemar contents are checked.
        private const float StateDeferLimit = 30f;    // A rebuild waiting for the item to be put down gives up after this.
        private const int MaxPizzaMessage = 450 * 1024; // Under Steam's 512 KB limit; bigger ones drop the height map.

        private enum PlaceKind : byte
        {
            Loose = 0,
            Hand = 1,
            Scene = 2,   // A spawn point in the kitchen (oven spot, decoration spot, table), found by ID or by path.
            OnItem = 3,  // A spawn point on another item (a peel, a plate), found by that item's ID.
        }

        private sealed class PlaceState
        {
            public SpawnPoint Owner;     // Last owner sent or applied.
            public SpawnPoint Seen;      // Owner at the last check.
            public int SeenFor;          // Checks in a row it has been Seen.
            public bool Force;           // Send at the next check even if unchanged (a new item).
            // v0.14.3: physics last sent from here (kinematic, colliders on). Null when the last placement came
            // from the other player, so only the copy that placed it sends later physics changes.
            public bool? SentKinematic;
            public string SentColliders;   // v0.14.4: ColliderSignature (each collider's on/off and layer).
            public int PhysicsChangedFor;
        }

        private sealed class PendingState
        {
            public byte[] Json;
            public byte[] Binary;
            public List<KeyValuePair<int, byte[][]>> Masks;
            public float Waited;
        }

        private readonly List<IMovable> _pizzaCreated = new List<IMovable>();
        private readonly HashSet<IMovable> _pizzaSuppressed = new HashSet<IMovable>();
        private readonly Dictionary<int, PlaceState> _placeOf = new Dictionary<int, PlaceState>();
        private readonly Dictionary<int, PendingState> _pendingState = new Dictionary<int, PendingState>();
        private readonly Dictionary<int, float> _heatSent = new Dictionary<int, float>();
        private readonly Dictionary<int, string> _bemarSig = new Dictionary<int, string>();
        private readonly List<int> _pizzaScratch = new List<int>();
        private readonly HashSet<PizzaBase> _stateDirty = new HashSet<PizzaBase>();
        private float _placeTimer, _heatTimer, _bemarTimer;
        private bool _applyingPizza;
        private readonly List<KeyValuePair<int, IMovable>> _looseToTrack = new List<KeyValuePair<int, IMovable>>();
        private readonly List<PendingPaint> _pendingPaint = new List<PendingPaint>();
        private static int _inLooseSphere;
        private PizzaDecorationFlowManager _subscribedFlow;
        private PizzaDoughMachine _subscribedMachine;

        private static readonly AccessTools.FieldRef<PizzaHeatTakerComponent, float> TakenHeatRef =
            SafeFieldRef<PizzaHeatTakerComponent, float>("takenHeat");
        private static readonly AccessTools.FieldRef<PizzaHeatTakerComponent, bool> HeatAdjustedRef =
            SafeFieldRef<PizzaHeatTakerComponent, bool>("takenHeatByMarginAdjusted");
        private static readonly MethodInfo SauceLoadComplete = AccessTools.Method(typeof(PizzaSauceComponentSave), "OnLoadSceneComplete");
        private static readonly MethodInfo UpdateHeatMaterial = AccessTools.Method(typeof(PizzaHeatTakerComponent), "UpdateMaterial");

        internal static bool PizzaMode =>
            Singleton<GameManager>.Me != null && Singleton<GameManager>.Me.GameState.HasFlag(GameState.Pizza);

        private static bool IsPizzaItem(IMovable m) => m is PizzaBase || m is PizzaDough;

        // v0.14.3: GN containers (bemars) also get their spot synced, so a container put into or taken out of the
        // cutting machine is attached or let go on both screens (the machine only cuts into an attached one).
        // Ones hidden in another GN drawer preset are skipped.
        private static bool IsPlacedItem(IMovable m) =>
            IsPizzaItem(m) || (m is BemarBase bemar && bemar != null && bemar.gameObject.activeInHierarchy);

        // ---------- Patches ----------

        private void PatchPizza()
        {
            PatchPizzaMethod(typeof(PizzaGenerator), nameof(PizzaGenerator.GenerateDough),
                new[] { typeof(Dictionary<int, float>), typeof(int), typeof(bool), typeof(bool) }, null, nameof(PizzaCreatedPostfix));
            PatchPizzaMethod(typeof(PizzaGenerator), nameof(PizzaGenerator.GenerateRawPizza),
                new[] { typeof(PizzaDough) }, null, nameof(PizzaCreatedPostfix));
            PatchPizzaMethod(typeof(PizzaCheckoutWindow), nameof(PizzaCheckoutWindow.DestroyContainerWithParts),
                new[] { typeof(Container) }, nameof(CheckoutDestroyPrefix), null);
            // v0.14.1: flour and other loose products poured from a bag (each "sphere" is a new ProductPart).
            PatchPizzaMethod(typeof(VirtualLooseProductTransporter), nameof(VirtualLooseProductTransporter.CreateSphere),
                null, nameof(LooseSpherePrefix), nameof(LooseSpherePostfix));
            PatchPizzaMethod(typeof(ActionsManager), nameof(ActionsManager.Throw),
                new[] { typeof(IMovable), typeof(Vector3), typeof(bool), typeof(float), typeof(bool) }, nameof(LooseThrowPrefix), null);
            // v0.14.1: the dough machine empties its mixer (mixing done, or the clear switch).
            PatchPizzaMethod(typeof(PizzaDoughMachineMixerContainer), nameof(PizzaDoughMachineMixerContainer.Clear),
                Type.EmptyTypes, nameof(MixerClearPrefix), null);
        }

        private void PatchPizzaMethod(Type type, string method, Type[] args, string prefix, string postfix)
        {
            try
            {
                MethodInfo target = args == null ? AccessTools.DeclaredMethod(type, method) : AccessTools.Method(type, method, args);
                if (target == null)
                    throw new MissingMethodException(type.Name, method);
                _harmony.Patch(target,
                    prefix: prefix == null ? null : new HarmonyMethod(typeof(ItemSync), prefix),
                    postfix: postfix == null ? null : new HarmonyMethod(typeof(ItemSync), postfix));
            }
            catch (Exception e)
            {
                _log.LogError($"[Pizza] Patching {type.Name}.{method} failed; that part of the Pizza DLC isn't synced: {e}");
            }
        }

        // GenerateDough / GenerateRawPizza: a new dough ball or pizza. It gets its ID at the next tick, once the game
        // has put it where it goes.
        private static void PizzaCreatedPostfix(object __result)
        {
            try
            {
                ItemSync sync = Instance;
                if (sync == null || sync._applyingPizza || !(__result is IMovable m))
                    return;
                if (sync._session.IsConnected && sync._registryScene != null)
                    sync._pizzaCreated.Add(m);
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] create patch error: " + e);
            }
        }

        // The checkout window destroys the served plate and pizza itself (no ActionsManager.Remove): tell the others.
        private static void CheckoutDestroyPrefix(Container c)
        {
            try
            {
                ItemSync sync = Instance;
                if (sync == null || c == null || !sync._session.IsConnected || sync._registryScene == null)
                    return;
                var gone = new List<IMovable>(c.MovablesRecursive) { c };
                foreach (IMovable m in gone)
                {
                    if (IsAlive(m) && sync._netIdOf.TryGetValue(m, out int netId))
                        sync.SendRemoved(netId, "served at the pizza window");
                }
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] checkout patch error: " + e);
            }
        }

        private void ResetPizza()
        {
            _pizzaCreated.Clear();
            _pizzaSuppressed.Clear();
            _placeOf.Clear();
            _remoteTouched.Clear();
            _pendingState.Clear();
            _heatSent.Clear();
            _bemarSig.Clear();
            _stateDirty.Clear();
            _looseToTrack.Clear();
            _pendingPaint.Clear();
        }

        // ---------- Tick (from ItemSync.Tick, before the lifecycle scan) ----------

        private void TickPizza(float deltaTime)
        {
            if (!_session.IsConnected || _registryScene == null || !PizzaMode)
            {
                _pizzaCreated.Clear();
                return;
            }
            AnnounceCreatedPizzas();
            TrackLooseParts();
            SendDeadPizzas();
            SendDirtyStates();

            _placeTimer += deltaTime;
            if (_placeTimer >= PlaceInterval)
            {
                _placeTimer = 0f;
                SubscribePizzaEvents();
                CheckPlacements();
            }
            _heatTimer += deltaTime;
            if (_session.IsHost && _heatTimer >= HeatInterval)
            {
                _heatTimer = 0f;
                SendHeat();
            }
            _bemarTimer += deltaTime;
            if (_bemarTimer >= BemarInterval)
            {
                _bemarTimer = 0f;
                CheckBemars();
            }
            RetryPendingStates(deltaTime);
            ApplyPendingPaint(deltaTime);
        }

        private void SubscribePizzaEvents()
        {
            if (_subscribedFlow == null)
            {
                PizzaDecorationFlowManager flow = Object.FindObjectOfType<PizzaDecorationFlowManager>();
                if (flow != null)
                {
                    _subscribedFlow = flow;
                    flow.DecorationEnded += OnDecorationEnded;
                    flow.DecorationSpotExit += OnDecorationSpotExit;
                }
            }
            if (_subscribedMachine == null)
            {
                PizzaDoughMachine machine = Object.FindObjectOfType<PizzaDoughMachine>();
                if (machine != null)
                {
                    _subscribedMachine = machine;
                    machine.DoughMade += OnDoughMade;
                }
            }
        }

        // Both copies run the dough machine (its switches are synced), so only the host's dough counts. The client's
        // copy of each ball comes from the host.
        private void OnDoughMade(PizzaDough dough)
        {
            try
            {
                if (dough == null || _session.IsHost || !_session.IsConnected || _registryScene == null)
                    return;
                _pizzaSuppressed.Add(dough);
                _pizzaCreated.Remove(dough);
                Object.Destroy(dough.gameObject);
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Dropping the dough machine's local dough failed: {e.Message}");
            }
        }

        private void OnDecorationEnded(PizzaBase pizza)
        {
            if (pizza != null)
                _stateDirty.Add(pizza);
        }

        private void OnDecorationSpotExit(PizzaDecorationSpot spot)
        {
            if (spot != null && spot.CurrentPizza != null)
                _stateDirty.Add(spot.CurrentPizza);
        }

        // ---------- New items ----------

        private void AnnounceCreatedPizzas()
        {
            if (_pizzaCreated.Count == 0)
                return;
            var created = new List<IMovable>(_pizzaCreated);
            _pizzaCreated.Clear();
            foreach (IMovable m in created)
            {
                if (!IsAlive(m) || _netIdOf.ContainsKey(m) || _pizzaSuppressed.Contains(m))
                    continue;
                int netId = NewLocalId();
                Bind(netId, m);
                if (!SendPizzaState(netId, m, isNew: true))
                    continue;
                _placeOf[netId] = new PlaceState { Force = true };
                _log.LogInfo($"[Pizza] Made {Describe(netId, m)}; sent it to the other player.");
                // Split off straight into the hand: start sending its pose like any picked-up item.
                if (Player.Me != null && m.OwnerSpawnPoint != null && m.OwnerSpawnPoint.InHand
                    && ReferenceEquals(m.OwnerSpawnPoint, Player.Me.HandSpawnPoint))
                    TakeAuthority(netId, m).InHand = true;
            }
        }

        private bool SendPizzaState(int netId, IMovable m, bool isNew)
        {
            byte[] json, binary;
            try
            {
                MovableSave save = m is PizzaBase pizza ? pizza.SaveMovable() : ((PizzaDough)m).SaveMovable();
                json = Pack(save);
                binary = save.BinaryData(out _, out byte[] data) ? data : null;
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Couldn't save {Describe(netId, m)} to send it: {e.Message}");
                return false;
            }
            if (binary != null && json.Length + binary.Length > MaxPizzaMessage)
            {
                _log.LogWarning($"[Pizza] {Describe(netId, m)} is too big to send whole ({binary.Length} bytes of height map); sending it without the height map.");
                binary = null;
            }
            Transform t = m.gameObject.transform;
            NetDataWriter w = _session.BeginMessage(MessageType.PizzaItemState);
            w.Put(netId);
            w.Put(isNew);
            PutVector(w, t.position);
            PutQuaternion(w, t.rotation);
            // v0.14.6: PutBytesWithLength stores a 16-bit length and silently cut anything over 64 KB, which is
            // why the sauce never arrived whole. PutBlob uses a full int length.
            PutBlob(w, json);
            PutBlob(w, binary);
            // v0.14.1: the sauce (and any stain) painted on the pizza lives in its PaintData masks, not in PizzaSave.
            List<KeyValuePair<int, byte[][]>> masks = m is PizzaBase ? EncodePaintMasks(m, MaxPizzaMessage - json.Length - (binary?.Length ?? 0)) : null;
            w.Put(masks?.Count ?? 0);
            if (masks != null)
            {
                foreach (KeyValuePair<int, byte[][]> mask in masks)
                {
                    w.Put(mask.Key);
                    PutBlob(w, mask.Value[0]);
                    PutBlob(w, mask.Value[1]);
                }
            }
            _session.SendToAll(DeliveryMethod.ReliableOrdered);
            return true;
        }

        private void OnPizzaItemState(NetDataReader reader)
        {
            int netId = reader.GetInt();
            bool isNew = reader.GetBool();
            Vector3 position = GetVector(reader);
            Quaternion rotation = GetQuaternion(reader);
            byte[] json = GetBlob(reader);
            byte[] binary = GetBlob(reader);
            var masks = new List<KeyValuePair<int, byte[][]>>();
            int maskCount = reader.AvailableBytes >= 4 ? reader.GetInt() : 0;
            for (int i = 0; i < maskCount; i++)
            {
                int index = reader.GetInt();
                byte[] mask = GetBlob(reader);
                byte[] normal = GetBlob(reader);
                masks.Add(new KeyValuePair<int, byte[][]>(index, new[] { mask, normal }));
            }
            if (_registryScene == null || Player.Me == null)
                return;

            if (isNew || !TryGetItem(netId, out IMovable old))
            {
                if (TryGetItem(netId, out _) || _goneHere.Contains(netId))
                    return;
                IMovable copy = BuildFromSave(json, binary, position, rotation);
                if (copy == null)
                    return;
                Bind(netId, copy);
                QueuePaint(copy, masks);
                _placeOf[netId] = new PlaceState { Owner = copy.OwnerSpawnPoint, Seen = copy.OwnerSpawnPoint };
                _log.LogInfo($"[Pizza] Other player made {Describe(netId, copy)}; built a copy here.");
                return;
            }
            if (!(old is PizzaBase))
                return;
            _pendingState[netId] = new PendingState { Json = json, Binary = binary, Masks = masks };
            TryApplyState(netId);
        }

        private IMovable BuildFromSave(byte[] json, byte[] binary, Vector3 position, Quaternion rotation)
        {
            try
            {
                MovableSave save = Unpack<MovableSave>(json);
                if (save == null)
                    return null;
                save.spawnPointId = -1;
                save.position = position;
                save.rotation = rotation;
                if (save is PizzaSave pizzaSave)
                {
                    pizzaSave.IsAttachedToPizzaPeel = false;
                    if (binary != null && binary.Length > 0)
                        pizzaSave.DeserializeBinary(new Dictionary<int, byte[]> { { pizzaSave.movableId, binary } });
                }
                IMovable built;
                _applyingPizza = true;
                try
                {
                    built = save.AfterLoadMovable();
                    if (save is PizzaSave loaded)
                    {
                        loaded.HandleAfterLoadAll();
                        // v0.14.1: the sauce component sets its look up on the next scene load (OnLoadSceneComplete),
                        // which never comes for a pizza built during play. Run it now; it also unhooks itself.
                        foreach (PizzaComponentSave component in loaded.savedComponents)
                        {
                            if (component is PizzaSauceComponentSave sauce && SauceLoadComplete != null)
                                SauceLoadComplete.Invoke(sauce, null);
                        }
                    }
                }
                finally
                {
                    _applyingPizza = false;
                }
                if (!IsAlive(built))
                    return null;
                built.GlobalId = save.movableId;
                built.gameObject.transform.SetPositionAndRotation(position, rotation);
                return built;
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Couldn't build the other player's dough or pizza here: {e}");
                return null;
            }
        }

        // ---------- Pizza rebuilt after decorating ----------

        private void SendDirtyStates()
        {
            if (_stateDirty.Count == 0)
                return;
            foreach (PizzaBase pizza in _stateDirty)
            {
                if (pizza != null && _netIdOf.TryGetValue(pizza, out int netId))
                {
                    SendPizzaState(netId, pizza, isNew: false);
                    _log.LogInfo($"[Pizza] Sent the decorated {Describe(netId, pizza)}.");
                }
            }
            _stateDirty.Clear();
        }

        private void RetryPendingStates(float deltaTime)
        {
            if (_pendingState.Count == 0)
                return;
            _pizzaScratch.Clear();
            _pizzaScratch.AddRange(_pendingState.Keys);
            foreach (int netId in _pizzaScratch)
            {
                if (!_pendingState.TryGetValue(netId, out PendingState pending))
                    continue;
                pending.Waited += deltaTime;
                if (pending.Waited > StateDeferLimit)
                {
                    _pendingState.Remove(netId);
                    _log.LogWarning($"[Pizza] Gave up updating pizza {netId}: it stayed in use here.");
                    continue;
                }
                TryApplyState(netId);
            }
        }

        // Replace this copy's pizza with the one the other player sent, unless someone is using it right now.
        private void TryApplyState(int netId)
        {
            if (!_pendingState.TryGetValue(netId, out PendingState pending))
                return;
            if (!TryGetItem(netId, out IMovable m) || !(m is PizzaBase old))
            {
                _pendingState.Remove(netId);
                return;
            }
            if (PizzaBusyHere(netId, old))
                return;
            _pendingState.Remove(netId);

            SpawnPoint owner = old.OwnerSpawnPoint;
            PizzaPeel peel = PeelOf(owner);
            Transform t = old.gameObject.transform;
            Vector3 position = t.position;
            Quaternion rotation = t.rotation;
            bool kinematic = old.PhysicsController != null && old.PhysicsController.MoveRigidbody != null && old.PhysicsController.MoveRigidbody.isKinematic;
            bool colliders = CollidersOn(old);
            int layer = LayerOf(old);
            int[] colliderStates = ColliderStates(old);
            // v0.14.6: the other copy sent no sauce (it never got it, or couldn't read it back), but this one has it.
            // Rebuilding without it wiped the sauce here too, e.g. after the client opened and closed the editor.
            List<KeyValuePair<int, byte[][]>> keptSauce = null;
            if (pending.Masks == null || pending.Masks.Count == 0)
            {
                keptSauce = EncodePaintMasks(old, MaxPizzaMessage);
                if (keptSauce.Count == 0)
                    keptSauce = null;
            }

            IMovable built = BuildFromSave(pending.Json, pending.Binary, position, rotation);
            if (!(built is PizzaBase pizza))
            {
                if (IsAlive(built))
                    Object.Destroy(built.gameObject);
                return;
            }
            _applyingPizza = true;
            try
            {
                Unplace(old);
                _netIdOf.Remove(old);
                _localTracks.Remove(netId);
                Object.Destroy(old.gameObject);
                Bind(netId, pizza);
                if (peel != null)
                    peel.AttachPizzaToPeel(pizza);
                else if (owner != null)
                    owner.RegisterMovable(pizza, copy: false, pay: false, playSound: false);
                pizza.gameObject.transform.SetPositionAndRotation(position, rotation);
                SetPhysics(pizza, kinematic, colliders, layer, colliderStates);
            }
            finally
            {
                _applyingPizza = false;
            }
            if (_placeOf.TryGetValue(netId, out PlaceState place))
            {
                place.Owner = pizza.OwnerSpawnPoint;
                place.Seen = pizza.OwnerSpawnPoint;
            }
            QueuePaint(pizza, keptSauce ?? pending.Masks);
            _log.LogInfo($"[Pizza] Other player decorated pizza {netId}; rebuilt it here{(keptSauce != null ? $" (their copy had no sauce; kept the {keptSauce.Count} sauce layer(s) already on it here)" : string.Empty)}.");
        }

        private bool PizzaBusyHere(int netId, PizzaBase pizza)
        {
            if (_remoteHeld.ContainsKey(netId))
                return true;
            if (_localTracks.TryGetValue(netId, out LocalTrack track) && track.InHand)
                return true;
            SpawnPoint owner = pizza.OwnerSpawnPoint;
            if (owner != null && owner.InHand)
                return true;
            PizzaPeel peel = PeelOf(owner);
            if (peel != null && Player.Me != null && ReferenceEquals(Player.Me.ActiveMovable, peel))
                return true;
            if (peel != null && _netIdOf.TryGetValue(peel, out int peelId) && _remoteHeld.ContainsKey(peelId))
                return true;
            if (owner is PizzaDecorationSpot && _subscribedFlow != null && _subscribedFlow.IsRunning)
                return true;
            return false;
        }

        // ---------- Removed ----------

        // Dough rolled into a pizza, dough balls merged or split, a pizza burnt up in the oven: the game destroys them
        // directly. Runs every frame in pizza mode, before ItemLifecycle's scan would quietly forget them.
        private void SendDeadPizzas()
        {
            _pizzaScratch.Clear();
            foreach (KeyValuePair<int, IMovable> pair in _byNetId)
            {
                if (IsPizzaItem(pair.Value) && !IsAlive(pair.Value))
                    _pizzaScratch.Add(pair.Key);
            }
            foreach (int netId in _pizzaScratch)
            {
                _placeOf.Remove(netId);
                _heatSent.Remove(netId);
                _pendingState.Remove(netId);
                if (_remoteHeld.TryGetValue(netId, out RemoteHeldItem held))
                {
                    ReleaseRemoteHeld(held, snap: false);
                    _remoteHeld.Remove(netId);
                }
                _removedHere.Remove(netId);
                SendRemoved(netId, "used up (dough or pizza)");
            }
        }

        // ---------- Where each one sits ----------

        private void CheckPlacements()
        {
            foreach (KeyValuePair<int, IMovable> pair in _byNetId)
            {
                IMovable m = pair.Value;
                if (!IsAlive(m) || !IsPlacedItem(m))
                    continue;
                if (!_placeOf.TryGetValue(pair.Key, out PlaceState place))
                {
                    // Already here when the item table was made.
                    _placeOf[pair.Key] = new PlaceState { Owner = m.OwnerSpawnPoint, Seen = m.OwnerSpawnPoint };
                    continue;
                }
                SpawnPoint now = m.OwnerSpawnPoint;
                if (!ReferenceEquals(now, place.Seen))
                {
                    place.Seen = now;
                    place.SeenFor = 0;
                    continue;
                }
                place.SeenFor++;
                if (place.SeenFor >= 1 && !place.Force && ReferenceEquals(now, place.Owner))
                {
                    CheckPhysicsChange(pair.Key, m, place);
                    continue;
                }
                // Wait until it has stayed put for a check, so the in-between steps of a move aren't sent.
                if (place.SeenFor < 1 || (!place.Force && ReferenceEquals(now, place.Owner)))
                    continue;
                if (_remoteHeld.ContainsKey(pair.Key))
                    continue;
                // v0.14.3: a GN drawer preset switch moves bemars in and out of the drawer on both copies by itself.
                if (m is BemarBase && Time.unscaledTime - PizzaGameSync.LastPresetSwitch < 1.5f
                    && (now is DrawerSpawnPoint || place.Owner is DrawerSpawnPoint))
                {
                    place.Owner = now;
                    continue;
                }
                // v0.14.2: the other player just moved or placed it, and nothing here is moving it: this change is
                // the game settling their move on this copy. Sending it back made both copies chase each other
                // (split dough froze in mid-air, "... is holding that" on both screens).
                if (!place.Force && TouchedRemotelyRecently(pair.Key) && !MovingHere(pair.Key))
                {
                    place.Owner = now;
                    continue;
                }
                SpawnPoint previous = place.Owner;
                bool localCause = place.Force || MovedByLocalPlayer(previous, m);
                place.Owner = now;
                place.Force = false;
                SendPlacement(pair.Key, m, localCause);
            }
        }

        // v0.14.2: when the other player last moved, placed or let go of an item here.
        private readonly Dictionary<int, float> _remoteTouched = new Dictionary<int, float>();
        private const float RemoteSettleWindow = 2f;

        internal void NoteRemoteTouch(int netId) => _remoteTouched[netId] = Time.unscaledTime;

        private bool TouchedRemotelyRecently(int netId) =>
            _remoteTouched.TryGetValue(netId, out float at) && Time.unscaledTime - at < RemoteSettleWindow;

        private bool MovingHere(int netId) =>
            _localTracks.TryGetValue(netId, out LocalTrack track) && (track.InHand || track.Sending);

        // The item's last holder (a peel, a tray) is one this player is carrying or just let go of.
        private bool MovedByLocalPlayer(SpawnPoint previous, IMovable m)
        {
            if (previous == null)
                return false;
            if (previous.InHand)
                return true;
            IMovable holder = HolderOf(previous, m);
            return holder != null && _netIdOf.TryGetValue(holder, out int holderId) && MovingHere(holderId);
        }

        // v0.14.3: the game turns a put-down item's colliders and physics back on a moment after it lands, often after
        // its placement was sent. The other copy kept the colliders off, so the dough fell through the counter there
        // and was held in mid-air. Resend the placement when its physics settle differently.
        private void CheckPhysicsChange(int netId, IMovable m, PlaceState place)
        {
            if (!place.SentKinematic.HasValue || _remoteHeld.ContainsKey(netId) || MovingHereInHand(netId))
            {
                place.PhysicsChangedFor = 0;
                return;
            }
            Rigidbody body = MainBodyOf(m);
            bool kinematic = body != null && body.isKinematic;
            string colliders = ColliderSignature(m);
            if (kinematic == place.SentKinematic.Value && colliders == place.SentColliders)
            {
                place.PhysicsChangedFor = 0;
                return;
            }
            if (++place.PhysicsChangedFor < 2)
                return;   // Wait for it to hold for two checks.
            place.PhysicsChangedFor = 0;
            SendPlacement(netId, m, localCause: false);
        }

        private bool MovingHereInHand(int netId) =>
            _localTracks.TryGetValue(netId, out LocalTrack track) && track.InHand;

        private void SendPlacement(int netId, IMovable m, bool localCause = true)
        {
            SpawnPoint owner = m.OwnerSpawnPoint;
            Transform t = m.gameObject.transform;
            NetDataWriter w = _session.BeginMessage(MessageType.PizzaPlace);
            w.Put(netId);
            PlaceKind kind = PlaceKind.Loose;
            int holderId = -1;
            int index = -1;
            IMovable holder = null;
            if (owner != null && owner.InHand)
                kind = PlaceKind.Hand;
            else if (owner != null && (holder = HolderOf(owner, m)) != null && _netIdOf.TryGetValue(holder, out holderId))
                kind = PlaceKind.OnItem;
            else if (owner != null)
                kind = PlaceKind.Scene;
            w.Put((byte)kind);
            switch (kind)
            {
                case PlaceKind.OnItem:
                    index = Array.IndexOf(holder.gameObject.GetComponentsInChildren<SpawnPoint>(true), owner);
                    w.Put(holderId);
                    w.Put(index);
                    Transform ht = holder.gameObject.transform;
                    PutVector(w, ht.InverseTransformPoint(t.position));
                    PutQuaternion(w, Quaternion.Inverse(ht.rotation) * t.rotation);
                    break;
                case PlaceKind.Scene:
                    w.Put(owner.id);
                    PutVector(w, owner.transform.position);
                    w.Put(PathOf(owner.transform));
                    PutVector(w, t.position);
                    PutQuaternion(w, t.rotation);
                    break;
                default:
                    PutVector(w, t.position);
                    PutQuaternion(w, t.rotation);
                    break;
            }
            Rigidbody body = MainBodyOf(m);
            bool sentKinematic = body != null && body.isKinematic;
            w.Put(sentKinematic);
            w.Put(CollidersOn(m));
            w.Put(LayerOf(m));
            // v0.14.4: every collider's own state. One value for all of them switched the dough's other colliders to
            // the first one's state and layer, so on the other copy it fell through the counter.
            int[] states = ColliderStates(m);
            w.Put(states.Length);
            foreach (int state in states)
                w.Put(state);
            if (_placeOf.TryGetValue(netId, out PlaceState sent))
            {
                sent.SentKinematic = sentKinematic;
                sent.SentColliders = ColliderSignature(m);
            }
            _session.SendToAll(DeliveryMethod.ReliableOrdered);
            _log.LogInfo($"[Pizza] {Describe(netId, m)} is now {kind}{(owner != null ? " (" + owner.GetType().Name + ")" : string.Empty)}.");
            // Let go loose (dropped off a tipped peel): send its fall like a thrown item. v0.14.2: only when this
            // player caused it; otherwise both copies started sending the same fall.
            if (kind == PlaceKind.Loose && body != null && !body.isKinematic && localCause)
                SendUntilRest(netId, m);
        }

        private void OnPizzaPlace(NetDataReader reader)
        {
            int netId = reader.GetInt();
            var kind = (PlaceKind)reader.GetByte();
            int holderId = -1, index = -1, spawnId = 0;
            Vector3 spawnAt = Vector3.zero, position = Vector3.zero;
            Quaternion rotation = Quaternion.identity;
            string path = null;
            switch (kind)
            {
                case PlaceKind.OnItem:
                    holderId = reader.GetInt();
                    index = reader.GetInt();
                    position = GetVector(reader);
                    rotation = GetQuaternion(reader);
                    break;
                case PlaceKind.Scene:
                    spawnId = reader.GetInt();
                    spawnAt = GetVector(reader);
                    path = reader.GetString(1024);
                    position = GetVector(reader);
                    rotation = GetQuaternion(reader);
                    break;
                default:
                    position = GetVector(reader);
                    rotation = GetQuaternion(reader);
                    break;
            }
            bool kinematic = reader.GetBool();
            bool colliders = reader.GetBool();
            int layer = reader.GetInt();
            int stateCount = reader.AvailableBytes >= 4 ? reader.GetInt() : 0;
            var colliderStates = new int[Mathf.Clamp(stateCount, 0, 256)];
            for (int i = 0; i < colliderStates.Length; i++)
                colliderStates[i] = reader.GetInt();

            if (!TryGetItem(netId, out IMovable m) || !(IsPizzaItem(m) || m is BemarBase))
                return;
            if (_localTracks.TryGetValue(netId, out LocalTrack track) && track.InHand)
                return;   // In our hand now; ours wins.
            NoteRemoteTouch(netId);
            // v0.14.2: resting but watched here: the move below would look like the game moving it again.
            if (track != null && !track.Sending)
                _localTracks.Remove(netId);

            SpawnPoint target = null;
            PizzaPeel peel = null;
            if (kind == PlaceKind.OnItem)
            {
                if (!TryGetItem(holderId, out IMovable holder))
                {
                    _log.LogWarning($"[Pizza] Item {netId} went onto item {holderId}, which this copy doesn't have.");
                    return;
                }
                SpawnPoint[] points = holder.gameObject.GetComponentsInChildren<SpawnPoint>(true);
                target = index >= 0 && index < points.Length ? points[index] : null;
                peel = target is PizzaPeelPizzaSpawnpoint ? holder as PizzaPeel : null;
                Transform ht = holder.gameObject.transform;
                position = ht.TransformPoint(position);
                rotation = ht.rotation * rotation;
            }
            else if (kind == PlaceKind.Scene)
            {
                target = FindSceneSpawnPoint(spawnId, spawnAt, path);
                if (target == null)
                    _log.LogWarning($"[Pizza] Couldn't find the spot item {netId} went to (ID {spawnId}, {path}); left it loose here.");
            }

            _applyingPizza = true;
            try
            {
                if (!ReferenceEquals(m.OwnerSpawnPoint, target) || target == null)
                {
                    Unplace(m);
                    if (peel != null && m is PizzaBase pizza)
                        peel.AttachPizzaToPeel(pizza);
                    else if (target != null)
                        target.RegisterMovable(m, copy: false, pay: false, playSound: false);
                }
                if (kind != PlaceKind.Hand && !(peel != null && m is PizzaBase))
                    m.gameObject.transform.SetPositionAndRotation(position, rotation);
                if (kind != PlaceKind.Hand)
                    SetPhysics(m, kinematic, colliders, layer, colliderStates);
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Placing item {netId} failed: {e.Message}");
            }
            finally
            {
                _applyingPizza = false;
            }
            if (!_placeOf.TryGetValue(netId, out PlaceState place))
                _placeOf[netId] = place = new PlaceState();
            place.Owner = m.OwnerSpawnPoint;
            place.Seen = m.OwnerSpawnPoint;
            place.SeenFor = 0;
            place.Force = false;
            place.SentKinematic = null;
            place.SentColliders = null;
            place.PhysicsChangedFor = 0;
        }

        // Take an item off whatever holds it here (a peel lets go of its pizza properly).
        private static void Unplace(IMovable m)
        {
            SpawnPoint owner = m.OwnerSpawnPoint;
            if (owner == null)
                return;
            PizzaPeel peel = PeelOf(owner);
            if (peel != null && m is PizzaBase pizza && ReferenceEquals(peel.AttachedPizza, pizza))
                peel.UnattachPizzaFromPeel();
            else
                owner.UnregisterMovable(m);
        }

        private static PizzaPeel PeelOf(SpawnPoint owner) =>
            owner is PizzaPeelPizzaSpawnpoint ? owner.GetComponentInParent<PizzaPeel>() : null;

        // The item a spawn point belongs to (a peel's blade, a plate), not counting the item itself.
        private static IMovable HolderOf(SpawnPoint owner, IMovable self)
        {
            foreach (MonoBehaviour b in owner.GetComponentsInParent<MonoBehaviour>(true))
            {
                if (b is IMovable holder && !ReferenceEquals(holder, self))
                    return holder;
            }
            return null;
        }

        private static SpawnPoint FindSceneSpawnPoint(int id, Vector3 near, string path)
        {
            if (id != 0)
            {
                SpawnPoint best = null;
                float bestDistance = 1f;
                foreach (SpawnPoint sp in Game.KitchenServices.Tools.FindTools<SpawnPoint>())
                {
                    if (sp == null || sp.id != id)
                        continue;
                    float d = Vector3.Distance(sp.transform.position, near);
                    if (d < bestDistance)
                    {
                        best = sp;
                        bestDistance = d;
                    }
                }
                if (best != null)
                    return best;
            }
            Transform t = FindByPath(path);
            return t != null ? t.GetComponent<SpawnPoint>() : null;
        }

        // "name#sibling/name#sibling/..." from the scene root, so two copies of one prefab are told apart.
        internal static string PathOf(Transform t)
        {
            var parts = new List<string>();
            for (Transform c = t; c != null; c = c.parent)
                parts.Add(c.name + "#" + c.GetSiblingIndex());
            parts.Reverse();
            return string.Join("/", parts);
        }

        internal static Transform FindByPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;
            string[] parts = path.Split('/');
            Transform current = null;
            foreach (string part in parts)
            {
                int hash = part.LastIndexOf('#');
                string name = hash >= 0 ? part.Substring(0, hash) : part;
                int.TryParse(hash >= 0 ? part.Substring(hash + 1) : "-1", out int sibling);
                Transform next = null;
                if (current == null)
                {
                    foreach (GameObject root in UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects())
                    {
                        if (root.name == name && (next == null || root.transform.GetSiblingIndex() == sibling))
                            next = root.transform;
                    }
                }
                else
                {
                    if (sibling >= 0 && sibling < current.childCount && current.GetChild(sibling).name == name)
                        next = current.GetChild(sibling);
                    else
                        next = current.Find(name);
                }
                if (next == null)
                    return null;
                current = next;
            }
            return current;
        }

        private static bool CollidersOn(IMovable m)
        {
            if (m.PhysicsController == null || m.PhysicsController.colliders == null)
                return true;
            foreach (Collider c in m.PhysicsController.colliders)
            {
                if (c != null)
                    return c.enabled;
            }
            return true;
        }

        private static int LayerOf(IMovable m)
        {
            if (m.PhysicsController != null && m.PhysicsController.colliders != null)
            {
                foreach (Collider c in m.PhysicsController.colliders)
                {
                    if (c != null)
                        return c.gameObject.layer;
                }
            }
            return m.gameObject.layer;
        }

        // Copy the sender's physics: the oven freezes a pizza and moves it to the "InMove" layer, a peel turns its
        // pizza's colliders off.
        // Each of the item's colliders as (on ? 1 : 0) | (layer << 1), in PhysicsController.colliders order.
        private static int[] ColliderStates(IMovable m)
        {
            if (m.PhysicsController == null || m.PhysicsController.colliders == null)
                return new int[0];
            var states = new List<int>();
            foreach (Collider c in m.PhysicsController.colliders)
                states.Add(c == null ? 0 : (c.enabled ? 1 : 0) | (c.gameObject.layer << 1));
            return states.ToArray();
        }

        private static string ColliderSignature(IMovable m) => string.Join(",", ColliderStates(m));

        private static void SetPhysics(IMovable m, bool kinematic, bool colliders, int layer, int[] states)
        {
            List<Collider> list = m.PhysicsController != null ? m.PhysicsController.colliders : null;
            if (states == null || list == null || states.Length != list.Count)
            {
                SetPhysics(m, kinematic, colliders, layer);
                return;
            }
            Rigidbody body = MainBodyOf(m);
            if (body != null && !IsFrozen(body))
            {
                // v0.14.6: no longer turns gravity off with kinematic. The game only ever switches kinematic, so a dough
                // placed while still kinematic (mid-move) kept no gravity for good and hung in mid-air on both screens.
                body.isKinematic = kinematic;
                if (!kinematic)
                    body.useGravity = true;
            }
            if (m is PizzaBase pizza)
                pizza.ToggleColliders(colliders);
            for (int i = 0; i < list.Count; i++)
            {
                Collider c = list[i];
                if (c == null)
                    continue;
                if (!(m is PizzaBase))
                    c.enabled = (states[i] & 1) != 0;
                int l = states[i] >> 1;
                if (l >= 0 && l < 32)
                    c.gameObject.layer = l;
            }
        }

        private static void SetPhysics(IMovable m, bool kinematic, bool colliders, int layer)
        {
            Rigidbody body = MainBodyOf(m);
            if (body != null && !IsFrozen(body))
            {
                // v0.14.6: no longer turns gravity off with kinematic. The game only ever switches kinematic, so a dough
                // placed while still kinematic (mid-move) kept no gravity for good and hung in mid-air on both screens.
                body.isKinematic = kinematic;
                if (!kinematic)
                    body.useGravity = true;
            }
            if (m is PizzaBase pizza)
                pizza.ToggleColliders(colliders);
            if (m.PhysicsController != null && m.PhysicsController.colliders != null)
            {
                foreach (Collider c in m.PhysicsController.colliders)
                {
                    if (c != null)
                    {
                        if (!(m is PizzaBase))
                            c.enabled = colliders;
                        if (layer >= 0 && layer < 32)
                            c.gameObject.layer = layer;
                    }
                }
            }
        }

        // ---------- Baking (host) ----------

        private void SendHeat()
        {
            if (TakenHeatRef == null)
                return;
            foreach (KeyValuePair<int, IMovable> pair in _byNetId)
            {
                if (!(pair.Value is PizzaBase pizza) || pizza == null || pizza.PizzaHeatTakerComponent == null)
                    continue;
                float heat = TakenHeatRef(pizza.PizzaHeatTakerComponent);
                if (_heatSent.TryGetValue(pair.Key, out float sent) && Mathf.Abs(sent - heat) < 0.25f)
                    continue;
                _heatSent[pair.Key] = heat;
                NetDataWriter w = _session.BeginMessage(MessageType.PizzaHeat);
                w.Put(pair.Key);
                w.Put(heat);
                w.Put(HeatAdjustedRef != null && HeatAdjustedRef(pizza.PizzaHeatTakerComponent));
                _session.SendToAll(DeliveryMethod.ReliableOrdered);
            }
        }

        private void OnPizzaHeat(NetDataReader reader)
        {
            int netId = reader.GetInt();
            float heat = reader.GetFloat();
            bool adjusted = reader.GetBool();
            if (_session.IsHost || TakenHeatRef == null || !TryGetItem(netId, out IMovable m) || !(m is PizzaBase pizza))
                return;
            PizzaHeatTakerComponent taker = pizza.PizzaHeatTakerComponent;
            if (taker == null)
                return;
            TakenHeatRef(taker) = heat;
            if (HeatAdjustedRef != null)
                HeatAdjustedRef(taker) = adjusted;
            try
            {
                UpdateHeatMaterial?.Invoke(taker, null);
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Updating pizza {netId}'s bake colour failed: {e.Message}");
            }
        }

        // ---------- Bemars ----------

        private void CheckBemars()
        {
            foreach (KeyValuePair<int, IMovable> pair in _byNetId)
            {
                if (!(pair.Value is BemarBase bemar) || bemar == null || !bemar.gameObject.activeInHierarchy || bemar.BemarContains == null)
                    continue;
                BemarContainsComponent contains = bemar.BemarContains;
                string sig = BemarSignature(contains);
                if (!_bemarSig.TryGetValue(pair.Key, out string last))
                {
                    _bemarSig[pair.Key] = sig;   // Same as the other copy at the start (it came with the world).
                    continue;
                }
                if (sig == last)
                    continue;
                _bemarSig[pair.Key] = sig;
                NetDataWriter w = _session.BeginMessage(MessageType.BemarContents);
                w.Put(pair.Key);
                w.Put(contains.CurrentContainsID);
                w.Put((int)contains.CurrentInsidesType);
                w.Put(contains.CurrentGramsWeight);
                w.PutBytesWithLength(contains.PizzaSauceStats != null ? Pack(contains.PizzaSauceStats) : new byte[0]);
                _session.SendToAll(DeliveryMethod.ReliableOrdered);
            }
        }

        private static string BemarSignature(BemarContainsComponent c) =>
            $"{c.CurrentContainsID}|{(int)c.CurrentInsidesType}|{Mathf.RoundToInt(c.CurrentGramsWeight * 10f)}|{(c.PizzaSauceStats != null ? 1 : 0)}";

        private void OnBemarContents(NetDataReader reader)
        {
            int netId = reader.GetInt();
            int id = reader.GetInt();
            var type = (BemarInsidesType)reader.GetInt();
            float grams = reader.GetFloat();
            byte[] sauce = reader.GetBytesWithLength();
            if (!TryGetItem(netId, out IMovable m) || !(m is BemarBase bemar) || bemar.BemarContains == null)
                return;
            BemarContainsComponent contains = bemar.BemarContains;
            try
            {
                PizzaSauceStats stats = sauce.Length > 0 ? Unpack<PizzaSauceStats>(sauce) : null;
                bool empty = id == int.MinValue || type == BemarInsidesType.None || grams <= 0f;
                if (empty)
                {
                    if (contains.CurrentContainsID != int.MinValue)
                        contains.ClearContains();
                }
                else if (contains.CurrentContainsID == id && contains.CurrentInsidesType == type)
                {
                    float delta = grams - contains.CurrentGramsWeight;
                    if (delta > 0.01f)
                        contains.TryAddIngredient(id, delta, type, BemarContainsComponent.AddType.Load);
                    else if (delta < -0.01f)
                        contains.TakeOutIngredient(-delta, out _);
                }
                else
                {
                    contains.ClearContains();
                    if (stats != null)
                        contains.TryAddIngredient(id, stats, grams, type, BemarContainsComponent.AddType.Load);
                    else
                        contains.TryAddIngredient(id, grams, type, BemarContainsComponent.AddType.Load);
                }
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Setting bemar {netId}'s contents failed: {e.Message}");
            }
            _bemarSig[netId] = BemarSignature(contains);
        }

        // ---------- Loose products poured from a bag (v0.14.1) ----------

        // VirtualLooseProductTransporter.CreateSphere makes a new ProductPart (a portion of flour) and throws it with
        // ActionsManager.Throw. Only the pourer's copy does this, so each portion is sent and thrown on the other copy too.
        private static void LooseSpherePrefix() => _inLooseSphere++;

        private static void LooseSpherePostfix() => _inLooseSphere = Math.Max(0, _inLooseSphere - 1);

        private static void LooseThrowPrefix(IMovable movable, Vector3 worldSpaceDirection, float throwForce)
        {
            try
            {
                ItemSync sync = Instance;
                if (_inLooseSphere <= 0 || sync == null || sync._applyingPizza || !(movable is ProductPart part) || part == null)
                    return;
                if (!sync._session.IsConnected || sync._registryScene == null || sync._netIdOf.ContainsKey(part))
                    return;
                sync.SendLoosePart(part, worldSpaceDirection, throwForce);
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] loose pour patch error: " + e);
            }
        }

        private void SendLoosePart(ProductPart part, Vector3 direction, float force)
        {
            int netId = NewLocalId();
            Bind(netId, part);
            Transform t = part.transform;
            NetDataWriter w = _session.BeginMessage(MessageType.LoosePart);
            w.Put(netId);
            w.Put(part.AssetId);
            PutVector(w, t.position);
            PutQuaternion(w, t.rotation);
            PutVector(w, direction);
            w.Put(force);
            w.PutBytesWithLength(part.stats != null ? Pack(part.stats) : new byte[0]);
            _session.SendToAll(DeliveryMethod.ReliableOrdered);
            // Send where it lands, so it ends up in (or next to) the mixer the same way on every screen.
            _looseToTrack.Add(new KeyValuePair<int, IMovable>(netId, part));
        }

        private void TrackLooseParts()
        {
            if (_looseToTrack.Count == 0)
                return;
            foreach (KeyValuePair<int, IMovable> pair in _looseToTrack)
            {
                if (IsAlive(pair.Value) && _byNetId.TryGetValue(pair.Key, out IMovable m) && ReferenceEquals(m, pair.Value))
                    SendUntilRest(pair.Key, pair.Value);
            }
            _looseToTrack.Clear();
        }

        private void OnLoosePart(NetDataReader reader)
        {
            int netId = reader.GetInt();
            int assetId = reader.GetInt();
            Vector3 position = GetVector(reader);
            Quaternion rotation = GetQuaternion(reader);
            Vector3 direction = GetVector(reader);
            float force = reader.GetFloat();
            byte[] stats = reader.GetBytesWithLength();
            if (_registryScene == null || Player.Me == null || TryGetItem(netId, out _) || _goneHere.Contains(netId))
                return;
            try
            {
                ProductPart part = CreateProductPart(assetId, position, rotation);
                if (part == null)
                {
                    _log.LogWarning($"[Pizza] Couldn't make a copy of the other player's poured product {assetId}.");
                    return;
                }
                if (stats.Length > 0)
                    part.stats = Unpack<ProductPartStats>(stats);
                Bind(netId, part);
                _applyingPizza = true;
                try
                {
                    Singleton<ActionsManager>.Me.Throw(part, direction != Vector3.zero ? direction : Vector3.down, addForce: true, force, withoutSound: true);
                }
                finally
                {
                    _applyingPizza = false;
                }
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Pouring the other player's product {assetId} here failed: {e.Message}");
            }
        }

        // ---------- Dough machine mixer emptied (v0.14.1) ----------

        // Mixing (or the clear switch) empties the mixer. Tell the other copy, whose mixer may not have run (it
        // kept the yeast in the v0.14.0 test).
        private static void MixerClearPrefix(PizzaDoughMachineMixerContainer __instance)
        {
            try
            {
                ItemSync sync = Instance;
                if (sync == null || __instance == null || !sync._session.IsConnected || sync._registryScene == null)
                    return;
                var gone = new List<IMovable>(__instance.MovablesRecursive);
                foreach (ProductPart part in __instance.GetPartsRecursive())
                    gone.Add(part);
                foreach (IMovable m in gone)
                {
                    if (IsAlive(m) && sync._netIdOf.TryGetValue(m, out int netId))
                        sync.SendRemoved(netId, "used up in the dough mixer");
                }
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Pizza] mixer clear patch error: " + e);
            }
        }

        // ---------- Sauce and stains painted on a pizza (v0.14.1) ----------

        private const int PaintMaskSize = 256;

        private sealed class PendingPaint
        {
            public PizzaBase Pizza;
            public List<KeyValuePair<int, byte[][]>> Masks;
            public float Waited;
        }

        // v0.14.2: the paint lives on each PaintData renderer material ("_StainMaskMap" / "_StainMaskNormalMap"), which
        // PaintManager.SetTexture creates the first time something is painted there. PaintData.StainMask stays null.
        // Key = PaintData index * 16 + material index; value = (mask, normal) as deflated 256 px RGBA.
        private const string StainMap = "_StainMaskMap";
        private const string StainNormalMap = "_StainMaskNormalMap";

        private List<KeyValuePair<int, byte[][]>> EncodePaintMasks(IMovable m, int budget)
        {
            var result = new List<KeyValuePair<int, byte[][]>>();
            try
            {
                PaintData[] all = SaucePaintData(m as PizzaBase);
                int used = 0;
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] == null || all[i].Renderer == null)
                        continue;
                    Material[] materials = all[i].StainMaterials;
                    for (int j = 0; j < materials.Length && j < 16; j++)
                    {
                        if (materials[j] == null || !materials[j].HasProperty(StainMap))
                            continue;
                        RenderTexture maskTexture = materials[j].GetTexture(StainMap) as RenderTexture;
                        if (maskTexture == null)
                            continue;
                        byte[] mask = EncodeTexture(maskTexture);
                        if (IsBlank(mask))
                            continue;   // v0.14.5: nothing painted (sending it wiped the other screen's sauce).
                        RenderTexture normalTexture = materials[j].GetTexture(StainNormalMap) as RenderTexture;
                        byte[] normal = normalTexture != null ? EncodeTexture(normalTexture) : null;
                        if (mask == null)
                            continue;
                        if (normal != null && used + mask.Length + normal.Length > budget)
                            normal = null;
                        if (used + mask.Length + (normal?.Length ?? 0) > budget)
                        {
                            _log.LogWarning($"[Pizza] A painted layer of {m.gameObject.name} is too big to send; the other screen won't show it.");
                            continue;
                        }
                        used += mask.Length + (normal?.Length ?? 0);
                        result.Add(new KeyValuePair<int, byte[][]>(i * 16 + j, new[] { mask, normal }));
                    }
                }
                _log.LogInfo($"[Pizza] Sauce on {m.gameObject.name}: {result.Count} painted layer(s) of {all.Length} paint surface(s), {used} bytes.");
                foreach (KeyValuePair<int, byte[][]> layer in result)
                {
                    PaintData data = all[layer.Key / 16];
                    Texture mask = data.StainMaterials[layer.Key % 16].GetTexture(StainMap);
                    _log.LogInfo($"[Pizza]   layer {layer.Key}: mask {MaskStats(layer.Value[0])}, normal {MaskStats(layer.Value[1])}; {SauceWiring(m as PizzaBase, data, mask)}");
                }
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Pizza] Reading the sauce on {m.gameObject.name} failed: {e.Message}");
            }
            return result;
        }

        private static byte[] EncodeTexture(RenderTexture source)
        {
            int size = Mathf.Min(PaintMaskSize, Mathf.Max(source.width, 1));
            RenderTexture temp = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32);
            RenderTexture previous = RenderTexture.active;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            try
            {
                Graphics.Blit(source, temp);
                RenderTexture.active = temp;
                texture.ReadPixels(new Rect(0, 0, size, size), 0, 0);
                texture.Apply();
                // v0.14.1: raw RGBA, deflated (EncodeToPNG needs ImageConversionModule, which won't build against net472).
                byte[] raw = texture.GetRawTextureData();
                using (var output = new MemoryStream())
                {
                    output.WriteByte((byte)(size >> 8));
                    output.WriteByte((byte)size);
                    using (var deflate = new DeflateStream(output, CompressionMode.Compress))
                        deflate.Write(raw, 0, raw.Length);
                    return output.ToArray();
                }
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(temp);
                Object.Destroy(texture);
            }
        }

        private void QueuePaint(IMovable m, List<KeyValuePair<int, byte[][]>> masks)
        {
            if (m is PizzaBase pizza && masks != null && masks.Count > 0)
                _pendingPaint.Add(new PendingPaint { Pizza = pizza, Masks = masks });
        }

        // Give the new pizza a moment to finish setting up (renderers, sauce controller), then paint it.
        private void ApplyPendingPaint(float deltaTime)
        {
            for (int i = _pendingPaint.Count - 1; i >= 0; i--)
            {
                PendingPaint pending = _pendingPaint[i];
                pending.Waited += deltaTime;
                if (pending.Pizza == null)
                {
                    _pendingPaint.RemoveAt(i);
                    continue;
                }
                if (pending.Waited < 0.3f)
                    continue;
                _pendingPaint.RemoveAt(i);
                try
                {
                    PaintData[] all = SaucePaintData(pending.Pizza);
                    int painted = 0;
                    PaintData lastData = null;
                    Texture lastMask = null;
                    foreach (KeyValuePair<int, byte[][]> mask in pending.Masks)
                    {
                        int index = mask.Key / 16, materialIndex = mask.Key % 16;
                        if (index >= all.Length || all[index] == null || all[index].Renderer == null)
                            continue;
                        PaintData data = all[index];
                        Material[] materials = data.StainMaterials;
                        if (materialIndex >= materials.Length || materials[materialIndex] == null)
                            continue;
                        Material material = materials[materialIndex];
                        RenderTexture maskTexture = material.GetTexture(StainMap) as RenderTexture;
                        if (maskTexture == null)
                            maskTexture = NewMask(data);
                        if (IsBlank(mask.Value[0]))
                            continue;   // v0.14.5: an empty mask would only wipe paint that is here.
                        string written = DecodeInto(mask.Value[0], maskTexture);
                        RenderTexture normalTexture = material.GetTexture(StainNormalMap) as RenderTexture;
                        if (mask.Value[1] != null && mask.Value[1].Length > 0)
                        {
                            if (normalTexture == null)
                                normalTexture = NewMask(data);
                            DecodeInto(mask.Value[1], normalTexture);
                        }
                        Singleton<PaintManager>.Me.AddPaintData(data.ClonedObjectParent ?? data);
                        material.SetTexture(StainMap, maskTexture);
                        if (normalTexture != null)
                            material.SetTexture(StainNormalMap, normalTexture);
                        // v0.14.4: also the way a save is loaded (PaintManagerSave): the PaintData keeps the masks.
                        if (materialIndex == 0 && normalTexture != null)
                        {
                            data.StainMask = maskTexture;
                            data.StainNormalMask = normalTexture;
                        }
                        painted++;
                        lastData = data;
                        lastMask = maskTexture;
                        _log.LogInfo($"[Pizza]   layer {mask.Key}: mask {MaskStats(mask.Value[0])}, normal {MaskStats(mask.Value[1])}; written: {written}, reads back as {MaskStats(EncodeTexture(maskTexture))}");
                    }
                    PizzaSauceController sauce = pending.Pizza.PizzaSauceController;
                    if (sauce != null && painted > 0)
                    {
                        sauce.Initialize(null);
                        sauce.UpdateMaterials();
                        sauce.UpdateMaskRatioThreshold();
                    }
                    _log.LogInfo($"[Pizza] Painted {painted} of {pending.Masks.Count} sauce layer(s) onto {pending.Pizza.gameObject.name} ({all.Length} paint surface(s) here); {SauceWiring(pending.Pizza, lastData, lastMask)}");
                }
                catch (Exception e)
                {
                    _log.LogWarning($"[Pizza] Painting the sauce onto {pending.Pizza.gameObject.name} failed: {e.Message}");
                }
            }
        }

        // v0.14.3: only the sauce's own paint surface (what PizzaDecorationSauceComponent paints). Every PaintData under
        // the pizza also took in the toppings' (cheese etc.), whose order differs between copies, so indexes didn't match.
        private static PaintData[] SaucePaintData(PizzaBase pizza)
        {
            if (pizza == null || pizza.PizzaSauceController == null)
                return new PaintData[0];
            return pizza.PizzaSauceController.GetComponentsInChildren<PaintData>(true);
        }

        private static RenderTexture NewMask(PaintData data)
        {
            int size = Mathf.Max(data.Resolution, 64);
            var rt = new RenderTexture(size, size, 0, RenderTextureFormat.ARGB32);
            rt.Create();
            return rt;
        }

        // v0.14.4 diagnostics: average of each channel (0-255) of a packed mask, e.g. "R12 G0 B0 A40".
        private static string MaskStats(byte[] data)
        {
            try
            {
                if (data == null || data.Length < 3)
                    return "none";
                byte[] raw;
                using (var input = new DeflateStream(new MemoryStream(data, 2, data.Length - 2), CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    input.CopyTo(output);
                    raw = output.ToArray();
                }
                long r = 0, g = 0, b = 0, a = 0;
                int n = raw.Length / 4;
                for (int i = 0; i + 3 < raw.Length; i += 4)
                {
                    r += raw[i];
                    g += raw[i + 1];
                    b += raw[i + 2];
                    a += raw[i + 3];
                }
                n = Math.Max(n, 1);
                return $"{(data[0] << 8) | data[1]}px R{r / n} G{g / n} B{b / n} A{a / n}";
            }
            catch (Exception e)
            {
                return "unreadable (" + e.Message + ")";
            }
        }

        private static readonly AccessTools.FieldRef<PizzaSauceController, MeshRenderer> SaucePaintedRendererRef =
            AccessTools.FieldRefAccess<PizzaSauceController, MeshRenderer>("paintedMeshObjectRenderer");
        private static readonly AccessTools.FieldRef<PizzaSauceController, MeshRenderer> SauceResultRendererRef =
            AccessTools.FieldRefAccess<PizzaSauceController, MeshRenderer>("resultMeshObjectRenderer");

        // How the sauce is wired up on this copy, for the log.
        private static string SauceWiring(PizzaBase pizza, PaintData data, Texture expectedMask)
        {
            try
            {
                PizzaSauceController sauce = pizza.PizzaSauceController;
                if (sauce == null)
                    return "no sauce controller";
                MeshRenderer painted = SaucePaintedRendererRef(sauce);
                MeshRenderer result = SauceResultRendererRef(sauce);
                Texture onPainted = painted != null ? painted.material.GetTexture(StainMap) : null;
                Texture height = result != null && result.material.HasProperty("_HeightBlendMap") ? result.material.GetTexture("_HeightBlendMap") : null;
                return $"surface '{data?.gameObject.name}' renderer '{data?.Renderer?.name}', sauce painted renderer '{painted?.name}' "
                    + $"(same: {data != null && ReferenceEquals(painted, data.Renderer)}, has our mask: {expectedMask != null && ReferenceEquals(onPainted, expectedMask)}, mask set: {onPainted != null}), "
                    + $"result '{result?.name}' active {result != null && result.gameObject.activeInHierarchy} enabled {result != null && result.enabled}, "
                    + $"height map is painted mask: {ReferenceEquals(height, sauce.PaintedMaskRenderTexture)}, sauce stats {(pizza.PizzaIngredientsComponent?.PizzaSauceStats != null ? pizza.PizzaIngredientsComponent.PizzaSauceStats.RecipeID.ToString() : "none")}";
            }
            catch (Exception e)
            {
                return "unreadable (" + e.Message + ")";
            }
        }

        // Returns how the paint was written, for the log.
        private static string DecodeInto(byte[] data, RenderTexture target)
        {
            if (data == null || data.Length < 3)
                return "no data";
            int size = (data[0] << 8) | data[1];
            byte[] raw = Inflate(data);
            if (size <= 0 || raw.Length != size * size * 4)
                return $"bad size ({raw.Length} bytes for {size} px)";
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            RenderTexture previous = RenderTexture.active;
            try
            {
                texture.LoadRawTextureData(raw);
                texture.Apply();
                if (!target.IsCreated())
                    target.Create();
                Graphics.Blit(texture, target);
                if (!IsBlank(EncodeTexture(target)))
                    return "blit ok";
                // v0.14.5: the blit left it empty on the client in the v0.14.4 test. Draw it the way PaintManager draws
                // its brushes instead.
                RenderTexture.active = target;
                GL.PushMatrix();
                GL.LoadPixelMatrix(0f, target.width, target.height, 0f);
                Graphics.DrawTexture(new Rect(0f, 0f, target.width, target.height), texture);
                GL.PopMatrix();
                RenderTexture.active = previous;
                return IsBlank(EncodeTexture(target)) ? "still empty after blit and draw" : "blit empty, draw ok";
            }
            finally
            {
                RenderTexture.active = previous;
                Object.Destroy(texture);
            }
        }

        // A byte array with a 32-bit length (LiteNetLib's PutBytesWithLength is limited to 65535 bytes and cuts the rest).
        internal static void PutBlob(NetDataWriter w, byte[] data)
        {
            data = data ?? new byte[0];
            w.Put(data.Length);
            w.Put(data);
        }

        internal static byte[] GetBlob(NetDataReader reader)
        {
            int length = reader.GetInt();
            if (length < 0 || length > reader.AvailableBytes)
                throw new InvalidOperationException($"blob of {length} bytes with only {reader.AvailableBytes} left");
            var data = new byte[length];
            reader.GetBytes(data, length);
            return data;
        }

        private static byte[] Inflate(byte[] data)
        {
            using (var input = new DeflateStream(new MemoryStream(data, 2, data.Length - 2), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                return output.ToArray();
            }
        }

        // True when a packed mask has nothing painted in it (every byte 0).
        private static bool IsBlank(byte[] data)
        {
            if (data == null || data.Length < 3)
                return true;
            foreach (byte b in Inflate(data))
            {
                if (b != 0)
                    return false;
            }
            return true;
        }

        // ---------- Packing (same as ContentsSync: game-save JSON, deflated) ----------

        private static byte[] Pack(object state)
        {
            byte[] json = Encoding.UTF8.GetBytes(state is MovableSave
                ? JsonConvert.SerializeObject(state, typeof(MovableSave), SaveUtility.JsonSerializerSettings)
                : JsonConvert.SerializeObject(state, SaveUtility.JsonSerializerSettings));
            using (var output = new MemoryStream())
            {
                using (var deflate = new DeflateStream(output, CompressionMode.Compress))
                    deflate.Write(json, 0, json.Length);
                return output.ToArray();
            }
        }

        private static T Unpack<T>(byte[] data)
        {
            using (var input = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
            using (var reader = new StreamReader(input, Encoding.UTF8))
                return JsonConvert.DeserializeObject<T>(reader.ReadToEnd(), SaveUtility.JsonSerializerSettings);
        }

        internal static byte[] PackState(object state) => Pack(state);
        internal static T UnpackState<T>(byte[] data) => Unpack<T>(data);
    }
}
