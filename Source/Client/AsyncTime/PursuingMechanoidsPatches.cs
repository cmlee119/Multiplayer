using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Multiplayer.Client.AsyncTime;

// Odyssey's "pursuing mechanoids" scenario part (ScenPart_PursuingMechanoids) schedules a warning
// letter and two mechanoid drop raids a fixed number of ticks after a gravship lands on a map. It
// stores the target ticks per map (mapWarningTimers/mapRaidTimers) and, in ScenPart.Tick(), fires
// them when Find.TickManager.TicksGame reaches the target.
//
// The MP ticker only runs Scenario.TickScenario() (via TickManager.DoSingleTick) during the WORLD
// tick, so vanilla's countdown advances on world time. Under async time each map runs on its own
// clock and the world clock advances at the speed of the fastest map. A player who pauses or slows
// their freshly-landed map therefore still gets raided as soon as *world* time - driven by the other
// players' maps - reaches the target, even though their own map barely advanced. See the report that
// prompted this: "my colony wasn't running but the mechanoids all rushed in".
//
// Fix: make the countdown map-local, mirroring how MultiplayerAsyncQuest ticks quests per map.
//  1. StartTimers reads Find.TickManager.TicksGame to set the targets; wrap it so it reads the landed
//     map's mapTicks. This bases the target on the map's own clock and makes the value deterministic
//     across clients (landing runs in the render loop, where the raw TicksGame value is unspecified).
//  2. Suppress the vanilla world-tick execution of Tick() under async time...
//  3. ...and instead run the per-map countdown during that map's own async tick (AsyncTimeComp.Tick),
//     where Find.TickManager.TicksGame == map.mapTicks, so the %2500 gate and equality checks all line
//     up with map-local time exactly like vanilla single-player, and the raid fires in the map's
//     deterministic rand/faction context.
//
// Only affects async time; non-async MP and single-player keep vanilla behavior (all clocks lockstep).

// (1) Base the warning/raid targets on the landed map's local clock.
[HarmonyPatch(typeof(ScenPart_PursuingMechanoids), "StartTimers")]
static class PursuingMechanoidsStartTimersMapTime
{
    static void Prefix(Map map, ref TimeSnapshot? __state)
    {
        if (Multiplayer.Client == null || !Multiplayer.GameComp.asyncTime) return;
        if (map?.AsyncTime() == null) return;

        __state = TimeSnapshot.GetAndSetFromMap(map);
    }

    static void Finalizer(TimeSnapshot? __state) => __state?.Set();
}

// (2) Under async time, don't run the countdown on the world clock - AsyncPursuingMechanoids runs it
// per map instead. Other clocks are lockstep in non-async MP / single-player, so let vanilla run.
[HarmonyPatch(typeof(ScenPart_PursuingMechanoids), nameof(ScenPart_PursuingMechanoids.Tick))]
static class PursuingMechanoidsSuppressWorldTick
{
    static bool Prefix() => Multiplayer.Client == null || !Multiplayer.GameComp.asyncTime;
}

// (3) Run the pursuing-mechanoids countdown for a single map on its own clock. Called from
// AsyncTimeComp.Tick() while the map is ticking, so Find.TickManager.TicksGame == map.mapTicks and the
// map's rand/faction context is active. This reproduces ScenPart_PursuingMechanoids.Tick() scoped to
// one map (constants mirror the vanilla TickInterval / SecondRaidDelay / raid point values).
public static class AsyncPursuingMechanoids
{
    public static void Tick(Map map)
    {
        if (Multiplayer.Client == null || !Multiplayer.GameComp.asyncTime) return;

        // Find.TickManager.TicksGame == map.mapTicks here (AsyncTimeComp.Tick sets it). Gate on the
        // 2500-tick interval first, exactly like vanilla, so the scenario lookup below is rare.
        int ticks = Find.TickManager.TicksGame;
        if (ticks % 2500 != 0) return;

        var part = Find.Scenario?.AllParts.OfType<ScenPart_PursuingMechanoids>().FirstOrDefault();
        if (part == null || !part.mapWarningTimers.ContainsKey(map)) return;

        if (part.Disabled || GravshipUtility.GetPlayerGravEngine_NewTemp(map) == null)
        {
            part.mapWarningTimers.Remove(map);
            part.mapRaidTimers.Remove(map);
            return;
        }

        if (ticks == part.TimerIntervalTick(part.mapWarningTimers[map]))
        {
            Thing console = map.listerThings.ThingsOfDef(ThingDefOf.PilotConsole).FirstOrDefault();
            Find.LetterStack.ReceiveLetter("LetterLabelMechanoidThreat".Translate(),
                "LetterTextMechanoidThreat".Translate(), LetterDefOf.ThreatSmall, console);
        }

        if (ticks == part.TimerIntervalTick(part.mapRaidTimers[map]))
            part.FireRaid_NewTemp(map, 1.5f, 2000f);

        if (ticks == part.TimerIntervalTick(part.mapRaidTimers[map] + 30000))
            part.FireRaid_NewTemp(map, 2f, 8000f);
    }
}
