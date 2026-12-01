# Ori Co-op

![Ori Co-op cover illustration with a twilight forest and the launcher's Host and Join controls](assets/ori-coop-cover.jpg)

> **Before you can play co-op:** Both players must complete the prologue, which takes about five minutes. Your teammate will appear once both of you have finished it.

Ori Co-op is an unofficial two-player mod for **Ori and the Blind Forest: Definitive Edition**. It adds a Windows launcher, shared world progress, a teammate HUD, and co-op controls for two players on a LAN or Radmin VPN.

**Version 0.4.0** supports the Windows Steam edition, build `1096284`. Each player needs a copy of the game. The mod is a development release. The launcher, connections, keyboard remapping, and selected encounter flows were tested locally with two game instances. A full two-PC Radmin VPN playthrough and physical controller remapping are still unverified.

## Download and install

1. Both players download **OriCoop-0.4.0.zip** from the release page. You can also use **Code → Download ZIP** on the repository and take the nested `OriCoop` folder from the extracted source. Use the complete folder so the executable can find its plugin and scripts. [Download Ori Co-op 0.4.0](https://github.com/StormSplits/Ori-and-the-blind-forest/releases/tag/v0.4.0)
2. In Steam, right-click **Ori and the Blind Forest: Definitive Edition** and choose **Manage → Browse local files**. Put the `OriCoop` folder beside `oriDE.exe`.
3. For a fresh installation, download the official **BepInEx 5.4.23.2 Windows x86** archive. Create `OriCoop/deps` if needed and put `BepInEx_win_x86_5.4.23.2.zip` there as a ZIP. The installer checks its SHA-256 and extracts it. [Download BepInEx for Windows x86](https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.2/BepInEx_win_x86_5.4.23.2.zip)
4. Close Ori. Open **Ori Co-op.exe** inside `OriCoop` and select **Install co-op support** or **Update co-op support** if shown. Keep `OriCoop/profiles` when upgrading. The installer stops if it detects a conflicting loader.

Launching Ori directly from Steam opens the original single-player game.

## Host and join

1. Connect both PCs to the same LAN or private Radmin VPN network. [Radmin VPN help](https://www.radmin-vpn.com/help/)
2. The host opens **Ori Co-op.exe**, selects **Host**, enters their IPv4 address from the chosen network, and clicks **Connect**. Copy the launcher’s shared session key and give it to your teammate privately.
3. The second player selects **Join**, enters the **host's IPv4 address**, pastes the same session key, and clicks **Connect**. Both players must use the same mod version and port. The default is TCP `38729`.
4. When the launcher says **Connected**, select **Slot 1** in both game windows. The teammate appears after the prologue when both players are controlling Ori and the teammate is in a visible area.

Use **Connection settings** to change the profile, port, or window mode. Reuse the same host and guest profiles when resuming a world. Use a fresh guest profile when joining a different host world.

## Co-op controls

Open **Controls** in the launcher for the selected role and profile. Click a binding and press a keyboard key or an Xbox-compatible controller button. **Esc** cancels and **Backspace** clears the binding. Close that profile's game before editing. Changes apply on its next launch. Native movement and combat controls are set in Ori's own menus.

| Default key | Action |
| --- | --- |
| `F3` | Share health with a nearby teammate. |
| `F4` | Share energy with a nearby teammate. |
| `F5` | Send or accept a travel invitation at a protected entrance. |
| `F6` | Spend one energy to shield a teammate from enemy hits. |
| `F7` | Bash off a nearby teammate after unlocking Bash. |
| `F8` | Meet your teammate at an activated Spirit Well from safe ground. |
| `F9` | Place a map marker or clear it while standing nearby. |
| `F10` | Focus at a Spirit Well. Stand on opposite sides and press within three seconds of each other to complete the optional challenge. |

When the game displays **Both players needed**, stand on safe ground and press **F5**. Your teammate uses their own binding to accept and travel to you. In ordinary combat, the player who dies returns to their own checkpoint. In supported protected encounters, they spectate until the survivor reaches a valid checkpoint or the team wipes and retries.

The host's **Difficulty** setting applies to both players. Each player can choose a **Loadout** and adjust **Display** settings in their profile's `BepInEx/config/ori.de.lan.coop.cfg` with the game closed. Each player keeps their own native Ability Tree.

## Troubleshooting

- **The launcher cannot find Ori.** Check that `OriCoop` is beside `oriDE.exe` in the Definitive Edition game folder.
- **Install is blocked.** Verify the Steam build and the pinned x86 loader archive. If another loader is already installed, keep it intact and check for conflicts before proceeding.
- **The games cannot connect.** Verify the host address, session key, TCP port, mod version, and network membership on both PCs. If the host firewall blocks Ori, allow its inbound TCP port on the trusted network.
- **This profile belongs to another world.** Pick a fresh guest profile under **Connection settings**.
- **The teammate is invisible.** Finish the prologue on both PCs, use Slot 1, and move into the same visible area.

The launcher and game use separate co-op profiles under `OriCoop/profiles`. Each profile's `game.log` can help with diagnosis. Remove local paths, network addresses, and other identifying details before sharing logs or screenshots.

## Build from source

Start with the repository's nested `OriCoop` folder beside `oriDE.exe`. Download the pinned loader archive from the install steps. Build from the game folder with Windows PowerShell and .NET Framework 4.8.

```powershell
Expand-Archive -LiteralPath .\OriCoop\deps\BepInEx_win_x86_5.4.23.2.zip -DestinationPath .\OriCoop\deps\BepInEx -Force
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\OriCoop\Build.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\OriCoop\Build-Launcher.ps1
```

The build writes `OriCoop/bin/OriCoop.dll` and `OriCoop/Ori Co-op.exe`. Run the launcher to install or update the plugin.

- [AI-assisted setup guide and release checksums](readai.md)
- [Standalone launcher executable](https://github.com/StormSplits/Ori-and-the-blind-forest/releases/download/v0.4.0/Ori-Coop.exe). Place it inside the complete `OriCoop` folder if replacing an existing launcher.
