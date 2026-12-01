using BepInEx.Configuration;
using Game;
using UnityEngine;

namespace OriCoop
{
    internal sealed class CoopHud
    {
        private readonly ConfigEntry<bool> hudEnabled, mapIndicators;
        private readonly Color teammateColor;
        private readonly GameObject[] mapObjects = new GameObject[4];
        private AreaMapUI attachedMap;
        private GUIStyle title, detail, caption, centerTitle, centerDetail, amount;
        private Texture2D mote;
        private static readonly Color HealthColor = new Color(0.64f, 0.86f, 0.42f);
        private static readonly Color EnergyColor = new Color(0.41f, 0.75f, 1f);
        private static readonly Color Ink = new Color(0.026f, 0.052f, 0.065f, 0.94f);
        private static readonly Color Mist = new Color(0.74f, 0.85f, 0.88f);
        private static readonly Color Gold = new Color(1f, 0.81f, 0.51f);

        public CoopHud(ConfigFile config, bool hosting)
        {
            hudEnabled = config.Bind("Display", "ShowHud", true);
            mapIndicators = config.Bind("Display", "ShowMapIndicators", true);
            var color = config.Bind("Display", "TeammateColor", hosting ? "71DCFF" : "FFD088",
                "Six RGB hex digits for the teammate accent in the HUD and map.");
            teammateColor = ParseColor(color.Value);
        }

        public Color Color { get { return teammateColor; } }

        private static Color ParseColor(string value)
        {
            uint number;
            if (value == null || value.Length != 6 || !uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out number))
                return new Color(0.45f, 0.86f, 1f);
            return new Color(((number >> 16) & 255) / 255f, ((number >> 8) & 255) / 255f, (number & 255) / 255f);
        }

        public void Draw(SeinCharacter local, PlayerFrame remote, bool connected, string status, SharedCampaign world,
            CoopActions coop, ProtectedEncounters encounters, CoopLobby lobby)
        {
            string encounter = encounters.Status;
            bool prompt = encounters.EntrancePrompt || encounters.InvitePrompt;
            string sessionNotice = lobby.PauseNotice ?? lobby.TitleNotice;
            if ((!local && encounter == null && !prompt && sessionNotice == null) || Event.current.type != EventType.Repaint) return;
            if (title == null)
            {
                title = Style(16, FontStyle.Bold, new Color(0.92f, 0.97f, 1f), TextAnchor.MiddleLeft);
                detail = Style(12, FontStyle.Normal, Mist, TextAnchor.MiddleLeft);
                caption = Style(11, FontStyle.Bold, Mist, TextAnchor.MiddleLeft);
                amount = Style(12, FontStyle.Normal, Mist, TextAnchor.MiddleRight);
                centerTitle = Style(19, FontStyle.Bold, Gold, TextAnchor.MiddleCenter);
                centerDetail = Style(13, FontStyle.Normal, Mist, TextAnchor.MiddleCenter);
                mote = MakeMote();
            }
            var previous = GUI.matrix;
            float scale = Mathf.Clamp(Screen.height / 800f, 0.8f, 1.35f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            try
            {
                if (sessionNotice != null) DrawSessionNotice(Screen.width / scale, Screen.height / scale, sessionNotice, lobby.PauseNotice != null);
                else
                {
                    if (hudEnabled.Value) DrawTeammate(Screen.width / scale, local, remote, connected, status, world, coop, encounter);
                    if (prompt) DrawEntrance(Screen.width / scale, Screen.height / scale, encounters, connected);
                }
            }
            finally { GUI.matrix = previous; }
        }

        private void DrawSessionNotice(float width, float height, string message, bool gamePaused)
        {
            float panelWidth = Mathf.Min(490f, width - 32f);
            var rect = new Rect((width - panelWidth) / 2f, gamePaused ? 26f : height - 85f, panelWidth, 48f);
            Panel(rect, gamePaused ? Gold : teammateColor);
            GUI.Label(new Rect(rect.x + 10, rect.y, rect.width - 20, rect.height), message, gamePaused ? centerTitle : centerDetail);
        }

        private void DrawTeammate(float screen, SeinCharacter local, PlayerFrame remote, bool connected, string status,
            SharedCampaign world, CoopActions coop, string encounter)
        {
            float x = screen - 274f, y = 22f;
            bool present = remote != null && remote.Active;
            var panel = new Rect(x, y, 252, present ? 121 : 99);
            Panel(panel, teammateColor);
            Paint(new Rect(x + 12, y + 9, 19, 19), mote, connected ? teammateColor : new Color(0.62f, 0.65f, 0.67f));
            GUI.Label(new Rect(x + 34, y + 6, 129, 24), "Teammate", title);
            if (present && local)
                GUI.Label(new Rect(x + 151, y + 6, 86, 24),
                    Mathf.RoundToInt(Vector3.Distance(local.Position, CoopActions.Position(remote))) + " m", amount);
            if (present)
            {
                DrawResource(x + 15, y + 32, "Health", remote.Health / 4f, remote.MaxHealth / 4f, HealthColor);
                DrawResource(x + 15, y + 53, "Energy", remote.Energy, remote.MaxEnergy, EnergyColor);
            }
            else
                GUI.Label(new Rect(x + 15, y + 28, 223, 24), connected ?
                    encounter == null ? "Connected · waiting in the forest" : encounter : (status ?? "Connecting"), detail);

            float footer = panel.yMax - 44;
            Paint(new Rect(x + 15, footer, 222, 1), Texture2D.whiteTexture, new Color(0.65f, 0.82f, 0.87f, 0.19f));
            string progress = "Keys " + world.Journal.Keystones + "  ·  Map stones " + world.Journal.MapFragments;
            if (GameWorld.Instance) progress += "  ·  " + GameWorld.Instance.CompletionPercentage + "%";
            GUI.Label(new Rect(x + 15, footer + 3, 223, 19), progress, detail);
            string state = present && encounter != null ? encounter : coop.NoticeUntil > CoopClock.Now ?
                coop.Notice : coop.Loadout + "  ·  " + coop.Difficulty;
            GUI.Label(new Rect(x + 15, footer + 20, 223, 19), state, detail);
        }

        private void DrawResource(float x, float y, string label, float current, float max, Color color)
        {
            GUI.Label(new Rect(x, y, 59, 18), label, caption);
            int beads = Mathf.Clamp(Mathf.CeilToInt(max), 1, 10);
            float fill = max > 0 ? current / max * beads : 0;
            for (int index = 0; index < beads; index++)
            {
                Color tint = Color.Lerp(new Color(0.29f, 0.36f, 0.39f, 0.65f), color, Mathf.Clamp01(fill - index));
                Paint(new Rect(x + 57 + index * 10f, y + 2, 14, 14), mote, tint);
            }
            GUI.Label(new Rect(x + 161, y, 61, 18), current.ToString("0.#") + "/" + max.ToString("0.#"), amount);
        }

        private void DrawEntrance(float width, float height, ProtectedEncounters encounter, bool connected)
        {
            var rect = new Rect((width - 450) / 2, height - 139, 450, 77);
            Panel(rect, Gold);
            Paint(new Rect(rect.x + 17, rect.y + 15, 21, 21), mote, Gold);
            Paint(new Rect(rect.xMax - 38, rect.y + 15, 21, 21), mote, Gold);
            GUI.Label(new Rect(rect.x + 38, rect.y + 8, rect.width - 76, 32),
                encounter.GatherTitle, centerTitle);
            string line = connected || encounter.GatherTitle == "Reward visit" ? encounter.GatherDetail : "Waiting for your teammate to connect";
            if ((connected || encounter.GatherTitle == "Reward visit") && encounter.GatherHint != "Unassigned" && !line.StartsWith("Invite sent") &&
                !line.StartsWith("Traveling") && !line.StartsWith("Unsafe") && !line.StartsWith("This"))
                line = "[" + encounter.GatherHint + "]  " + line;
            GUI.Label(new Rect(rect.x + 10, rect.y + 40, rect.width - 20, 22), line, centerDetail);
        }

        private static GUIStyle Style(int size, FontStyle weight, Color color, TextAnchor alignment)
        {
            var style = new GUIStyle(GUI.skin.label) { fontSize = size, fontStyle = weight, alignment = alignment,
                padding = new RectOffset(0, 0, 0, 0), clipping = TextClipping.Clip };
            style.normal.textColor = color;
            return style;
        }

        private static void Panel(Rect rect, Color accent)
        {
            Paint(rect, Texture2D.whiteTexture, Ink);
            accent.a = 0.62f;
            Paint(new Rect(rect.x, rect.y, rect.width, 1), Texture2D.whiteTexture, accent);
            accent.a = 0.24f;
            Paint(new Rect(rect.x, rect.yMax - 1, rect.width, 1), Texture2D.whiteTexture, accent);
        }

        private static void Paint(Rect rect, Texture texture, Color tint)
        {
            Color previous = GUI.color;
            GUI.color = tint;
            GUI.DrawTexture(rect, texture);
            GUI.color = previous;
        }

        private static Texture2D MakeMote()
        {
            const int size = 24;
            var texture = new Texture2D(size, size, TextureFormat.ARGB32, false) { wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float radius = Vector2.Distance(new Vector2(x, y), new Vector2(11.5f, 11.5f));
                    float alpha = Mathf.Clamp01((5f - radius) * 0.6f) + Mathf.Clamp01((11.5f - radius) / 11.5f) * 0.24f;
                    texture.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(alpha)));
                }
            texture.Apply();
            return texture;
        }

        public void UpdateMap(PlayerFrame local, PlayerFrame remote)
        {
            var map = AreaMapUI.Instance;
            bool visible = mapIndicators.Value && GameMapUI.Instance && GameMapUI.Instance.IsVisible && map && map.Navigation != null;
            if (!visible)
            {
                foreach (var marker in mapObjects) if (marker) marker.SetActive(false);
                return;
            }
            if (attachedMap != map)
            {
                for (int i = 0; i < mapObjects.Length; i++)
                {
                    if (mapObjects[i]) Object.Destroy(mapObjects[i]);
                    mapObjects[i] = null;
                }
                attachedMap = map;
            }
            UpdateSymbol(0, remote != null && remote.Active, remote == null ? Vector3.zero : CoopActions.Position(remote),
                map.PlayerPositionMarkerPrefab, teammateColor, 0.85f);
            UpdateSymbol(1, remote != null && remote.Active && remote.HasCheckpoint,
                remote == null ? Vector3.zero : new Vector3(remote.CheckpointX, remote.CheckpointY, 0f),
                map.SoulFlamePositionMarkerPrefab, teammateColor, 0.8f);
            UpdateSymbol(2, remote != null && remote.Active && remote.HasMarker,
                remote == null ? Vector3.zero : new Vector3(remote.MarkerX, remote.MarkerY, 0f),
                map.PlayerPositionMarkerPrefab, new Color(1f, 0.8f, 0.42f), 0.55f);
            UpdateSymbol(3, local != null && local.HasMarker,
                local == null ? Vector3.zero : new Vector3(local.MarkerX, local.MarkerY, 0f),
                map.PlayerPositionMarkerPrefab, new Color(0.55f, 1f, 0.6f), 0.55f);
        }

        private void UpdateSymbol(int index, bool visible, Vector3 position, GameObject prefab, Color color, float size)
        {
            var symbol = mapObjects[index];
            if (!visible || !prefab)
            {
                if (symbol) symbol.SetActive(false);
                return;
            }
            if (!symbol)
            {
                symbol = (GameObject)Object.Instantiate(prefab);
                symbol.transform.SetParent(attachedMap.FadeOutGroup, false);
                symbol.transform.localScale *= size;
                TransparencyAnimator.Register(symbol.transform);
                foreach (var renderer in symbol.GetComponentsInChildren<Renderer>(true))
                {
                    if (renderer.sharedMaterial && renderer.sharedMaterial.HasProperty("_Color"))
                    {
                        var properties = new MaterialPropertyBlock();
                        renderer.GetPropertyBlock(properties);
                        properties.SetColor("_Color", color);
                        renderer.SetPropertyBlock(properties);
                    }
                }
                mapObjects[index] = symbol;
            }
            symbol.transform.localPosition = attachedMap.Navigation.WorldToMapPosition(position + Vector3.up);
            symbol.SetActive(true);
        }
    }
}
