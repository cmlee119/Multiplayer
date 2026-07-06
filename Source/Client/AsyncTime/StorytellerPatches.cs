using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Client.AsyncTime;

[HarmonyPatch]
public class StorytellerTickPatch
{
    public static bool updating;

    static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(Storyteller), nameof(Storyteller.StorytellerTick));
        yield return AccessTools.Method(typeof(StoryWatcher), nameof(StoryWatcher.StoryWatcherTick));
    }

    static bool Prefix()
    {
        updating = true;
        return Multiplayer.Client == null || Multiplayer.Ticking;
    }

    static void Finalizer() => updating = false;
}

[HarmonyPatch(typeof(Storyteller))]
[HarmonyPatch(nameof(Storyteller.AllIncidentTargets), MethodType.Getter)]
public class StorytellerTargetsPatch
{
    static void Postfix(List<IIncidentTarget> __result)
    {
        if (Multiplayer.Client == null) return;

        if (Multiplayer.MapContext != null)
        {
            __result.Clear();
            __result.Add(Multiplayer.MapContext);
        }
        else if (AsyncWorldTimeComp.tickingWorld)
        {
            __result.Clear();

            foreach (var caravan in Find.WorldObjects.Caravans)
                if (caravan.IsPlayerControlled)
                    __result.Add(caravan);

            __result.Add(Find.World);
        }
    }
}

// The MP Mod's ticker calls Storyteller.StorytellerTick() on both the World and each Map, each tick
// This patch aims to ensure each "spawn raid" Quest is only triggered once, to prevent 2x or 3x sized raids
[HarmonyPatch(typeof(Quest), nameof(Quest.PartsListForReading), MethodType.Getter)]
public class QuestPartsListForReadingPatch
{
    static void Postfix(ref List<QuestPart> __result)
    {
        if (StorytellerTickPatch.updating)
        {
            __result = __result.Where(questPart => {
                if (questPart is QuestPart_ThreatsGenerator questPartThreatsGenerator)
                {
                    return questPartThreatsGenerator.mapParent?.Map == Multiplayer.MapContext;
                }
                return true;
            }).ToList();
        }
    }
}

[HarmonyPatch(typeof(StorytellerUtility), nameof(StorytellerUtility.DefaultParmsNow))]
static class MapContextIncidentParms
{
    static void Prefix(IIncidentTarget target, ref Map __state)
    {
        // This may be running inside a context already
        if (AsyncTimeComp.tickingMap != null)
            return;

        if (AsyncWorldTimeComp.tickingWorld && target is Map map)
        {
            AsyncTimeComp.tickingMap = map;
            map.AsyncTime().PreContext();
            __state = map;
        }
    }

    static void Finalizer(Map __state)
    {
        if (__state != null)
        {
            __state.AsyncTime().PostContext();
            AsyncTimeComp.tickingMap = null;
        }
    }
}

[HarmonyPatch(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute))]
static class MapContextIncidentExecute
{
    static void Prefix(IncidentParms parms, ref Map __state)
    {
        if (AsyncWorldTimeComp.tickingWorld && parms.target is Map map)
        {
            AsyncTimeComp.tickingMap = map;
            map.AsyncTime().PreContext();
            __state = map;
        }
    }

    static void Finalizer(Map __state)
    {
        if (__state != null)
        {
            __state.AsyncTime().PostContext();
            AsyncTimeComp.tickingMap = null;
        }
    }
}

// RimWorld 1.6 grants the Map_PlayerHome incident-target tag far more broadly than 1.5:
//  - Settlement.IncidentTargetTags treats any settlement without pawns hostile to the current
//    Faction.OfPlayer (SettlementDefeatUtility.IsDefeated) as the player's home;
//  - MapParent.IncidentTargetTags yields it for every gravship-landed map (Odyssey), and funnels
//    the def/comp-level tags of every non-overriding subclass (Site, space sites, EscapeShip);
//  - DestroyedSettlement.IncidentTargetTags yields it unconditionally.
//
// The storyteller is ticked once per player faction (FactionRepeater) with Faction.OfPlayer swapped,
// so under multifaction every other co-op player's home map passes those checks for every faction:
// each faction's storyteller generates raids targeting the same map, multiplying raids by the
// player-faction count and routing the letters to the wrong player. See rwmt/Multiplayer#659.
//
// Restore the 1.5 rule at the generation stage: a map is Map_PlayerHome only for the faction that
// owns its world object. A foreign/defeated/factionless parent degrades to the vanilla fallback tag
// (Map_Misc), kept only when the ticking faction actually has colonists standing on the map — the
// same presence gate previously applied to Map_Misc alone. Only synchronized simulation state is
// read (Faction.OfPlayer during the tick is the repeated faction on every client; parent faction;
// spawned pawn lists) and no Rand is consumed, so the result is identical on every client.
[HarmonyPatch]
static class IncidentTargetTagsPatch
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.DeclaredMethod(typeof(MapParent), nameof(MapParent.IncidentTargetTags));
        yield return AccessTools.DeclaredMethod(typeof(Settlement), nameof(Settlement.IncidentTargetTags));
        yield return AccessTools.DeclaredMethod(typeof(DestroyedSettlement), nameof(DestroyedSettlement.IncidentTargetTags));
    }

    static IEnumerable<IncidentTargetTagDef> Postfix(IEnumerable<IncidentTargetTagDef> tags, MapParent __instance)
    {
        foreach (var tag in tags)
        {
            // Map_PlayerHome belongs only to the faction that owns this map; for any other ticking
            // faction degrade it to Map_Misc (kept only when that faction is visiting the map).
            if (tag == IncidentTargetTagDefOf.Map_PlayerHome && !IsPlayerHomeForCurrentFaction(__instance))
            {
                if (TickingFactionIsVisiting(__instance))
                    yield return IncidentTargetTagDefOf.Map_Misc;
                continue;
            }

            // Only return Map_Misc if the player's faction is (heuristically) visiting the map.
            // This affects multifaction where the storyteller ticks on every settlement per faction.
            if (tag == IncidentTargetTagDefOf.Map_Misc && !TickingFactionIsVisiting(__instance))
                continue;

            yield return tag;
        }
    }

    static bool IsPlayerHomeForCurrentFaction(MapParent parent)
    {
        // Own world object (1.5 semantics).
        if (parent.Faction == Faction.OfPlayer)
            return true;

        // Another player faction's home is never ours.
        if (parent.Faction is { IsPlayer: true })
            return false;

        // Defeated/destroyed/factionless parent (the cases 1.6 widened): a home only for a faction
        // whose colonists are actually standing on the map.
        return TickingFactionIsVisiting(parent);
    }

    static bool TickingFactionIsVisiting(MapParent parent)
    {
        return Find.AnyPlayerHomeMap != null
            && parent.Map is { } map
            && map.mapPawns.AnyColonistSpawned;
    }
}

[HarmonyPatch(typeof(StorytellerUtility), nameof(StorytellerUtility.DefaultThreatPointsNow))]
static class FixMultifactionPocketMapDefaultThreatPointsNow
{
    static bool Prefix(IIncidentTarget target)
    {
        // StorytellerUtility.DefaultThreatPointsNow uses Find.AnyPlayerHomeMap if
        // the target map is a pocket map. In such a situation, we stop the method
        // from executing if Find.AnyPlayerHomeMap would return null, as otherwise
        // we'll end up with a very frequent error spam from spectator faction and
        // any other factions without a map.
        return Multiplayer.Client == null || target is not Map { IsPocketMap: true } || Find.AnyPlayerHomeMap != null;
    }
}
