# Changelog: TOR - Host Tools (formerly TOR - Hostfix)

## 1.1.3 (2026-12-11)

Full release. Brings the settings sync on start from test version 1.1.2.1 (see below) to everyone and ships a much
smaller build. No feature was removed.

### Smaller download
- **The DLL shrinks from 658 KB to 308 KB.** The 26 language tables and the web config page are packed into one
  Brotli resource at build time (`HfPackResources` in the csproj) and read through `HFLocalization.ReadResource`.
  The tables share their keys, so one stream packs far better than one resource per file. The source files in
  `Resources/` are unchanged.
- Plugin GUID, config sections and keys, RPC ids, localization keys, override files and Harmony targets are unchanged.
- Dead code removed: a debug switch in the settings presets window that was never set, an unused field in the
  statistics, unused usings. Comments and formatting were tightened (same compiled code).
- Building no longer copies the DLL into the game folder on its own; `-p:HostFixDeploy=true` turns the copy on.
- Test: all 27 packed files compared byte for byte with their sources; the slim build ran in the game next to the
  other mods on 2026-12-06 with the same log lines as before. Not checked in the game yet: the web config page in
  the browser and a language switch.

## 1.1.2.1 (2026-12-05, test version)

### Settings sync on start
- **Every setting goes to all players once more when Start is pressed** (`StartResync.cs`, config
  `[HostTools] Resync Settings On Start`, default on). The Other Roles shares all options only when a player joins and
  afterwards just single changes; a player who missed a packet in a wave of joins kept wrong values and played the
  round with other settings than the host. One full sync during the countdown closes that gap.
- The sync is spread over a moment (200 options and 900 bytes per packet, 0.15 s apart: about 850 options take some
  3 seconds), and the countdown cannot end before the last packet is out, also when it is skipped or shortened.
  With TOR - Forgotten Fixes its paced queue sends the sync, without it Host Tools paces it the same way. The vanilla
  options go along.
- Host only, guests need nothing for it. It cannot repair a guest who lacks one of the host's mods: TOR's receiver
  stops at the first option it does not know.
- Test (host and two local clients): both clients changed 30 options locally, all three checksums matched again
  during the countdown and in the round, the ship was up 10.6 s after Start.

## 1.1.0 (2026-11-13)

### Statistics, game look, standalone (2026-11-13)
- **Works without TOR - Forgotten Fixes and Unknown's Collection.** No compile reference to Forgotten Fixes any more:
  the UI building blocks are copies (`SharedVanillaUI.cs`, `SharedGameUI.cs`, `SharedModalGuard.cs`,
  `SharedLobbyPanelGuard.cs`), the rest is in `HostShared.cs` (lobby menu: Forgotten Fixes' menu or an own corner
  tile `HostMenuUI`; option sync: Forgotten Fixes' paced queue or TOR's own). The connection lights still need
  Forgotten Fixes (every client answers the ping) and only show with it.
- **Statistics tab** (`HostStats.cs`, `HostRoundRecorder.cs`): every hosted round in `BepInEx/config/HostTools/stats.tsv`;
  early deaths, first victim, time of death, survival, wins, kills, one line per map, periods today / 7 / 30 days / all.
- **Every window in the game's own menu look**; open windows block the game's buttons and keep the crewmate still.
- **Connection lights**: a notice in the game's notification area when a player turns red (at most every 3 minutes).

### Snitch: evil host missing from the meeting list (2026-11-11)
- **Fix 4 is back, rebuilt and tested with two clients** (`SnitchHostRoom.cs`, config `[Fixes] SnitchHostRoom`,
  default on). Cause in TOR 4.8.0: every client sends its room (`ShareRoom`) at the start of `StartMeeting` and
  clears `Snitch.playerRoomMap` at the end of the same prefix; the Snitch reads the map 0.4 s later. Vanilla runs
  `StartMeeting` on the host first and only then sends the meeting RPC, so the host's room reaches every client
  before their own reset and is wiped. The host now sends its room again on the next frame and 0.15 s later, both
  after the meeting RPC. Host only, clients need nothing but TOR.
- Test (two local clients, host with Host Tools, client with TOR only, four meetings each): without the fix the
  Snitch list stayed empty in all three rounds with an evil host; with the fix the host is listed in all three.
  The control round (evil client, host as Snitch) listed the client both times.

### Host Tools (2026-11-11)
- **New public name "TOR - Host Tools".** GUID (`com.trackerteam.hostfix`), DLL name and repository are unchanged.
- **Soft dependency on TOR - Forgotten Fixes** (`HostTools.cs`): the fixes keep running with The Other Roles alone,
  the tools start only when Forgotten Fixes is loaded and new enough (public UI building blocks).
- **Moved here from Forgotten Fixes**: settings presets (`SettingsPresets.cs`, `SettingsPresetsUI.cs`, now with a
  range of lobby sizes per preset and a suggestion in the lobby), settings export and import (`SettingsShare.cs`),
  the web settings page (`WebConfig.cs`, config section `[WebConfig]` is now in this mod's config file) and the
  panel of the connection traffic light (`ConnectionLightUI.cs`). Also the lobby size above 15 (`LobbySizeLimit.cs`,
  option 1378, `/size`): it only ever ran on the host. Forgotten Fixes reads the raised limit through the AppDomain
  key `HostTools.LobbySize.Max`.
- **New** (`HostToolsLogic.cs`, `HostToolsUI.cs`): start check, settings log, evening plan, player notes, settings
  rescue, lobby guard. Files live in `BepInEx/config/HostTools`.
- **Build**: the project now references TheOtherRoles.dll and UsefulTORStuff.dll; the release workflow downloads both.

### Bug-Audit 2026-09-03
- **Draft-Picker-Entfernung** (`HostFixPlugin.cs`, Fix 3 `RemoveDisconnectedPicker`): disconnectete
  Spieler wurden nur entfernt, wenn sie ganz vorne in der Draft-pickOrder standen. TORs eigener
  Draft-Code iteriert aber die komplette Liste und warf weiterhin, wenn ein disconnecteter Spieler
  weiter hinten in der Warteschlange stand. Jetzt wird jede Position geprüft, nicht nur der Kopf.
- **Updater-Fehlerbehandlung** (`HostFixUpdater.cs`): ein fehlgeschlagener Schreibvorgang wurde als
  Erfolg gemeldet, obwohl die alte DLL bereits nach `.old` verschoben war (die beim nächsten Start
  gelöscht wird), sodass am Ende keine funktionsfähige HostFix-Datei mehr übrig war. Jetzt sorgt
  eine `IsCompletedSuccessfully`-Prüfung nach dem Schreiben, try/catch um den Move der alten Datei,
  ein Rollback auf die alte Datei bei Fehlschlag, das Löschen einer halb geschriebenen Datei ohne
  Vorgänger und ein Null-Guard für ein fehlendes Release-Asset dafür, dass ein misslungenes Update
  wieder ein No-op bleibt statt den Mod lahmzulegen.

### Performance (Audit 2026-09-01)
- **Versionszeile** (`VersionDisplayPatch`): die HUD-Zeile wurde jeden Frame neu formatiert, nur
  um sie mit ihrem Cache zu vergleichen. Jetzt entscheiden die Identität der übersetzten Vorlage
  und der Testversionen-Schalter, wann neu gebaut wird.
- **Collective-HUD-Zeile** (`UnknownsCollective.cs`, in allen fünf Mods gleich): Block gecacht,
  neu nur bei geänderter Mitgliedszeile, Anzahl, Auf-/Zuklappen oder Lobby-/Runden-Wechsel.

## 1.0.16

Patch bump. Host-only plugin; no cross-client wire changes.

### P0 — Crash / correctness
- **P0.1** — `CoShowAnnouncement`: `yield return null;` → `yield break;` and a null-guard on
  `MainMenuManager` before `StartCoroutine(...)` (announcement coroutine + `OnSceneLoaded`),
  preventing `Instantiate(null)` and a NRE.
- **P0.2** — `CoCheckForUpdate`: GitHub deserialize + sort wrapped in try/catch/finally so a
  rate-limit/malformed response can no longer kill the coroutine and wedge `_busy`/`_checkCompleted`
  for the session. `Releases == null` treated as "no update"; all exits reset the flags.
- **P0.4** — `SnitchHostRoomFix` gains `Reset()` (clears the pending re-broadcast). It is called
  from `ResetVariablesPatch.Postfix` (TOR's per-round reset) and whenever `HudManagerSafetyNet`
  sees `GameState != Started`, so a `ShareRoom` scheduled in a meeting that ends within the 0.15 s
  delay (or after a host leave) can no longer fire a bogus re-broadcast into the next game.

### P2 — QoL / hygiene
- **P2.3** — PingTracker version line guarded by its `hostFixCredits` marker against per-frame
  stacking.
- **P2.8** — Updater sends a `User-Agent` header on the GitHub API request.

### Feature support
- **F2** — added `GetReleaseNotes()` to the updater so UsefulTORStuff's Mod Manager can show Host
  Fix's release notes and include it in "Update All". HostFix remains **excluded from the F1
  combined lobby handshake** by design (host-only).
