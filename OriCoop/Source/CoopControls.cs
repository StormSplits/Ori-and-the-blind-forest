using System;
using System.Runtime.InteropServices;

namespace OriCoop
{
    internal sealed class CoopControl
    {
        public readonly string Id, Label, DefaultKey;

        private CoopControl(string id, string label, string defaultKey)
        {
            Id = id;
            Label = label;
            DefaultKey = defaultKey;
        }

        public static readonly CoopControl[] All =
        {
            new CoopControl("DonateHealth", "Share health", "F3"),
            new CoopControl("DonateEnergy", "Share energy", "F4"),
            new CoopControl("GatherAtEntrance", "Meet teammate or return", "F5"),
            new CoopControl("Shield", "Shield teammate", "F6"),
            new CoopControl("TeammateBash", "Bash off teammate", "F7"),
            new CoopControl("MeetAtSpiritWell", "Meet at Spirit Well", "F8"),
            new CoopControl("MapMarker", "Place or clear map marker", "F9"),
            new CoopControl("SpiritWellFocus", "Focus at Spirit Well", "F10")
        };
    }

    internal static class CoopPad
    {
        private static readonly ushort[] Masks =
        {
            0x1000, 0x2000, 0x4000, 0x8000, 0x0100, 0x0200, 0x0020, 0x0010,
            0x0040, 0x0080, 0x0001, 0x0002, 0x0004, 0x0008
        };
        private static readonly string[] Names =
        {
            "A", "B", "X", "Y", "LB", "RB", "View", "Menu", "L Stick", "R Stick",
            "D-pad Up", "D-pad Down", "D-pad Left", "D-pad Right"
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct State
        {
            public uint Packet;
            public ushort Buttons;
            public byte LeftTrigger, RightTrigger;
            public short LeftX, LeftY, RightX, RightY;
        }

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
        private static extern uint ReadState(uint user, out State state);

        public static ushort Read()
        {
            for (uint user = 0; user < 4; user++)
            {
                State state;
                if (ReadState(user, out state) == 0) return state.Buttons;
            }
            return 0;
        }

        public static string FirstBinding(ushort buttons)
        {
            for (int index = 0; index < Masks.Length; index++)
                if ((buttons & Masks[index]) != 0) return "XInput" + index;
            return null;
        }

        private static int Index(string binding)
        {
            int index;
            return binding != null && binding.StartsWith("XInput", StringComparison.Ordinal) &&
                int.TryParse(binding.Substring(6), out index) && index >= 0 && index < Masks.Length ? index : -1;
        }

        public static bool Pressed(string binding, ushort buttons)
        {
            int index = Index(binding);
            return index >= 0 && (buttons & Masks[index]) != 0;
        }

        public static string Display(string binding)
        {
            int index = Index(binding);
            return index >= 0 ? Names[index] : binding == "None" ? "Unassigned" : binding;
        }
    }
}
