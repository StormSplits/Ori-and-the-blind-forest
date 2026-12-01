# AI-assisted Ori Co-op setup

Use this guide to help either player install **Ori Co-op 0.4.0** for **Ori and the Blind Forest: Definitive Edition**, Windows Steam build `1096284`. Confirm whether the player is hosting or joining. Both players need a copy of the game.

## Prepare the files

1. Download **OriCoop-0.4.0.zip** from the release page, or use the nested `OriCoop` folder from the repository's source download. The standalone executable is for replacing the launcher in that complete folder. [Ori Co-op release](https://github.com/StormSplits/Ori-and-the-blind-forest/releases/tag/v0.4.0)
2. Locate the player's actual Definitive Edition installation through **Steam → Manage → Browse local files**. Put the complete `OriCoop` folder beside `oriDE.exe`. Close Ori before updating and preserve any existing `OriCoop/profiles` directory and Steam saves.
3. For a clean install, put the official `BepInEx_win_x86_5.4.23.2.zip` in `OriCoop/deps`. Keep the archive intact. [Official BepInEx download](https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.2/BepInEx_win_x86_5.4.23.2.zip)
4. Open `OriCoop/Ori Co-op.exe` and use **Install co-op support** or **Update co-op support** if shown. If the installer detects another loader, leave it intact and report the conflict.

Check the following SHA-256 values when verifying the download or diagnosing an unsupported installation. A build made from source can have different binary hashes.

| File | SHA-256 |
| --- | --- |
| Release launcher `Ori Co-op.exe` | `7FDF2483C1F032D64206336834C0CA822497EC5EF52CB0FBAD9FF4C4D2A63B64` |
| `OriCoop/bin/OriCoop.dll` | `87039A062B6A869BAEA3FB634B23725852D9E4FF81D1D4DD4D93A9033AF5183B` |
| `BepInEx_win_x86_5.4.23.2.zip` | `7DD51193587A86C11A58530AEEB4789B15763CC6CF2C55E71785CEF4EF214253` |
| `oriDE_Data/Managed/Assembly-CSharp.dll` | `18E70A4C96F093B6DC0ECE83AD2842FD45A130196F17A13008D202E7B69C1D88` |

## Connect and verify

- Get both PCs onto the same trusted LAN or private Radmin VPN network. Have the players enter their VPN credentials and shared session key locally. Keep those values and real network addresses out of chat, command lines, support posts, and screenshots. [Radmin VPN help](https://www.radmin-vpn.com/help/)
- For **Host**, enter this PC's address from the chosen network and click **Connect**. Have the host copy the launcher’s session key and give it directly to the guest.
- For **Join**, enter the host's address and use the same session key. Both players need the same mod version and TCP port, which defaults to `38729`. Use **Connection settings** to change the port or select an existing profile.
- Confirm **Connected**, then have both players choose **Slot 1** and finish the prologue. If possible, verify both characters are visible in the same area. Report the launcher connection and in-game visibility separately.
- If progress must be resumed, reuse the profiles for that world. Use a new guest profile for a different host. Check the launcher and profile's `game.log` if setup fails. Redact identifying details before passing on any log excerpt.

The launcher’s **Controls** tab edits co-op bindings for the selected profile. At a protected entrance, **F5** sends or accepts a travel invitation by default. Direct Steam launches open single-player. [Full setup guide](README.md)
