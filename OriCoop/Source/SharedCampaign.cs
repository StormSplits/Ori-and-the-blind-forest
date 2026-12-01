using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Core;
using Game;
using HarmonyLib;
using Sein.World;
using UnityEngine;

namespace OriCoop
{
    internal sealed class SharedCampaign
    {
        private const uint SaveTrailer = 0x3253434f;
        internal static readonly AbilityType[] CoreAbilities =
        {
            AbilityType.SpiritFlame, AbilityType.WallJump, AbilityType.ChargeFlame, AbilityType.DoubleJump,
            AbilityType.Bash, AbilityType.Stomp, AbilityType.Glide, AbilityType.Climb, AbilityType.ChargeJump,
            AbilityType.Dash, AbilityType.Grenade
        };
        private static readonly FieldInfo MapFaces = AccessTools.Field(typeof(RuntimeGameWorldArea), "m_worldAreaStates");
        private static readonly FieldInfo SpawnedPickup = AccessTools.Field(typeof(CollectablePlaceholder), "m_instance");
        private static readonly FieldInfo PuzzleSolved = AccessTools.Field(typeof(TimedDoor), "m_isSolved");
        private static SharedCampaign instance;
        private WorldReplication replication;
        private readonly WorldReplication[] worlds = new WorldReplication[LobbyState.SlotCount];
        private readonly string profile;
        private int activeSlot;
        private readonly SharedProgress progress;
        private readonly int role;
        private readonly Dictionary<Guid, PickupBase> pickupTouches = new Dictionary<Guid, PickupBase>();
        private readonly Dictionary<PickupBase, Guid> spawnIds = new Dictionary<PickupBase, Guid>();
        private readonly Dictionary<Guid, int> doorInserts = new Dictionary<Guid, int>();
        private readonly Dictionary<Guid, Entity> breakables = new Dictionary<Guid, Entity>();
        private readonly Dictionary<Guid, TimedDoor> puzzles = new Dictionary<Guid, TimedDoor>();
        private int appliedRevision;
        private int checkpointRevision;
        private float nextDiscovery;
        private bool applying;

        public WorldJournal Journal { get { return replication.Journal; } }
        public int HostRevision { get { return replication.HostRevision; } }
        public bool CompleteWellChallenge(Guid well) { return role == 1 && replication.Propose(new WorldChange(WorldKind.WellChallenge, well, 1)); }
        internal bool Commit(WorldKind kind, Guid entity, int value = 1) { return replication.Propose(new WorldChange(kind, entity, value)); }
        internal void IdentifyDrop(ExpOrbPickup pickup, Guid id) { spawnIds[pickup] = id; }
        internal void ForgetDrop(PickupBase pickup) { spawnIds.Remove(pickup); }

        public SharedCampaign(bool hosting, string profile, Harmony harmony)
        {
            instance = this;
            role = hosting ? 1 : 2;
            this.profile = profile;
            worlds[0] = replication = new WorldReplication(hosting, profile);
            progress = new SharedProgress(this, hosting, harmony);
            Patch(harmony, typeof(SeinPickupProcessor), "OnCollectKeystonePickup", "CollectPickup");
            Patch(harmony, typeof(SeinPickupProcessor), "OnCollectMapStonePickup", "CollectPickup");
            Patch(harmony, typeof(SeinPickupProcessor), "OnCollectMaxEnergyContainerPickup", "CollectPickup");
            Patch(harmony, typeof(SeinPickupProcessor), "OnCollectMaxHealthContainerPickup", "CollectPickup");
            Patch(harmony, typeof(SeinPickupProcessor), "OnCollectSkillPointPickup", "CollectPickup");
            Patch(harmony, typeof(SeinPickupProcessor), "OnCollectExpOrbPickup", "CollectPickup");
            Patch(harmony, typeof(PickupBase), "FixedUpdate", "PickupFixedUpdate");
            Patch(harmony, typeof(PickupBase), "OnPoolSpawned", null, "PickupReused");
            Patch(harmony, typeof(CollectablePlaceholder), "Instantiate", null, "PickupInstantiated");
            Patch(harmony, typeof(DoorWithSlots), "FixedUpdate", "KeystoneDoorUpdate");
            Patch(harmony, typeof(EnergyDoor), "FixedUpdate", "EnergyDoorUpdate");
            Patch(harmony, typeof(MapStone), "FixedUpdate", "MapAltarUpdate");
            Patch(harmony, typeof(GameController), "CreateCheckpoint", "BeforeCheckpoint", "AfterCheckpoint");
            Patch(harmony, typeof(RestoreCheckpointController), "RestoreCheckpoint", null, "AfterRestore");
            Patch(harmony, typeof(SaveGameController), "LoadFromReader", null, "ReadSaveTrailer");
            Patch(harmony, typeof(GameController), "OnGameReset", null, "ResetCampaign");
            Patch(harmony, typeof(TeleporterController), "Activate", null, "SpiritWellActivated");
            Patch(harmony, typeof(SavePedestal), "SaveOnPedestal", null, "SpiritWellSaved");
            Patch(harmony, typeof(SetSeinWorldStateAction), "Perform", null, "StoryChanged");
            Patch(harmony, typeof(Lever), "OnPushLeverLeft", null, "LeverMoved");
            Patch(harmony, typeof(Lever), "OnPushLeverRight", null, "LeverMoved");
            Patch(harmony, typeof(Lever), "OnPushLeverMiddle", null, "LeverMoved");
            Patch(harmony, typeof(TimedDoor), "Awake", null, "PuzzleAwake");
            Patch(harmony, typeof(TimedDoor), "PuzzleSolved", null, "PuzzleCompleted");
            Patch(harmony, typeof(Entity), "Awake", null, "EntityAwake");
            Patch(harmony, typeof(EntityDamageReciever), "OnRecieveDamage", null, "DestructibleDamaged");
        }

        private static bool EnergyDoorUpdate(EnergyDoor __instance)
        {
            if (!InCampaign() || !__instance.IsGuidInitialized() || __instance.AmountOfEnergyRequired < 1) return true;
            var world = instance;
            Guid id = Entity(__instance);
            int receipt;
            if (world.Journal.TryGet(WorldKind.EnergyDoor, id, out receipt))
            {
                if (__instance.CurrentState != EnergyDoor.State.Opened)
                {
                    if (__instance.CurrentState == EnergyDoor.State.Highlighted && Characters.Ori) __instance.Unhighlight();
                    __instance.AmountOfEnergyUsed = receipt >> 2;
                    __instance.CurrentState = EnergyDoor.State.Opened;
                    if (__instance.OnOpenedAction) __instance.OnOpenedAction.Perform(null);
                    world.doorInserts.Remove(id);
                }
                return true;
            }
            if (__instance.CurrentState != EnergyDoor.State.Highlighted) return true;
            if (!__instance.SeinInRange || !Characters.Sein.Controller.CanMove)
            {
                world.doorInserts.Remove(id);
                if (Characters.Ori) __instance.Unhighlight();
                __instance.CurrentState = EnergyDoor.State.Normal;
                return false;
            }
            if (Characters.Sein.IsSuspended || !Core.Input.SpiritFlame.OnPressed) return true;
            int price = __instance.AmountOfEnergyRequired;
            if (!Characters.Sein.Energy.CanAfford(price))
            {
                if (__instance.OnFailAction) __instance.OnFailAction.Perform(null);
                if (UI.SeinUI) UI.SeinUI.ShakeEnergyOrbBar();
                world.doorInserts.Remove(id);
                return false;
            }
            int inserted;
            world.doorInserts.TryGetValue(id, out inserted);
            inserted = Math.Min(inserted + 1, price);
            world.doorInserts[id] = inserted;
            if (__instance.PlaceSlotSoundProvider)
                Sound.Play(__instance.PlaceSlotSoundProvider.GetSound(null), __instance.transform.position, null);
            if (inserted == price) world.replication.Propose(new WorldChange(WorldKind.EnergyDoor, id, price * 4 + world.role));
            return false;
        }

        private static bool PermanentLever(Lever lever)
        {
            return lever.LeverType == Lever.LeverMode.LeftRightToggle || lever.LeverType == Lever.LeverMode.LeftMiddleRightStay;
        }

        private static void LeverMoved(Lever __instance)
        {
            if (!InCampaign() || instance.applying || !PermanentLever(__instance)) return;
            Guid id = Entity(__instance);
            if (id != Guid.Empty) instance.replication.Propose(new WorldChange(WorldKind.Lever, id, (int)__instance.Direction));
        }

        private static void PuzzleAwake(TimedDoor __instance)
        {
            if (instance != null && __instance.IsGuidInitialized()) instance.puzzles[Entity(__instance)] = __instance;
        }

        private static void PuzzleCompleted(TimedDoor __instance)
        {
            if (!InCampaign() || instance.applying || !__instance.IsGuidInitialized() || !(bool)PuzzleSolved.GetValue(__instance)) return;
            instance.replication.Propose(new WorldChange(WorldKind.TimedPuzzle, Entity(__instance), 1));
        }

        private static bool IsDestructible(Entity entity)
        {
            return entity && (entity is ChargeFlameWall || entity is StompableFloor || entity is ProjectileExplodeWall || entity is PetrifiedPlant);
        }

        private static void EntityAwake(Entity __instance)
        {
            if (instance != null && IsDestructible(__instance) && __instance.IsGuidInitialized())
                instance.breakables[Entity(__instance)] = __instance;
        }

        private static void DestructibleDamaged(EntityDamageReciever __instance)
        {
            if (!InCampaign() || instance.applying || !IsDestructible(__instance.Entity) ||
                !__instance.Entity.IsGuidInitialized() || !__instance.NoHealthLeft) return;
            instance.replication.Propose(new WorldChange(WorldKind.Destructible, Entity(__instance.Entity), 1));
        }

        private static void Patch(Harmony harmony, Type type, string method, string prefix, string postfix = null)
        {
            MethodInfo target = AccessTools.DeclaredMethod(type, method);
            if (target == null) throw new MissingMethodException(type.Name, method);
            harmony.Patch(target,
                prefix == null ? null : new HarmonyMethod(typeof(SharedCampaign), prefix),
                postfix == null ? null : new HarmonyMethod(typeof(SharedCampaign), postfix));
        }

        internal static bool InCampaign()
        {
            return instance != null && GameStateMachine.Instance &&
                GameStateMachine.Instance.CurrentState == GameStateMachine.State.Game && Characters.Sein &&
                GameController.Instance && !GameController.Instance.IsLoadingGame && IsSelectedSlot();
        }

        internal static bool IsSelectedSlot()
        {
            return instance != null && SaveSlotsManager.Instance && SaveSlotsManager.CurrentSlotIndex == instance.activeSlot;
        }

        internal static string SlotDirectory(string profile, int index)
        {
            return index == 0 ? profile : Path.Combine(profile, "slot-" + (index + 1));
        }

        public void SelectSlot(int index)
        {
            if (activeSlot == index) return;
            if (worlds[index] == null)
                worlds[index] = new WorldReplication(role == 1, Directory.CreateDirectory(SlotDirectory(profile, index)).FullName);
            activeSlot = index;
            replication = worlds[index];
            replication.ResetLink();
            ResetCampaign();
            progress.ResetJournalCursor();
        }

        internal static Guid Entity(GuidOwner owner)
        {
            return owner && owner.IsGuidInitialized() ? new Guid(owner.MoonGuid.ToByteArray()) : Guid.Empty;
        }

        internal static Guid NamedId(string name)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] full = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(name));
                var id = new byte[16];
                Buffer.BlockCopy(full, 0, id, 0, id.Length);
                return new Guid(id);
            }
        }

        internal static Guid IndexedId(int domain, int index, int subIndex = 0)
        {
            return new Guid(domain, 0x4158, 0x434f, (byte)index,
                (byte)(index >> 8), (byte)(index >> 16), (byte)(index >> 24),
                (byte)subIndex, (byte)(subIndex >> 8), (byte)(subIndex >> 16), (byte)(subIndex >> 24));
        }

        private static WorldChange PickupChange(PickupBase pickup, bool allowDynamicExperience = false)
        {
            Guid id;
            if (!instance.spawnIds.TryGetValue(pickup, out id))
            {
                var scene = SceneRoot.FindFromTransform(pickup.transform);
                if (pickup.IsGuidInitialized() && scene && scene.SaveSceneManager &&
                    ReferenceEquals(scene.SaveSceneManager.IdToSaveSerialize(pickup.MoonGuid), pickup))
                {
                    var icon = pickup.GetComponent<VisibleOnWorldMap>();
                    id = icon && icon.IsGuidInitialized() ? Entity(icon) : Entity(pickup);
                }
                else if (allowDynamicExperience && pickup is ExpOrbPickup)
                {
                    id = Guid.NewGuid();
                    instance.spawnIds[pickup] = id;
                }
                else return default(WorldChange);
            }
            var key = pickup as KeystonePickup;
            if (key) return new WorldChange(WorldKind.Keystone, id, key.Amount);
            if (pickup is MapStonePickup) return new WorldChange(WorldKind.MapFragment, id, 1);
            if (pickup is MaxHealthContainerPickup) return new WorldChange(WorldKind.HealthCell, id, 4);
            var energy = pickup as MaxEnergyContainerPickup;
            if (energy) return new WorldChange(WorldKind.EnergyCell, id, energy.Amount);
            if (pickup is SkillPointPickup) return new WorldChange(WorldKind.SkillPoint, id, 1);
            var experience = pickup as ExpOrbPickup;
            if (experience) return new WorldChange(WorldKind.Experience, id, experience.Amount);
            return default(WorldChange);
        }

        internal bool HasNearbyReward(SeinCharacter player)
        {
            if (!player || !Scenes.Manager || !player.PlayerAbilities) return false;
            Vector3 position = player.Position;
            var root = Scenes.Manager.FindLoadedSceneRootFromPosition(position);
            if (!root) return false;
            foreach (var pedestal in root.GetComponentsInChildren<GetAbilityPedestal>())
                if ((pedestal.transform.position - position).sqrMagnitude <= 81f &&
                    pedestal.CurrentState != GetAbilityPedestal.States.Completed && !player.PlayerAbilities.HasAbility(pedestal.Ability))
                    return true;
            foreach (var pickup in root.GetComponentsInChildren<PickupBase>())
            {
                if (pickup.IsCollected || (pickup.transform.position - position).sqrMagnitude > 81f) continue;
                var change = PickupChange(pickup);
                if (change.Valid && !Journal.Satisfies(change)) return true;
            }
            return false;
        }

        private static bool CollectPickup(PickupBase __0)
        {
            if (!InCampaign() || instance.applying || !__0 || __0.IsCollected) return !__0 || !__0.IsCollected;
            var change = PickupChange(__0, true);
            if (!change.Valid) return true;
            if (instance.Journal.Satisfies(change))
            {
                HidePickup(__0);
                return false;
            }
            if (instance.replication.Propose(change)) instance.pickupTouches[change.Entity] = __0;
            return false;
        }

        private static bool PickupFixedUpdate(PickupBase __instance)
        {
            if (!InCampaign() || __instance.IsCollected) return true;
            if (__instance is RestoreHealthPickup || __instance is EnergyOrbPickup) return true;
            var change = PickupChange(__instance);
            if (!change.Valid || !instance.Journal.Satisfies(change)) return true;
            if (instance.pickupTouches.ContainsKey(change.Entity) && instance.appliedRevision < instance.Journal.Count) return false;
            HidePickup(__instance);
            return false;
        }

        private static void PickupReused(PickupBase __instance)
        {
            if (instance != null) instance.spawnIds.Remove(__instance);
        }

        private static void PickupInstantiated(CollectablePlaceholder __instance)
        {
            if (instance == null || __instance.RespawnTime > 0f || !__instance.IsGuidInitialized()) return;
            var spawned = (GameObject)SpawnedPickup.GetValue(__instance);
            if (!spawned) return;
            var pickup = spawned.GetComponentInChildren<PickupBase>();
            if (!pickup) return;
            var icon = __instance.GetComponent<VisibleOnWorldMap>();
            instance.spawnIds[pickup] = icon && icon.IsGuidInitialized() ? Entity(icon) : Entity(__instance);
        }

        private static void HidePickup(PickupBase pickup)
        {
            pickup.IsCollected = true;
            pickup.gameObject.SetActive(false);
        }

        private static bool KeystoneDoorUpdate(DoorWithSlots __instance)
        {
            if (!InCampaign() || !__instance.IsGuidInitialized() || __instance.NumberOfOrbsRequired < 1) return true;
            var world = instance;
            Guid id = Entity(__instance);
            int paid;
            if (world.Journal.TryGet(WorldKind.KeystoneDoor, id, out paid))
            {
                if (__instance.CurrentState != DoorWithSlots.State.Opened)
                {
                    if (__instance.CurrentState == DoorWithSlots.State.Highlighted && Characters.Ori) __instance.Unhighlight();
                    __instance.NumberOfOrbsUsed = paid;
                    __instance.CurrentState = DoorWithSlots.State.Opened;
                    if (__instance.OnOpenedAction) __instance.OnOpenedAction.Perform(null);
                    world.doorInserts.Remove(id);
                }
                return true;
            }
            if (__instance.CurrentState != DoorWithSlots.State.Highlighted) return true;
            if (!__instance.SeinInRange || !Characters.Sein.Controller.CanMove)
            {
                world.doorInserts.Remove(id);
                if (Characters.Ori) __instance.Unhighlight();
                __instance.CurrentState = DoorWithSlots.State.Normal;
                return false;
            }
            if (Characters.Sein.IsSuspended || !Core.Input.SpiritFlame.OnPressed) return true;
            int price = __instance.NumberOfOrbsRequired;
            if (world.Journal.Keystones < price)
            {
                if (__instance.OnFailAction) __instance.OnFailAction.Perform(null);
                if (UI.SeinUI) UI.SeinUI.ShakeKeystones();
                world.doorInserts.Remove(id);
                return false;
            }
            int inserted;
            world.doorInserts.TryGetValue(id, out inserted);
            inserted = Math.Min(inserted + 1, price);
            world.doorInserts[id] = inserted;
            if (__instance.PlaceLeafSoundSoundProvider)
                Sound.Play(__instance.PlaceLeafSoundSoundProvider.GetSound(null), __instance.transform.position, null);
            if (inserted == price) world.replication.Propose(new WorldChange(WorldKind.KeystoneDoor, id, price));
            return false;
        }

        private static bool MapAltarUpdate(MapStone __instance)
        {
            if (!InCampaign() || !__instance.IsGuidInitialized()) return true;
            Guid id = Entity(__instance);
            var world = instance;
            int ignored;
            if (world.Journal.TryGet(WorldKind.MapAltar, id, out ignored))
            {
                if (!__instance.Activated)
                {
                    if (__instance.CurrentState == MapStone.State.Highlighted && Characters.Ori) __instance.Unhighlight();
                    __instance.CurrentState = MapStone.State.Activated;
                    if (__instance.WorldArea && GameWorld.Instance)
                    {
                        var runtime = GameWorld.Instance.FindRuntimeArea(__instance.WorldArea);
                        if (runtime != null) runtime.DiscoverAllAreas();
                    }
                }
                return true;
            }
            if (__instance.CurrentState != MapStone.State.Highlighted) return true;
            if (__instance.DistanceToSein > __instance.Radius || !Characters.Sein.IsOnGround || __instance.OriHasTargets)
            {
                if (Characters.Ori) __instance.Unhighlight();
                __instance.CurrentState = MapStone.State.Normal;
                return false;
            }
            if (!Characters.Sein.Controller.CanMove || Characters.Sein.IsSuspended || !Core.Input.SpiritFlame.OnPressed) return true;
            if (world.Journal.MapFragments > 0)
                world.replication.Propose(new WorldChange(WorldKind.MapAltar, id, 1));
            else
            {
                if (UI.SeinUI) UI.SeinUI.ShakeMapstones();
                if (__instance.OnFailAction) __instance.OnFailAction.Perform(null);
            }
            return false;
        }

        private static void SpiritWellActivated(string __0)
        {
            if (!InCampaign() || instance.applying || string.IsNullOrEmpty(__0)) return;
            instance.replication.Propose(new WorldChange(WorldKind.SpiritWell, NamedId("well/" + __0), 1));
        }

        private static void SpiritWellSaved(SavePedestal __instance)
        {
            if (!InCampaign() || instance.applying) return;
            var teleporter = __instance.GetComponent<SceneTeleporter>();
            if (!teleporter || string.IsNullOrEmpty(teleporter.Identifier)) return;
            Guid well = NamedId("well/" + teleporter.Identifier);
            instance.replication.Propose(new WorldChange(WorldKind.SpiritWell, well, 1));
            instance.replication.Propose(new WorldChange(WorldKind.SharedCheckpoint, well, 1));
        }

        private static bool IsStoryMilestone(WorldState state)
        {
            return state == WorldState.GinsoTreeKey || state == WorldState.ForlornRuinsKey || state == WorldState.MountHoruKey ||
                state == WorldState.SpiritTreeReached || state == WorldState.GumoFree;
        }

        private static void StoryChanged(SetSeinWorldStateAction __instance)
        {
            if (InCampaign() && !instance.applying && __instance.IsTrue && IsStoryMilestone(__instance.State))
                instance.replication.Propose(new WorldChange(WorldKind.StoryFlag, IndexedId(2, (int)__instance.State), 1));
        }

        private static void BeforeCheckpoint()
        {
            if (InCampaign()) instance.Apply(Characters.Sein);
        }

        private static void AfterCheckpoint()
        {
            if (InCampaign()) instance.checkpointRevision = instance.appliedRevision;
        }

        private static void AfterRestore()
        {
            if (instance != null)
            {
                instance.appliedRevision = instance.checkpointRevision;
                instance.progress.Restored();
            }
        }

        private static void ResetCampaign()
        {
            if (instance == null) return;
            instance.pickupTouches.Clear();
            instance.doorInserts.Clear();
            instance.spawnIds.Clear();
            instance.breakables.Clear();
            instance.puzzles.Clear();
            instance.appliedRevision = 0;
            instance.checkpointRevision = 0;
            instance.nextDiscovery = 0;
            instance.progress.Reset();
        }

        private static void ReadSaveTrailer(BinaryReader __0, bool __result)
        {
            if (!__result || !IsSelectedSlot()) return;
            long remaining = __0.BaseStream.Length - __0.BaseStream.Position;
            int revision = 0;
            if (remaining == 8 && __0.ReadUInt32() == SaveTrailer) revision = __0.ReadInt32();
            if (revision < 0 || revision > WorldJournal.MaxChanges || instance.role == 1 && revision > instance.Journal.Count)
                throw new InvalidDataException("The selected slot references a missing world transaction");
            instance.checkpointRevision = revision;
            instance.appliedRevision = revision;
        }

        public byte[] WriteSaveTrailer(byte[] vanillaSave)
        {
            if (!IsSelectedSlot()) return vanillaSave;
            using (var stream = new MemoryStream(vanillaSave.Length + 8))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(vanillaSave);
                writer.Write(SaveTrailer);
                writer.Write(checkpointRevision);
                return stream.ToArray();
            }
        }

        public void Update(SeinCharacter local, float now)
        {
            if (!local || !InCampaign()) return;
            Apply(local);
            progress.Update(local, now);
            if (now < nextDiscovery) return;
            nextDiscovery = now + 0.25f;
            int collected;
            foreach (var ability in CoreAbilities)
                if (local.PlayerAbilities.HasAbility(ability))
                    replication.Propose(new WorldChange(WorldKind.CoreAbility, IndexedId(1, (int)ability), 1));
                else if (ability == AbilityType.SpiritFlame && Characters.Ori &&
                    Journal.TryGet(WorldKind.CoreAbility, IndexedId(1, (int)ability), out collected))
                    local.PlayerAbilities.SetAbility(ability, true);
            progress.PublishExistingUpgrades(local);
            if (!GameWorld.Instance || !local.IsOnGround && local.IsSuspended) return;
            var areas = GameWorld.Instance.RuntimeAreas;
            for (int index = 0; index < areas.Count; index++)
            {
                var cage = areas[index].Area.CageStructureTool;
                if (!cage) continue;
                var face = cage.FindFaceAtPositionFaster(cage.transform.InverseTransformPoint(local.Position));
                if (face != null && areas[index].GetFaceState(face.ID) == WorldMapAreaState.Visited)
                    replication.Propose(new WorldChange(WorldKind.MapFace, IndexedId(3, index, face.ID), 1));
            }
            applying = true;
            try { ReplayStaticState(); }
            finally { applying = false; }
        }

        private void Apply(SeinCharacter local)
        {
            if (applying || appliedRevision > Journal.Count || !local || !local.Inventory || !local.Level || !local.Energy ||
                local.Mortality == null || !local.Mortality.Health) return;
            applying = true;
            try
            {
                local.Inventory.Keystones = Journal.Keystones;
                local.Inventory.MapStones = Journal.MapFragments;
                int limit = Journal.Count;
                while (appliedRevision < limit)
                {
                    var change = Journal[appliedRevision];
                    PickupBase touched;
                    pickupTouches.TryGetValue(change.Entity, out touched);
                    switch (change.Kind)
                    {
                        case WorldKind.HealthCell:
                            local.Mortality.Health.MaxHealth += change.Value;
                            if (touched) local.Mortality.Health.RestoreAllHealth();
                            break;
                        case WorldKind.EnergyCell:
                            local.Energy.Max += change.Value;
                            if (touched) local.Energy.RestoreAllEnergy();
                            break;
                        case WorldKind.Experience: local.Level.GainExperience(change.Value); break;
                        case WorldKind.SkillPoint:
                            local.Level.GainSkillPoint();
                            local.Inventory.SkillPointsCollected++;
                            break;
                        case WorldKind.EnergyDoor:
                            if ((change.Value & 3) == role)
                                local.Energy.Spend(Mathf.Min(local.Energy.Current, change.Value >> 2));
                            break;
                        case WorldKind.WellChallenge:
                            if (TeleporterController.Instance && local.IsOnGround)
                            {
                                foreach (var well in TeleporterController.Instance.Teleporters)
                                {
                                    if ((well.WorldPosition - local.Position).sqrMagnitude > 36f ||
                                        NamedId("well/" + well.Identifier) != change.Entity) continue;
                                    local.Mortality.Health.RestoreAllHealth();
                                    local.Energy.RestoreAllEnergy();
                                    break;
                                }
                            }
                            break;
                        case WorldKind.CoreAbility:
                            foreach (var ability in CoreAbilities)
                                if (change.Entity == IndexedId(1, (int)ability) && !local.PlayerAbilities.HasAbility(ability) &&
                                    (ability != AbilityType.SpiritFlame || Characters.Ori))
                                    local.PlayerAbilities.SetAbility(ability, true);
                            break;
                        case WorldKind.SkillUpgrade:
                            progress.ApplyUpgrade(local, change.Entity);
                            break;
                    }
                    appliedRevision++;
                    if (touched && !touched.IsCollected)
                    {
                        pickupTouches.Remove(change.Entity);
                        touched.Collected();
                    }
                }
            }
            finally { applying = false; }
        }

        private void ReplayStaticState()
        {
            int ignored;
            foreach (var lever in new List<Lever>(Lever.All))
            {
                if (!lever || !PermanentLever(lever) || !Journal.TryGet(WorldKind.Lever, Entity(lever), out ignored) ||
                    (int)lever.Direction == ignored) continue;
                lever.SetLeverDirection((Lever.LeverDirections)ignored);
            }
            foreach (var pair in new List<KeyValuePair<Guid, TimedDoor>>(puzzles))
            {
                var door = pair.Value;
                if (!door) { puzzles.Remove(pair.Key); continue; }
                if (door.gameObject.activeInHierarchy && door.GetComponent<TickingTimer>() && door.ActionAtSolved &&
                    Journal.TryGet(WorldKind.TimedPuzzle, pair.Key, out ignored) && !(bool)PuzzleSolved.GetValue(door)) door.PuzzleSolved();
            }
            foreach (var pair in new List<KeyValuePair<Guid, Entity>>(breakables))
            {
                var entity = pair.Value;
                if (!entity) { breakables.Remove(pair.Key); continue; }
                if (!entity.gameObject.activeInHierarchy || !entity.DamageReciever || entity.DamageReciever.NoHealthLeft ||
                    !Journal.TryGet(WorldKind.Destructible, pair.Key, out ignored)) continue;
                DamageType type = entity is StompableFloor ? DamageType.Stomp : entity is ProjectileExplodeWall ? DamageType.Projectile : DamageType.Grenade;
                entity.DamageReciever.OnRecieveDamage(new Damage(entity.DamageReciever.Health + 1f, Vector2.zero,
                    entity.Position, type, Characters.Sein.gameObject));
            }
            if (Journal.TryGet(WorldKind.StoryFlag, IndexedId(2, (int)WorldState.GinsoTreeKey), out ignored)) Keys.GinsoTree = true;
            if (Journal.TryGet(WorldKind.StoryFlag, IndexedId(2, (int)WorldState.ForlornRuinsKey), out ignored)) Keys.ForlornRuins = true;
            if (Journal.TryGet(WorldKind.StoryFlag, IndexedId(2, (int)WorldState.MountHoruKey), out ignored)) Keys.MountHoru = true;
            if (Journal.TryGet(WorldKind.StoryFlag, IndexedId(2, (int)WorldState.SpiritTreeReached), out ignored)) Sein.World.Events.SpiritTreeReached = true;
            if (Journal.TryGet(WorldKind.StoryFlag, IndexedId(2, (int)WorldState.GumoFree), out ignored)) Sein.World.Events.GumoFree = true;
            if (TeleporterController.Instance)
            {
                foreach (var well in TeleporterController.Instance.Teleporters)
                    if (!well.Activated && Journal.TryGet(WorldKind.SpiritWell, NamedId("well/" + well.Identifier), out ignored))
                        well.Activated = true;
            }
            if (!GameWorld.Instance) return;
            var areas = GameWorld.Instance.RuntimeAreas;
            for (int index = 0; index < areas.Count; index++)
            {
                var area = areas[index];
                var cage = area.Area.CageStructureTool;
                if (!cage) continue;
                var states = (Dictionary<int, WorldMapAreaState>)MapFaces.GetValue(area);
                foreach (var face in cage.Faces)
                {
                    if (area.GetFaceState(face.ID) == WorldMapAreaState.Visited ||
                        !Journal.TryGet(WorldKind.MapFace, IndexedId(3, index, face.ID), out ignored)) continue;
                    states[face.ID] = WorldMapAreaState.Visited;
                    area.DirtyCompletionAmount();
                }
                foreach (var icon in area.Icons)
                {
                    WorldKind kind;
                    switch (icon.Icon)
                    {
                        case WorldMapIconType.Keystone: kind = WorldKind.Keystone; break;
                        case WorldMapIconType.HealthUpgrade: kind = WorldKind.HealthCell; break;
                        case WorldMapIconType.EnergyUpgrade: kind = WorldKind.EnergyCell; break;
                        case WorldMapIconType.AbilityPoint: kind = WorldKind.SkillPoint; break;
                        case WorldMapIconType.Experience: kind = WorldKind.Experience; break;
                        case WorldMapIconType.MapstonePickup: kind = WorldKind.MapFragment; break;
                        default: continue;
                    }
                    if (!Journal.TryGet(kind, new Guid(icon.Guid.ToByteArray()), out ignored)) continue;
                    icon.SetIcon(WorldMapIconType.Invisible);
                    area.DirtyCompletionAmount();
                }
            }
        }

        public byte[] Send(byte[] transient) { return replication.Send(transient); }
        public byte[] Receive(byte[] payload) { return replication.Receive(payload, ValidateProposal); }
        public void ResetLink() { replication.ResetLink(); }

        private bool ValidateProposal(WorldChange change)
        {
            if (change.Kind == WorldKind.CoreAbility)
            {
                foreach (var ability in CoreAbilities)
                    if (change.Entity == IndexedId(1, (int)ability)) return true;
                return false;
            }
            if (change.Kind == WorldKind.StoryFlag)
            {
                foreach (WorldState state in Enum.GetValues(typeof(WorldState)))
                    if (IsStoryMilestone(state) && change.Entity == IndexedId(2, (int)state)) return true;
                return false;
            }
            if (change.Kind == WorldKind.Achievement) return progress.KnowsAchievement(change.Entity);
            if (change.Kind == WorldKind.SkillUpgrade) return SharedProgress.KnowsUpgrade(change.Entity);
            return change.Kind != WorldKind.WellChallenge && (change.Kind != WorldKind.EnergyDoor || (change.Value & 3) == 2);
        }
    }
}
