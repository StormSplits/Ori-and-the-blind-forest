using System;
using System.IO;

namespace OriCoop
{
    internal enum LobbyStage : byte { Starting, Title, OpeningSlot, World }

    internal struct LobbyState
    {
        internal const int SlotCount = 10;
        public LobbyStage Stage;
        public byte SlotNumber, Difficulty;
        public bool MenuOpen;
        public Guid Selection;

        public int Slot { get { return SlotNumber - 1; } }

        public bool SharesWorld(LobbyState other)
        {
            return Stage == LobbyStage.World && other.Stage == LobbyStage.World && SlotNumber != 0 && SlotNumber == other.SlotNumber;
        }

        public bool CanHostStart(int slot)
        {
            return Stage == LobbyStage.Title || Stage == LobbyStage.World && Slot == slot;
        }

        public bool IsWaitingForPeer(LobbyState other)
        {
            return Stage == LobbyStage.World && SlotNumber != 0 && SlotNumber == other.SlotNumber && other.Stage == LobbyStage.Title;
        }

        public void Write(BinaryWriter writer)
        {
            writer.Write((byte)Stage);
            writer.Write(SlotNumber);
            writer.Write(Difficulty);
            writer.Write(MenuOpen);
            writer.Write(Selection.ToByteArray());
        }

        public static LobbyState Read(BinaryReader reader)
        {
            var state = new LobbyState { Stage = (LobbyStage)reader.ReadByte(), SlotNumber = reader.ReadByte(),
                Difficulty = reader.ReadByte(), MenuOpen = reader.ReadBoolean(), Selection = new Guid(reader.ReadBytes(16)) };
            if (state.Stage > LobbyStage.World || state.SlotNumber > SlotCount || state.Difficulty > 3 ||
                (state.Stage == LobbyStage.OpeningSlot || state.Stage == LobbyStage.World) && state.SlotNumber == 0)
                throw new InvalidDataException("Invalid co-op menu state");
            return state;
        }
    }
}
