using System;
using System.Collections.Generic;
using System.IO;

namespace OriCoop
{
    internal sealed class WorldReplication
    {
        private const int BatchSize = 24;
        private const int MaxPending = 512;
        private readonly bool host;
        private readonly List<WorldChange> pending = new List<WorldChange>();
        private readonly List<WorldChange> rejected = new List<WorldChange>();
        private int guestRevision;
        public readonly WorldJournal Journal;
        public int HostRevision { get; private set; }

        public WorldReplication(bool host, string profile)
        {
            this.host = host;
            Journal = new WorldJournal(profile);
        }

        public bool Propose(WorldChange change)
        {
            if (Journal.Satisfies(change)) return true;
            if (host) return Journal.Commit(change);
            if (!change.Valid) return false;
            for (int i = 0; i < pending.Count; i++)
            {
                if (pending[i].Kind != change.Kind || pending[i].Entity != change.Entity) continue;
                pending[i] = change;
                return true;
            }
            if (pending.Count >= MaxPending) return false;
            pending.Add(change);
            return true;
        }

        public byte[] Send(byte[] transient)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Journal.Count);
                writer.Write(Journal.Fingerprint(Journal.Count));
                if (host)
                {
                    int start = Math.Min(guestRevision, Journal.Count);
                    int count = Math.Min(Journal.Count - start, BatchSize);
                    writer.Write(start);
                    writer.Write((byte)count);
                    for (int i = 0; i < count; i++) Journal[start + i].Write(writer);
                    writer.Write((byte)rejected.Count);
                    foreach (var change in rejected) change.Write(writer);
                }
                else
                {
                    int count = Math.Min(pending.Count, BatchSize);
                    writer.Write((byte)count);
                    for (int i = 0; i < count; i++) pending[i].Write(writer);
                }
                if (transient != null) writer.Write(transient);
                return stream.ToArray();
            }
        }

        public byte[] Receive(byte[] packet, Func<WorldChange, bool> validate)
        {
            using (var stream = new MemoryStream(packet, false))
            using (var reader = new BinaryReader(stream))
            {
                int revision = reader.ReadInt32();
                ulong fingerprint = reader.ReadUInt64();
                if (revision < 0 || revision > WorldJournal.MaxChanges)
                    throw new InvalidDataException("Invalid world revision");
                if (host)
                {
                    if (revision > Journal.Count) throw new InvalidDataException("Guest has a newer world history than the host");
                    if (Journal.Fingerprint(revision) != fingerprint) throw new InvalidDataException("Guest history differs from the host");
                    guestRevision = revision;
                    WorldChange[] proposals = ReadList(reader);
                    rejected.Clear();
                    foreach (var proposal in proposals)
                    {
                        if (Journal.Satisfies(proposal)) continue;
                        if (Journal.ChangedAfter(proposal, revision) || !validate(proposal) || !Journal.Commit(proposal)) rejected.Add(proposal);
                    }
                    HostRevision = Journal.Count;
                }
                else
                {
                    int start = reader.ReadInt32();
                    WorldChange[] changes = ReadList(reader);
                    var denials = ReadList(reader);
                    if (revision < Journal.Count || start < 0 || start > revision || changes.Length > revision - start)
                        throw new InvalidDataException("Host world history has rolled back");
                    // A new connection can initially contain a packet prepared for an older peer.
                    // The next packet will reflect the revision we advertise on this connection.
                    if (start <= Journal.Count) Journal.Append(start, changes);
                    if (revision == Journal.Count && Journal.Fingerprint(revision) != fingerprint)
                        throw new InvalidDataException("World history differs from the host");
                    HostRevision = revision;
                    pending.RemoveAll(change => Journal.Satisfies(change) || Contains(denials, change));
                }
                return reader.ReadBytes((int)(stream.Length - stream.Position));
            }
        }

        public void ResetLink()
        {
            guestRevision = 0;
            rejected.Clear();
        }

        private static bool Contains(WorldChange[] changes, WorldChange other)
        {
            foreach (var change in changes)
                if (change.Kind == other.Kind && change.Entity == other.Entity && change.Value == other.Value) return true;
            return false;
        }

        private static WorldChange[] ReadList(BinaryReader reader)
        {
            int count = reader.ReadByte();
            if (count > BatchSize) throw new InvalidDataException("Too many world changes in a packet");
            var result = new WorldChange[count];
            for (int i = 0; i < count; i++) result[i] = WorldChange.Read(reader);
            return result;
        }
    }
}
