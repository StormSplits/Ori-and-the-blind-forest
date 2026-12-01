using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using BepInEx;
using Core;
using Game;
using HarmonyLib;
using UnityEngine;

namespace OriCoop
{
    [BepInPlugin(Id, "Ori DE LAN Co-op", "0.6.0")]
    public sealed class Plugin : BaseUnityPlugin
    {
        private const string Id = "ori.de.lan.coop";
        private const string AssemblyFingerprint = "18E70A4C96F093B6DC0ECE83AD2842FD45A130196F17A13008D202E7B69C1D88";
        private static string saveDirectory;
        private static SharedCampaign campaign;
        private static Plugin instance;
        private FileStream profileLock;
        private PeerSession session;
        private TeammateRenderer avatar;
        private CoopActions coop;
        private SharedCombat combat;
        private EnemyLoot loot;
        private SharedSceneMotion motion;
        private ProtectedEncounters encounters;
        private CoopHud hud;
        private CoopLobby lobby;
        private PlayerFrame currentFrame;
        private string lastStatus;
        private bool ready;
        private bool hosting;
        private float nextSend;
        private float lastReceivedAt;
        private PlayerFrame lastReceived;
        private byte[] lastPayload;
        private bool wasSharingWorld;
        private Harmony harmony;

        private void Awake()
        {
            string mode = Environment.GetEnvironmentVariable("ORICOOP_MODE");
            if (string.IsNullOrEmpty(mode)) return;

            try
            {
                hosting = mode == "Host";
                if (!hosting && mode != "Join") throw new ArgumentException("Unknown co-op mode");
                string profile = Environment.GetEnvironmentVariable("ORICOOP_PROFILE");
                string secret = Environment.GetEnvironmentVariable("ORICOOP_KEY");
                IPAddress address;
                int port;
                if (string.IsNullOrEmpty(profile) || secret == null || secret.Length < 16 ||
                    !IPAddress.TryParse(Environment.GetEnvironmentVariable("ORICOOP_ADDRESS"), out address) ||
                    address.AddressFamily != AddressFamily.InterNetwork ||
                    !int.TryParse(Environment.GetEnvironmentVariable("ORICOOP_PORT"), out port) || port < 1 || port > 65535)
                    throw new ArgumentException("Invalid launch settings. Use Start-Coop.ps1 to launch co-op.");

                Directory.CreateDirectory(profile);
                profileLock = new FileStream(Path.Combine(profile, "in-use.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                saveDirectory = Path.Combine(profile, "saves");
                Directory.CreateDirectory(saveDirectory);
                CheckBuild();
                harmony = new Harmony(Id);
                harmony.Patch(AccessTools.PropertyGetter(typeof(OutputFolder), "PlayerDataFolderPath"),
                    prefix: new HarmonyMethod(typeof(Plugin), "RedirectPlayerData"));
                harmony.Patch(AccessTools.Method(typeof(SaveGameController), "SaveToFile"),
                    prefix: new HarmonyMethod(typeof(Plugin), "WriteSave"));
                harmony.Patch(AccessTools.Method(typeof(SaveGameController), "LoadFromFile"),
                    prefix: new HarmonyMethod(typeof(Plugin), "LoadSave"));
                harmony.Patch(AccessTools.DeclaredMethod(typeof(SaveSlotsManager), "PrepareSlots"),
                    prefix: new HarmonyMethod(typeof(Plugin), "RepairSlotList"));
                harmony.Patch(AccessTools.DeclaredMethod(typeof(GameController), "OnApplicationFocus"),
                    prefix: new HarmonyMethod(typeof(Plugin), "KeepCoopRunning"));
                harmony.Patch(AccessTools.DeclaredMethod(typeof(ReturnToTitleScreenAction), "Perform"),
                    prefix: new HarmonyMethod(typeof(Plugin), "SaveBeforeTitle"));
                campaign = new SharedCampaign(hosting, profile, harmony);
                coop = new CoopActions(hosting, profile, Config, harmony, campaign);
                combat = new SharedCombat(hosting, coop, harmony);
                loot = new EnemyLoot(campaign, harmony);
                motion = new SharedSceneMotion(hosting, combat, harmony);
                encounters = new ProtectedEncounters(hosting, harmony, Config, message => Logger.LogInfo(message));
                encounters.AttachWorld(campaign);
                hud = new CoopHud(Config, hosting);
                lobby = new CoopLobby(hosting, harmony, SelectSlot);
                session = new PeerSession(hosting, address, port, secret, profile);
                avatar = new TeammateRenderer(hud.Color);
                Application.runInBackground = true;
                DontDestroyOnLoad(gameObject);
                instance = this;
                ready = true;
                Logger.LogInfo("Started " + mode + " on " + address + ":" + port + " with isolated saves");
            }
            catch (Exception error)
            {
                Logger.LogError(error);
                Application.Quit();
            }
        }

        private static void SaveBeforeTitle()
        {
            if (instance) instance.SaveOnExit();
        }

        private void OnApplicationQuit() { SaveOnExit(); }

        private void SaveOnExit()
        {
            if (!ready) return;
            var actor = CurrentPlayer();
            if (!encounters.CanSaveOnExit(actor) || !Scenes.Manager || !Scenes.Manager.FindLoadedSceneRootFromPosition(actor.Position)) return;
            var controller = GameController.Instance;
            if (!controller.SaveGameController.CanPerformSave()) return;
            try
            {
                controller.CreateCheckpoint();
                controller.SaveGameController.PerformSave();
            }
            catch (Exception error) { Logger.LogWarning("Could not save the exit checkpoint. " + error.GetType().Name); }
        }

        private void SelectSlot(int index)
        {
            campaign.SelectSlot(index);
            coop.StartSlot(index);
            combat.StartSlot();
            loot.StartSlot();
            motion.StartSlot();
            encounters.StartSlot();
            currentFrame = new PlayerFrame();
            lastPayload = null;
            lastReceived = null;
            avatar.Hide();
        }

        private static void CheckBuild()
        {
            using (var hash = System.Security.Cryptography.SHA256.Create())
            using (FileStream assembly = File.OpenRead(Path.Combine(Path.Combine(Application.dataPath, "Managed"), "Assembly-CSharp.dll")))
            {
                string actual = BitConverter.ToString(hash.ComputeHash(assembly)).Replace("-", "");
                if (actual != AssemblyFingerprint) throw new InvalidDataException("This Ori build has not been validated for the co-op plugin");
            }
        }

        private static bool RedirectPlayerData(ref string __result)
        {
            __result = saveDirectory;
            return false;
        }

        private static bool KeepCoopRunning(GameController __instance, bool __0)
        {
            __instance.PreventFocusPause = true;
            GameController.IsFocused = __0;
            Application.runInBackground = true;
            return false;
        }

        private static bool WriteSave(SaveGameController __instance, string filename)
        {
            // Preserve the native save format and replace the file only after all bytes are written.
            string fullPath = Path.GetFullPath(filename);
            if (!string.Equals(Path.GetDirectoryName(fullPath), saveDirectory, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Co-op save path is outside the selected profile");
            AtomicFile.Write(fullPath, campaign.WriteSaveTrailer(__instance.SaveToBytes()));
            return false;
        }

        private static bool LoadSave(SaveGameController __instance, string filename, ref bool __result)
        {
            string fullPath = Path.GetFullPath(filename);
            if (!string.Equals(Path.GetDirectoryName(fullPath), saveDirectory, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Co-op save path is outside the selected profile");
            string previous = fullPath + ".previous";
            if (!File.Exists(previous)) return true;

            if (TryReadSave(__instance, fullPath)) { __result = true; return false; }
            __result = TryReadSave(__instance, previous);
            if (__result) RestorePreviousSave(fullPath, previous);
            return false;
        }

        private static void RepairSlotList()
        {
            // Only repair a present file. A player can deliberately delete a slot without erasing its backup.
            for (int slot = 0; slot < SaveGameController.MAX_SAVES; slot++)
            {
                string file = Path.Combine(saveDirectory, "saveFile" + slot + ".sav");
                string previous = file + ".previous";
                if (File.Exists(file) && File.Exists(previous) && !HasSlotHeader(file) && HasSlotHeader(previous))
                    RestorePreviousSave(file, previous);
            }
        }

        private static bool HasSlotHeader(string path)
        {
            try
            {
                using (var reader = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)))
                    return new SaveSlotInfo().LoadFromReader(reader);
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is InvalidDataException) && !(error is ArgumentException)) throw;
                return false;
            }
        }

        private static void RestorePreviousSave(string path, string previous)
        {
            byte[] recovered = File.ReadAllBytes(previous);
            if (File.Exists(path)) File.Move(path, path + ".damaged-" + Guid.NewGuid().ToString("N"));
            AtomicFile.Write(path, recovered);
            UnityEngine.Debug.Log("Ori Co-op recovered the previous native save: " + Path.GetFileName(path));
        }

        private static bool TryReadSave(SaveGameController controller, string filename)
        {
            try
            {
                using (var reader = new BinaryReader(File.Open(filename, FileMode.Open, FileAccess.Read, FileShare.Read)))
                    return controller.LoadFromReader(reader);
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is InvalidDataException) && !(error is ArgumentException)) throw;
                return false;
            }
        }

        private void LateUpdate()
        {
            if (!ready) return;
            float realNow = Time.realtimeSinceStartup;
            string status = session.Status;
            if (!string.Equals(status, lastStatus, StringComparison.Ordinal))
            {
                lastStatus = status;
                Logger.LogInfo(status);
            }

            var sein = CurrentPlayer();
            PlayerFrame frame;
            byte[] payload;
            session.ReadRemote(out frame, out payload);
            bool connected = session.Connected;
            lobby.Update(frame, connected);
            bool sharingWorld = connected && frame != null && lobby.Local.SharesWorld(frame.Lobby);
            if (sharingWorld != wasSharingWorld)
            {
                wasSharingWorld = sharingWorld;
                campaign.ResetLink();
                lastPayload = null;
            }
            if (lobby.Paused)
            {
                if (realNow >= nextSend)
                {
                    nextSend = realNow + 0.025f;
                    session.Publish((currentFrame ?? new PlayerFrame()).WithLobby(lobby.Local));
                }
                hud.UpdateMap(currentFrame, sharingWorld ? frame : null);
                return;
            }
            if (!sharingWorld)
            {
                frame = null;
                payload = null;
            }
            float now = CoopClock.Now;
            coop.Update(sein, frame, now, encounters.Running);
            combat.Update(sein, frame);
            motion.Update(sein, frame, now);
            if (payload != null && payload.Length > 0 && payload != lastPayload)
            {
                lastPayload = payload;
                try
                {
                    var transient = campaign.Receive(payload);
                    if (transient.Length != 0)
                        using (var reader = new BinaryReader(new MemoryStream(transient, false)))
                        {
                            coop.Read(reader, sein);
                            combat.Read(reader);
                            loot.Read(reader, now);
                            motion.Read(reader, now);
                            encounters.Read(reader, now);
                            if (reader.BaseStream.Position != reader.BaseStream.Length)
                                throw new InvalidDataException("Unexpected co-op message data");
                        }
                }
                catch (Exception error)
                {
                    Logger.LogError("Shared world update failed: " + error.Message);
                    session.Disconnect();
                }
            }
            encounters.Update(sein, frame, sharingWorld, now);
            sein = CurrentPlayer();
            campaign.Update(sein, now);
            loot.Update(sein, now);
            if (realNow >= nextSend)
            {
                nextSend = realNow + 0.025f;
                currentFrame = sein ? Capture(sein) : new PlayerFrame();
                currentFrame.Lobby = lobby.Local;
                if (sein) coop.Populate(currentFrame, sein, now);
                if (!sharingWorld) session.Publish(currentFrame);
                else
                {
                    using (var stream = new MemoryStream())
                    using (var writer = new BinaryWriter(stream))
                    {
                        coop.Write(writer, now);
                        combat.Write(writer, now);
                        loot.Write(writer, now);
                        motion.Write(writer);
                        encounters.Write(writer);
                        session.Publish(currentFrame, campaign.Send(stream.ToArray()));
                    }
                }
            }

            hud.UpdateMap(currentFrame, frame);
            if (frame != lastReceived)
            {
                lastReceived = frame;
                lastReceivedAt = now;
            }
            var renderSource = sein ? sein : encounters.SpectatorActor;
            if (!renderSource || frame == null || !frame.Active || now - lastReceivedAt > 0.5f || !SceneVisible(frame.Scene))
            {
                avatar.Hide();
                return;
            }
            avatar.Render(renderSource, frame, now - lastReceivedAt);
        }

        private void OnGUI()
        {
            if (ready) hud.Draw(CurrentPlayer(), session.Remote, session.Connected, session.Status, campaign, coop, encounters, lobby);
        }

        private static SeinCharacter CurrentPlayer()
        {
            var state = GameStateMachine.Instance;
            var controller = GameController.Instance;
            var sein = Characters.Sein;
            if (!state || state.CurrentState != GameStateMachine.State.Game || !controller || controller.IsLoadingGame ||
                !SharedCampaign.IsSelectedSlot() || !sein || !sein.gameObject.activeInHierarchy ||
                sein.PlatformBehaviour == null || sein.PlatformBehaviour.Visuals == null)
                return null;
            return sein;
        }

        private static PlayerFrame Capture(SeinCharacter sein)
        {
            Vector3 position = sein.Position;
            var scene = Scenes.Manager ? Scenes.Manager.FindLoadedSceneRootFromPosition(position) : null;
            var visuals = sein.PlatformBehaviour.Visuals;
            if (!scene || scene.MetaData == null || !visuals.SpriteRenderer || !visuals.SpriteRenderer.enabled ||
                !visuals.SpriteRenderer.gameObject.activeInHierarchy || !visuals.Animation || !visuals.Animation.Animator ||
                !visuals.Animation.Animator.CurrentAnimation)
                return new PlayerFrame();

            AtlasSpriteTexture texture = visuals.Animation.Animator.TextureAnimator.Texture;
            if (texture == null) return new PlayerFrame();
            Transform sprite = visuals.SpriteRenderer.transform;
            Vector3 offset = sprite.position - position;
            Vector3 scale = sprite.lossyScale;
            Quaternion rotation = sprite.rotation;
            Vector2 velocity = sein.PhysicsSpeed;
            var health = sein.Mortality.Health;
            return new PlayerFrame
            {
                Active = true,
                Scene = new Guid(scene.MetaData.SceneMoonGuid.ToByteArray()),
                Sprite = new Guid(texture.Guid.ToByteArray()),
                X = position.x, Y = position.y, Z = position.z,
                Vx = velocity.x, Vy = velocity.y,
                OffsetX = offset.x, OffsetY = offset.y, OffsetZ = offset.z,
                RotationX = rotation.x, RotationY = rotation.y, RotationZ = rotation.z, RotationW = rotation.w,
                ScaleX = scale.x, ScaleY = scale.y, ScaleZ = scale.z,
                Health = health.Amount, MaxHealth = health.MaxHealth, Energy = sein.Energy.Current, MaxEnergy = sein.Energy.Max
            };
        }

        private static bool SceneVisible(Guid scene)
        {
            if (!Scenes.Manager) return false;
            MoonGuid guid = new MoonGuid(scene.ToByteArray());
            foreach (var loaded in Scenes.Manager.ActiveScenes)
                if (loaded.IsVisible && loaded.MetaData.SceneMoonGuid == guid) return true;
            return false;
        }

        private void OnDestroy()
        {
            if (instance == this) instance = null;
            if (session != null) session.Dispose();
            if (lobby != null) lobby.Dispose();
            if (avatar != null) avatar.Dispose();
            if (encounters != null) encounters.Dispose();
            if (harmony != null) harmony.UnpatchSelf();
            if (profileLock != null) profileLock.Dispose();
        }
    }
}
