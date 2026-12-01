using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Core;
using Game;
using HarmonyLib;
using UnityEngine;

namespace OriCoop
{
    internal sealed class SharedProgress
    {
        private static readonly MoonGuid RamCollision = new MoonGuid(1087113836, 1185960941, 1642752647, 1859784564);
        private static readonly MoonGuid RamSequence = new MoonGuid(-332182752, 1297868694, -287679309, 2039847369);
        private static readonly MoonGuid SeinClear = new MoonGuid(-1709003014, 1234977805, -402556280, -1532684728);
        private const string RamRoom = "sunkenGladesEnemyIntroductionC";
        private const string SeinRoom = "sunkenGladesOriRoom";
        private static readonly FieldInfo RamTriggered = AccessTools.Field(typeof(RunActionCondition), "m_actionTriggered");
        private static readonly FieldInfo EnemiesKilled = AccessTools.Field(typeof(AllEnemiesKilledTrigger), "m_counter");
        private static readonly Dictionary<Guid, AbilityType> Upgrades = ((AbilityType[])Enum.GetValues(typeof(AbilityType)))
            .Where(a => !SharedCampaign.CoreAbilities.Contains(a)).ToDictionary(a => SharedCampaign.IndexedId(4, (int)a));
        private static SharedProgress instance;
        private readonly SharedCampaign world;
        private readonly bool host;
        private readonly HashSet<Trigger> replayed = new HashSet<Trigger>();
        private readonly Dictionary<Guid, AchievementAsset> achievements = new Dictionary<Guid, AchievementAsset>();
        private readonly HashSet<Guid> awarded = new HashSet<Guid>();
        private readonly HashSet<Guid> pendingAwards = new HashSet<Guid>();
        private readonly Dictionary<SceneRoot, ProgressScene> scenes = new Dictionary<SceneRoot, ProgressScene>();
        private float nextScan, nextAchievementScan;
        private bool replayingAchievement;
        private bool inspectCheckpoint = true;
        private int nextAchievement;

        private sealed class ProgressScene
        {
            public RunActionCondition Ram;
            public ActivateAction RamUnlock;
            public ActivateAction SeinUnlock;
            public AllEnemiesKilledTrigger[] Gates;
        }

        public SharedProgress(SharedCampaign world, bool hosting, Harmony harmony)
        {
            instance = this;
            this.world = world;
            host = hosting;
            Patch(harmony, typeof(RunActionCondition), "Perform", null, "RamConditionRan");
            Patch(harmony, typeof(Trigger), "ProcessTrigger", null, "TriggerAccepted");
            Patch(harmony, typeof(SpawnOrbsAction), "Perform", "ShareRamReward", null);
            Patch(harmony, typeof(PlayerAbilities), "SetAbility", null, "SkillEarned");
            Patch(harmony, typeof(AchievementsController), "AwardAchievement", null, "AchievementEarned");
        }

        private static void Patch(Harmony harmony, Type type, string method, string prefix, string postfix)
        {
            harmony.Patch(AccessTools.DeclaredMethod(type, method),
                prefix: prefix == null ? null : new HarmonyMethod(typeof(SharedProgress), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(SharedProgress), postfix));
        }

        private static bool IsRam(RunActionCondition action)
        {
            return action && action.MoonGuid == RamCollision && action.Condition is RammingEnemyRammedWallCondition &&
                action.Action && action.Action.MoonGuid == RamSequence;
        }

        private static bool IsGate(AllEnemiesKilledTrigger trigger)
        {
            return trigger && trigger.IsGuidInitialized() && trigger.ActionToRun && trigger.TriggerOnCounter > 0 &&
                (trigger.TriggerOnce || trigger.ActionToRun is AnimatorAction) && SceneRoot.FindFromTransform(trigger.transform);
        }

        private static void RamConditionRan(RunActionCondition __instance)
        {
            if (SharedCampaign.InCampaign() && IsRam(__instance) && (bool)RamTriggered.GetValue(__instance))
                instance.world.Commit(WorldKind.EncounterClear, SharedCampaign.Entity(__instance));
        }

        private static void TriggerAccepted(Trigger __instance)
        {
            var trigger = __instance as AllEnemiesKilledTrigger;
            if (!SharedCampaign.InCampaign() || !IsGate(trigger)) return;
            instance.replayed.Add(trigger);
            instance.world.Commit(WorldKind.EncounterClear, SharedCampaign.Entity(trigger));
        }

        private static bool ShareRamReward(SpawnOrbsAction __instance, IContext __0)
        {
            if (!SharedCampaign.InCampaign() || !__instance.OrbSpawner || !__instance.transform.parent) return true;
            var sequence = __instance.transform.parent.GetComponent<ActionSequence>();
            if (!sequence || sequence.MoonGuid != RamSequence) return true;
            var progress = instance;
            int state;
            if (progress.world.Journal.TryGet(WorldKind.EncounterClear, new Guid(RamCollision.ToByteArray()), out state) && state == 2)
                return false;
            var scene = SceneRoot.FindFromTransform(sequence.transform);
            if (!scene || scene.MetaData == null) return true;
            EnemyLoot.SpawnAuthoredOrbs(__instance.OrbSpawner, new Guid(scene.MetaData.SceneMoonGuid.ToByteArray()),
                new Guid(RamSequence.ToByteArray()), __0);
            return false;
        }

        private static void SkillEarned(PlayerAbilities __instance, AbilityType __0, bool __1)
        {
            if (!__1 || !SharedCampaign.InCampaign() || Characters.Sein.PlayerAbilities != __instance ||
                !__instance.HasAbility(__0)) return;
            bool core = SharedCampaign.CoreAbilities.Contains(__0);
            if (core || Enum.IsDefined(typeof(AbilityType), __0))
                instance.world.Commit(core ? WorldKind.CoreAbility : WorldKind.SkillUpgrade, SharedCampaign.IndexedId(core ? 1 : 4, (int)__0));
        }

        public static bool KnowsUpgrade(Guid id) { return Upgrades.ContainsKey(id); }

        public void PublishExistingUpgrades(SeinCharacter actor)
        {
            foreach (var upgrade in Upgrades)
                if (actor.PlayerAbilities.HasAbility(upgrade.Value)) world.Commit(WorldKind.SkillUpgrade, upgrade.Key);
        }

        public void ApplyUpgrade(SeinCharacter actor, Guid id)
        {
            AbilityType ability;
            if (Upgrades.TryGetValue(id, out ability) && !actor.PlayerAbilities.HasAbility(ability))
                actor.PlayerAbilities.SetAbility(ability, true);
        }

        private static Guid AchievementId(AchievementAsset asset)
        {
            return asset && !string.IsNullOrEmpty(asset.SteamIdentifier)
                ? SharedCampaign.NamedId("achievement/" + asset.SteamIdentifier) : Guid.Empty;
        }

        private static void AchievementEarned(AchievementAsset __0)
        {
            if (instance == null || instance.replayingAchievement || !SharedCampaign.InCampaign() ||
                CheatsHandler.DebugWasEnabled || !Steamworks.EnableAchievements || !__0 || !__0.IsEarnt) return;
            Guid id = AchievementId(__0);
            if (id == Guid.Empty) return;
            instance.achievements[id] = __0;
            instance.awarded.Add(id);
            instance.world.Commit(WorldKind.Achievement, id);
        }

        public bool KnowsAchievement(Guid id)
        {
            AchievementAsset asset;
            if (achievements.TryGetValue(id, out asset) && asset) return true;
            float now = CoopClock.Now;
            if (now < nextAchievementScan) return false;
            nextAchievementScan = now + 0.5f;
            foreach (AchievementAsset candidate in Resources.FindObjectsOfTypeAll(typeof(AchievementAsset)))
            {
                Guid key = AchievementId(candidate);
                if (key != Guid.Empty) achievements[key] = candidate;
            }
            return achievements.TryGetValue(id, out asset) && asset;
        }

        public void Update(SeinCharacter local, float now)
        {
            ReplayAchievements();
            if (now < nextScan || !Scenes.Manager) return;
            nextScan = now + 0.2f;
            if (host && inspectCheckpoint)
            {
                inspectCheckpoint = false;
                ImportCompletedRooms();
            }
            foreach (var loaded in Scenes.Manager.ActiveScenes.ToArray())
            {
                var root = loaded.SceneRoot;
                if (!root || !loaded.IsVisible || !loaded.HasStartBeenCalled || loaded.MetaData == null) continue;
                ProgressScene progress;
                if (!scenes.TryGetValue(root, out progress))
                {
                    progress = new ProgressScene
                    {
                        Ram = loaded.MetaData.Scene == RamRoom
                            ? root.GetComponentsInChildren<RunActionCondition>(true).FirstOrDefault(IsRam) : null,
                        Gates = root.GetComponentsInChildren<AllEnemiesKilledTrigger>(true).Where(IsGate).ToArray()
                    };
                    if (progress.Ram)
                        progress.RamUnlock = ((ActionSequence)progress.Ram.Action).Actions.OfType<ActivateAction>()
                            .FirstOrDefault(action => !action.Activate && action.Target && action.Target.name == "noSoulFlameZone");
                    var sein = progress.Gates.FirstOrDefault(gate => gate.MoonGuid == SeinClear);
                    if (sein && sein.ActionToRun is ActionSequence)
                        progress.SeinUnlock = ((ActionSequence)sein.ActionToRun).Actions.OfType<ActivateAction>()
                            .FirstOrDefault(action => !action.Activate && action.Target && action.Target.name == "blocker");
                    scenes.Add(root, progress);
                }
                bool near = loaded.MetaData.IsInsideSceneBounds(local.Position);
                ReconcileRam(progress.Ram, progress.RamUnlock, near);
                foreach (var gate in progress.Gates) ReconcileGate(gate, gate.MoonGuid == SeinClear ? progress.SeinUnlock : null, near);
            }
            if (scenes.Count > 24)
                foreach (var root in scenes.Keys.Where(root => !root).ToArray()) scenes.Remove(root);
            if (replayed.Count > 64) replayed.RemoveWhere(trigger => !trigger);
        }

        private void ImportCompletedRooms()
        {
            // These two records are from the pinned Steam build's native serializers.
            // Read the saved scene data even when the host has moved beyond the room.
            byte[] ram = SavedObject(RamRoom, RamCollision, 2);
            if (ram != null && ram[0] == 1) world.Commit(WorldKind.EncounterClear, new Guid(RamCollision.ToByteArray()), 2);
            byte[] sein = SavedObject(SeinRoom, SeinClear, 5);
            if (sein != null && BitConverter.ToInt32(sein, 0) >= 3 && sein[4] == 0)
                world.Commit(WorldKind.EncounterClear, new Guid(SeinClear.ToByteArray()), 2);
        }

        private static byte[] SavedObject(string room, MoonGuid id, int size)
        {
            var scene = Scenes.Manager.GetSceneInformation(room);
            if (scene == null) return null;
            var saved = Game.Checkpoint.SaveGameData.GetScene(scene.SceneMoonGuid);
            if (saved == null) return null;
            foreach (var record in saved.SaveObjects)
                if (record.Id == id && record.Data != null && record.Data.MemoryStream.Length == size)
                    return record.Data.MemoryStream.ToArray();
            return null;
        }

        private void ReconcileRam(RunActionCondition ram, ActivateAction unlock, bool near)
        {
            if (!ram) return;
            Guid id = SharedCampaign.Entity(ram);
            int state;
            bool done = (bool)RamTriggered.GetValue(ram);
            if (world.Journal.TryGet(WorldKind.EncounterClear, id, out state))
            {
                bool interrupted = unlock && unlock.Target.activeSelf && !((ActionSequence)ram.Action).IsRunning;
                if (near && (!done || interrupted) && ram.Action.gameObject.activeInHierarchy)
                {
                    RamTriggered.SetValue(ram, true);
                    ram.Action.Perform(null);
                }
            }
            else if (done) world.Commit(WorldKind.EncounterClear, id, 2);
        }

        private void ReconcileGate(AllEnemiesKilledTrigger gate, ActivateAction unlock, bool near)
        {
            if (!gate) return;
            Guid id = SharedCampaign.Entity(gate);
            int count = (int)EnemiesKilled.GetValue(gate);
            int state;
            if (!world.Journal.TryGet(WorldKind.EncounterClear, id, out state))
            {
                if (count >= gate.TriggerOnCounter && (!gate.Condition || gate.TriggerOnce && !gate.Active))
                    world.Commit(WorldKind.EncounterClear, id, 2);
                return;
            }
            if (!near) return;
            // Keep the actual passage open even if a local cutscene was skipped, interrupted or still has to run.
            if (unlock && unlock.Target.activeSelf) unlock.Perform(null);
            if (replayed.Contains(gate)) return;
            if (!gate.Active || !gate.gameObject.activeInHierarchy)
            {
                if (gate.ActionOnAwakeTrigger && count < gate.TriggerOnCounter)
                {
                    EnemiesKilled.SetValue(gate, gate.TriggerOnCounter);
                    gate.ActionOnAwakeTrigger.Perform(null);
                }
                return;
            }
            EnemiesKilled.SetValue(gate, Math.Max(count, gate.TriggerOnCounter));
            gate.DoTrigger(false);
        }

        private void ReplayAchievements()
        {
            while (nextAchievement < world.Journal.Count)
            {
                WorldChange change = world.Journal[nextAchievement++];
                if (change.Kind == WorldKind.Achievement && !awarded.Contains(change.Entity)) pendingAwards.Add(change.Entity);
            }
            if (pendingAwards.Count == 0 || !Steamworks.EnableAchievements || CheatsHandler.DebugWasEnabled) return;
            pendingAwards.RemoveWhere(id =>
            {
                if (awarded.Contains(id)) return true;
                if (!KnowsAchievement(id)) return false;
                replayingAchievement = true;
                try { AchievementsController.AwardAchievement(achievements[id]); }
                finally { replayingAchievement = false; }
                awarded.Add(id);
                return true;
            });
        }

        public void Restored()
        {
            inspectCheckpoint = true;
            replayed.Clear();
        }

        public void ResetJournalCursor()
        {
            nextAchievement = 0;
            pendingAwards.Clear();
        }

        public void Reset()
        {
            scenes.Clear();
            Restored();
            nextScan = 0;
        }
    }
}
