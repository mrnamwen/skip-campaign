# Skip Campaign

Adds an opt-in **Skip Campaign** toggle to Path of Exile 3.29 character creation so new characters can spawn directly in **Karui Shores** (or another configured town) at endgame level with campaign quest flags, Pantheon gods, Lilly Roth's Act 6 gem shop & hideout unlocks, passive & refund skill books, Kitava resistance penalties, Acts 1–10 town & field waypoints, refund points, Labyrinth ascendancy trials, and starting gold automatically applied.

## Optional LECE Client Plugin

This is a **dual mod** for LECE (LocalExile Client Extender; `nativeClient.required = false`, zero `rawAccess` required):

- **With LECE 1.6.11 or later (`Client/` -> `skip-campaign.Client.dll` + `client-assets/`):**
  - Injects a warm-gold **Skip Campaign** checkbox directly into every League Selection card (`LeagueOverlay` via `ScreenSlot.LeagueCardModes`) with a hover tooltip covering the next character and the no-equipment warning.
  - Docks a centered `760×76 VU` mirror bar directly above the Create Character name frame (`ScreenSlot.CreateCharacterBar`) showing **Starts without equipment** when checked. Before the first in-game handshake, the bar labels Karui Shores and level 68 as defaults. After sync it shows the server’s destination and level until disconnect.
  - Tags outgoing `C→S 0x12` (`CreateCharacter.S78`) with `|nm:skip_campaign=1` when checked (and explicitly removes the key when unchecked), resets automatically on successful creation, screen exit/cancellation, or disconnect, and preserves the toggle only across failed creation attempts (for example, name already taken).
  - Spawns the new character directly in the configured town at the configured level with `SuppressStartKit = true` (no Twilight Strand flash), applies staged idempotent one-time progression on first login, and shows a **Campaign Skipped** HUD toast via `IToastService` with the full breakdown posted to chat.
- **Without LECE (vanilla client):**
  - The server mod works cleanly out of the box, with `/skipcampaign apply` providing the exact same staged idempotent progression and teleport to the configured starting town.

## Good to know

- A character created with **Skip Campaign** ticked starts with **no items**: no starter weapon, gem, flasks or scrolls. `/skipcampaign apply` leaves the character's items as they are.
- On a Waypoint PoB import, newly granted quest points replace existing extra passive points up to the number granted. The save combines imported and manually added points, so only the excess is preserved. Characters without a PoB import keep all manually added points.
- Character creation and `/skipcampaign apply` save the approved level, town and reward settings before progression begins. If interrupted, the grant resumes on entry with those settings. If travel remains pending, run `/skipcampaign apply` to finish the trip.
- Starting gold is credited to the shared league stash once per skipped character. The server saves receipts on the character and in the league stash together with the refund minimum and completion marker. Restoring only the character cannot repeat a deposit the stash recorded. Set `startingGold` to `0` on a shared server.
- `/skipcampaign apply` validates travel eligibility (rejecting dead or already-transferring characters) before mutating progression or gold. If travel is later interrupted or refused after progression commits, re-running `/skipcampaign apply` retries travel only without re-granting progression or gold.
- Campaign progression unlocks all 4 major and 8 minor Pantheon gods, Act 1–10 town & post-Innocence field waypoints, Lilly Roth's Act 6 gem shop & hideout, and all 4 refund-only Books of Regrets alongside the 22 Book of Skill flags. Existing Bandit choices stay intact and undecided characters can still choose. The skip grants endgame access and leaves Atlas completion and Kirac missions unchanged.
- The ascendancy points are granted and the Normal/Cruel/Merciless Trials, league trial flags, and Labyrinth quest tracker flags are synchronized, while the ascendancy class itself is still chosen in a Labyrinth.
- When the skip is refused (disabled, or no completed character in the league), the character starts normally and a chat message says why.
- Waypoint does not install a mod with a client half while LocalExile uses a linked Client folder.

## Chat commands

| Command | What it does |
|---|---|
| `/skipcampaign` or `/skipcampaign status` | Shows active settings, whether this character has skipped the campaign (including any pending travel retry), and whether the LECE client plugin is connected |
| `/skipcampaign apply` | Vanilla-client fallback: validates travel eligibility, applies the configured campaign skip progression to the current character (respecting `enabled` and `requireLeagueCompletion`), and travels to the starting town (or retries pending travel if progression already completed) |

## Settings

Editable in Waypoint or `data/mods/skip-campaign.json`:

| Setting | Default | Description |
|---|---|---|
| `enabled` | `true` | Enable or disable campaign skipping on character creation and `/skipcampaign apply` |
| `requireLeagueCompletion` | `false` | Require at least one living character in the exact same league (respecting SSF and Hardcore death isolation) at or above Lv.68, in Karui Shores (`2_11_endgame_town`), or in endgame maps (`MapWorlds*`) |
| `startingAreaId` | `2_11_endgame_town` | Starting town `WorldAreas` Id assigned before first login (Karui Shores); an Id that is not a town is ignored and the default used |
| `startingLevel` | `68` | Starting character level (`1`–`100`) |
| `grantCampaignPassiveBooks` | `true` | Grant all Acts 1–10 campaign Book of Skill (`+23` passive points) and refund-only Book of Regrets quest flags (Bandits are left open so you can still choose) |
| `grantAscendancyTrials` | `true` | Complete the Normal, Cruel and Merciless Trials of Ascendancy, synchronize Labyrinth quest tracker and league trial flags, and award those Labyrinths' ascendancy points (`6` points) on first login |
| `startingGold` | `50000` | Gold credited atomically once per skipped character to the shared league stash on first login (`0`–`10000000`) |
| `refundPoints` | `20` | Minimum passive refund points ensured on first login (`0`–`255`) |

## Compatibility

Targets LocalExile **0.7.3-beta**, **0.8.0-beta**, **0.9.0-beta** and **0.9.1-beta**. The optional client plugin runs on LECE `>=1.6.11 <2.0.0`. The release workflow compiles it against the LECE 1.5.0 SDK.

## Language

Server chat replies and notices default to English. Set the `language` setting to `zh-Hans` for Simplified Chinese, or `en` for English. When the mod has a client interface, its on-screen text follows the game client's detected language independently of this server setting.
