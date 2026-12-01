using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace OriCoop
{
    internal sealed class SharedSceneMotion
    {
        private sealed class Shot
        {
            public Guid Id, Source;
            public Projectile Projectile;
            public ProjectileSpawner Spawner;
            public float LastSeen;
        }

        private sealed class Platform
        {
            public Guid Id;
            public SinMovingPlatform Motion;
        }

        private const int ShotLimit = 12, PlatformLimit = 16;
        private static readonly FieldInfo PlatformTime = AccessTools.Field(typeof(SinMovingPlatform), "m_time");
        private static SharedSceneMotion instance;
        private readonly bool host;
        private readonly SharedCombat combat;
        private readonly List<Shot> localShots = new List<Shot>();
        private readonly Dictionary<Guid, Shot> replicas = new Dictionary<Guid, Shot>();
        private readonly Dictionary<Projectile, Guid> replicaProjectiles = new Dictionary<Projectile, Guid>();
        private readonly Dictionary<Guid, ProjectileSpawner> spawners = new Dictionary<Guid, ProjectileSpawner>();
        private readonly List<ProjectileSpawner> registered = new List<ProjectileSpawner>();
        private readonly Dictionary<Guid, Platform> platforms = new Dictionary<Guid, Platform>();
        private readonly List<Platform> publishing = new List<Platform>();
        private bool replaying;
        private PlayerFrame peer;
        private SeinCharacter local;
        private Guid localScene;
        private int platformRotation;
        private float nextIndex;

        public SharedSceneMotion(bool host, SharedCombat combat, Harmony harmony)
        {
            this.host = host;
            this.combat = combat;
            instance = this;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ProjectileSpawner), "Awake"),
                postfix: new HarmonyMethod(typeof(SharedSceneMotion), "SpawnerAwake"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ProjectileSpawner), "SpawnProjectile"),
                postfix: new HarmonyMethod(typeof(SharedSceneMotion), "Spawned"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ProjectileSpawner), "OnTimedTrigger"),
                prefix: new HarmonyMethod(typeof(SharedSceneMotion), "LocalTrigger"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SpawnProjectileAction), "Perform"),
                prefix: new HarmonyMethod(typeof(SharedSceneMotion), "LocalAction"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ProjectileSpawner), "AimAt"),
                postfix: new HarmonyMethod(typeof(SharedSceneMotion), "AimAtClosest"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ProjectileDamageDealer), "DealDamage"),
                prefix: new HarmonyMethod(typeof(SharedSceneMotion), "ApplyDamage"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Projectile), "OnPoolSpawned"),
                postfix: new HarmonyMethod(typeof(SharedSceneMotion), "ProjectileReused"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SinMovingPlatform), "Start"),
                postfix: new HarmonyMethod(typeof(SharedSceneMotion), "RegisterPlatform"));
        }

        public void StartSlot()
        {
            localShots.Clear();
            foreach (var shot in replicas.Values)
                if (shot.Projectile) InstantiateUtility.Destroy(shot.Projectile.gameObject);
            replicas.Clear();
            replicaProjectiles.Clear();
            spawners.Clear();
            publishing.Clear();
            nextIndex = 0;
            local = null;
            peer = null;
        }

        private static void SpawnerAwake(ProjectileSpawner __instance)
        {
            if (instance != null) instance.registered.Add(__instance);
        }

        private Guid SourceId(ProjectileSpawner spawner)
        {
            if (!spawner) return Guid.Empty;
            var enemy = spawner.GetComponentInParent<Enemy>();
            if (enemy)
            {
                Guid id;
                if (!combat.TryIdentify(enemy, out id)) return Guid.Empty;
                var path = spawner.transform;
                string key = "spawner/" + id.ToString("N");
                while (path && path != enemy.transform)
                {
                    key += "/" + path.GetSiblingIndex();
                    path = path.parent;
                }
                return SharedCampaign.NamedId(key);
            }
            return spawner.IsGuidInitialized() ? new Guid(spawner.MoonGuid.ToByteArray()) : Guid.Empty;
        }

        private static void Spawned(ProjectileSpawner __instance, Projectile __result)
        {
            var motion = instance;
            if (motion == null || !motion.local || motion.replaying || !__result) return;
            Guid source = motion.SourceId(__instance);
            if (source == Guid.Empty) return;
            if (motion.IsReplica(__instance.transform.position)) return;
            motion.spawners[source] = __instance;
            motion.localShots.Add(new Shot { Id = Guid.NewGuid(), Source = source, Projectile = __result, Spawner = __instance });
        }

        private static bool LocalTrigger(ProjectileSpawner __instance)
        {
            var motion = instance;
            return motion == null || !motion.local || motion.SourceId(__instance) == Guid.Empty || !motion.IsReplica(__instance.transform.position);
        }

        private static bool LocalAction(SpawnProjectileAction __instance)
        {
            return !__instance.Spawner || LocalTrigger(__instance.Spawner);
        }

        private static void AimAtClosest(ProjectileSpawner __instance, Transform __0)
        {
            var motion = instance;
            if (motion == null || !motion.local || !__0 || motion.peer == null || !motion.peer.Active ||
                __0.root != motion.local.transform.root || !__instance.GetComponentInParent<Enemy>() ||
                CoopActions.SceneAt(__instance.transform.position) != motion.peer.Scene) return;
            Vector3 position = __instance.transform.position;
            Vector3 guest = CoopActions.Position(motion.peer);
            if ((guest - position).sqrMagnitude < (__0.position - position).sqrMagnitude)
                __instance.Direction = (guest - position).normalized;
        }

        private static bool ApplyDamage(ProjectileDamageDealer __instance, GameObject __0)
        {
            var motion = instance;
            if (motion == null || !motion.local || !__0) return true;
            var projectile = __instance.GetComponent<Projectile>();
            if (!projectile || !motion.replicaProjectiles.ContainsKey(projectile)) return true;
            return __0.transform == motion.local.transform || __0.transform.IsChildOf(motion.local.transform);
        }

        private static void ProjectileReused(Projectile __instance)
        {
            var motion = instance;
            if (motion == null) return;
            Guid id;
            if (motion.replicaProjectiles.TryGetValue(__instance, out id))
            {
                motion.replicaProjectiles.Remove(__instance);
                motion.replicas.Remove(id);
            }
            motion.localShots.RemoveAll(shot => shot.Projectile == __instance);
        }

        private static void RegisterPlatform(SinMovingPlatform __instance)
        {
            if (instance == null || !__instance.IsGuidInitialized()) return;
            var id = new Guid(__instance.MoonGuid.ToByteArray());
            instance.platforms[id] = new Platform { Id = id, Motion = __instance };
        }

        private bool IsReplica(Vector3 position)
        {
            return peer != null && peer.Active && (!host || localScene != peer.Scene) && peer.Scene == CoopActions.SceneAt(position) &&
                (position - CoopActions.Position(peer)).sqrMagnitude < 3600f;
        }

        public void Update(SeinCharacter player, PlayerFrame remote, float now)
        {
            local = player;
            peer = remote;
            publishing.Clear();
            localScene = local ? CoopActions.SceneAt(local.Position) : Guid.Empty;
            if (now < nextIndex) return;
            nextIndex = now + 0.3f;
            registered.RemoveAll(spawner => !spawner);
            spawners.Clear();
            foreach (var spawner in registered)
            {
                var id = SourceId(spawner);
                if (id != Guid.Empty) spawners[id] = spawner;
            }
            localShots.RemoveAll(shot => !shot.Projectile || !shot.Projectile.gameObject.activeInHierarchy || !shot.Spawner ||
                IsReplica(shot.Spawner.transform.position));
            foreach (var shot in new List<Shot>(replicas.Values))
            {
                if (local && peer != null && peer.Active && now - shot.LastSeen < 1.1f && shot.Projectile && shot.Projectile.gameObject.activeInHierarchy)
                    continue;
                if (shot.Projectile)
                {
                    if (shot.Projectile.gameObject.activeInHierarchy) InstantiateUtility.Destroy(shot.Projectile.gameObject);
                    replicaProjectiles.Remove(shot.Projectile);
                }
                replicas.Remove(shot.Id);
            }
        }

        public void Write(BinaryWriter writer)
        {
            int shotCount = local ? Math.Min(localShots.Count, ShotLimit) : 0;
            writer.Write((byte)shotCount);
            for (int i = localShots.Count - shotCount; i < localShots.Count; i++)
            {
                var shot = localShots[i];
                writer.Write(shot.Id.ToByteArray());
                writer.Write(shot.Source.ToByteArray());
                bool alive = shot.Projectile && shot.Projectile.gameObject.activeInHierarchy;
                writer.Write(alive);
                if (!alive) continue;
                WriteVector(writer, shot.Projectile.Position);
                WriteVector(writer, shot.Projectile.SpeedVector);
                writer.Write(shot.Projectile.Gravity);
                var damage = shot.Projectile.GetComponent<ProjectileDamageDealer>();
                writer.Write(damage ? damage.Damage : 0f);
            }
            publishing.Clear();
            if (local && localScene != Guid.Empty)
            {
                foreach (var platform in platforms.Values)
                    if (platform.Motion && platform.Motion.gameObject.activeInHierarchy &&
                        !IsReplica(platform.Motion.transform.position) && (platform.Motion.transform.position - local.Position).sqrMagnitude < 3600f)
                        publishing.Add(platform);
            }
            int platformCount = Math.Min(publishing.Count, PlatformLimit);
            writer.Write((byte)platformCount);
            for (int i = 0; i < platformCount; i++)
            {
                var platform = publishing[(platformRotation + i) % publishing.Count];
                writer.Write(platform.Id.ToByteArray());
                writer.Write((float)PlatformTime.GetValue(platform.Motion));
            }
            if (publishing.Count != 0) platformRotation = (platformRotation + platformCount) % publishing.Count;
        }

        public void Read(BinaryReader reader, float now)
        {
            int count = reader.ReadByte();
            if (count > ShotLimit) throw new InvalidDataException("Too many projectile snapshots");
            for (int i = 0; i < count; i++)
            {
                var id = new Guid(reader.ReadBytes(16));
                var source = new Guid(reader.ReadBytes(16));
                bool alive = reader.ReadBoolean();
                if (!alive) continue;
                Vector3 position = ReadVector(reader);
                Vector3 velocity = ReadVector(reader);
                float gravity = ReadFloat(reader);
                float damage = ReadFloat(reader);
                if (!local || peer == null || !peer.Active || (local.Position - position).sqrMagnitude > 2500f) continue;
                ProjectileSpawner spawner;
                if (!spawners.TryGetValue(source, out spawner) || !spawner || !spawner.Projectile ||
                    (CoopActions.Position(peer) - spawner.transform.position).sqrMagnitude > 3600f) continue;
                if (!IsReplica(spawner.transform.position)) continue;
                Shot shot;
                if (!replicas.TryGetValue(id, out shot))
                {
                    replaying = true;
                    Projectile replica;
                    try { replica = spawner.SpawnProjectile(); }
                    finally { replaying = false; }
                    if (!replica) continue;
                    shot = new Shot { Id = id, Source = source, Spawner = spawner, Projectile = replica };
                    replicas.Add(id, shot);
                    replicaProjectiles[replica] = id;
                }
                shot.LastSeen = now;
                if (!shot.Projectile || !shot.Projectile.gameObject.activeInHierarchy) continue;
                shot.Projectile.Position = position;
                shot.Projectile.SpeedVector = Vector3.ClampMagnitude(velocity, 150f);
                shot.Projectile.Gravity = Mathf.Clamp(gravity, -150f, 150f);
                var receiver = shot.Projectile.GetComponent<ProjectileDamageDealer>();
                if (receiver) receiver.Damage = Mathf.Clamp(damage, 0f, 200f);
            }
            int changes = reader.ReadByte();
            if (changes > PlatformLimit) throw new InvalidDataException("Too many moving platform snapshots");
            for (int i = 0; i < changes; i++)
            {
                Guid id = new Guid(reader.ReadBytes(16));
                float phase = ReadFloat(reader);
                Platform platform;
                if (!local || !platforms.TryGetValue(id, out platform) || !platform.Motion || !platform.Motion.gameObject.activeInHierarchy ||
                    !IsReplica(platform.Motion.transform.position)) continue;
                float localPhase = (float)PlatformTime.GetValue(platform.Motion);
                if (Mathf.Abs(localPhase - phase) < 0.03f) continue;
                PlatformTime.SetValue(platform.Motion, Mathf.Abs(localPhase - phase) > 1f ? phase : Mathf.Lerp(localPhase, phase, 0.25f));
                platform.Motion.UpdatePosition();
            }
        }

        private static void WriteVector(BinaryWriter writer, Vector3 vector)
        {
            writer.Write(vector.x); writer.Write(vector.y); writer.Write(vector.z);
        }

        private static Vector3 ReadVector(BinaryReader reader)
        {
            return new Vector3(ReadFloat(reader), ReadFloat(reader), ReadFloat(reader));
        }

        private static float ReadFloat(BinaryReader reader)
        {
            float result = reader.ReadSingle();
            if (float.IsNaN(result) || Mathf.Abs(result) > 1000000f) throw new InvalidDataException("Invalid scene motion value");
            return result;
        }
    }
}
