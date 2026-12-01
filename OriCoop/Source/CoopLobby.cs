using System;
using System.Collections.Generic;
using Game;
using HarmonyLib;
using UnityEngine;

namespace OriCoop
{
    internal sealed class CoopLobby
    {
        private static CoopLobby instance;
        private readonly bool host;
        private readonly Action<int> selectWorld;
        private readonly List<RigidbodyState> menuBodies = new List<RigidbodyState>();
        private LobbyState peer, local;
        private SaveSlotsUI blockedSlotInput;
        private bool connected, applyingSelection, opening, freeze, previousMenuButton, menuPhysicsHeld;
        private int selectedSlot = -1;
        private byte difficulty;
        private Guid hostSelection, usedSelection;
        private float openingUntil, previousScale;
        private bool previousAudioPause;
        private string notice;
        private float noticeUntil;

        public CoopLobby(bool hosting, Harmony harmony, Action<int> selectWorld)
        {
            instance = this;
            host = hosting;
            this.selectWorld = selectWorld;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SaveSlotsUI), "UsedSaveSlotSelected"),
                prefix: new HarmonyMethod(typeof(CoopLobby), "SelectExisting"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SaveSlotsUI), "EmptySaveSlotSelected"),
                prefix: new HarmonyMethod(typeof(CoopLobby), "SelectEmpty"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SaveSlotsUI), "SetDifficulty"),
                prefix: new HarmonyMethod(typeof(CoopLobby), "SelectDifficulty"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SaveSlotsUI), "FixedUpdate"),
                postfix: new HarmonyMethod(typeof(CoopLobby), "KeepSlotMenuActive"));
        }

        public LobbyState Local { get { return local; } }
        public bool Paused { get; private set; }
        public string PauseNotice { get; private set; }
        public string TitleNotice
        {
            get
            {
                if (local.Stage != LobbyStage.Title) return null;
                if (notice != null && Time.realtimeSinceStartup < noticeUntil) return notice;
                if (!connected) return host ? "Waiting for your teammate to connect" : "Connecting to the host";
                if (peer.Stage == LobbyStage.Starting) return "Connected. Your teammate is opening the start menu.";
                if (peer.Stage == LobbyStage.OpeningSlot) return "Your teammate is opening Slot " + peer.SlotNumber;
                if (host) return peer.Stage == LobbyStage.World ? "Select Slot " + peer.SlotNumber + " to rejoin your teammate" :
                    "Both players connected. Select a save slot.";
                if (peer.Stage == LobbyStage.World && peer.Selection == usedSelection)
                    return "Select Slot " + peer.SlotNumber + " to rejoin the host";
                return "Both players connected. Waiting for the host to select a slot.";
            }
        }

        private static bool SelectExisting(SaveSlotsUI __instance)
        {
            if (instance.applyingSelection) return true;
            if (!instance.CanSelect(__instance))
            {
                instance.blockedSlotInput = __instance;
                return false;
            }
            instance.Begin(__instance.CurrentSlotIndex, (byte)__instance.CurrentSaveSlot.SaveSlot.Difficulty);
            return true;
        }

        private static bool SelectEmpty(SaveSlotsUI __instance)
        {
            return instance.applyingSelection || instance.CanSelect(__instance);
        }

        private static bool SelectDifficulty(SaveSlotsUI __instance, DifficultyMode __0)
        {
            if (instance.applyingSelection) return true;
            if (!instance.CanSelect(__instance)) return false;
            instance.Begin(__instance.CurrentSlotIndex, (byte)__0);
            return true;
        }

        private static void KeepSlotMenuActive(SaveSlotsUI __instance)
        {
            if (instance.blockedSlotInput != __instance) return;
            instance.blockedSlotInput = null;
            __instance.Active = true;
        }

        private bool CanSelect(SaveSlotsUI menu)
        {
            if (opening || !AtTitle()) return false;
            if (!connected)
                return Announce("Connect both players before choosing a slot");
            if (!host)
            {
                if (peer.Stage == LobbyStage.World && peer.Slot == menu.CurrentSlotIndex && peer.Selection == usedSelection)
                    return true;
                return Announce("The host chooses the co-op save slot");
            }
            if (!peer.CanHostStart(menu.CurrentSlotIndex))
                return Announce(peer.Stage == LobbyStage.World ? "Your teammate must return to the title screen to switch slots" :
                    "Wait for your teammate to reach the title screen");
            return true;
        }

        private bool Announce(string message)
        {
            notice = message;
            noticeUntil = Time.realtimeSinceStartup + 4f;
            return false;
        }

        private void Begin(int slot, byte nativeDifficulty)
        {
            selectWorld(slot);
            selectedSlot = slot;
            difficulty = nativeDifficulty;
            opening = true;
            openingUntil = Time.realtimeSinceStartup + 25f;
            if (host) hostSelection = Guid.NewGuid();
            else usedSelection = peer.Selection;
        }

        private static bool AtTitle()
        {
            var game = GameStateMachine.Instance;
            return game && (game.CurrentState == GameStateMachine.State.StartScreen || game.CurrentState == GameStateMachine.State.TitleScreen) &&
                SaveSlotsManager.Instance && SaveSlotsUI.Instance && TitleScreenManager.CurrentScreen != TitleScreenManager.Screen.Undefined &&
                TitleScreenManager.CurrentScreen != TitleScreenManager.Screen.WaitingForSaveGame;
        }

        public void Update(PlayerFrame frame, bool linked)
        {
            connected = linked && frame != null;
            peer = connected ? frame.Lobby : new LobbyState();
            bool atTitle = AtTitle();
            var game = GameStateMachine.Instance;
            var controller = GameController.Instance;
            bool inWorld = game && controller && !controller.IsLoadingGame &&
                (game.CurrentState == GameStateMachine.State.Game || game.CurrentState == GameStateMachine.State.Prologue);

            if (opening && inWorld) opening = false;
            if (opening && atTitle && Time.realtimeSinceStartup >= openingUntil)
            {
                opening = false;
                if (SaveSlotsUI.Instance) SaveSlotsUI.Instance.Active = true;
                Announce("The selected slot did not open. Try selecting it again.");
            }
            // Let the native title screen finish querying saves before issuing the guest's selection.
            if (!host && connected && atTitle && !opening && peer.Selection != Guid.Empty && peer.Selection != usedSelection &&
                (peer.Stage == LobbyStage.OpeningSlot || peer.Stage == LobbyStage.World)) JoinHostSlot();
            if (!host && inWorld && connected && peer.Stage == LobbyStage.World && peer.Slot == selectedSlot)
                usedSelection = peer.Selection;

            bool menuButton = PlayerInput.Instance && PlayerInput.Instance.Active && PlayerInput.Instance.Start.GetButton();
            if (freeze && inWorld && menuButton && !previousMenuButton && GameController.IsFocused && UI.Menu)
                UI.Menu.DoMenuKeyPress();
            previousMenuButton = menuButton;

            int slot = selectedSlot;
            if (inWorld && slot < 0 && SaveSlotsManager.Instance) slot = SaveSlotsManager.CurrentSlotIndex;
            local = new LobbyState
            {
                Stage = opening ? LobbyStage.OpeningSlot : inWorld ? LobbyStage.World : atTitle ? LobbyStage.Title : LobbyStage.Starting,
                SlotNumber = slot < 0 ? (byte)0 : (byte)(slot + 1), Difficulty = difficulty,
                Selection = host ? hostSelection : usedSelection,
                MenuOpen = inWorld && UI.MainMenuVisible
            };

            bool remotePause = connected && local.SharesWorld(peer) && peer.MenuOpen;
            bool atPeerTitle = connected && local.IsWaitingForPeer(peer);
            Paused = local.MenuOpen || remotePause || atPeerTitle;
            PauseNotice = remotePause ? (host ? "The guest has paused the game" : "The host has paused the game") :
                atPeerTitle ? (host ? "The guest is at the title screen" : "The host is at the title screen") : null;
            HoldMenuPhysics(local.MenuOpen);
            ApplyRemoteFreeze((remotePause || atPeerTitle) && !local.MenuOpen);
            CoopClock.SetPaused(Paused);
        }

        private void HoldMenuPhysics(bool hold)
        {
            if (menuPhysicsHeld == hold) return;
            menuPhysicsHeld = hold;
            if (hold)
            {
                // The native menu suspends game scripts but leaves Unity physics ticking for its UI.
                foreach (var body in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
                {
                    if (!body.gameObject.activeInHierarchy || body.isKinematic) continue;
                    menuBodies.Add(new RigidbodyState { Rigidbody = body, Velocity = body.velocity, AngularVelocity = body.angularVelocity });
                    body.isKinematic = true;
                }
            }
            else
            {
                foreach (var state in menuBodies)
                {
                    var body = state.Rigidbody;
                    if (!body) continue;
                    body.isKinematic = false;
                    if (!body.gameObject.activeInHierarchy) continue;
                    body.velocity = state.Velocity;
                    body.angularVelocity = state.AngularVelocity;
                }
                menuBodies.Clear();
            }
        }

        private void JoinHostSlot()
        {
            var menu = SaveSlotsUI.Instance;
            if (!menu || !menu.ItemsUI) return;
            if (UI.MainMenuVisible && UI.Menu) UI.Menu.HideMenuScreen(true);
            SaveSlotsManager.PrepareSlots();
            TitleScreenManager.SetScreenImmediate(TitleScreenManager.Screen.SaveSlots);
            menu.RefreshSlots();
            if (peer.Slot >= menu.Items.Count || !menu.Items[peer.Slot]) return;
            menu.SetCurrentItemAndScroll(peer.Slot);
            menu.CurrentSaveSlot.ChangeSelectionIndex(-1);
            if (menu.CurrentSaveSlot.HasSave && !menu.CurrentSaveSlot.IsReady) return;
            applyingSelection = true;
            try
            {
                Begin(peer.Slot, peer.Difficulty);
                if (menu.CurrentSaveSlot.HasSave)
                {
                    menu.UsedSaveSlotSelected();
                    menu.Active = false;
                }
                else
                {
                    menu.EmptySaveSlotSelected();
                    menu.SetDifficulty((DifficultyMode)peer.Difficulty);
                }
            }
            finally { applyingSelection = false; }
        }

        private void ApplyRemoteFreeze(bool hold)
        {
            if (freeze == hold) return;
            freeze = hold;
            if (hold)
            {
                previousScale = Time.timeScale;
                previousAudioPause = AudioListener.pause;
                Time.timeScale = 0f;
                AudioListener.pause = true;
            }
            else
            {
                Time.timeScale = previousScale;
                AudioListener.pause = previousAudioPause;
            }
        }

        public void Dispose()
        {
            ApplyRemoteFreeze(false);
            HoldMenuPhysics(false);
            CoopClock.SetPaused(false);
            instance = null;
        }
    }

    internal static class CoopClock
    {
        private static float stoppedAt, pausedDuration;
        private static bool paused;
        internal static float Now { get { return (paused ? stoppedAt : Time.realtimeSinceStartup) - pausedDuration; } }

        internal static void SetPaused(bool value)
        {
            if (paused == value) return;
            paused = value;
            if (paused) stoppedAt = Time.realtimeSinceStartup;
            else pausedDuration += Time.realtimeSinceStartup - stoppedAt;
        }
    }
}
