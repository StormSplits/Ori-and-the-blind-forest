using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Configuration;
using Core;
using Game;
using HarmonyLib;
using UnityEngine;

namespace OriCoop
{
    internal enum CoopDifficulty : byte { Casual, Normal, Hardcore }
    internal enum CoopLoadout { Rescue, Support, Mobility, Combat, Defense, Exploration }
    internal enum CoopAction : byte { DonateHealth = 2, DonateEnergy, Shield, Bash }

    internal sealed class CoopActions
    {
        private struct Request
        {
            public int Sequence, Token;
            public CoopAction Action;
            public float Expiry;
        }

        private const float SupportDistance = 10f;
        private static CoopActions instance;
        private Guid runId = Guid.NewGuid();
        private readonly bool host;
        private readonly List<Request> outbox = new List<Request>();
        private readonly Dictionary<CoopAction, CoopBinding> controls = new Dictionary<CoopAction, CoopBinding>();
        private readonly CoopBinding teleportKey, markerKey, focusKey;
        private readonly ConfigEntry<CoopLoadout> loadout;
        private readonly ConfigEntry<CoopDifficulty> difficulty;
        private readonly string profile;
        private string markerPath;
        private readonly SharedCampaign world;
        private Guid remoteId;
        private int received, sent;
        private byte acceptedMask;
        private int healthRefund, energyRefund;
        private float actionReady, attackUntil, automaticCheckpointAt;
        private Guid automaticCheckpointScene;
        private PlayerFrame remote;
        private bool hasMarker;
        private Vector3 marker;
        private Guid wellFocus;
        private float wellFocusUntil;
        public CoopDifficulty Difficulty { get; private set; }
        public CoopLoadout Loadout { get { return loadout.Value; } }
        public string Notice { get; private set; }
        public float NoticeUntil { get; private set; }

        public CoopActions(bool hosting, string profile, ConfigFile config, Harmony harmony, SharedCampaign world)
        {
            instance = this;
            host = hosting;
            this.world = world;
            this.profile = profile;
            difficulty = config.Bind("Co-op", "Difficulty", CoopDifficulty.Normal, "Host rules for enemy health, recovery resources and checkpoints.");
            loadout = config.Bind("Co-op", "Loadout", CoopLoadout.Support, "Choose your co-op specialty. Ori's native Ability Tree remains on your personal save.");
            controls.Add(CoopAction.DonateHealth, new CoopBinding(config, "DonateHealth"));
            controls.Add(CoopAction.DonateEnergy, new CoopBinding(config, "DonateEnergy"));
            controls.Add(CoopAction.Shield, new CoopBinding(config, "Shield"));
            controls.Add(CoopAction.Bash, new CoopBinding(config, "TeammateBash"));
            teleportKey = new CoopBinding(config, "MeetAtSpiritWell");
            markerKey = new CoopBinding(config, "MapMarker");
            focusKey = new CoopBinding(config, "SpiritWellFocus");
            LoadMarker(0);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SeinDamageReciever), "OnRecieveDamage"), new HarmonyMethod(typeof(CoopActions), "OnDamage"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SeinPickupProcessor), "OnCollectRestoreHealthPickup"), new HarmonyMethod(typeof(CoopActions), "HealthPickup"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SeinPickupProcessor), "OnCollectEnergyOrbPickup"), new HarmonyMethod(typeof(CoopActions), "EnergyPickup"));
        }

        private void LoadMarker(int slot)
        {
            hasMarker = false;
            markerPath = Path.Combine(SharedCampaign.SlotDirectory(profile, slot), "map-marker.dat");
            if (File.Exists(markerPath))
            {
                using (var reader = new BinaryReader(File.OpenRead(markerPath)))
                    if (reader.BaseStream.Length == 12)
                    {
                        marker = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                        hasMarker = ValidPosition(marker.x) && ValidPosition(marker.y) && ValidPosition(marker.z);
                    }
            }
        }

        public void StartSlot(int slot)
        {
            LoadMarker(slot);
            runId = Guid.NewGuid();
            remoteId = Guid.Empty;
            remote = null;
            outbox.Clear();
            received = sent = healthRefund = energyRefund = 0;
            acceptedMask = 0;
            actionReady = attackUntil = automaticCheckpointAt = wellFocusUntil = NoticeUntil = 0;
            automaticCheckpointScene = wellFocus = Guid.Empty;
        }

        private static bool InGame()
        {
            return GameStateMachine.Instance && GameStateMachine.Instance.CurrentState == GameStateMachine.State.Game &&
                GameController.Instance && !GameController.Instance.IsLoadingGame && SharedCampaign.IsSelectedSlot();
        }

        private static bool OnDamage(Damage __0)
        {
            if (instance == null || !InGame()) return true;
            return __0.Type != DamageType.Bash || !__0.Sender || __0.Sender.name != "Co-op teammate (visual only)";
        }

        private static void HealthPickup(RestoreHealthPickup __0)
        {
            if (!InGame() || !__0 || !Characters.Sein || instance == null) return;
            int bonus = instance.Difficulty == CoopDifficulty.Casual ? 2 : instance.Difficulty == CoopDifficulty.Hardcore ? -2 : 0;
            if (bonus != 0 && __0.Amount >= Math.Abs(bonus)) Characters.Sein.Mortality.Health.GainHealth(bonus);
        }

        private static void EnergyPickup(EnergyOrbPickup __0)
        {
            if (!InGame() || !__0 || !Characters.Sein || instance == null) return;
            if (instance.Difficulty == CoopDifficulty.Casual) Characters.Sein.Energy.Gain(__0.Amount * 0.25f);
            else if (instance.Difficulty == CoopDifficulty.Hardcore && Characters.Sein.Energy.Current > 0.25f)
                Characters.Sein.Energy.Spend(Mathf.Min(__0.Amount * 0.25f, Characters.Sein.Energy.Current));
        }

        private static bool ValidPosition(float value) { return !float.IsNaN(value) && Math.Abs(value) <= 100000f; }
        internal static Vector3 Position(PlayerFrame frame) { return new Vector3(frame.X, frame.Y, frame.Z); }

        internal static Guid SceneAt(Vector3 position)
        {
            var root = Scenes.Manager ? Scenes.Manager.FindLoadedSceneRootFromPosition(position) : null;
            return root && root.MetaData != null ? new Guid(root.MetaData.SceneMoonGuid.ToByteArray()) : Guid.Empty;
        }

        private bool Near(SeinCharacter local, PlayerFrame other, float radius)
        {
            return local && other != null && other.Active && (Position(other) - local.Position).sqrMagnitude <= radius * radius &&
                other.Scene != Guid.Empty && other.Scene == SceneAt(local.Position);
        }

        private static bool Safe(SeinCharacter local)
        {
            if (!local.IsOnGround || !local.Controller.CanMove || !local.SoulFlame || !local.Abilities.SpiritFlameTargetting) return false;
            var safety = local.SoulFlame.IsSafeToCastSoulFlame;
            return safety == SeinSoulFlame.SoulFlamePlacementSafety.Safe || safety == SeinSoulFlame.SoulFlamePlacementSafety.SavePedestal;
        }

        public void Update(SeinCharacter local, PlayerFrame peer, float now, bool protectedEncounter)
        {
            if (host) Difficulty = difficulty.Value;
            remote = peer;
            if (!local || !InGame()) return;
            if (healthRefund > 0) { local.Mortality.Health.GainHealth(healthRefund); healthRefund = 0; }
            if (energyRefund > 0) { local.Energy.Gain(energyRefund); energyRefund = 0; }
            if (local.IsSuspended || !local.Controller.CanMove) return;
            if (Core.Input.SpiritFlame.OnPressed && local.PlayerAbilities.HasAbility(AbilityType.SpiritFlame)) attackUntil = now + 0.4f;
            if (markerKey.Pressed()) PlaceMarker(local.Position);
            if (!protectedEncounter && teleportKey.Pressed()) MeetAtWell(local);
            if (focusKey.Pressed()) FocusWell(local, now);
            if (host && wellFocus != Guid.Empty && now < wellFocusUntil && remote != null && remote.Active && remote.Safe &&
                remote.WellFocus == wellFocus && Near(local, remote, 12f)) SolveWell(local);

            if (now >= actionReady && Near(local, remote, Loadout == CoopLoadout.Rescue ? 15f : SupportDistance))
            {
                foreach (var control in controls)
                {
                    if (!control.Value.Pressed()) continue;
                    Act(control.Key, local, now);
                    break;
                }
            }

            if (!protectedEncounter && (Difficulty == CoopDifficulty.Casual || Loadout == CoopLoadout.Exploration && Difficulty != CoopDifficulty.Hardcore) &&
                now >= automaticCheckpointAt && Safe(local))
            {
                Guid scene = SceneAt(local.Position);
                if (scene != Guid.Empty && scene != automaticCheckpointScene)
                {
                    automaticCheckpointScene = scene;
                    automaticCheckpointAt = now + 55f;
                    GameController.Instance.CreateCheckpoint();
                    GameController.Instance.SaveGameController.PerformSave();
                    Announce("Auto checkpoint saved");
                }
            }
        }

        private void Act(CoopAction action, SeinCharacter local, float now)
        {
            if (outbox.Count >= 8 || !Near(local, remote, Loadout == CoopLoadout.Rescue ? 15f : SupportDistance)) return;
            int token;
            switch (action)
            {
                case CoopAction.DonateHealth:
                    if (local.Mortality.Health.Amount <= 4f || remote.Health >= remote.MaxHealth) return;
                    local.Mortality.Health.LoseHealth(4);
                    token = Loadout == CoopLoadout.Support ? 6 : 4;
                    break;
                case CoopAction.DonateEnergy:
                    if (!local.Energy.CanAfford(1f) || remote.Energy >= remote.MaxEnergy) return;
                    local.Energy.Spend(1f);
                    token = Loadout == CoopLoadout.Support ? 3 : 2;
                    break;
                case CoopAction.Shield:
                    if (!local.Energy.CanAfford(1f)) return;
                    local.Energy.Spend(1f);
                    token = Loadout == CoopLoadout.Defense ? 5 : 3;
                    break;
                case CoopAction.Bash:
                    if (!local.PlayerAbilities.HasAbility(AbilityType.Bash) || !local.Abilities.Bash ||
                        !Near(local, remote, 4f) || SeinAbilityRestrictZone.IsInside()) return;
                    Vector3 direction = ((local.Position - Position(remote)).normalized + Vector3.up * 0.55f).normalized;
                    token = (direction.x >= 0f ? 1 : -1);
                    Launch(local, direction, Loadout == CoopLoadout.Mobility ? 39f : 31f);
                    break;
                default:
                    return;
            }
            outbox.Add(new Request { Sequence = ++sent, Action = action, Token = token, Expiry = now + 1.5f });
            actionReady = now + (action == CoopAction.Shield ? 6f : action == CoopAction.Bash ? 2f : 0.5f);
        }

        private bool ReceiveAction(CoopAction action, int token, SeinCharacter local)
        {
            if (!local || !InGame() || !Near(local, remote, 17f)) return false;
            switch (action)
            {
                case CoopAction.DonateHealth:
                    if ((token != 4 && token != 6) || local.Mortality.Health.IsFull) return false;
                    local.Mortality.Health.GainHealth(token);
                    return true;
                case CoopAction.DonateEnergy:
                    if ((token != 2 && token != 3) || local.Energy.Current >= local.Energy.Max) return false;
                    local.Energy.Gain(token * 0.5f);
                    return true;
                case CoopAction.Shield:
                    if ((token != 3 && token != 5)) return false;
                    local.Mortality.DamageReciever.MakeInvincibleToEnemies(token);
                    return true;
                case CoopAction.Bash:
                    if (!local.Controller.CanMove || (token != 1 && token != -1) || SeinAbilityRestrictZone.IsInside()) return false;
                    Launch(local, new Vector3(-token, 0.55f, 0), 21f);
                    return true;
                default:
                    return false;
            }
        }

        private static void Launch(SeinCharacter local, Vector3 vector, float velocity)
        {
            local.PlatformBehaviour.PlatformMovement.WorldSpeed = (Vector2)vector.normalized * velocity;
            local.ResetAirLimits();
        }

        private void MeetAtWell(SeinCharacter local)
        {
            if (remote == null || !remote.Active || !remote.Safe || !Safe(local) ||
                !TeleporterController.Instance || !GameMapUI.Instance || GameMapUI.Instance.Teleporters == null ||
                local.Abilities.Carry && local.Abilities.Carry.CurrentCarryable != null) return;
            foreach (var well in TeleporterController.Instance.Teleporters)
            {
                if (!well.Activated || Vector3.Distance(well.WorldPosition, Position(remote)) > 5f ||
                    Vector3.Distance(well.WorldPosition, local.Position) < 10f) continue;
                TeleporterController.BeginTeleportation(well);
                Announce("Traveling to teammate's Spirit Well");
                return;
            }
        }

        private void PlaceMarker(Vector3 position)
        {
            if (hasMarker && (marker - position).sqrMagnitude < 4f)
            {
                AtomicFile.Write(markerPath, new byte[0]);
                hasMarker = false;
                Announce("Co-op map marker cleared");
                return;
            }
            marker = position;
            hasMarker = true;
            using (var stream = new MemoryStream(12))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(position.x); writer.Write(position.y); writer.Write(position.z);
                AtomicFile.Write(markerPath, stream.ToArray());
            }
            Announce("Co-op map marker placed");
        }

        private void FocusWell(SeinCharacter local, float now)
        {
            if (!TeleporterController.Instance || !Safe(local)) return;
            foreach (var well in TeleporterController.Instance.Teleporters)
            {
                if (!well.Activated || (well.WorldPosition - local.Position).sqrMagnitude > 36f) continue;
                Guid id = SharedCampaign.NamedId("well/" + well.Identifier);
                int unused;
                if (world.Journal.TryGet(WorldKind.WellChallenge, id, out unused))
                {
                    Announce("This Spirit Well challenge is complete");
                    return;
                }
                wellFocus = id;
                wellFocusUntil = now + 3f;
                Announce("Focus together on opposite sides of the well");
                return;
            }
        }

        private void SolveWell(SeinCharacter local)
        {
            if (!Safe(local) || !TeleporterController.Instance) return;
            foreach (var well in TeleporterController.Instance.Teleporters)
            {
                Vector3 self = local.Position - well.WorldPosition;
                Vector3 other = Position(remote) - well.WorldPosition;
                if (!well.Activated || self.sqrMagnitude > 36f || other.sqrMagnitude > 36f ||
                    self.x * other.x > -0.64f || SharedCampaign.NamedId("well/" + well.Identifier) != wellFocus) continue;
                if (world.CompleteWellChallenge(wellFocus)) Announce("Spirit Well harmony complete");
                wellFocus = Guid.Empty;
                break;
            }
        }

        private void Announce(string message)
        {
            Notice = message;
            NoticeUntil = CoopClock.Now + 3f;
        }

        public void Populate(PlayerFrame frame, SeinCharacter local, float now)
        {
            if (!frame.Active) return;
            frame.Safe = Safe(local);
            frame.Attacking = now < attackUntil;
            frame.HasCheckpoint = local.SoulFlame && local.SoulFlame.SoulFlameExists;
            if (frame.HasCheckpoint)
            {
                frame.CheckpointX = local.SoulFlame.SoulFlamePosition.x;
                frame.CheckpointY = local.SoulFlame.SoulFlamePosition.y;
            }
            frame.HasMarker = hasMarker;
            frame.MarkerX = marker.x;
            frame.MarkerY = marker.y;
            frame.WellFocus = now < wellFocusUntil ? wellFocus : Guid.Empty;
        }

        public void Write(BinaryWriter writer, float now)
        {
            writer.Write(runId.ToByteArray());
            writer.Write(remoteId.ToByteArray());
            writer.Write(received);
            writer.Write(acceptedMask);
            writer.Write((byte)Difficulty);
            writer.Write((byte)outbox.Count);
            foreach (var item in outbox)
            {
                writer.Write(item.Sequence);
                writer.Write((byte)(now <= item.Expiry ? item.Action : 0));
                writer.Write(item.Token);
            }
        }

        public void Read(BinaryReader reader, SeinCharacter local)
        {
            var sender = new Guid(reader.ReadBytes(16));
            var ackRun = new Guid(reader.ReadBytes(16));
            int ack = reader.ReadInt32();
            byte outcome = reader.ReadByte();
            var preset = (CoopDifficulty)reader.ReadByte();
            if (ackRun == runId && ack >= 0 && ack <= sent)
            {
                foreach (var item in outbox)
                {
                    int offset = ack - item.Sequence;
                    if (offset < 0 || offset >= 8 || (outcome & (1 << offset)) != 0) continue;
                    if (item.Action == CoopAction.DonateHealth) healthRefund += 4;
                    if (item.Action == CoopAction.DonateEnergy || item.Action == CoopAction.Shield) energyRefund++;
                }
                outbox.RemoveAll(item => item.Sequence <= ack);
            }
            if (!host && preset <= CoopDifficulty.Hardcore) Difficulty = preset;
            bool newRun = sender != remoteId;
            if (newRun) { received = 0; acceptedMask = 0; remoteId = sender; }
            int count = reader.ReadByte();
            if (count > 8) throw new InvalidDataException("Too many co-op requests");
            for (int index = 0; index < count; index++)
            {
                int sequence = reader.ReadInt32();
                var action = (CoopAction)reader.ReadByte();
                int token = reader.ReadInt32();
                if (newRun && index == 0 && sequence > 0) received = sequence - 1;
                if (sequence <= received) continue;
                if (sequence != received + 1 || action > CoopAction.Bash)
                    throw new InvalidDataException("Invalid co-op request sequence");
                received = sequence;
                acceptedMask = (byte)((acceptedMask << 1) | (ReceiveAction(action, token, local) ? 1 : 0));
            }
        }
    }
}
