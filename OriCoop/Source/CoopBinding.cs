using System;
using System.Linq;
using BepInEx.Configuration;
using UnityEngine;

namespace OriCoop
{
    internal sealed class CoopBinding
    {
        private static int sampledFrame = -1;
        private static ushort previousPad, padEdges;
        private readonly ConfigEntry<KeyCode> keyboard;
        private readonly ConfigEntry<string> controller;
        private readonly KeyCode legacyController;

        public CoopBinding(ConfigFile config, string id)
        {
            var action = CoopControl.All.First(control => control.Id == id);
            keyboard = config.Bind("Keyboard", id, (KeyCode)Enum.Parse(typeof(KeyCode), action.DefaultKey));
            controller = config.Bind("Controller", id, "None");
            string value = controller.Value;
            if (value.StartsWith("Joystick", StringComparison.Ordinal) && Enum.IsDefined(typeof(KeyCode), value))
                legacyController = (KeyCode)Enum.Parse(typeof(KeyCode), value);
        }

        public string Hint
        {
            get
            {
                if (keyboard.Value == KeyCode.None) return CoopPad.Display(controller.Value);
                return controller.Value == "None" ? keyboard.Value.ToString() :
                    keyboard.Value + " / " + CoopPad.Display(controller.Value);
            }
        }

        public bool Pressed()
        {
            if (Time.frameCount != sampledFrame)
            {
                sampledFrame = Time.frameCount;
                ushort current = CoopPad.Read();
                padEdges = (ushort)(current & ~previousPad);
                previousPad = current;
            }
            return UnityEngine.Input.GetKeyDown(keyboard.Value) || UnityEngine.Input.GetKeyDown(legacyController) ||
                CoopPad.Pressed(controller.Value, padEdges);
        }
    }
}
