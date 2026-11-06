using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using ProductsTransformation;
using UnityEngine;
using WIUtils;
using Object = UnityEngine.Object;

namespace CookingSimMP
{
    // v0.13.3: the Halloween witch's cauldron (MagicalObjectsTransformationController), and anything else that turns
    // up in the kitchen after the item table was sent.
    //
    // Late items: the event's decorations load from an asset bundle a moment after the kitchen, so the cauldron (and
    // any other event item) wasn't there yet when the host sent the item table, never got an ID, and a pick-up only
    // showed on one screen. Once a second the host looks for pickable decoration-type items (DummyMovable) without an
    // ID, gives each one an ID and sends it (ItemLate). The client pairs it with its own copy (same type and asset,
    // same saved ID or the nearest one), waiting up to two minutes for its copy to load. Host items the client
    // couldn't match from the item table itself wait the same way.
    //
    // The cauldron itself (host decides, everyone sees it):
    //  - Ingredients: anything dropped into the cauldron is swallowed by the host's copy only (ObjectsContainer.
    //    InsertObject), and only once nobody is still holding it there. The host tells every client (CauldronInsert),
    //    and each client swallows its copy the same way (shrink, splash, the mixture fills), so both cauldrons hold
    //    the same ingredients and count down together.
    //  - The new items: only the host's cauldron makes them (a client's MagicalObjectsSpawner.SpawnElements does
    //    nothing). Each item the host's cauldron throws out is sent like a bought item (ItemSpawned), and its flight
    //    is sent until it lands, so it's the same item in the same place on every screen.
    //  - Other things that throw items out with the same spawner (the chaos tool) are sent the same way by
    //    whoever used them.
    internal sealed partial class ItemSync
    {
        private const float LateScanInterval = 1f;
        private const float LateWait = 120f;           // Client: how long a host item without a copy here is looked for.
        private const float LateMatchDistance = 1f;    // Max metres between host and client copies of a late item.
        private const int LateMaxPerScan = 32;
        private const float CauldronFindDistance = 3f;

        private static readonly MethodInfo InsertObjectMethod =
            AccessTools.Method(typeof(ObjectsContainer), "InsertObject", new[] { typeof(MonoBehaviour) });

        private static bool _applyingCauldron;           // Swallowing an item because the host's cauldron did.

        private float _lateScanTimer;
        private readonly HashSet<IMovable> _lateSeen = new HashSet<IMovable>();          // Host: no ID at the last scan.
        private readonly List<LateEntry> _latePending = new List<LateEntry>();           // Client: no copy here yet.
        private readonly HashSet<MonoBehaviour> _swallowed = new HashSet<MonoBehaviour>(); // In a cauldron, shrinking away.

        private sealed class LateEntry
        {
            public int NetId;
            public string TypeName;
            public int AssetId;
            public int GlobalId;
            public Vector3 Position;
            public float GiveUpAt;
            public bool Reported;
        }

        private void PatchCauldron()
        {
            PatchCauldronMethod(typeof(ObjectsContainer), "InsertObject", new[] { typeof(MonoBehaviour) },
                nameof(InsertObjectPrefix), nameof(InsertObjectPostfix));
            PatchCauldronMethod(typeof(MagicalObjectsSpawner), nameof(MagicalObjectsSpawner.SpawnElements), new[] { typeof(ObjectsIDCollection) },
                nameof(SpawnElementsPrefix), null);
            PatchCauldronMethod(typeof(MagicalObjectsSpawner), "ProcessMovableAfterRegisteredInSpawnPoint", new[] { typeof(IMovable) },
                null, nameof(MagicalSpawnPostfix));
            // v0.13.4: the cauldron on its stand is only a display; clicking it (DummyMovableSpawner) makes the real
            // cauldron in the clicker's hand, on that screen alone.
            PatchCauldronMethod(typeof(DummyMovableSpawner), "ProcessMovableAfterRegisteredInSpawnPoint", new[] { typeof(IMovable) },
                null, nameof(DisplayTakenPostfix));
            if (InsertObjectMethod == null)
                _log.LogError("[Cauldron] Couldn't find ObjectsContainer.InsertObject; the client's cauldron won't show the host's ingredients.");
        }

        private void PatchCauldronMethod(Type type, string method, Type[] args, string prefix, string postfix)
        {
            try
            {
                MethodInfo original = AccessTools.Method(type, method, args);
                if (original == null)
                {
                    _log.LogError($"[Cauldron] Couldn't find {type.Name}.{method}; that part of cauldron syncing is off.");
                    return;
                }
                _harmony.Patch(original,
                    prefix: prefix != null ? new HarmonyMethod(typeof(ItemSync), prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(typeof(ItemSync), postfix) : null);
            }
            catch (Exception e)
            {
                _log.LogError($"[Cauldron] Patching {type.Name}.{method} failed; that part of cauldron syncing is off: {e}");
            }
        }

        private void ResetLate()
        {
            _lateSeen.Clear();
            _latePending.Clear();
            _swallowed.Clear();
            _lateScanTimer = 0f;
        }

        private void TickLate(float deltaTime)
        {
            _lateScanTimer -= deltaTime;
            if (_lateScanTimer > 0f)
                return;
            _lateScanTimer = LateScanInterval;
            _swallowed.RemoveWhere(m => m == null);
            if (!_session.IsConnected || !HasTable || !WorldSync.InKitchen)
                return;
            if (_session.IsHost)
                RegisterLateItems();
            else
                MatchLateItems();
        }

        // ---------- Late items: host ----------

        private void RegisterLateItems()
        {
            var stillUnknown = new List<IMovable>();
            int sent = 0;
            foreach (DummyMovable dummy in Object.FindObjectsOfType<DummyMovable>())
            {
                if (dummy == null || dummy is FracturedDummyMovable || _swallowed.Contains(dummy) || !(dummy is IMovable m))
                    continue;
                if (_netIdOf.ContainsKey(m))
                    continue;
                // Only once it has been here a second: something just bought or rebuilt gets its own ID meanwhile.
                if (!_lateSeen.Contains(m) || sent >= LateMaxPerScan)
                {
                    stillUnknown.Add(m);
                    continue;
                }
                sent++;
                int netId = NewLocalId();
                _byNetId[netId] = m;
                _netIdOf[m] = netId;
                NetDataWriter writer = _session.BeginMessage(MessageType.ItemLate);
                writer.Put(netId);
                writer.Put(TypeKey(m));
                writer.Put(m.AssetId);
                writer.Put(m.GlobalId);
                PutVector(writer, m.gameObject.transform.position);
                _session.SendToAll(DeliveryMethod.ReliableOrdered);
                _log.LogInfo($"{Describe(netId, m)} appeared after the item table was sent; sent it to the other players.");

                if (Player.Me != null && ReferenceEquals(Player.Me.ActiveMovable, m))
                {
                    LocalTrack track = TakeAuthority(netId, m);
                    track.InHand = true;
                }
            }
            _lateSeen.Clear();
            foreach (IMovable m in stillUnknown)
                _lateSeen.Add(m);
        }

        // ---------- Late items: client ----------

        private void OnItemLate(NetDataReader reader)
        {
            var entry = new LateEntry
            {
                NetId = reader.GetInt(),
                TypeName = reader.GetString(128),
                AssetId = reader.GetInt(),
                GlobalId = reader.GetInt(),
                Position = GetVector(reader),
                GiveUpAt = Time.unscaledTime + LateWait,
            };
            if (_session.IsHost || _registryScene == null)
                return;
            _latePending.Add(entry);
            _log.LogInfo($"The host's {entry.TypeName} {entry.NetId} (asset {entry.AssetId}) turned up after the item table; looking for it here.");
            MatchLateItems();
        }

        // A host item from the item table that has no copy here yet (an event item still loading).
        private void AddLatePending(int netId, string typeName, int assetId, int globalId, Vector3 position)
        {
            _latePending.Add(new LateEntry
            {
                NetId = netId, TypeName = typeName, AssetId = assetId, GlobalId = globalId, Position = position,
                GiveUpAt = Time.unscaledTime + LateWait,
            });
        }

        private void MatchLateItems()
        {
            if (_latePending.Count == 0)
                return;
            List<IMovable> local = null;
            for (int i = _latePending.Count - 1; i >= 0; i--)
            {
                LateEntry entry = _latePending[i];
                if (_byNetId.TryGetValue(entry.NetId, out IMovable known) && IsAlive(known))
                {
                    _latePending.RemoveAt(i);
                    continue;
                }
                if (Time.unscaledTime > entry.GiveUpAt)
                {
                    _log.LogInfo($"The host's {entry.TypeName} {entry.NetId} (asset {entry.AssetId}) never turned up here; it won't sync.");
                    _latePending.RemoveAt(i);
                    continue;
                }
                if (local == null)
                    local = UnmatchedLocalDummies();
                IMovable best = BestLocalFor(entry, local, out string how);
                if (best == null)
                    continue;
                local.Remove(best);
                _latePending.RemoveAt(i);
                Bind(entry.NetId, best);
                _log.LogInfo($"Matched the host's late item {Describe(entry.NetId, best)} ({how}).");
            }
        }

        private List<IMovable> UnmatchedLocalDummies()
        {
            var local = new List<IMovable>();
            foreach (DummyMovable dummy in Object.FindObjectsOfType<DummyMovable>())
            {
                if (dummy != null && !(dummy is FracturedDummyMovable) && dummy is IMovable m && !_netIdOf.ContainsKey(m))
                    local.Add(m);
            }
            return local;
        }

        // v0.13.3: the copy here that is the host's item: the same saved ID, else the nearest one within a metre, else
        // the only one of its kind on both sides (the cauldron can sit somewhere else here than on the host's screen,
        // e.g. where the event put it on load), else the nearest one anywhere when asked to force it.
        private IMovable BestLocalFor(LateEntry entry, List<IMovable> local, out string how, bool force = false)
        {
            how = null;
            IMovable nearest = null;
            float nearestDistance = float.MaxValue;
            int kinds = 0;
            foreach (IMovable c in local)
            {
                if (!IsAlive(c) || c.AssetId != entry.AssetId || TypeKey(c) != entry.TypeName)
                    continue;
                kinds++;
                if (c.GlobalId == entry.GlobalId)
                {
                    how = "same saved ID";
                    return c;
                }
                float d = Vector3.Distance(c.gameObject.transform.position, entry.Position);
                if (d < nearestDistance)
                {
                    nearest = c;
                    nearestDistance = d;
                }
            }
            if (nearest == null)
                return null;
            if (nearestDistance <= LateMatchDistance)
            {
                how = $"{nearestDistance:0.00} m apart";
                return nearest;
            }
            int pendingKinds = 0;
            foreach (LateEntry other in _latePending)
            {
                if (other.AssetId == entry.AssetId && other.TypeName == entry.TypeName)
                    pendingKinds++;
            }
            if (kinds == 1 && pendingKinds <= 1)
            {
                how = $"the only one, {nearestDistance:0.0} m apart; moving it to the host's spot";
                MoveTo(nearest, entry.Position);
                return nearest;
            }
            if (force)
            {
                how = $"nearest of {kinds}, {nearestDistance:0.0} m apart; moving it to the host's spot";
                MoveTo(nearest, entry.Position);
                return nearest;
            }
            if (!entry.Reported)
            {
                entry.Reported = true;
                _log.LogInfo($"The host's {entry.TypeName} {entry.NetId} (asset {entry.AssetId}) has {kinds} possible copies here, the nearest {nearestDistance:0.0} m away; waiting for a closer one.");
            }
            return null;
        }

        private static void MoveTo(IMovable m, Vector3 position)
        {
            if (Player.Me != null && ReferenceEquals(Player.Me.ActiveMovable, m))
                return;   // In this player's hand; its pose goes to the host from here.
            Transform t = m.gameObject.transform;
            if (t.parent == null || t.parent.GetComponentInParent<IMovable>() == null)
                t.position = position;
        }

        // Someone picked up an item this copy has no ID for; if it's a host item still waiting for its copy here,
        // pair them now. local = the item in this player's hand, or null for "the other player picked up netId".
        private bool TryClaimLate(IMovable local, int netId, out int claimedId)
        {
            claimedId = -1;
            if (_session.IsHost || _latePending.Count == 0)
                return false;
            for (int i = 0; i < _latePending.Count; i++)
            {
                LateEntry entry = _latePending[i];
                if (local == null && entry.NetId != netId)
                    continue;
                if (local != null && (local.AssetId != entry.AssetId || TypeKey(local) != entry.TypeName || _netIdOf.ContainsKey(local)))
                    continue;
                if (_byNetId.TryGetValue(entry.NetId, out IMovable known) && IsAlive(known))
                    continue;
                IMovable best = local ?? BestLocalFor(entry, UnmatchedLocalDummies(), out _, force: true);
                if (best == null)
                    continue;
                _latePending.RemoveAt(i);
                Bind(entry.NetId, best);
                claimedId = entry.NetId;
                _log.LogInfo($"Matched the host's late item {Describe(entry.NetId, best)} as it was picked up.");
                return true;
            }
            return false;
        }

        // ---------- Cauldron: ingredients ----------

        private static MagicalObjectsTransformationController CauldronOf(ObjectsContainer container)
        {
            if (container == null)
                return null;
            MagicalObjectsTransformationController owner = container.GetComponentInParent<MagicalObjectsTransformationController>();
            if (owner != null)
                return owner;
            foreach (MagicalObjectsTransformationController c in Object.FindObjectsOfType<MagicalObjectsTransformationController>())
            {
                if (c != null && c.ObjectsContainer == container)
                    return c;
            }
            return null;
        }

        // Only the host's cauldron swallows things, and only once nobody else is still holding them over it.
        private static bool InsertObjectPrefix(ObjectsContainer __instance, MonoBehaviour objectToInsert, out bool __state)
        {
            __state = false;
            try
            {
                if (Instance == null || objectToInsert == null || !Instance._session.IsConnected)
                    return true;
                if (Instance._swallowed.Contains(objectToInsert))
                    return true;   // Already in; the game ignores it.
                if (!Instance._session.IsHost)
                {
                    if (!_applyingCauldron)
                        return false;
                    __state = true;
                    return true;
                }
                if (objectToInsert is IMovable movable && Instance.IsHeldByOther(movable, out _))
                    return false;   // Still in another player's hand (or pan); try again next frame.
                MagicalObjectsTransformationController cauldron = CauldronOf(__instance);
                if (cauldron != null && Instance.IsRemoteHeld(cauldron))
                    return false;   // Someone else is carrying the cauldron; it swallows nothing on the way.
                __state = true;
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Cauldron] patch error: " + e);
                return true;
            }
        }

        private static void InsertObjectPostfix(ObjectsContainer __instance, MonoBehaviour objectToInsert, bool __state)
        {
            try
            {
                if (!__state || Instance == null || objectToInsert == null)
                    return;
                Instance._swallowed.Add(objectToInsert);
                if (Instance._session.IsHost)
                    Instance.OnHostSwallowed(__instance, objectToInsert);
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Cauldron] patch error: " + e);
            }
        }

        private void OnHostSwallowed(ObjectsContainer container, MonoBehaviour swallowed)
        {
            if (!(swallowed is IMovable movable) || !_netIdOf.TryGetValue(movable, out int itemId))
            {
                _log.LogInfo($"[Cauldron] Swallowed {swallowed.GetType().Name} '{swallowed.name}', which has no ID; the other players won't see it go in.");
                return;
            }
            MagicalObjectsTransformationController cauldron = CauldronOf(container);
            int cauldronId = -1;
            if (cauldron != null && cauldron is IMovable cm && _netIdOf.TryGetValue(cm, out int id))
                cauldronId = id;
            Vector3 where = cauldron != null ? cauldron.transform.position : container.transform.position;

            NetDataWriter writer = _session.BeginMessage(MessageType.CauldronInsert);
            writer.Put(cauldronId);
            PutVector(writer, where);
            writer.Put(itemId);
            _session.SendToAll(DeliveryMethod.ReliableOrdered);
            _log.LogInfo($"[Cauldron] Swallowed {Describe(itemId, movable)}; sent it to the other players.");
            // It shrinks and is destroyed by the game; nothing more to sync for it.
            DropItem(itemId);
        }

        private void OnCauldronInsert(NetDataReader reader)
        {
            int cauldronId = reader.GetInt();
            Vector3 where = GetVector(reader);
            int itemId = reader.GetInt();
            if (_session.IsHost)
                return;
            if (!TryGetItem(itemId, out IMovable movable) || !(movable is MonoBehaviour item))
            {
                _log.LogInfo($"[Cauldron] The host's cauldron swallowed item {itemId}, which isn't on this screen.");
                ForgetItem(itemId);
                return;
            }
            MagicalObjectsTransformationController cauldron = FindCauldron(cauldronId, where);
            DropItem(itemId);
            if (cauldron == null || cauldron.ObjectsContainer == null || InsertObjectMethod == null)
            {
                _log.LogWarning($"[Cauldron] The host's cauldron swallowed {Describe(itemId, movable)}, but there's no cauldron here; removing the item.");
                Object.Destroy(item.gameObject);
                return;
            }
            if (Player.Me != null && ReferenceEquals(Player.Me.ActiveMovable, movable))
            {
                // Picked up again here just as the host's cauldron took it: it's gone there, so it goes here too.
                if (movable.CanThrow)
                    Singleton<ActionsManager>.Me.Throw(movable, addForce: false, withoutSound: true);
            }
            try
            {
                _applyingCauldron = true;
                InsertObjectMethod.Invoke(cauldron.ObjectsContainer, new object[] { item });
                _log.LogInfo($"[Cauldron] The host's cauldron swallowed {Describe(itemId, movable)}; so did this one.");
            }
            catch (Exception e)
            {
                _log.LogWarning($"[Cauldron] Swallowing {Describe(itemId, movable)} here failed, so it's removed instead: {e.InnerException?.Message ?? e.Message}");
                if (item != null)
                    Object.Destroy(item.gameObject);
            }
            finally
            {
                _applyingCauldron = false;
            }
        }

        private MagicalObjectsTransformationController FindCauldron(int cauldronId, Vector3 where)
        {
            if (cauldronId >= 0 && TryGetItem(cauldronId, out IMovable m) && m is MagicalObjectsTransformationController known)
                return known;
            MagicalObjectsTransformationController best = null;
            float bestDistance = CauldronFindDistance;
            foreach (MagicalObjectsTransformationController c in Object.FindObjectsOfType<MagicalObjectsTransformationController>())
            {
                if (c == null)
                    continue;
                float d = Vector3.Distance(c.transform.position, where);
                if (d <= bestDistance)
                {
                    best = c;
                    bestDistance = d;
                }
            }
            return best;
        }

        // ---------- Display stands (DummyMovableSpawner) ----------

        private static readonly AccessTools.FieldRef<DummyMovableSpawner, GameObject> SpawnerDisplay =
            SafeFieldRef<DummyMovableSpawner, GameObject>("presentationObject");
        private static readonly AccessTools.FieldRef<DummyMovableSpawner, bool> SpawnerHidesDisplay =
            SafeFieldRef<DummyMovableSpawner, bool>("disablePresentationObjectIfDummyMovableExist");

        private static AccessTools.FieldRef<T, F> SafeFieldRef<T, F>(string name) where T : class
        {
            try
            {
                return AccessTools.FieldRefAccess<T, F>(name);
            }
            catch (Exception e)
            {
                Debug.LogError($"[CookingSimMP] [Cauldron] Couldn't find {typeof(T).Name}.{name}: {e.Message}");
                return null;
            }
        }

        // A player took the cauldron (or anything else) off its display stand: the new item is in their hand. Send it
        // like a bought item, so the other players get the same item and see it carried.
        private static void DisplayTakenPostfix(DummyMovableSpawner __instance, IMovable movable)
        {
            try
            {
                if (Instance == null || !IsAlive(movable))
                    return;
                Instance.AnnounceNewItem(movable, "Took");
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Cauldron] patch error: " + e);
            }
        }

        // The other player took an item off a display stand: hide the display here too (the game hides it on the
        // taker's screen), so there's one cauldron on screen, not the display and the copy.
        private void HideSpawnerDisplay(int assetId, Vector3 near)
        {
            if (SpawnerDisplay == null)
                return;
            DummyMovableSpawner best = null;
            float bestDistance = float.MaxValue;
            foreach (DummyMovableSpawner spawner in Object.FindObjectsOfType<DummyMovableSpawner>())
            {
                if (spawner == null || spawner.DummyMovableToSpawnID != assetId)
                    continue;
                GameObject display = SpawnerDisplay(spawner);
                if (display == null || !display.activeSelf)
                    continue;
                if (SpawnerHidesDisplay != null && !SpawnerHidesDisplay(spawner))
                    continue;
                float d = Vector3.Distance(spawner.transform.position, near);
                if (d < bestDistance)
                {
                    best = spawner;
                    bestDistance = d;
                }
            }
            if (best == null)
                return;
            SpawnerDisplay(best).SetActive(false);
            _log.LogInfo($"The other player took item {assetId} off its stand '{best.name}'; hid the stand's display here.");
        }

        // ---------- Cauldron: the new items ----------

        // Only the host's cauldron makes new items; a client's copy gets them from the host.
        private static bool SpawnElementsPrefix()
        {
            try
            {
                if (!PauseSync.IsClient)
                    return true;
                Instance?._log.LogInfo("[Cauldron] This cauldron is done; the host's makes the new items.");
                return false;
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Cauldron] patch error: " + e);
                return true;
            }
        }

        // The spawner has just thrown a new item out (the host's cauldron, or anyone's chaos tool): copy it to the
        // other players and send its flight until it lands.
        private static void MagicalSpawnPostfix(IMovable movable)
        {
            try
            {
                Instance?.OnMagicalSpawn(movable);
            }
            catch (Exception e)
            {
                Debug.LogError("[CookingSimMP] [Cauldron] patch error: " + e);
            }
        }

        private void OnMagicalSpawn(IMovable movable)
        {
            if (!IsAlive(movable) || !_session.IsConnected || _registryScene == null)
                return;
            AnnounceNewItem(movable, "Made");
            if (_netIdOf.TryGetValue(movable, out int netId))
                SendUntilRest(netId, movable);
        }
    }
}
