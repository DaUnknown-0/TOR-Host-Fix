// TOR - Host Tools (C) 2026 DaUnknown-0, GPL-3.0-or-later. See LICENSE.

/*
 * GuesserForceGuard (20.11.2026, Fehlerbericht "[Fix2] assignGuesserGamemode crashed: Index was out of range").
 * Mit "Force Jackal/Thief Guesser" sucht TOR den Spieler per FindIndex in der Neutralen-Liste; fehlt er dort (isNeutral
 * false über die erste RoleInfo, oder er ist weg), wirft playerList[-1] und niemand bekommt den Guesser. Der Prefix schaltet
 * die Zwangswahl genau dann ab (Neutrale bekommen ihn zufällig) und loggt einmal den Betroffenen. Nur Host.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace HostFixPlugin;

internal static class GuesserForceGuard {
    private static FieldInfo jackalField, thiefField;

    internal static void Init(Harmony harmony, Assembly tor) {
        try {
            var patchType = tor.GetType("TheOtherRoles.Patches.RoleManagerSelectRolesPatch");
            var method = patchType?.GetMethod("assignGuesserGamemodeToPlayers", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            jackalField = tor.GetType("TheOtherRoles.TheOtherRoles+Jackal")?.GetField("jackal", BindingFlags.Public | BindingFlags.Static);
            thiefField = tor.GetType("TheOtherRoles.TheOtherRoles+Thief")?.GetField("thief", BindingFlags.Public | BindingFlags.Static);
            if (method == null || jackalField == null || thiefField == null) {
                HostFixPlugin.Logger.LogWarning("[GuesserForceGuard] TOR members not found - guard skipped.");
                return;
            }
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(GuesserForceGuard), nameof(Prefix)));
            HostFixPlugin.Logger.LogInfo("[GuesserForceGuard] patched assignGuesserGamemodeToPlayers.");
        } catch (Exception ex) {
            HostFixPlugin.Logger.LogWarning($"[GuesserForceGuard] patch failed: {ex.Message}");
        }
    }

    private static void Prefix(List<PlayerControl> playerList, ref bool forceJackal, ref bool forceThief) {
        try {
            if (playerList == null) return;
            if (forceJackal && Missing(jackalField, playerList, "Jackal")) forceJackal = false;
            if (forceThief && Missing(thiefField, playerList, "Thief")) forceThief = false;
        } catch (Exception ex) {
            HostFixPlugin.Logger.LogWarning($"[GuesserForceGuard] check failed: {ex.Message}");
        }
    }

    // true = Spieler existiert, steht aber nicht in der Liste (TOR würde mit Index -1 abstürzen)
    private static bool Missing(FieldInfo field, List<PlayerControl> list, string role) {
        var p = field.GetValue(null) as PlayerControl;
        if (p == null) return false;
        if (list.Any(x => x != null && x.PlayerId == p.PlayerId)) return false;
        string first = "?";
        try { first = TheOtherRoles.RoleInfo.getRoleInfoForPlayer(p, false).FirstOrDefault()?.name ?? "none"; } catch { }
        HostFixPlugin.Logger.LogWarning($"[GuesserForceGuard] forced {role} guesser skipped: {role} (player {p.PlayerId}, "
            + $"disconnected={p.Data?.Disconnected}, first role info '{first}') is not in TOR's neutral list.");
        return true;
    }
}
