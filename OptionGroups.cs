// TOR Host Tools (C) 2026 DaUnknown-0, GPL-3.0-or-later. See LICENSE.

/*
 * OptionGroups - TOR's option packets, one mod per packet (Settings-Desync, User 2026-12-13).
 *
 * TOR's receiver (RPCProcedure.HandleShareOptions) looks every id up with First(): at the first id a guest does not
 * know, it throws and drops the REST of the packet. TOR's own sender (CustomOption.ShareOptionSelections) packs 200
 * options at a time in list order, so a single unknown option in the middle costs every option behind it. Host Tools
 * itself puts one (1378 "Maximum Lobby Size", LobbySizeLimit.cs) next to TOR's role-count block, as the 17th entry:
 * a guest with plain TOR lost about 180 TOR settings on every full sync, on join and at Start (StartResync).
 *
 * Without Forgotten Fixes on the host (it already sends grouped, OptionSyncFix), this replaces TOR's sender:
 *   - TOR's own options first (the static fields of CustomOptionHolder), then one run per mod (the CustomOptions
 *     reachable from the static fields of each assembly that references TOR), options of unknown owner one each;
 *     a packet never mixes two groups, so an unknown option can only take its own group with it,
 *   - a selection outside its list (TOR's import sets it unchecked) goes back to the default first and is logged;
 *     a guest would wrap it round to another value, the host itself would throw on reading it.
 * StartResync uses the same order and boundaries for its own pacing.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Hazel;
using TheOtherRoles;

namespace HostFixPlugin;

internal static class OptionGroups {
    private const int ChunkSize = 200;
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static HashSet<int> torIds;
    private static readonly Dictionary<int, int> groupOf = new();
    private static int resolvedCount = -1, unknownNext;
    private static byte shareOptionsId;

    private static void Log(string s) => HostFixPlugin.Logger?.LogInfo("[OptionGroups] " + s);

    /// <summary>-1 for TOR's own options, then one number per mod; unknown owners get a group of their own.</summary>
    internal static int GroupOf(CustomOption option) {
        if (option == null) return int.MaxValue;
        Resolve();
        if (torIds.Contains(option.id)) return -1;
        if (groupOf.TryGetValue(option.id, out int g)) return g;
        g = unknownNext++;
        groupOf[option.id] = g;
        return g;
    }

    /// <summary>TOR's options first, then group by group; inside a group TOR's list order stays.</summary>
    internal static List<CustomOption> Ordered(IEnumerable<CustomOption> options) =>
        options.Where(o => o != null && o.id != 0).Select((o, i) => (o, i))
               .OrderBy(x => GroupOf(x.o)).ThenBy(x => x.i).Select(x => x.o).ToList();

    /// <summary>A selection outside the option's list goes back to its default. Returns how many were repaired.</summary>
    internal static int RepairRanges(IEnumerable<CustomOption> options) {
        int n = 0;
        foreach (var o in options) {
            try {
                if (o?.selections == null || o.selections.Length == 0) continue;
                if (o.selection >= 0 && o.selection < o.selections.Length) continue;
                int bad = o.selection;
                o.selection = Math.Clamp(o.defaultSelection, 0, o.selections.Length - 1);
                try { if (o.entry != null) o.entry.Value = o.selection; } catch { }
                HostFixPlugin.Logger?.LogWarning($"[OptionGroups] option {o.id} '{o.name}': value {bad} outside its {o.selections.Length} choices, back to default {o.selection}.");
                n++;
            } catch { }
        }
        return n;
    }

    private static void Resolve() {
        if (resolvedCount == CustomOption.options.Count && torIds != null) return;
        torIds = new HashSet<int>();
        foreach (var f in typeof(CustomOptionHolder).GetFields(AnyStatic))
            try { if (f.FieldType == typeof(CustomOption) && f.GetValue(null) is CustomOption o) torIds.Add(o.id); } catch { }
        groupOf.Clear();
        int group = 0;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies().OrderBy(a => a.FullName)) {
            if (asm == typeof(CustomOption).Assembly) continue;
            try {
                if (!asm.GetReferencedAssemblies().Any(a => a.Name == "TheOtherRoles")) continue;
                var ids = Collect(asm);
                ids.ExceptWith(torIds);
                bool any = false;
                foreach (int id in ids) if (groupOf.TryAdd(id, group)) any = true;
                if (any) group++;
            } catch (Exception e) {
                HostFixPlugin.Logger?.LogWarning($"[OptionGroups] owner of {asm.GetName().Name}: {e.Message}");
            }
        }
        unknownNext = group;
        resolvedCount = CustomOption.options.Count;
    }

    // Every CustomOption reachable from a static field of the assembly (directly, or in an array / list / dictionary).
    private static HashSet<int> Collect(Assembly asm) {
        var ids = new HashSet<int>();
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
        catch { return ids; }
        foreach (var t in types) {
            FieldInfo[] fields;
            try { fields = t.GetFields(AnyStatic); } catch { continue; }
            foreach (var f in fields) {
                // Only fields that can hold options: reading a static field runs its type's static constructor.
                if (!CanHold(f.FieldType)) continue;
                object v;
                try { v = f.GetValue(null); } catch { continue; }
                Harvest(v, ids, 0);
            }
        }
        return ids;
    }

    private static bool CanHold(Type t) {
        if (t == typeof(CustomOption)) return true;
        if (t.IsArray) return t.GetElementType() == typeof(CustomOption);
        return t.IsGenericType && t.GetGenericArguments().Contains(typeof(CustomOption));
    }

    private static void Harvest(object v, HashSet<int> ids, int depth) {
        if (v == null || depth > 2 || ReferenceEquals(v, CustomOption.options) || v is string) return;
        if (v is CustomOption o) { ids.Add(o.id); return; }
        if (v is IDictionary d) { foreach (var x in d.Values) Harvest(x, ids, depth + 1); return; }
        if (v is IEnumerable e) { try { foreach (var x in e) Harvest(x, ids, depth + 1); } catch { } }
    }

    // ------------------------------------------------------------------------------------------------ TOR's sender
    private static bool ResolveRpcId() {
        try {
            var t = typeof(CustomOption).Assembly.GetType("TheOtherRoles.CustomRPC");
            if (t == null) return false;
            shareOptionsId = Convert.ToByte(Enum.Parse(t, "ShareOptions"));
            return shareOptionsId != 0;
        } catch { return false; }
    }

    [HarmonyPatch(typeof(CustomOption), nameof(CustomOption.ShareOptionSelections))]
    private static class SharePatch {
        // Forgotten Fixes replaces this sender with its own grouped queue; then nothing happens here (HarmonyX runs
        // every prefix, so this one must step aside on its own).
        public static bool Prefix() {
            if (Uts.Loaded) return true;
            try {
                if (PlayerControl.AllPlayerControls.Count <= 1 || PlayerControl.LocalPlayer == null) return true;
                if (AmongUsClient.Instance == null || !AmongUsClient.Instance.AmHost) return true;
                if (shareOptionsId == 0 && !ResolveRpcId()) return true;
                RepairRanges(CustomOption.options);
                var list = Ordered(CustomOption.options);
                int packets = 0, offset = 0;
                while (offset < list.Count) {
                    int group = GroupOf(list[offset]), amount = 0;
                    while (offset + amount < list.Count && amount < ChunkSize && GroupOf(list[offset + amount]) == group) amount++;
                    var w = AmongUsClient.Instance.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, shareOptionsId, SendOption.Reliable, -1);
                    w.Write((byte)amount);
                    for (int i = 0; i < amount; i++) {
                        w.WritePacked((uint)list[offset + i].id);
                        w.WritePacked((uint)Math.Max(0, list[offset + i].selection));
                    }
                    AmongUsClient.Instance.FinishRpcImmediately(w);
                    offset += amount;
                    packets++;
                }
                Log($"sent {list.Count} option(s) in {packets} packet(s), one mod per packet.");
                return false;
            } catch (Exception e) {
                HostFixPlugin.Logger?.LogWarning($"[OptionGroups] grouped send failed, TOR's own instead: {e.Message}");
                return true;
            }
        }
    }
}
