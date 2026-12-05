// TOR Host Tools - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * StartResync - the host sends every setting to everyone once more when Start is pressed (User 2026-12-04).
 *
 * The Other Roles shares all options only when a player spawns and afterwards just single changes. A player who
 * missed a packet in a wave of joins keeps wrong values until the next join, and the round then runs with different
 * settings on that client. One full sync during the countdown closes that gap. Host only: guests need nothing for
 * it, the packets are TOR's own ShareOptions.
 *
 * The sync starts with the countdown and is spread over a moment (200 options and 900 bytes per packet, 0.15 s apart:
 * about 850 options are some 3 seconds), so pressing Start feels as before. The countdown cannot end before the last
 * packet is out, also when it is skipped or shortened.
 *
 *   with TOR - Forgotten Fixes   its paced queue takes the full sync (grouped by mod)
 *   without                      the same pacing here. TOR's own ShareOptionSelections is not used for this: it sends
 *                                everything in one burst, and bursts have cost players their connection.
 *
 * The vanilla options go along (LogicOptions.SyncOptions). Without Forgotten Fixes the preset index (option 0) is
 * left out: a guest would load his own preset file for a moment.
 *
 * What this cannot repair: a guest who does not have one of the host's mods. TOR's receiver stops at the first
 * option it does not know and drops the rest of that packet, on every sync.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using Hazel;
using TheOtherRoles;
using UnityEngine;

namespace HostFixPlugin;

internal static class StartResync
{
    private const int ChunkSize = 200, ChunkBytes = 900;
    private const float ChunkGap = 0.15f;
    private const float HoldAt = 0.6f;                       // the countdown waits here while packets are still queued
    private const float MaxHold = 12f;                       // never hold a start longer than this

    private static ConfigEntry<bool> enabled;
    private static List<CustomOption> queue;                 // own pacing (without Forgotten Fixes)
    private static float nextChunk;
    private static int queueGame = int.MinValue, sentOptions, sentPackets;
    private static byte shareOptionsId;
    private static bool warnedRpc;
    private static int holdGame = int.MinValue;              // a sync of this lobby is running for this countdown
    private static float holdUntil;

    internal static void Bind(ConfigFile cfg)
    {
        enabled = cfg.Bind("HostTools", "Resync Settings On Start", true,
            "As host, send all settings to every player once more when you press Start (spread over a moment), so nobody "
            + "plays the round with values he missed in the lobby.");
    }

    private static void Log(string s) => HostFixPlugin.Logger?.LogInfo("[StartResync] " + s);

    private static bool CanSend()
    {
        try
        {
            return HostToolsFiles.HostOnline() && PlayerControl.LocalPlayer != null && PlayerControl.AllPlayerControls.Count > 1;
        }
        catch { return false; }
    }

    [HarmonyPatch(typeof(GameStartManager), nameof(GameStartManager.BeginGame))]
    private static class BeginGamePatch
    {
        public static void Prefix(GameStartManager __instance, out bool __state)
        {
            __state = false;
            try { __state = __instance.startState == GameStartManager.StartingStates.NotStarting; } catch { }
        }

        // Only a start that went through (TOR's and the mods' own checks can refuse it, Forgotten Fixes can hold it
        // back and call BeginGame again later): the countdown has just begun.
        public static void Postfix(GameStartManager __instance, bool __state)
        {
            try
            {
                if (!__state || __instance.startState != GameStartManager.StartingStates.Countdown) return;
                if (enabled == null || !enabled.Value || !CanSend()) return;
                try { GameManager.Instance.LogicOptions.SyncOptions(); } catch { }
                if (!QueueThroughUts()) QueueOwn();
                holdGame = AmongUsClient.Instance.GameId;
                holdUntil = Time.realtimeSinceStartup + MaxHold;
            }
            catch (Exception e)
            {
                queue = null;
                holdGame = int.MinValue;
                HostFixPlugin.Logger?.LogWarning($"[StartResync] start: {e.Message}");
            }
        }
    }

    // ------------------------------------------------------------------------------------------ Forgotten Fixes' queue
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private static PropertyInfo utsSending;
    private static bool utsSendingLooked;

    /// <summary>Forgotten Fixes still has option packets waiting.</summary>
    private static bool UtsSending()
    {
        try
        {
            if (!utsSendingLooked) { utsSendingLooked = true; utsSending = Uts.Type("PacedOptionSync")?.GetProperty("Sending", AnyStatic); }
            return utsSending?.GetValue(null) is bool b && b;
        }
        catch { return false; }
    }

    private static bool QueueThroughUts()
    {
        try
        {
            var m = Uts.Type("PacedOptionSync")?.GetMethod("QueueFullSync", AnyStatic, null, Type.EmptyTypes, null);
            if (m == null) return false;
            m.Invoke(null, null);
            Log($"start: full sync of {CustomOption.options.Count} option(s) handed to Forgotten Fixes' queue.");
            return true;
        }
        catch (Exception e)
        {
            HostFixPlugin.Logger?.LogWarning($"[StartResync] Forgotten Fixes' queue failed, own pacing instead: {(e.InnerException ?? e).Message}");
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------------ own pacing
    // TOR's CustomRPC enum is internal: its ShareOptions value is read once by name.
    private static bool ResolveRpcId()
    {
        try
        {
            var t = typeof(CustomOption).Assembly.GetType("TheOtherRoles.CustomRPC");
            if (t == null) return false;
            shareOptionsId = Convert.ToByte(Enum.Parse(t, "ShareOptions"));
            return shareOptionsId != 0;
        }
        catch { return false; }
    }

    private static void QueueOwn()
    {
        if (shareOptionsId == 0 && !ResolveRpcId())
        {
            if (!warnedRpc) HostFixPlugin.Logger?.LogWarning("[StartResync] TOR's ShareOptions RPC id not found, nothing sent.");
            warnedRpc = true;
            return;
        }
        float now = Time.realtimeSinceStartup;
        if (queue != null && queueGame == AmongUsClient.Instance.GameId && now - nextChunk < 1f) return;   // still sending
        queue = CustomOption.options.Where(o => o != null && o.id != 0).ToList();
        if (queue.Count == 0) { queue = null; return; }
        queueGame = AmongUsClient.Instance.GameId;
        sentOptions = sentPackets = 0;
        nextChunk = now;
        Log($"start: full sync of {queue.Count} option(s) queued (own pacing).");
    }

    private static int PackedSize(uint v)
    {
        int n = 1;
        while (v >= 0x80) { v >>= 7; n++; }
        return n;
    }

    private static uint Selection(CustomOption o) => (uint)Math.Max(0, o.selection);

    private static void SendChunk()
    {
        int amount = 0, bytes = 1;
        while (amount < queue.Count && amount < ChunkSize)
        {
            var o = queue[amount];
            int size = PackedSize((uint)o.id) + PackedSize(Selection(o));
            if (amount > 0 && bytes + size > ChunkBytes) break;
            bytes += size;
            amount++;
        }
        var writer = AmongUsClient.Instance.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, shareOptionsId, SendOption.Reliable, -1);
        writer.Write((byte)amount);
        for (int i = 0; i < amount; i++)
        {
            writer.WritePacked((uint)queue[i].id);
            writer.WritePacked(Selection(queue[i]));         // read now, not when Start was pressed
        }
        AmongUsClient.Instance.FinishRpcImmediately(writer);
        queue.RemoveRange(0, amount);
        sentOptions += amount;
        sentPackets++;
        if (queue.Count > 0) return;
        queue = null;
        Log($"sent {sentOptions} option(s) in {sentPackets} packet(s).");
    }

    [HarmonyPatch(typeof(GameStartManager), nameof(GameStartManager.Update))]
    private static class UpdatePatch
    {
        public static void Prefix(GameStartManager __instance)
        {
            if (queue == null && holdGame == int.MinValue) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                if (queue != null)
                {
                    if (!CanSend() || AmongUsClient.Instance.GameId != queueGame) queue = null;
                    else if (now >= nextChunk) { SendChunk(); nextChunk = now + ChunkGap; }
                }
                if (holdGame == int.MinValue) return;
                bool counting = __instance.startState == GameStartManager.StartingStates.Countdown;
                if (!counting || now > holdUntil || AmongUsClient.Instance.GameId != holdGame || (queue == null && !UtsSending()))
                {
                    holdGame = int.MinValue;                 // sent, start cancelled or given up
                    return;
                }
                // A skipped or short countdown must not start the round before the last packet is out.
                if (__instance.countDownTimer < HoldAt) __instance.countDownTimer = HoldAt;
            }
            catch (Exception e)
            {
                queue = null;
                holdGame = int.MinValue;
                HostFixPlugin.Logger?.LogWarning($"[StartResync] send failed: {e.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameJoined))]
    private static class JoinedPatch
    {
        public static void Postfix() { queue = null; queueGame = holdGame = int.MinValue; }
    }
}
