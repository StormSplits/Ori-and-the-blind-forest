using System;
using System.Collections.Generic;
using System.IO;
using Core;
using Game;
using HarmonyLib;
using UnityEngine;

namespace OriCoop
{
    internal sealed class EnemyLoot
    {
        private const int PacketLimit = 24;
        private const int RetentionLimit = 192;
        private const float Lifetime = 16f;
        private static EnemyLoot instance;
        private static DropSource currentSource;
        private readonly SharedCampaign campaign;
        private readonly List<Drop> outgoing = new List<Drop>();
        private readonly List<Drop> incoming = new List<Drop>();
        private readonly Dictionary<Guid, float> seen = new Dictionary<Guid, float>();
        private readonly List<Guid> expired = new List<Guid>();
        private readonly Dictionary<Damage, DropSource> deaths = new Dictionary<Damage, DropSource>();
        private readonly List<Damage> expiredDeaths = new List<Damage>();
        private int rotation;

        private struct Drop
        {
            public Guid Id, Scene;
            public OrbSpawnerManager.ItemType Type;
            public DropPickup.State State;
            public Vector2 Position, Velocity;
            public float Expires;
        }

        private sealed class DropSource
        {
            public Guid Id, Scene;
            public DamageReciever Receiver;
            public int Index;
            public float Expires;
        }

        public EnemyLoot(SharedCampaign campaign, Harmony harmony)
        {
            instance = this;
            this.campaign = campaign;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(DamageReciever), "OnRecieveDamage"),
                prefix: new HarmonyMethod(typeof(EnemyLoot), "BeginDamage"),
                finalizer: new HarmonyMethod(typeof(EnemyLoot), "EndDamage"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(OrbSpawnerManager), "Spawn"),
                prefix: new HarmonyMethod(typeof(EnemyLoot), "CaptureDrop"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(OrbSpawner), "SpawnOrbs"),
                prefix: new HarmonyMethod(typeof(EnemyLoot), "BeginOrbAction"),
                finalizer: new HarmonyMethod(typeof(EnemyLoot), "RestoreSource"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PickupBase), "OnPoolSpawned"),
                prefix: new HarmonyMethod(typeof(EnemyLoot), "ForgetPooledPickup"));
        }

        public void StartSlot()
        {
            outgoing.Clear();
            incoming.Clear();
            seen.Clear();
            deaths.Clear();
            rotation = 0;
        }

        private static void BeginDamage(DamageReciever __instance, Damage __0, out DropSource __state)
        {
            __state = currentSource;
            currentSource = null;
            Guid scene, id;
            if (__instance.NoHealthLeft || __0.Amount < __instance.Health || !SharedCampaign.InCampaign() ||
                !SharedCombat.IdentifyDropSource(__instance, out scene, out id)) return;
            currentSource = new DropSource { Id = id, Scene = scene, Receiver = __instance,
                Expires = CoopClock.Now + Lifetime };
            instance.deaths[__0] = currentSource;
        }

        private static void EndDamage(Damage __0, DropSource __state)
        {
            if (currentSource != null && currentSource.Receiver)
            {
                if (currentSource.Receiver.NoHealthLeft) currentSource.Receiver = null;
                else instance.deaths.Remove(__0);
            }
            currentSource = __state;
        }

        private static void BeginOrbAction(IContext __0, out DropSource __state)
        {
            __state = currentSource;
            var context = __0 as IDamageContext;
            DropSource source;
            if (currentSource == null && context != null && instance.deaths.TryGetValue(context.Damage, out source))
                currentSource = source;
        }

        private static void RestoreSource(DropSource __state) { currentSource = __state; }

        internal static void SpawnAuthoredOrbs(OrbSpawner spawner, Guid scene, Guid id, IContext context)
        {
            var previous = currentSource;
            currentSource = new DropSource { Id = id, Scene = scene };
            try { spawner.SpawnOrbs(context); }
            finally { currentSource = previous; }
        }

        private static void ForgetPooledPickup(PickupBase __instance)
        {
            if (instance != null) instance.campaign.ForgetDrop(__instance);
        }

        private static bool CaptureDrop(OrbSpawnerManager __instance, OrbSpawnerManager.ItemType __0, Vector2 __1,
            Vector2 __2, DropPickup.State __3)
        {
            var source = currentSource;
            if (source == null || source.Receiver && !source.Receiver.NoHealthLeft || !SharedCampaign.InCampaign()) return true;
            Guid id = SharedCampaign.NamedId("enemy-loot/" + source.Id + "/" + source.Index++);
            if (instance.seen.ContainsKey(id)) return false;
            Guid room = CoopActions.SceneAt(__1);
            var drop = new Drop { Id = id, Scene = room == Guid.Empty ? source.Scene : room, Type = __0, State = __3, Position = __1, Velocity = __2,
                Expires = CoopClock.Now + Lifetime };
            if (!instance.Spawn(__instance, drop)) return true;
            instance.seen[id] = drop.Expires + 1f;
            if (instance.outgoing.Count == RetentionLimit) instance.outgoing.RemoveAt(0);
            instance.outgoing.Add(drop);
            return false;
        }

        private bool Spawn(OrbSpawnerManager manager, Drop drop)
        {
            GameObject prefab;
            switch (drop.Type)
            {
                case OrbSpawnerManager.ItemType.GreenExpOrb: prefab = manager.GreenExpOrb; break;
                case OrbSpawnerManager.ItemType.BlueExpOrb: prefab = manager.BlueExpOrb; break;
                case OrbSpawnerManager.ItemType.RedExpOrb: prefab = manager.RedExpOrb; break;
                case OrbSpawnerManager.ItemType.YellowExpOrb: prefab = manager.YellowExpOrb; break;
                case OrbSpawnerManager.ItemType.Health: prefab = manager.HealthPickup; break;
                case OrbSpawnerManager.ItemType.Energy: prefab = manager.EnergyPickup; break;
                default: return false;
            }
            if (!prefab) return false;
            var actor = (GameObject)InstantiateUtility.Instantiate(prefab, drop.Position, Quaternion.identity);
            actor.GetComponent<Rigidbody>().velocity = drop.Velocity;
            actor.GetComponent<DropPickup>().CurrentState = drop.State;
            var experience = actor.GetComponentInChildren<ExpOrbPickup>(true);
            if (experience) campaign.IdentifyDrop(experience, drop.Id);
            return true;
        }

        public void Write(BinaryWriter writer, float now)
        {
            outgoing.RemoveAll(drop => drop.Expires <= now);
            int count = Math.Min(outgoing.Count, PacketLimit);
            writer.Write((byte)count);
            for (int i = 0; i < count; i++)
            {
                var drop = outgoing[(rotation + i) % outgoing.Count];
                writer.Write(drop.Id.ToByteArray());
                writer.Write(drop.Scene.ToByteArray());
                writer.Write((byte)drop.Type);
                writer.Write((byte)drop.State);
                writer.Write(drop.Position.x); writer.Write(drop.Position.y);
                writer.Write(drop.Velocity.x); writer.Write(drop.Velocity.y);
                writer.Write(drop.Expires - now);
            }
            if (count != 0) rotation = (rotation + count) % outgoing.Count;
        }

        public void Read(BinaryReader reader, float now)
        {
            int count = reader.ReadByte();
            if (count > PacketLimit) throw new InvalidDataException("Too many enemy drops");
            for (int i = 0; i < count; i++)
            {
                var drop = new Drop { Id = new Guid(reader.ReadBytes(16)), Scene = new Guid(reader.ReadBytes(16)),
                    Type = (OrbSpawnerManager.ItemType)reader.ReadByte(), State = (DropPickup.State)reader.ReadByte(),
                    Position = new Vector2(ReadFinite(reader), ReadFinite(reader)), Velocity = new Vector2(ReadFinite(reader), ReadFinite(reader)) };
                float life = ReadFinite(reader);
                if (drop.Id == Guid.Empty || drop.Scene == Guid.Empty || drop.Type > OrbSpawnerManager.ItemType.Health ||
                    drop.State > DropPickup.State.Flashing || life <= 0 || life > Lifetime)
                    throw new InvalidDataException("Invalid enemy drop");
                if (seen.ContainsKey(drop.Id) || seen.Count >= 2 * RetentionLimit) continue;
                drop.Expires = now + life;
                seen.Add(drop.Id, drop.Expires + 1f);
                incoming.Add(drop);
            }
        }

        private static float ReadFinite(BinaryReader reader)
        {
            float value = reader.ReadSingle();
            if (float.IsNaN(value) || Mathf.Abs(value) > 1000000f) throw new InvalidDataException("Invalid enemy drop position");
            return value;
        }

        public void Update(SeinCharacter actor, float now)
        {
            foreach (var pair in deaths)
                if (pair.Value.Expires <= now) expiredDeaths.Add(pair.Key);
            foreach (var key in expiredDeaths) deaths.Remove(key);
            expiredDeaths.Clear();
            foreach (var pair in seen)
                if (pair.Value <= now) expired.Add(pair.Key);
            foreach (Guid id in expired) seen.Remove(id);
            expired.Clear();
            for (int i = incoming.Count - 1; i >= 0; i--)
            {
                var drop = incoming[i];
                if (drop.Expires <= now)
                {
                    incoming.RemoveAt(i);
                    continue;
                }
                if (!actor || !OrbSpawnerManager.Instance || !Scenes.Manager ||
                    ((Vector2)actor.Position - drop.Position).sqrMagnitude > 3600f) continue;
                var scene = Scenes.Manager.FindRuntimeSceneMetaData(new MoonGuid(drop.Scene.ToByteArray()));
                if (scene == null || !scene.IsInsideSceneBounds(drop.Position) ||
                    !Scenes.Manager.FindLoadedSceneRootFromPosition(drop.Position)) continue;
                if (Spawn(OrbSpawnerManager.Instance, drop)) incoming.RemoveAt(i);
            }
        }
    }
}
