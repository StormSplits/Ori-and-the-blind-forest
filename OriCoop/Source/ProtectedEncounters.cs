using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using Core;
using Game;
using HarmonyLib;
using UnityEngine;

namespace OriCoop
{
    internal sealed class ProtectedEncounters
    {
        private enum GateKind { Arena, Escape, Cutscene }

        private static readonly MoonGuid GinsoArenaEntrance = new MoonGuid(-27241779, 1246090372, 612297108, -1511560838);
        private static readonly MoonGuid GinsoArenaClear = new MoonGuid(-627974393, 1255028302, -367677274, 668375081);
        private static readonly MoonGuid GinsoHeartCutscene = new MoonGuid(1247514453, 1252824408, -1862877770, 1420644893);
        private static readonly MoonGuid ForlornNestEntrance = new MoonGuid(431423271, 1246553641, 547438512, 796518977);
        private static readonly MoonGuid ForlornNestOldEntrance = new MoonGuid(1946638116, 1290705513, 1271035033, 131044144);
        private static readonly MoonGuid ForlornKuroEntrance = new MoonGuid(1417336442, 1272205912, 1544027047, -1798477642);
        private static readonly MoonGuid GinsoEscapeStart = new MoonGuid(-1679049206, 1134072076, -1860355956, -1662641344);
        private static readonly MoonGuid ForlornEscapeStart = new MoonGuid(-223481340, 1302915393, -1245581126, 1353620807);
        private static readonly MoonGuid HoruEscapeStart = new MoonGuid(859291639, 1220870390, -2130383449, 1080843134);
        private static readonly MoonGuid HoruFinalApproach = new MoonGuid(746995635, 1212024259, -608503923, 1726012175);
        private static readonly MoonGuid[] EntryCheckpoints =
        {
            new MoonGuid(-1929193779, 1074334794, 1210608298, -1393818649), // Ginso arena lock
            new MoonGuid(615405178, 1150717490, 1775773613, 727068681), // Ginso flood launch
            new MoonGuid(-1830085578, 1129010473, -1086423627, 2010432637), // Forlorn wind escape launch
            new MoonGuid(1439970700, 1260802172, 1685192108, -478315682), // Forlorn Kuro landing
            new MoonGuid(-830056028, 1167062503, 202138556, 1996138994) // Horu resurrection launch
        };

        private sealed class Gate
        {
            public Guid Id, Scene;
            public Component Owner;
            public Vector3 Entrance;
            public GateKind Kind;
            public Action Start;
            public Action Reset;
            public ActionSequence CutsceneSequence;
        }

        private static ProtectedEncounters instance;
        private static readonly FieldInfo CutsceneConsumed = AccessTools.Field(typeof(CutsceneTrigger), "m_wasTriggered");
        private readonly bool host;
        private readonly Action<string> log;
        private readonly CoopBinding gather;
        private EncounterRound coordinator = new EncounterRound();
        private readonly HashSet<ActionSequence> finishes = new HashSet<ActionSequence>();
        private Guid processId = Guid.NewGuid();
        private Guid peerProcess;
        private EncounterReport peer, local;
        private EncounterDecision decision;
        private Gate pending, active;
        private ActionSequence arenaClear;
        private SeinCharacter spectator;
        private GameObject followTarget;
        private bool replaying, restoring, completionPending, heldInput, cutsceneStarted, movementLocked, saveStoryCompletion;
        private float peerAt, returnDeadline;
        private float inviteUntil, gatherNoticeUntil;
        private Guid acceptedGather;
        private bool travelPending;
        private string gatherNotice;
        private bool incomingGather;
        private bool rewardNearby;
        private float nextRewardScan;
        private Vector3 invitePosition;
        private RuntimeSceneMetaData rewardOrigin;
        private Vector3 returnPosition;
        private SharedCampaign world;

        public ProtectedEncounters(bool hosting, Harmony harmony, ConfigFile config, Action<string> log)
        {
            instance = this;
            host = hosting;
            this.log = log;
            gather = new CoopBinding(config, "GatherAtEntrance");
            Patch(harmony, typeof(Trigger), "DoTrigger", "OnTrigger", null);
            Patch(harmony, typeof(CutsceneTrigger), "OnTriggerEnter", "OnCutsceneTrigger", null);
            Patch(harmony, typeof(RegisterSkipCutsceneAction), "Perform", null, "OnRegisterTimeline");
            Patch(harmony, typeof(ActionSequence), "Perform", "OnAuthoredSequence", "OnSequenceStarted");
            Patch(harmony, typeof(CreateCheckpointAction), "Perform", "AllowScriptedCheckpoint", null);
            Patch(harmony, typeof(CompleteGameAction), "Perform", null, "OnStoryCompleted");
            Patch(harmony, typeof(ActivateCharacterAction), "Perform", "AllowCharacterActivation", null);
            Patch(harmony, typeof(SeinDamageReciever), "OnKill", "OnKill", null);
            Patch(harmony, typeof(SeinDamageReciever), "OnRecieveDamage", "AllowSpectatorDamage", null);
            Patch(harmony, typeof(GameController), "CreateCheckpoint", "AllowCheckpoint", "OnCheckpoint");
            Patch(harmony, typeof(PickupBase), "FixedUpdate", "AllowSpectatorPickup", null);
            Patch(harmony, typeof(ScenesManager), "TestForFallOutOfWorld", "AllowFallCheck", null);
        }

        public SeinCharacter SpectatorActor { get { return spectator; } }
        public bool Running { get { return active != null; } }
        public bool CanSaveOnExit(SeinCharacter actor)
        {
            return !Running && pending == null && !spectator && !restoring && !travelPending && rewardOrigin == null &&
                actor && actor.IsOnGround && actor.Controller.CanMove && actor.Mortality.Health.Amount > 0 &&
                (!actor.Abilities.Carry || actor.Abilities.Carry.CurrentCarryable == null) &&
                !WaterZone.PositionInWater(actor.Position) && !InNoSoulLinkZone(actor.Position);
        }
        internal void AttachWorld(SharedCampaign campaign) { world = campaign; }

        public string Status
        {
            get
            {
                if (restoring || decision.Phase == EncounterPhase.Restart) return "Restarting from checkpoint";
                if (spectator) return decision.Phase == EncounterPhase.Rally ? "Returning at the new checkpoint" : "Spectating teammate";
                if (local.Player == EncounterPlayer.Playing && peer.Round == local.Round && peer.Player == EncounterPlayer.Spectating)
                    return "Teammate spectating until next checkpoint";
                return null;
            }
        }

        public bool EntrancePrompt { get { return pending != null && active == null && local.Round == Guid.Empty; } }
        public bool InvitePrompt { get { return incomingGather || travelPending || rewardNearby || rewardOrigin != null ||
            local.RewardGather && local.Gather != Guid.Empty; } }
        public string GatherHint { get { return gather.Hint; } }
        public string GatherTitle
        {
            get
            {
                if (travelPending) return "Co-op travel";
                if (rewardOrigin != null) return "Reward visit";
                if (incomingGather) return peer.RewardGather ? "Shared reward invitation" : "Your teammate is waiting";
                if (EntrancePrompt) return "Both players needed";
                return "Shared reward nearby";
            }
        }

        public string GatherDetail
        {
            get
            {
                if (travelPending) return "Traveling to your teammate";
                if (CoopClock.Now < gatherNoticeUntil) return gatherNotice;
                if (rewardOrigin != null) return "Return to your previous location";
                if (incomingGather) return peer.RewardGather ? "Join your teammate for the reward" : "Travel to your teammate's entrance";
                if (local.Gather != Guid.Empty) return "Invite sent. Waiting for your teammate.";
                if (rewardNearby && pending == null) return "Invite your teammate to share this reward";
                return "Invite your teammate to travel here";
            }
        }

        private static void Patch(Harmony harmony, Type target, string method, string prefix, string postfix)
        {
            harmony.Patch(AccessTools.DeclaredMethod(target, method),
                prefix == null ? null : new HarmonyMethod(typeof(ProtectedEncounters), prefix),
                postfix == null ? null : new HarmonyMethod(typeof(ProtectedEncounters), postfix));
        }

        private static bool InGame()
        {
            return GameStateMachine.Instance && GameStateMachine.Instance.CurrentState == GameStateMachine.State.Game &&
                GameController.Instance && !GameController.Instance.IsLoadingGame && SharedCampaign.IsSelectedSlot();
        }

        private static bool OnTrigger(Trigger __instance, bool __0)
        {
            var encounters = instance;
            if (encounters.replaying || !InGame() || !__instance.Active || !__instance.ActionToRun) return true;
            if (__instance is AllEnemiesKilledTrigger)
            {
                if (encounters.active != null && encounters.active.Kind == GateKind.Arena &&
                    SceneId(__instance) == encounters.active.Scene && __instance.MoonGuid == GinsoArenaClear &&
                    (!__0 || !__instance.Condition || __instance.Condition.Validate(null)))
                    encounters.arenaClear = __instance.ActionToRun as ActionSequence;
                return true;
            }
            if (encounters.active != null)
            {
                if (__instance.MoonGuid == ForlornKuroEntrance)
                {
                    encounters.active.Kind = GateKind.Escape;
                    encounters.active.CutsceneSequence = null;
                    encounters.completionPending = false;
                }
                return true;
            }
            if (!Characters.Sein) return true;
            var scene = SceneRoot.FindFromTransform(__instance.transform);
            if (!scene || scene.MetaData == null) return true;
            string name = scene.MetaData.SceneName;
            GateKind kind;
            if (__instance.MoonGuid == GinsoArenaEntrance)
                kind = GateKind.Arena;
            else if (__instance.MoonGuid == GinsoHeartCutscene || __instance.MoonGuid == ForlornNestEntrance ||
                __instance.MoonGuid == ForlornNestOldEntrance)
                kind = GateKind.Cutscene;
            else if (__instance.MoonGuid == ForlornKuroEntrance || __instance.MoonGuid == HoruFinalApproach || IsKuroTimerEntry(__instance, name))
                kind = GateKind.Escape;
            else return true;
            if (__0 && __instance.Condition && !__instance.Condition.Validate(null)) return true;
            return encounters.Await(__instance, kind, () => __instance.DoTrigger(__0), null,
                kind == GateKind.Cutscene ? __instance.ActionToRun as ActionSequence : null);
        }

        private static bool IsKuroTimerEntry(Trigger trigger, string scene)
        {
            if (!scene.StartsWith("catAndMouse", StringComparison.Ordinal) ||
                !(trigger is PlayerCollisionTrigger || trigger is PlayerCollisionStayTrigger)) return false;
            var sequence = trigger.ActionToRun as ActionSequence;
            if (!sequence) return false;
            foreach (var action in sequence.Actions)
            {
                var message = action as SendMessageAction;
                if (message && message.Message == "Enter" && message.Target &&
                    message.Target.GetComponentInChildren<CatAndMouseRoomTimerController>()) return true;
            }
            return false;
        }

        private static bool IsEscapeStart(ActionSequence action)
        {
            return action.MoonGuid == GinsoEscapeStart || action.MoonGuid == ForlornEscapeStart || action.MoonGuid == HoruEscapeStart;
        }

        private static bool OnAuthoredSequence(ActionSequence __instance, IContext __0)
        {
            var encounters = instance;
            return encounters.replaying || !InGame() || !IsEscapeStart(__instance) ||
                encounters.Await(__instance, GateKind.Escape, () => __instance.Perform(__0), null, null);
        }

        private static bool OnCutsceneTrigger(CutsceneTrigger __instance, Collider __0)
        {
            var encounters = instance;
            if (encounters.replaying || !InGame() || !__0 || !__0.GetComponent<SeinController>() ||
                !__instance.Cutscene || !__instance.State || (bool)CutsceneConsumed.GetValue(__instance)) return true;
            return encounters.Await(__instance, GateKind.Cutscene, () => __instance.OnTriggerEnter(__0),
                () => CutsceneConsumed.SetValue(__instance, false), null);
        }

        private bool Await(Component owner, GateKind kind, Action start, Action reset, ActionSequence cutsceneSequence)
        {
            if (spectator) return false;
            // Native sub-triggers continue inside a running encounter, including when only one player is alive.
            if (active != null) return true;
            var player = Characters.Sein;
            Guid scene = SceneId(owner);
            if (!player || !player.Active || scene == Guid.Empty) return true;
            pending = new Gate
            {
                Id = GateId(owner, scene), Scene = scene, Entrance = player.Position, Owner = owner,
                Kind = kind, Start = start, Reset = reset, CutsceneSequence = cutsceneSequence
            };
            return false;
        }

        private static Guid GateId(Component owner, Guid scene)
        {
            var guidOwner = owner as GuidOwner;
            string path = owner.GetType().FullName;
            if (guidOwner && guidOwner.IsGuidInitialized())
                return SharedCampaign.NamedId(scene + "/encounter/" + path + "/" + guidOwner.MoonGuid);
            for (Transform item = owner.transform; item && item.parent; item = item.parent)
                path += "/" + item.name + "[" + item.GetSiblingIndex() + "]";
            return SharedCampaign.NamedId(scene + "/encounter/" + path + "/" + Array.IndexOf(owner.GetComponents(owner.GetType()), owner));
        }

        private static Guid SceneId(Component owner)
        {
            var root = SceneRoot.FindFromTransform(owner.transform);
            return root && root.MetaData != null ? new Guid(root.MetaData.SceneMoonGuid.ToByteArray()) : Guid.Empty;
        }

        private static bool InNoSoulLinkZone(Vector3 at)
        {
            foreach (var zone in NoSoulFlameZone.All)
                if (zone.BoundingRect.Contains(at)) return true;
            return false;
        }

        private static void OnRegisterTimeline(RegisterSkipCutsceneAction __instance)
        {
            if (instance.active != null && __instance.MasterTimelineSequence && __instance.MasterTimelineSequence.OnFinish)
                instance.finishes.Add(__instance.MasterTimelineSequence.OnFinish);
        }

        private static void OnSequenceStarted(ActionSequence __instance)
        {
            var encounters = instance;
            if (encounters.active != null && encounters.active.CutsceneSequence == __instance && __instance.IsRunning)
                encounters.cutsceneStarted = true;
            if (encounters.finishes.Remove(__instance)) encounters.completionPending = true;
        }

        private static bool OnKill(SeinDamageReciever __instance)
        {
            var encounters = instance;
            if (encounters.spectator && __instance.Sein == encounters.spectator) return false;
            if (encounters.restoring && __instance.Sein == Characters.Sein) return false;
            if (encounters.active == null || encounters.local.Player != EncounterPlayer.Playing ||
                !InGame() || __instance.Sein != Characters.Sein) return true;
            // Keep the normal One Life save semantics.
            if (DifficultyController.Instance.Difficulty == DifficultyMode.OneLife) return true;
            encounters.EnterSpectator(__instance.Sein);
            return false;
        }

        private static bool AllowSpectatorPickup() { return !instance.spectator; }
        private static bool AllowFallCheck() { return !instance.spectator; }
        private static bool AllowCheckpoint() { return !instance.spectator; }
        private static bool AllowCharacterActivation() { return !instance.spectator; }
        private static bool AllowSpectatorDamage(SeinDamageReciever __instance) { return !instance.spectator || __instance.Sein != instance.spectator; }

        private static bool AllowScriptedCheckpoint(CreateCheckpointAction __instance)
        {
            if (instance.spectator) return false;
            if (instance.active == null) return true;
            foreach (var guid in EntryCheckpoints)
                if (__instance.MoonGuid == guid) return false;
            return true;
        }

        private static void OnCheckpoint()
        {
            var encounters = instance;
            var actor = Characters.Sein;
            if (encounters.active == null || encounters.local.Player != EncounterPlayer.Playing ||
                !actor || !actor.Active || !InGame()) return;
            Vector3 position = actor.Position;
            Guid scene = CoopActions.SceneAt(position);
            if (scene == Guid.Empty || WaterZone.PositionInWater(position)) return;
            var progress = EncounterProgress.None;
            if (Sein.World.Events.WaterPurified) progress |= EncounterProgress.WaterPurified;
            if (Sein.World.Events.WindRestored) progress |= EncounterProgress.WindRestored;
            if (Sein.World.Events.WarmthReturned) progress |= EncounterProgress.WarmthReturned;
            encounters.local.Checkpoint = new EncounterCheckpoint
            {
                Scene = scene, X = position.x, Y = position.y, Z = position.z, Progress = progress
            };
        }

        private static void OnStoryCompleted(CompleteGameAction __instance)
        {
            var encounters = instance;
            if (encounters.active == null || encounters.local.Player != EncounterPlayer.Playing ||
                !SharedCampaign.IsSelectedSlot() ||
                !SaveSlotsManager.CurrentSaveSlot.Completed) return;
            var root = SceneRoot.FindFromTransform(__instance.transform);
            if (root && root.MetaData != null && root.MetaData.SceneName == "theSacrifice")
                encounters.local.StoryFinished = true;
        }

        private void EnterSpectator(SeinCharacter actor)
        {
            spectator = actor;
            local.Player = EncounterPlayer.Spectating;
            local.Checkpoint = new EncounterCheckpoint();
            heldInput = GameController.Instance.LockInput;
            GameController.Instance.LockInput = true;
            actor.Speed = Vector3.zero;
            actor.Active = false;
            SeinDeathCounter.Count++;
            SeinDeathsManager.OnDeath();
            followTarget = new GameObject("Co-op spectator camera target");
            UnityEngine.Object.DontDestroyOnLoad(followTarget);
            followTarget.transform.position = actor.Position;
            FollowCamera();
            log("Protected encounter: spectating");
        }

        private void FollowCamera()
        {
            var camera = UI.Cameras.Current;
            if (!camera || !followTarget || camera.Target == followTarget.transform) return;
            camera.ChangeTarget(followTarget.transform);
            camera.GoToChaseMode();
        }

        private void LeaveSpectator(bool checkpointReturn)
        {
            if (spectator)
            {
                if (GameController.Instance)
                {
                    GameController.Instance.LockInput = !checkpointReturn && heldInput;
                    if (checkpointReturn) GameController.Instance.LockInputByAction = false;
                }
                spectator.Active = true;
                if (UI.Cameras.Current)
                {
                    UI.Cameras.Current.ChangeTargetToCurrentCharacter();
                    UI.Cameras.Current.GoToChaseMode();
                    UI.Cameras.Current.MoveCameraToTargetInstantly();
                }
                if (checkpointReturn)
                {
                    spectator.Mortality.Health.RestoreAllHealth();
                    spectator.Mortality.Health.OnRespawn();
                    spectator.Mortality.DamageReciever.MakeInvincible(2.5f);
                }
            }
            spectator = null;
            if (followTarget) UnityEngine.Object.Destroy(followTarget);
            followTarget = null;
        }

        public void Update(SeinCharacter actor, PlayerFrame frame, bool connected, float now)
        {
            if (restoring)
            {
                if (!GameController.Instance || GameController.Instance.IsLoadingGame) return;
                if (saveStoryCompletion) MarkStoryComplete();
                Finish();
                log("Protected encounter: restored native checkpoint");
            }
            bool fresh = connected && now - peerAt <= 0.6f;
            if (pending != null && (!pending.Owner || !actor || (actor.Position - pending.Entrance).sqrMagnitude > 64f))
                pending = null;
            if (fresh && pending == null && active == null && local.Round == Guid.Empty && peer.Ready != Guid.Empty &&
                actor && frame != null && frame.Active && (CoopActions.Position(frame) - actor.Position).sqrMagnitude <= 64f)
                MatchAuthoredStart(actor, frame.Scene);
            local.Ready = pending == null ? Guid.Empty : pending.Id;
            UpdateGather(actor, frame, fresh, now);

            if (host)
            {
                bool present = fresh;
                if (coordinator.Decision.Phase == EncounterPhase.Waiting)
                    present = present && pending != null && frame != null && frame.Active &&
                        (CoopActions.Position(frame) - pending.Entrance).sqrMagnitude <= 144f;
                coordinator.Update(local, peer, present);
                decision = coordinator.Decision;
            }

            if (decision.Phase == EncounterPhase.Waiting)
            {
                if (local.Player == EncounterPlayer.Returned) local = new EncounterReport { Ready = local.Ready };
                return;
            }
            if (local.Round != decision.Round && decision.Phase == EncounterPhase.Running &&
                fresh && actor && pending != null && pending.Id == decision.Trigger)
                Begin();
            if (local.Round != decision.Round || local.Player == EncounterPlayer.Returned) return;
            if (spectator && followTarget)
            {
                if (decision.Phase == EncounterPhase.Running && fresh && peer.Player == EncounterPlayer.Playing && frame != null && frame.Active)
                {
                    Vector3 position = CoopActions.Position(frame);
                    followTarget.transform.position = Vector3.Lerp(followTarget.transform.position, position, 0.32f);
                }
                FollowCamera();
            }
            if (decision.Phase == EncounterPhase.Restart)
            {
                Restart();
                return;
            }
            if (decision.Phase == EncounterPhase.StoryFinished)
            {
                if (spectator)
                {
                    saveStoryCompletion = true;
                    Restart();
                }
                else
                {
                    if (!local.StoryFinished) MarkStoryComplete();
                    Finish();
                }
                return;
            }
            if (decision.Phase == EncounterPhase.Rally)
            {
                if (!spectator)
                {
                    if (ArenaClearReady())
                    {
                        if (active.Kind == GateKind.Arena && !local.Checkpoint.Exists && actor && actor.Controller.CanMove)
                        {
                            GameController.Instance.CreateCheckpoint();
                            GameController.Instance.SaveGameController.PerformSave();
                        }
                        Finish();
                    }
                }
                else Rally(now);
                return;
            }
            if (active != null && active.Kind == GateKind.Cutscene && actor)
            {
                if (!actor.Controller.CanMove) movementLocked = true;
                if (cutsceneStarted && (!active.CutsceneSequence || !active.CutsceneSequence.IsRunning) ||
                    !cutsceneStarted && movementLocked && actor.Controller.CanMove)
                    completionPending = true;
            }
            if (completionPending && actor && actor.Controller.CanMove && actor.IsOnGround && !actor.IsSuspended &&
                !WaterZone.PositionInWater(actor.Position) && (active.Kind == GateKind.Cutscene || !InNoSoulLinkZone(actor.Position)))
            {
                completionPending = false;
                GameController.Instance.CreateCheckpoint();
                if (local.Checkpoint.Exists) GameController.Instance.SaveGameController.PerformSave();
            }
        }

        private void UpdateGather(SeinCharacter actor, PlayerFrame frame, bool fresh, float now)
        {
            bool waiting = local.Round == Guid.Empty && active == null && !restoring && !travelPending;
            bool grounded = CanGather(actor);
            if (!InGame() && GameStateMachine.Instance && GameStateMachine.Instance.CurrentState != GameStateMachine.State.Game)
                rewardOrigin = null;
            if (!waiting || !grounded || !fresh || pending != null || rewardOrigin != null)
                rewardNearby = false;
            else if (now >= nextRewardScan)
            {
                nextRewardScan = now + 0.35f;
                rewardNearby = world != null && world.HasNearbyReward(actor);
            }

            if (!waiting || !fresh || now >= inviteUntil || !grounded ||
                (local.RewardGather ? pending != null || (actor.Position - invitePosition).sqrMagnitude > 36f : pending == null))
                local.Gather = Guid.Empty;

            incomingGather = waiting && fresh && rewardOrigin == null && peer.Gather != Guid.Empty &&
                acceptedGather != peer.Gather && frame != null && frame.Active &&
                (peer.RewardGather ? pending == null : peer.Ready != Guid.Empty && peer.Ready != local.Ready);
            if (!waiting || !grounded || !gather.Pressed()) return;
            if (rewardOrigin != null)
            {
                ReturnFromReward();
                return;
            }
            if (!fresh) return;
            if (incomingGather)
            {
                acceptedGather = peer.Gather;
                StartTravel(actor, frame, peer.RewardGather);
                return;
            }
            if ((pending != null && peer.Ready != local.Ready || rewardNearby) && local.Gather == Guid.Empty)
            {
                local.Gather = Guid.NewGuid();
                local.RewardGather = pending == null;
                invitePosition = actor.Position;
                inviteUntil = now + 16f;
                log(local.RewardGather ? "Co-op reward: sent invite" : "Protected encounter: sent entrance invite");
            }
        }

        private static bool CanGather(SeinCharacter actor)
        {
            return actor && InGame() && actor.IsOnGround && actor.Controller.CanMove && !actor.IsSuspended &&
                (!actor.Abilities.Carry || actor.Abilities.Carry.CurrentCarryable == null) && !WaterZone.PositionInWater(actor.Position);
        }

        private void StartTravel(SeinCharacter actor, PlayerFrame frame, bool reward)
        {
            if (!Scenes.Manager || !GoToSceneController.Instance) return;
            Vector3 destination = CoopActions.Position(frame);
            Vector3 origin = actor.Position;
            var targetScene = Scenes.Manager.FindRuntimeSceneMetaData(new MoonGuid(frame.Scene.ToByteArray()));
            var originScene = Scenes.Manager.FindRuntimeSceneMetaData(new MoonGuid(CoopActions.SceneAt(origin).ToByteArray()));
            if (targetScene == null || originScene == null || !targetScene.IsInsideSceneBounds(destination) || !targetScene.CanBeLoaded)
            {
                AnnounceGather("This entrance cannot be reached from here");
                return;
            }
            travelPending = true;
            pending = null;
            local.Ready = Guid.Empty;
            TravelTo(targetScene, destination, () =>
            {
                var player = Characters.Sein;
                if (!player || !player.Active || !targetScene.IsInsideSceneBounds(player.Position) ||
                    (player.Position - destination).sqrMagnitude > 9f || WaterZone.PositionInWater(player.Position))
                {
                    TravelTo(originScene, origin, () =>
                    {
                        travelPending = false;
                        AnnounceGather("Unsafe landing. Returned to your original location.");
                    });
                    return;
                }
                if (reward)
                {
                    rewardOrigin = originScene;
                    returnPosition = origin;
                    incomingGather = false;
                    log("Co-op reward: arrived and saved return location");
                }
                else log("Protected encounter: arrived at teammate entrance");
                travelPending = false;
            });
        }

        private void ReturnFromReward()
        {
            if (!GoToSceneController.Instance || !rewardOrigin.CanBeLoaded || !rewardOrigin.IsInsideSceneBounds(returnPosition))
            {
                AnnounceGather("This return location is unavailable");
                return;
            }
            travelPending = true;
            TravelTo(rewardOrigin, returnPosition, () =>
            {
                rewardOrigin = null;
                travelPending = false;
                log("Co-op reward: returned to previous location");
            });
        }

        private static void TravelTo(RuntimeSceneMetaData scene, Vector3 location, Action complete)
        {
            // The native controller copies this position synchronously before its asynchronous scene load.
            Vector2 original = scene.PlaceholderPosition;
            scene.PlaceholderPosition = location;
            try { GoToSceneController.Instance.GoToSceneAsync(scene, complete, false); }
            finally { scene.PlaceholderPosition = original; }
        }

        private void AnnounceGather(string message)
        {
            gatherNotice = message;
            gatherNoticeUntil = CoopClock.Now + 4f;
        }

        private void MatchAuthoredStart(SeinCharacter actor, Guid scene)
        {
            if (!Scenes.Manager || CoopActions.SceneAt(actor.Position) != scene) return;
            var root = Scenes.Manager.FindLoadedSceneRootFromPosition(actor.Position);
            if (!root || root.MetaData == null) return;
            string name = root.MetaData.SceneName;
            if (name != "ginsoTreeResurrection" && name != "forlornRuinsResurrection" && name != "catAndMouseResurrectionRoom") return;
            foreach (var action in root.GetComponentsInChildren<ActionSequence>(true))
            {
                if (!action.gameObject.activeInHierarchy || !IsEscapeStart(action) || GateId(action, scene) != peer.Ready) continue;
                Await(action, GateKind.Escape, () => action.Perform(null), null, null);
                return;
            }
        }

        private void Begin()
        {
            active = pending;
            pending = null;
            local = new EncounterReport { Round = decision.Round, Player = EncounterPlayer.Playing };
            returnDeadline = 0f;
            replaying = true;
            try { active.Start(); }
            finally { replaying = false; }
            log("Protected encounter started: " + active.Owner.name);
        }

        private bool ArenaClearReady()
        {
            if (active.Kind != GateKind.Arena || local.Checkpoint.Exists) return true;
            if (arenaClear) return !arenaClear.IsRunning;
            if (!Scenes.Manager) return false;
            var scene = new MoonGuid(active.Scene.ToByteArray());
            foreach (var loaded in Scenes.Manager.ActiveScenes)
            {
                if (!loaded.IsVisible || !loaded.HasStartBeenCalled || loaded.MetaData.SceneMoonGuid != scene) continue;
                foreach (var trigger in loaded.SceneRoot.GetComponentsInChildren<AllEnemiesKilledTrigger>(true))
                {
                    if (trigger.MoonGuid != GinsoArenaClear) continue;
                    arenaClear = trigger.ActionToRun as ActionSequence;
                    if (trigger.Active) trigger.DoTrigger(false);
                    return !arenaClear || !arenaClear.IsRunning;
                }
                return true;
            }
            return false;
        }

        private void Restart()
        {
            if (restoring || !GameController.Instance) return;
            restoring = true;
            var reset = active;
            LeaveSpectator(false);
            if (reset != null && reset.Owner && reset.Reset != null) reset.Reset();
            GameController.Instance.RestoreCheckpoint();
        }

        private void Rally(float now)
        {
            if (restoring || !Scenes.Manager || !GameController.Instance || GameController.Instance.IsLoadingGame) return;
            var point = decision.Checkpoint;
            var guid = new MoonGuid(point.Scene.ToByteArray());
            var position = new Vector3(point.X, point.Y, point.Z);
            var scene = Scenes.Manager.FindRuntimeSceneMetaData(guid);
            if (scene == null || !scene.IsInsideSceneBounds(position))
            {
                Restart();
                return;
            }
            if (returnDeadline == 0f)
            {
                returnDeadline = now + 8f;
                followTarget.transform.position = position;
                if ((point.Progress & EncounterProgress.WaterPurified) != 0) Sein.World.Events.WaterPurified = true;
                if ((point.Progress & EncounterProgress.WindRestored) != 0) Sein.World.Events.WindRestored = true;
                if ((point.Progress & EncounterProgress.WarmthReturned) != 0) Sein.World.Events.WarmthReturned = true;
                Scenes.Manager.SetTargetPositions(position);
                Scenes.Manager.AdditivelyLoadScenesAtPosition(position, async: true, loadingZones: false);
            }
            foreach (var loaded in Scenes.Manager.ActiveScenes)
            {
                if (!loaded.IsVisible || !loaded.HasStartBeenCalled || loaded.MetaData.SceneMoonGuid != guid) continue;
                if (WaterZone.PositionInWater(position)) break;
                if (!ArenaClearReady()) break;
                var actor = spectator;
                actor.Position = position;
                actor.Speed = Vector3.zero;
                Finish();
                LeaveSpectator(true);
                GameController.Instance.CreateCheckpoint();
                GameController.Instance.SaveGameController.PerformSave();
                log("Protected encounter: teammate checkpoint reached");
                return;
            }
            if (now >= returnDeadline) Restart();
        }

        private void Finish()
        {
            pending = null;
            active = null;
            finishes.Clear();
            arenaClear = null;
            completionPending = false;
            cutsceneStarted = false;
            movementLocked = false;
            saveStoryCompletion = false;
            restoring = false;
            local = new EncounterReport { Round = local.Round, Player = EncounterPlayer.Returned };
        }

        private static void MarkStoryComplete()
        {
            if (!SharedCampaign.IsSelectedSlot() || !GameController.Instance) return;
            var slot = SaveSlotsManager.CurrentSaveSlot;
            slot.Completed = true;
            slot.CompletedWithEverything = GameWorld.Instance && GameWorld.Instance.HasCompletedEverything();
            GameController.Instance.SaveGameController.PerformSave();
        }

        public void Write(BinaryWriter writer)
        {
            writer.Write(processId.ToByteArray());
            local.Write(writer);
            if (host) decision.Write(writer);
        }

        public void Read(BinaryReader reader, float now)
        {
            var source = new Guid(reader.ReadBytes(16));
            peer = EncounterReport.Read(reader);
            if (!host) decision = EncounterDecision.Read(reader);
            if (peerProcess != Guid.Empty && source != peerProcess && local.Round != Guid.Empty && local.Player != EncounterPlayer.Returned)
            {
                if (host) { coordinator.PeerRestarted(); Restart(); }
                else if (decision.Round == Guid.Empty) Restart();
            }
            peerProcess = source;
            peerAt = now;
        }

        public void Dispose()
        {
            LeaveSpectator(false);
            instance = null;
        }

        public void StartSlot()
        {
            LeaveSpectator(false);
            Finish();
            processId = Guid.NewGuid();
            coordinator = new EncounterRound();
            peerProcess = acceptedGather = Guid.Empty;
            peer = local = new EncounterReport();
            decision = new EncounterDecision();
            peerAt = returnDeadline = inviteUntil = gatherNoticeUntil = nextRewardScan = 0;
            incomingGather = travelPending = rewardNearby = heldInput = false;
            rewardOrigin = null;
        }
    }
}
