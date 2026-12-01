using System;
using System.IO;

namespace OriCoop
{
    internal enum EncounterPhase : byte { Waiting, Running, Rally, Restart, StoryFinished }
    internal enum EncounterPlayer : byte { Waiting, Playing, Spectating, Returned }

    [Flags]
    internal enum EncounterProgress : byte { None, WaterPurified = 1, WindRestored = 2, WarmthReturned = 4 }

    internal struct EncounterCheckpoint
    {
        public Guid Scene;
        public float X, Y, Z;
        public EncounterProgress Progress;
        public bool Exists { get { return Scene != Guid.Empty; } }

        public void Write(BinaryWriter writer)
        {
            writer.Write(Scene.ToByteArray());
            if (!Exists) return;
            writer.Write(X);
            writer.Write(Y);
            writer.Write(Z);
            writer.Write((byte)Progress);
        }

        public static EncounterCheckpoint Read(BinaryReader reader)
        {
            var point = new EncounterCheckpoint { Scene = new Guid(reader.ReadBytes(16)) };
            if (!point.Exists) return point;
            point.X = reader.ReadSingle();
            point.Y = reader.ReadSingle();
            point.Z = reader.ReadSingle();
            point.Progress = (EncounterProgress)reader.ReadByte();
            if (!Valid(point.X) || !Valid(point.Y) || !Valid(point.Z) ||
                (point.Progress & ~(EncounterProgress.WaterPurified | EncounterProgress.WindRestored | EncounterProgress.WarmthReturned)) != 0)
                throw new InvalidDataException("Invalid encounter checkpoint position");
            return point;
        }

        private static bool Valid(float value) { return !float.IsNaN(value) && Math.Abs(value) <= 100000f; }
    }

    internal struct EncounterReport
    {
        public Guid Ready, Round, Gather;
        public EncounterPlayer Player;
        public EncounterCheckpoint Checkpoint;
        public bool StoryFinished, RewardGather;

        public void Write(BinaryWriter writer)
        {
            writer.Write(Ready.ToByteArray());
            writer.Write(Round.ToByteArray());
            writer.Write((byte)Player);
            Checkpoint.Write(writer);
            writer.Write(StoryFinished);
            writer.Write(Gather != Guid.Empty);
            if (Gather != Guid.Empty)
            {
                writer.Write(Gather.ToByteArray());
                writer.Write(RewardGather);
            }
        }

        public static EncounterReport Read(BinaryReader reader)
        {
            var report = new EncounterReport
            {
                Ready = new Guid(reader.ReadBytes(16)),
                Round = new Guid(reader.ReadBytes(16)),
                Player = (EncounterPlayer)reader.ReadByte(),
                Checkpoint = EncounterCheckpoint.Read(reader),
                StoryFinished = reader.ReadBoolean()
            };
            if (reader.ReadBoolean())
            {
                report.Gather = new Guid(reader.ReadBytes(16));
                report.RewardGather = reader.ReadBoolean();
            }
            if (report.Player > EncounterPlayer.Returned) throw new InvalidDataException("Invalid encounter player state");
            return report;
        }
    }

    internal struct EncounterDecision
    {
        public Guid Trigger, Round;
        public EncounterPhase Phase;
        public EncounterCheckpoint Checkpoint;

        public void Write(BinaryWriter writer)
        {
            writer.Write(Trigger.ToByteArray());
            writer.Write(Round.ToByteArray());
            writer.Write((byte)Phase);
            Checkpoint.Write(writer);
        }

        public static EncounterDecision Read(BinaryReader reader)
        {
            var decision = new EncounterDecision
            {
                Trigger = new Guid(reader.ReadBytes(16)),
                Round = new Guid(reader.ReadBytes(16)),
                Phase = (EncounterPhase)reader.ReadByte(),
                Checkpoint = EncounterCheckpoint.Read(reader)
            };
            if (decision.Phase > EncounterPhase.StoryFinished ||
                (decision.Phase == EncounterPhase.Waiting) != (decision.Round == Guid.Empty) ||
                (decision.Phase == EncounterPhase.Rally && !decision.Checkpoint.Exists))
                throw new InvalidDataException("Invalid encounter decision");
            return decision;
        }
    }

    internal sealed class EncounterRound
    {
        public EncounterDecision Decision { get; private set; }

        public void PeerRestarted()
        {
            Decision = new EncounterDecision();
        }

        public void Update(EncounterReport host, EncounterReport guest, bool bothPresent)
        {
            var decision = Decision;
            if (decision.Phase == EncounterPhase.Waiting)
            {
                if (bothPresent && host.Ready != Guid.Empty && host.Ready == guest.Ready)
                    Decision = new EncounterDecision
                    {
                        Trigger = host.Ready,
                        Round = Guid.NewGuid(),
                        Phase = EncounterPhase.Running
                    };
                return;
            }

            if (!bothPresent || host.Round != decision.Round || guest.Round != decision.Round) return;
            if (decision.Phase != EncounterPhase.Running)
            {
                if (host.Player == EncounterPlayer.Returned && guest.Player == EncounterPlayer.Returned)
                    Decision = new EncounterDecision();
                return;
            }

            if (host.Player == EncounterPlayer.Spectating && guest.Player == EncounterPlayer.Spectating)
            {
                decision.Phase = EncounterPhase.Restart;
                Decision = decision;
                return;
            }

            if (host.Player == EncounterPlayer.Playing && host.StoryFinished ||
                guest.Player == EncounterPlayer.Playing && guest.StoryFinished)
            {
                decision.Phase = EncounterPhase.StoryFinished;
                Decision = decision;
                return;
            }
            if (host.Player == EncounterPlayer.Playing && host.Checkpoint.Exists &&
                guest.Player != EncounterPlayer.Waiting)
                decision.Checkpoint = host.Checkpoint;
            else if (guest.Player == EncounterPlayer.Playing && guest.Checkpoint.Exists &&
                host.Player != EncounterPlayer.Waiting)
                decision.Checkpoint = guest.Checkpoint;
            if (!decision.Checkpoint.Exists) return;
            decision.Phase = EncounterPhase.Rally;
            Decision = decision;
        }
    }
}
