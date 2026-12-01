using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace OriCoop
{
    internal sealed class PlayerFrame
    {
        public LobbyState Lobby;
        public bool Active;
        public Guid Scene, Sprite;
        public float X, Y, Z, Vx, Vy, OffsetX, OffsetY, OffsetZ;
        public float RotationX, RotationY, RotationZ, RotationW;
        public float ScaleX, ScaleY, ScaleZ, Health, MaxHealth, Energy, MaxEnergy;
        public bool Safe, Attacking, HasCheckpoint, HasMarker;
        public Guid WellFocus;
        public float CheckpointX, CheckpointY, MarkerX, MarkerY;

        internal void Write(BinaryWriter writer)
        {
            Lobby.Write(writer);
            writer.Write(Active);
            if (!Active) return;
            writer.Write(Scene.ToByteArray());
            writer.Write(Sprite.ToByteArray());
            writer.Write(X); writer.Write(Y); writer.Write(Z);
            writer.Write(Vx); writer.Write(Vy);
            writer.Write(OffsetX); writer.Write(OffsetY); writer.Write(OffsetZ);
            writer.Write(RotationX); writer.Write(RotationY); writer.Write(RotationZ); writer.Write(RotationW);
            writer.Write(ScaleX); writer.Write(ScaleY); writer.Write(ScaleZ);
            writer.Write(Health); writer.Write(MaxHealth); writer.Write(Energy); writer.Write(MaxEnergy);
            writer.Write((byte)((Safe ? 1 : 0) | (Attacking ? 4 : 0) |
                (HasCheckpoint ? 8 : 0) | (HasMarker ? 16 : 0) | (WellFocus != Guid.Empty ? 32 : 0)));
            if (HasCheckpoint) { writer.Write(CheckpointX); writer.Write(CheckpointY); }
            if (HasMarker) { writer.Write(MarkerX); writer.Write(MarkerY); }
            if (WellFocus != Guid.Empty) writer.Write(WellFocus.ToByteArray());
        }

        internal static PlayerFrame Read(BinaryReader reader)
        {
            var frame = new PlayerFrame();
            frame.Lobby = LobbyState.Read(reader);
            frame.Active = reader.ReadBoolean();
            if (!frame.Active) return frame;
            frame.Scene = new Guid(reader.ReadBytes(16));
            frame.Sprite = new Guid(reader.ReadBytes(16));
            frame.X = ReadFloat(reader); frame.Y = ReadFloat(reader); frame.Z = ReadFloat(reader);
            frame.Vx = ReadFloat(reader); frame.Vy = ReadFloat(reader);
            frame.OffsetX = ReadFloat(reader); frame.OffsetY = ReadFloat(reader); frame.OffsetZ = ReadFloat(reader);
            frame.RotationX = ReadFloat(reader); frame.RotationY = ReadFloat(reader);
            frame.RotationZ = ReadFloat(reader); frame.RotationW = ReadFloat(reader);
            frame.ScaleX = ReadFloat(reader); frame.ScaleY = ReadFloat(reader); frame.ScaleZ = ReadFloat(reader);
            frame.Health = ReadFloat(reader); frame.MaxHealth = ReadFloat(reader);
            frame.Energy = ReadFloat(reader); frame.MaxEnergy = ReadFloat(reader);
            int flags = reader.ReadByte();
            if (flags > 63) throw new InvalidDataException("Invalid player flags");
            frame.Safe = (flags & 1) != 0;
            frame.Attacking = (flags & 4) != 0;
            frame.HasCheckpoint = (flags & 8) != 0;
            frame.HasMarker = (flags & 16) != 0;
            if (frame.HasCheckpoint) { frame.CheckpointX = ReadFloat(reader); frame.CheckpointY = ReadFloat(reader); }
            if (frame.HasMarker) { frame.MarkerX = ReadFloat(reader); frame.MarkerY = ReadFloat(reader); }
            if ((flags & 32) != 0) frame.WellFocus = new Guid(reader.ReadBytes(16));
            return frame;
        }

        internal PlayerFrame WithLobby(LobbyState lobby)
        {
            var copy = (PlayerFrame)MemberwiseClone();
            copy.Lobby = lobby;
            return copy;
        }

        private static float ReadFloat(BinaryReader reader)
        {
            float value = reader.ReadSingle();
            if (float.IsNaN(value) || Math.Abs(value) > 1000000f)
                throw new InvalidDataException("Invalid player frame");
            return value;
        }
    }

    internal sealed class PeerSession : IDisposable
    {
        private const uint Protocol = 0x3643524F;
        internal const int MaxPayload = 8192;
        private sealed class Packet
        {
            public readonly PlayerFrame Frame;
            public readonly byte[] Payload;

            public Packet(PlayerFrame frame, byte[] payload)
            {
                Frame = frame;
                Payload = payload;
            }
        }
        private readonly bool hosting;
        private readonly IPAddress address;
        private readonly int port;
        private readonly byte[] secret;
        private readonly string worldPath;
        private readonly RNGCryptoServiceProvider random = new RNGCryptoServiceProvider();
        private readonly Thread worker;
        private readonly ManualResetEvent stopping = new ManualResetEvent(false);
        private readonly object gate = new object();
        private TcpClient connection;
        private TcpListener listener;
        private volatile Packet local = new Packet(new PlayerFrame(), new byte[0]);
        private volatile Packet remote;
        private volatile string status;
        private volatile bool connected;
        private Guid world;

        public string Status { get { return status; } }
        public bool Connected { get { return connected; } }
        public PlayerFrame Remote { get { var packet = remote; return packet == null ? null : packet.Frame; } }
        public byte[] Payload { get { var packet = remote; return packet == null ? null : packet.Payload; } }

        public void ReadRemote(out PlayerFrame frame, out byte[] payload)
        {
            Packet packet = remote;
            frame = packet == null ? null : packet.Frame;
            payload = packet == null ? null : packet.Payload;
        }

        public PeerSession(bool hosting, IPAddress address, int port, string secret, string profile)
        {
            this.hosting = hosting;
            this.address = address;
            this.port = port;
            this.secret = Encoding.UTF8.GetBytes(secret);
            worldPath = Path.Combine(profile, "world-id.txt");
            if (File.Exists(worldPath))
            {
                world = new Guid(File.ReadAllText(worldPath).Trim());
                if (world == Guid.Empty) throw new InvalidDataException("Invalid profile world ID");
            }
            else if (hosting)
            {
                world = Guid.NewGuid();
                StoreWorld(world);
            }

            if (hosting)
            {
                listener = new TcpListener(address, port);
                listener.Start(1);
            }
            worker = new Thread(Run);
            worker.IsBackground = true;
            worker.Name = "Ori Co-op network";
            worker.Start();
        }

        public void Publish(PlayerFrame frame, byte[] payload = null)
        {
            if (payload != null && payload.Length > MaxPayload) throw new ArgumentException("Co-op packet is too large");
            local = new Packet(frame, payload ?? new byte[0]);
        }

        private void Run()
        {
            while (!stopping.WaitOne(0, false))
            {
                TcpClient peer = null;
                try
                {
                    status = hosting ? "Waiting for teammate" : "Connecting to host";
                    peer = hosting ? listener.AcceptTcpClient() : new TcpClient(AddressFamily.InterNetwork);
                    lock (gate)
                    {
                        if (stopping.WaitOne(0, false)) break;
                        connection = peer;
                    }
                    if (!hosting) Connect(peer);
                    peer.NoDelay = true;
                    peer.ReceiveTimeout = 4000;
                    peer.SendTimeout = 4000;
                    Exchange(peer.GetStream());
                }
                catch (Exception error)
                {
                    if (stopping.WaitOne(0, false)) break;
                    status = error is InvalidDataException ? error.Message : "Connection interrupted";
                }
                finally
                {
                    connected = false;
                    remote = null;
                    lock (gate)
                    {
                        connection = null;
                        if (peer != null) peer.Close();
                    }
                }
                stopping.WaitOne(1500, false);
            }
        }

        private void Connect(TcpClient peer)
        {
            IAsyncResult attempt = peer.BeginConnect(address, port, null, null);
            using (WaitHandle completed = attempt.AsyncWaitHandle)
            {
                if (WaitHandle.WaitAny(new WaitHandle[] { completed, stopping }, 2500, false) != 0)
                    throw new IOException("Connection timed out");
                peer.EndConnect(attempt);
            }
        }

        private void Exchange(NetworkStream stream)
        {
            using (var reader = new BinaryReader(stream))
            using (var writer = new BinaryWriter(stream))
            using (var packet = new MemoryStream(128))
            using (var frameWriter = new BinaryWriter(packet))
            {
                Authenticate(reader, writer);
                status = "Connected";
                connected = true;
                while (!stopping.WaitOne(0, false))
                {
                    packet.SetLength(0);
                    Packet current = local;
                    current.Frame.Write(frameWriter);
                    frameWriter.Write((ushort)current.Payload.Length);
                    frameWriter.Write(current.Payload);
                    stream.Write(packet.GetBuffer(), 0, (int)packet.Length);
                    PlayerFrame remoteFrame = PlayerFrame.Read(reader);
                    int length = reader.ReadUInt16();
                    if (length > MaxPayload) throw new InvalidDataException("Co-op packet is too large");
                    byte[] payload = reader.ReadBytes(length);
                    if (payload.Length != length) throw new EndOfStreamException();
                    remote = new Packet(remoteFrame, payload);
                    stopping.WaitOne(25, false);
                }
            }
        }

        private void Authenticate(BinaryReader reader, BinaryWriter writer)
        {
            var localNonce = new byte[32];
            random.GetBytes(localNonce);
            writer.Write(Protocol);
            writer.Write(localNonce);
            if (reader.ReadUInt32() != Protocol) throw new InvalidDataException("Incompatible co-op protocol");
            byte[] remoteNonce = reader.ReadBytes(32);
            if (remoteNonce.Length != 32) throw new EndOfStreamException();
            byte[] hostNonce = hosting ? localNonce : remoteNonce;
            byte[] guestNonce = hosting ? remoteNonce : localNonce;

            if (hosting)
            {
                if (!Match(reader.ReadBytes(32), Proof(0, hostNonce, guestNonce, Guid.Empty)))
                    throw new InvalidDataException("Teammate authentication failed");
                writer.Write(world.ToByteArray());
                writer.Write(Proof(1, hostNonce, guestNonce, world));
                if (!Match(reader.ReadBytes(32), Proof(2, hostNonce, guestNonce, world)))
                    throw new InvalidDataException("Teammate rejected this world");
            }
            else
            {
                writer.Write(Proof(0, hostNonce, guestNonce, Guid.Empty));
                var hostWorld = new Guid(reader.ReadBytes(16));
                if (!Match(reader.ReadBytes(32), Proof(1, hostNonce, guestNonce, hostWorld)))
                    throw new InvalidDataException("Host authentication failed");
                if (hostWorld == Guid.Empty || (world != Guid.Empty && world != hostWorld))
                    throw new InvalidDataException("This profile belongs to another world");
                if (world == Guid.Empty)
                {
                    StoreWorld(hostWorld);
                    world = hostWorld;
                }
                writer.Write(Proof(2, hostNonce, guestNonce, world));
            }
        }

        private byte[] Proof(byte role, byte[] hostNonce, byte[] guestNonce, Guid worldId)
        {
            var input = new byte[81];
            input[0] = role;
            Buffer.BlockCopy(hostNonce, 0, input, 1, 32);
            Buffer.BlockCopy(guestNonce, 0, input, 33, 32);
            Buffer.BlockCopy(worldId.ToByteArray(), 0, input, 65, 16);
            using (var hmac = new HMACSHA256(secret)) return hmac.ComputeHash(input);
        }

        private static bool Match(byte[] received, byte[] expected)
        {
            if (received.Length != expected.Length) return false;
            int different = 0;
            for (int index = 0; index < received.Length; index++) different |= received[index] ^ expected[index];
            return different == 0;
        }

        private void StoreWorld(Guid id)
        {
            AtomicFile.Write(worldPath, Encoding.ASCII.GetBytes(id.ToString("D")));
        }

        public void Dispose()
        {
            lock (gate)
            {
                stopping.Set();
                if (listener != null) listener.Stop();
                if (connection != null) connection.Close();
            }
            if (worker.Join(5000)) stopping.Close();
        }

        public void Disconnect()
        {
            lock (gate) if (connection != null) connection.Close();
        }
    }
}
