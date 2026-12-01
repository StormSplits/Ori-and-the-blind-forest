using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace OriCoop
{
    internal enum WorldKind : byte
    {
        Keystone = 1, MapFragment, HealthCell, EnergyCell, Experience, SkillPoint,
        KeystoneDoor, MapAltar, CoreAbility, StoryFlag, MapFace, SpiritWell, Lever, Destructible, EnergyDoor,
        TimedPuzzle, WellChallenge, SharedCheckpoint, EncounterClear, Achievement, SkillUpgrade
    }

    internal struct WorldChange
    {
        public readonly WorldKind Kind;
        public readonly Guid Entity;
        public readonly int Value;

        public WorldChange(WorldKind kind, Guid entity, int value)
        {
            Kind = kind;
            Entity = entity;
            Value = value;
        }

        public bool Valid
        {
            get
            {
                if (Entity == Guid.Empty) return false;
                switch (Kind)
                {
                    case WorldKind.Keystone: case WorldKind.KeystoneDoor:
                    case WorldKind.HealthCell: case WorldKind.EnergyCell:
                        return Value >= 1 && Value <= 16;
                    case WorldKind.Experience:
                        return Value >= 1 && Value <= 10000;
                    case WorldKind.StoryFlag:
                        return Value >= -32768 && Value <= 32767;
                    case WorldKind.Lever:
                        return Value >= 0 && Value <= 2;
                    case WorldKind.EnergyDoor:
                        return (Value & 3) >= 1 && (Value & 3) <= 2 && (Value >> 2) >= 1 && (Value >> 2) <= 16;
                    case WorldKind.EncounterClear:
                        return Value == 1 || Value == 2;
                    case WorldKind.MapFragment: case WorldKind.SkillPoint: case WorldKind.MapAltar:
                    case WorldKind.CoreAbility: case WorldKind.MapFace: case WorldKind.SpiritWell:
                    case WorldKind.Destructible: case WorldKind.TimedPuzzle: case WorldKind.WellChallenge: case WorldKind.SharedCheckpoint:
                    case WorldKind.Achievement: case WorldKind.SkillUpgrade:
                        return Value == 1;
                    default:
                        return false;
                }
            }
        }

        public void Write(BinaryWriter writer)
        {
            writer.Write((byte)Kind);
            writer.Write(Entity.ToByteArray());
            writer.Write(Value);
        }

        public static WorldChange Read(BinaryReader reader)
        {
            var kind = (WorldKind)reader.ReadByte();
            var change = new WorldChange(kind, new Guid(reader.ReadBytes(16)), reader.ReadInt32());
            if (!change.Valid) throw new InvalidDataException("Invalid world change");
            return change;
        }
    }

    internal sealed class WorldJournal
    {
        private const uint Magic = 0x3257494F;
        internal const int MaxChanges = 32768;
        private const int EntrySize = 21;
        private const ulong InitialFingerprint = 14695981039346656037UL;
        private readonly List<WorldChange> entries = new List<WorldChange>();
        private readonly List<ulong> fingerprints = new List<ulong> { InitialFingerprint };
        private readonly Dictionary<KeyValuePair<WorldKind, Guid>, int> known = new Dictionary<KeyValuePair<WorldKind, Guid>, int>();
        private readonly Dictionary<Guid, int> leverUpdates = new Dictionary<Guid, int>();
        private readonly string path;

        public int Count { get { return entries.Count; } }
        public int Keystones { get; private set; }
        public int MapFragments { get; private set; }
        public WorldChange this[int index] { get { return entries[index]; } }
        public ulong Fingerprint(int revision) { return fingerprints[revision]; }

        public WorldJournal(string directory)
        {
            path = Path.Combine(directory, "world-v2.dat");
            if (!File.Exists(path) && !File.Exists(path + ".previous")) return;
            List<WorldChange> loaded;
            try { loaded = Load(path); }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is InvalidDataException)) throw;
                loaded = Load(path + ".previous");
                // Keep the known-good backup intact until the next successful commit.
                if (File.Exists(path)) File.Move(path, path + ".damaged-" + Guid.NewGuid().ToString("N"));
                Persist(loaded);
            }
            foreach (var entry in loaded) Add(entry);
        }

        public bool TryGet(WorldKind kind, Guid entity, out int value)
        {
            return known.TryGetValue(new KeyValuePair<WorldKind, Guid>(kind, entity), out value);
        }

        public bool CanCommit(WorldChange change)
        {
            int previous;
            if (!change.Valid || Count >= MaxChanges) return false;
            if (TryGet(change.Kind, change.Entity, out previous))
            {
                if (change.Kind == WorldKind.StoryFlag) return change.Value > previous;
                if (change.Kind == WorldKind.Lever) return change.Value != previous;
                return false;
            }
            if (change.Kind == WorldKind.KeystoneDoor) return change.Value <= Keystones;
            if (change.Kind == WorldKind.MapAltar) return MapFragments > 0;
            if (change.Kind == WorldKind.WellChallenge || change.Kind == WorldKind.SharedCheckpoint)
                return known.ContainsKey(new KeyValuePair<WorldKind, Guid>(WorldKind.SpiritWell, change.Entity));
            return true;
        }

        public bool Satisfies(WorldChange change)
        {
            int previous;
            if (!TryGet(change.Kind, change.Entity, out previous)) return false;
            if (change.Kind == WorldKind.Lever) return change.Value == previous;
            if (change.Kind == WorldKind.StoryFlag) return change.Value <= previous;
            return true;
        }

        public bool ChangedAfter(WorldChange change, int revision)
        {
            int lastUpdate;
            return change.Kind == WorldKind.Lever && leverUpdates.TryGetValue(change.Entity, out lastUpdate) && lastUpdate > revision;
        }

        public bool Commit(WorldChange change)
        {
            if (!CanCommit(change)) return false;
            Append(Count, new[] { change });
            return true;
        }

        public void Append(int start, WorldChange[] changes)
        {
            if (start < 0 || start > Count || changes.Length > MaxChanges - start)
                throw new InvalidDataException("World history has a gap");
            int index = 0;
            for (; index < changes.Length && start + index < Count; index++)
            {
                WorldChange existing = entries[start + index];
                WorldChange incoming = changes[index];
                if (existing.Kind != incoming.Kind || existing.Entity != incoming.Entity || existing.Value != incoming.Value)
                    throw new InvalidDataException("World history differs from the host");
            }
            if (index == changes.Length) return;
            var additions = new List<WorldChange>(changes.Length - index);
            var previousKeystones = Keystones;
            var previousFragments = MapFragments;
            int previousCount = Count;
            var previousValues = new Dictionary<KeyValuePair<WorldKind, Guid>, int?>(changes.Length - index);
            var previousLeverUpdates = new Dictionary<Guid, int>();
            try
            {
                for (; index < changes.Length; index++)
                {
                    WorldChange next = changes[index];
                    if (!CanCommit(next)) throw new InvalidDataException("World history contains a conflicting transaction");
                    var key = new KeyValuePair<WorldKind, Guid>(next.Kind, next.Entity);
                    int previous;
                    if (!previousValues.ContainsKey(key)) previousValues.Add(key, known.TryGetValue(key, out previous) ? (int?)previous : null);
                    if (next.Kind == WorldKind.Lever && !previousLeverUpdates.ContainsKey(next.Entity))
                    {
                        int oldRevision;
                        leverUpdates.TryGetValue(next.Entity, out oldRevision);
                        previousLeverUpdates.Add(next.Entity, oldRevision);
                    }
                    Add(next);
                    additions.Add(next);
                }
                Persist(entries);
            }
            catch
            {
                entries.RemoveRange(previousCount, additions.Count);
                fingerprints.RemoveRange(previousCount + 1, additions.Count);
                Keystones = previousKeystones;
                MapFragments = previousFragments;
                foreach (var pair in previousValues)
                {
                    if (pair.Value.HasValue) known[pair.Key] = pair.Value.Value;
                    else known.Remove(pair.Key);
                }
                foreach (var pair in previousLeverUpdates)
                {
                    if (pair.Value == 0) leverUpdates.Remove(pair.Key);
                    else leverUpdates[pair.Key] = pair.Value;
                }
                throw;
            }
        }

        private void Add(WorldChange change)
        {
            entries.Add(change);
            ulong hash = fingerprints[fingerprints.Count - 1];
            unchecked
            {
                hash = (hash ^ (byte)change.Kind) * 1099511628211UL;
                foreach (byte part in change.Entity.ToByteArray()) hash = (hash ^ part) * 1099511628211UL;
                hash = (hash ^ (uint)change.Value) * 1099511628211UL;
            }
            fingerprints.Add(hash);
            known[new KeyValuePair<WorldKind, Guid>(change.Kind, change.Entity)] = change.Value;
            switch (change.Kind)
            {
                case WorldKind.Keystone: Keystones += change.Value; break;
                case WorldKind.MapFragment: MapFragments++; break;
                case WorldKind.KeystoneDoor: Keystones -= change.Value; break;
                case WorldKind.MapAltar: MapFragments--; break;
                case WorldKind.Lever: leverUpdates[change.Entity] = Count; break;
            }
        }

        private static List<WorldChange> Load(string file)
        {
            var info = new FileInfo(file);
            if (info.Length < 40 || info.Length > 40 + EntrySize * MaxChanges)
                throw new InvalidDataException("World history has an invalid length");
            byte[] bytes = File.ReadAllBytes(file);
            int contentLength = bytes.Length - 32;
            using (var sha = SHA256.Create())
            {
                byte[] checksum = sha.ComputeHash(bytes, 0, contentLength);
                for (int i = 0; i < checksum.Length; i++)
                    if (bytes[contentLength + i] != checksum[i]) throw new InvalidDataException("World history checksum failed");
            }
            using (var stream = new MemoryStream(bytes, 0, contentLength))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadUInt32() != Magic) throw new InvalidDataException("Unknown world history format");
                int count = reader.ReadInt32();
                if (count < 0 || count > MaxChanges || count * EntrySize != contentLength - 8)
                    throw new InvalidDataException("World history has an invalid entry count");
                var result = new List<WorldChange>(count);
                for (int i = 0; i < count; i++) result.Add(WorldChange.Read(reader));
                return result;
            }
        }

        private void Persist(List<WorldChange> changes)
        {
            using (var stream = new MemoryStream(40 + EntrySize * changes.Count))
            using (var writer = new BinaryWriter(stream))
            using (var sha = SHA256.Create())
            {
                writer.Write(Magic);
                writer.Write(changes.Count);
                foreach (var change in changes) change.Write(writer);
                writer.Write(sha.ComputeHash(stream.GetBuffer(), 0, (int)stream.Length));
                AtomicFile.Write(path, stream.ToArray());
            }
        }
    }
}
