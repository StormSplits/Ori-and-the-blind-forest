using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Core;
using Game;
using HarmonyLib;
using UnityEngine;

namespace OriCoop
{
    internal sealed class SharedCombat
    {
        private sealed class EnemyState
        {
            public RespawningPlaceholder Spawn;
            public Guid Id, Scene;
            public Enemy Actor;
            public bool IsReplica, Hidden, Scaled;
        }

        private struct EnemyFrame
        {
            public Guid Id, Animation;
            public Vector3 Position;
            public float Health, MaxHealth, AnimationTime;
            public byte Flags;
        }

        private struct Hit
        {
            public Guid Target;
            public int Sequence;
            public DamageType Type;
            public float Damage, Expiry;
            public Vector2 Force;
        }

        private const int FrameLimit = 10;
        private const int HitLimit = 6;
        private static readonly FieldInfo SpawnKilled = AccessTools.Field(typeof(RespawningPlaceholder), "m_isKilled");
        private static readonly FieldInfo RespawnPending = AccessTools.Field(typeof(RespawningPlaceholder), "m_needsToRespawn");
        private static readonly FieldInfo RespawnAt = AccessTools.Field(typeof(RespawningPlaceholder), "m_respawnTime");
        private static SharedCombat instance;
        private readonly bool host;
        private readonly Guid senderId = Guid.NewGuid();
        private readonly CoopActions coop;
        private readonly Dictionary<Guid, EnemyState> enemies = new Dictionary<Guid, EnemyState>();
        private readonly Dictionary<Entity, EnemyState> actors = new Dictionary<Entity, EnemyState>();
        private readonly List<EnemyState> visible = new List<EnemyState>();
        private readonly List<Hit> outgoing = new List<Hit>();
        private readonly Dictionary<Guid, TextureAnimation> animations = new Dictionary<Guid, TextureAnimation>();
        private Guid remoteSender;
        private int hitSequence, seenHit, rotation;
        private float nextAnimationScan;
        private float lastLocalAttack;
        private PlayerFrame peer;
        private SeinCharacter local;
        private Guid localScene;
        private bool dispatching;

        public bool TryIdentify(Enemy enemy, out Guid id)
        {
            EnemyState state;
            if (enemy && actors.TryGetValue(enemy, out state)) { id = state.Id; return true; }
            id = Guid.Empty;
            return false;
        }

        public SharedCombat(bool hosting, CoopActions coop, Harmony harmony)
        {
            instance = this;
            host = hosting;
            this.coop = coop;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(EntityDamageReciever), "OnRecieveDamage"),
                prefix: new HarmonyMethod(typeof(SharedCombat), "RouteDamage"));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Entity), "PlayerPosition"),
                postfix: new HarmonyMethod(typeof(SharedCombat), "TargetNearest"));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Entity), "IsSuspended"),
                postfix: new HarmonyMethod(typeof(SharedCombat), "SuspendReplica"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RespawningPlaceholder), "Spawn"),
                postfix: new HarmonyMethod(typeof(SharedCombat), "RegisterSpawn"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(EntityController), "OnAnimationEnd"),
                prefix: new HarmonyMethod(typeof(SharedCombat), "AllowAnimationLogic"));
            harmony.Patch(AccessTools.PropertyGetter(typeof(EntityController), "NearSein"),
                postfix: new HarmonyMethod(typeof(SharedCombat), "NearEitherPlayer"));
        }

        private static void RegisterSpawn(RespawningPlaceholder __instance)
        {
            if (instance != null) instance.AddSpawn(__instance);
        }

        private void AddSpawn(RespawningPlaceholder spawn)
        {
            if (!spawn || !spawn.IsGuidInitialized() || !(spawn.CurrentEntity is Enemy)) return;
            var root = SceneRoot.FindFromTransform(spawn.transform);
            if (!root || root.MetaData == null) return;
            Guid scene = new Guid(root.MetaData.SceneMoonGuid.ToByteArray());
            Guid id = new Guid(spawn.MoonGuid.ToByteArray());
            EnemyState state;
            if (!enemies.TryGetValue(id, out state))
            {
                state = new EnemyState { Spawn = spawn, Id = id, Scene = scene };
                enemies.Add(id, state);
            }
            if (!ReferenceEquals(state.Actor, null)) actors.Remove(state.Actor);
            state.Spawn = spawn;
            state.Actor = (Enemy)spawn.CurrentEntity;
            state.Hidden = false;
            state.Scaled = false;
            actors[state.Actor] = state;
        }

        private static void SuspendReplica(Entity __instance, ref bool __result)
        {
            EnemyState state;
            if (instance != null && instance.actors.TryGetValue(__instance, out state) && state.IsReplica) __result = true;
        }

        private static bool AllowAnimationLogic(EntityController __instance)
        {
            EnemyState state;
            return instance == null || !__instance.Entity || !instance.actors.TryGetValue(__instance.Entity, out state) || !state.IsReplica;
        }

        private static void TargetNearest(Entity __instance, ref Vector3 __result)
        {
            var combat = instance;
            EnemyState state;
            if (combat == null || combat.peer == null || !combat.peer.Active ||
                !combat.actors.TryGetValue(__instance, out state) || state.IsReplica || state.Scene != combat.peer.Scene) return;
            Vector3 position = CoopActions.Position(combat.peer);
            if ((__instance.Position - position).sqrMagnitude < (__instance.Position - __result).sqrMagnitude)
                __result = position;
        }

        private static void NearEitherPlayer(EntityController __instance, ref bool __result)
        {
            var combat = instance;
            EnemyState state;
            if (__result || combat == null || !combat.local || combat.peer == null || !combat.peer.Active ||
                !__instance.Entity || !combat.actors.TryGetValue(__instance.Entity, out state) || state.IsReplica || state.Scene != combat.peer.Scene) return;
            __result = (__instance.Entity.Position - CoopActions.Position(combat.peer)).sqrMagnitude < 144f;
        }

        private static bool PlayerHit(DamageType type)
        {
            switch (type)
            {
                case DamageType.Bash: case DamageType.Stomp: case DamageType.StompBlast:
                case DamageType.SpiritFlame: case DamageType.SpiritFlameSplatter: case DamageType.ChargeFlame:
                case DamageType.Grenade: case DamageType.GrenadeSplatter: case DamageType.Nova:
                    return true;
                default: return false;
            }
        }

        private static bool RouteDamage(EntityDamageReciever __instance, Damage __0)
        {
            var combat = instance;
            EnemyState state;
            if (combat == null || !combat.local || !__instance.Entity || combat.dispatching ||
                !combat.actors.TryGetValue(__instance.Entity, out state)) return true;
            if (!state.IsReplica)
            {
                if (PlayerHit(__0.Type) && combat.peer != null && combat.peer.Active && combat.peer.Attacking &&
                    state.Scene == combat.peer.Scene && (state.Actor.Position - CoopActions.Position(combat.peer)).sqrMagnitude < 400f)
                    __0.SetAmount(__0.Amount * (combat.coop.Loadout == CoopLoadout.Combat ? 1.35f : 1.18f));
                return true;
            }
            if (PlayerHit(__0.Type) && __0.Amount > 0 && combat.outgoing.Count < HitLimit)
            {
                combat.outgoing.Add(new Hit { Target = state.Id, Sequence = ++combat.hitSequence,
                    Type = __0.Type, Damage = Mathf.Min(__0.Amount, 128f), Force = Vector2.ClampMagnitude(__0.Force, 120f),
                    Expiry = Time.realtimeSinceStartup + 1.5f });
            }
            return false;
        }

        public void Update(SeinCharacter player, PlayerFrame remote)
        {
            local = player;
            peer = remote;
            visible.Clear();
            if (!local) return;
            localScene = CoopActions.SceneAt(local.Position);
            if (Core.Input.SpiritFlame.OnPressed) lastLocalAttack = Time.realtimeSinceStartup;
            foreach (var spawn in RespawningPlaceholder.All)
            {
                EnemyState state;
                if (!spawn || !spawn.IsGuidInitialized()) continue;
                Guid id = new Guid(spawn.MoonGuid.ToByteArray());
                if (!enemies.TryGetValue(id, out state) || !ReferenceEquals(state.Spawn, spawn))
                {
                    AddSpawn(spawn);
                    if (!enemies.TryGetValue(id, out state) || !ReferenceEquals(state.Spawn, spawn)) continue;
                }
                bool peerOwnsScene = peer != null && peer.Active && peer.Scene == state.Scene &&
                    (CoopActions.Position(peer) - state.Spawn.Position).sqrMagnitude < 3600f;
                bool replica = peerOwnsScene && (!host || localScene != state.Scene);
                if (state.IsReplica && !replica && state.Hidden && state.Actor && state.Actor.DamageReciever.NoHealthLeft)
                {
                    spawn.DestroyCurrentInstance();
                    actors.Remove(state.Actor);
                    state.Actor = null;
                    SpawnKilled.SetValue(spawn, true);
                    bool respawn = spawn.RespawnOnTimeout && spawn.RespawnTime > 0f;
                    RespawnPending.SetValue(spawn, respawn);
                    if (respawn) RespawnAt.SetValue(spawn, GameController.Instance.GameTime + spawn.RespawnTime);
                }
                state.IsReplica = replica;
                if (!replica && state.Actor && !state.Scaled && state.Actor.DamageReciever &&
                    (state.Actor.Position - local.Position).sqrMagnitude < 3600f)
                {
                    if (peer != null && peer.Active)
                    {
                        float scale = coop.Difficulty == CoopDifficulty.Casual ? 1f : coop.Difficulty == CoopDifficulty.Hardcore ? 1.65f : 1.28f;
                        state.Actor.DamageReciever.MaxHealth *= scale;
                        state.Actor.DamageReciever.Health *= scale;
                        state.Scaled = true;
                    }
                }
                if (!replica && !host && state.Scene != localScene) continue;
                if (!replica && (state.Spawn.Position - local.Position).sqrMagnitude < 3600f && (state.Actor || spawn.EntityIsDead))
                    visible.Add(state);
            }
        }

        public void Write(BinaryWriter writer, float now)
        {
            writer.Write(senderId.ToByteArray());
            writer.Write(remoteSender.ToByteArray());
            writer.Write(seenHit);
            int count = Math.Min(visible.Count, FrameLimit);
            writer.Write((byte)count);
            for (int i = 0; i < count; i++)
            {
                var state = visible[(rotation + i) % visible.Count];
                WriteEnemy(writer, state);
            }
            if (visible.Count > 0) rotation = (rotation + count) % visible.Count;
            writer.Write((byte)outgoing.Count);
            foreach (var hit in outgoing)
            {
                writer.Write(hit.Sequence);
                writer.Write(hit.Target.ToByteArray());
                writer.Write((byte)hit.Type);
                writer.Write(hit.Expiry >= now ? hit.Damage : 0f);
                writer.Write(hit.Force.x);
                writer.Write(hit.Force.y);
            }
        }

        private static void WriteEnemy(BinaryWriter writer, EnemyState state)
        {
            Enemy actor = state.Actor;
            bool dead = state.Spawn.EntityIsDead || !actor || !actor.DamageReciever || actor.DamageReciever.NoHealthLeft;
            Guid animationId = Guid.Empty;
            float time = 0f;
            bool facing = false;
            if (actor && actor.Animation && actor.SpriteAnimator)
            {
                var animation = actor.SpriteAnimator.CurrentAnimation;
                if (animation && animation.FrameGuids.Count > 0)
                {
                    animationId = new Guid(animation.FrameGuids[0].ToByteArray());
                    time = actor.SpriteAnimator.CurrentAnimationTime;
                }
                facing = actor.SpriteMirror && actor.FaceLeft;
            }
            Vector3 position = actor ? actor.Position : state.Spawn.Position;
            writer.Write(state.Id.ToByteArray());
            writer.Write((byte)((dead ? 1 : 0) | (facing ? 2 : 0)));
            writer.Write(position.x); writer.Write(position.y); writer.Write(position.z);
            writer.Write(dead ? 0f : actor.DamageReciever.Health);
            writer.Write(dead ? 0f : actor.DamageReciever.MaxHealth);
            writer.Write(animationId.ToByteArray());
            writer.Write(time);
        }

        public void Read(BinaryReader reader)
        {
            Guid sender = new Guid(reader.ReadBytes(16));
            Guid ackSender = new Guid(reader.ReadBytes(16));
            int ack = reader.ReadInt32();
            if (ackSender == senderId && ack >= 0 && ack <= hitSequence) outgoing.RemoveAll(hit => hit.Sequence <= ack);
            bool newSender = sender != remoteSender;
            if (newSender) { remoteSender = sender; seenHit = 0; }
            int count = reader.ReadByte();
            if (count > FrameLimit) throw new InvalidDataException("Too many enemy snapshots");
            for (int i = 0; i < count; i++)
            {
                var frame = new EnemyFrame { Id = new Guid(reader.ReadBytes(16)), Flags = reader.ReadByte(),
                    Position = new Vector3(ReadFinite(reader), ReadFinite(reader), ReadFinite(reader)),
                    Health = ReadFinite(reader), MaxHealth = ReadFinite(reader), Animation = new Guid(reader.ReadBytes(16)), AnimationTime = ReadFinite(reader) };
                ApplyEnemy(frame);
            }
            int hits = reader.ReadByte();
            if (hits > HitLimit) throw new InvalidDataException("Too many attack requests");
            for (int i = 0; i < hits; i++)
            {
                var hit = new Hit { Sequence = reader.ReadInt32(), Target = new Guid(reader.ReadBytes(16)), Type = (DamageType)reader.ReadByte(),
                    Damage = ReadFinite(reader), Force = new Vector2(ReadFinite(reader), ReadFinite(reader)) };
                if (newSender && i == 0 && hit.Sequence > 0) seenHit = hit.Sequence - 1;
                if (hit.Sequence <= seenHit) continue;
                if (hit.Sequence != seenHit + 1 || !PlayerHit(hit.Type)) throw new InvalidDataException("Invalid attack request");
                seenHit = hit.Sequence;
                ApplyHit(hit);
            }
        }

        private static float ReadFinite(BinaryReader reader)
        {
            float value = reader.ReadSingle();
            if (float.IsNaN(value) || Mathf.Abs(value) > 1000000f) throw new InvalidDataException("Invalid combat state");
            return value;
        }

        private void ApplyHit(Hit hit)
        {
            EnemyState state;
            if (!local || peer == null || !peer.Active || hit.Damage <= 0 ||
                !enemies.TryGetValue(hit.Target, out state) || state.IsReplica || !state.Actor || !state.Actor.DamageReciever ||
                state.Actor.DamageReciever.NoHealthLeft || state.Scene != peer.Scene ||
                (state.Actor.Position - CoopActions.Position(peer)).sqrMagnitude > 1600f) return;
            float scale = Time.realtimeSinceStartup - lastLocalAttack < 0.45f ? 1.18f : 1f;
            var damage = new Damage(Mathf.Clamp(hit.Damage, 0f, 128f) * scale, Vector2.ClampMagnitude(hit.Force, 120f),
                state.Actor.Position, hit.Type, local.gameObject);
            dispatching = true;
            try { state.Actor.DamageReciever.OnRecieveDamage(damage); }
            finally { dispatching = false; }
        }

        private void ApplyEnemy(EnemyFrame frame)
        {
            EnemyState state;
            if (!local || !enemies.TryGetValue(frame.Id, out state) || !state.IsReplica || !state.Actor || !state.Actor.DamageReciever) return;
            var actor = state.Actor;
            if ((frame.Flags & 1) != 0)
            {
                actor.DamageReciever.Health = 0f;
                actor.gameObject.SetActive(false);
                state.Hidden = true;
                return;
            }
            if (state.Hidden)
            {
                actor.gameObject.SetActive(true);
                state.Hidden = false;
            }
            if (frame.MaxHealth <= 0f || frame.Health <= 0f || frame.Health > frame.MaxHealth) return;
            state.Scaled = true;
            actor.DamageReciever.MaxHealth = frame.MaxHealth;
            actor.DamageReciever.Health = frame.Health;
            actor.Position = (frame.Position - actor.Position).sqrMagnitude > 64f ? frame.Position : Vector3.Lerp(actor.Position, frame.Position, 0.6f);
            if (!actor.Animation || !actor.SpriteAnimator || !actor.SpriteMirror) return;
            actor.FaceLeft = (frame.Flags & 2) != 0;
            if (frame.Animation == Guid.Empty) return;
            TextureAnimation clip;
            if (!animations.TryGetValue(frame.Animation, out clip) || !clip)
            {
                float now = Time.realtimeSinceStartup;
                if (now >= nextAnimationScan)
                {
                    nextAnimationScan = now + 1f;
                    animations.Clear();
                    foreach (TextureAnimation candidate in Resources.FindObjectsOfTypeAll(typeof(TextureAnimation)))
                        if (candidate.FrameGuids.Count != 0) animations[new Guid(candidate.FrameGuids[0].ToByteArray())] = candidate;
                }
                animations.TryGetValue(frame.Animation, out clip);
            }
            if (clip && actor.SpriteAnimator.CurrentAnimation != clip)
                actor.SpriteAnimator.TextureAnimator.SetAnimation(clip);
            if (clip) actor.SpriteAnimator.CurrentAnimationTime = Mathf.Max(0f, frame.AnimationTime);
        }
    }
}
