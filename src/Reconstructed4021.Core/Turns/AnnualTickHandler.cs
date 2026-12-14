using Reconstructed4021.Core.Entities;
using Reconstructed4021.Core.Types;

namespace Reconstructed4021.Core.Turns;

/// <summary>
/// Runs the annual economy tick (UPDATE.PAS:UpdateUniverse). One type, split across four files by
/// concern — there's no cross-file coupling to track beyond the constructor-injected
/// <c>random</c> and the shared primitives declared here:
/// <list type="bullet">
/// <item>AnnualTickHandler.cs (this file) — orchestration (<see cref="RunAnnualTick"/>/
/// <see cref="UpdateWorld"/>/<see cref="UpdateStarbase"/>) and shared primitives (Rnd/Jitter/
/// ClampResource/PascalRound/ChangeRevIndex).</item>
/// <item>AnnualTickHandler.Production.cs — the production pipeline (raw materials, industry,
/// ships/cargo) and SupplyLink/SurplusLink.</item>
/// <item>AnnualTickHandler.Population.cs — efficiency, tech level, population, food, ambrosia.</item>
/// <item>AnnualTickHandler.Revolution.cs — military buildup, revolution/rebellion, hostile life.</item>
/// <item>AnnualTickHandler.Empire.cs — empire-level tech research (NewTechLevel/GetChanceForNewTech).</item>
/// <item>AnnualTickHandler.Construction.cs — construction-site countdown/completion (UpdateConstruction),
/// creating Starbases/Stargates/minefields on completion.</item>
/// </list>
/// </summary>
/// <param name="techDebugLog">
/// Optional per-empire-per-year sink for <see cref="NewTechLevel"/>'s own roll (year, TechLevel, per-lab
/// breakdown, chance, roll, outcome) -- added after a real playthrough (60+ years, one tech gained) that
/// this port's own formula/orchestration checked out correct against source but couldn't be fully
/// explained from sparse autosaves alone (17-year gaps between some). Null (the default, every other
/// caller/test) means no overhead beyond the null check.
/// </param>
/// <param name="keepUnspentIndustryMetals">
/// When false (the default, matching v1.31), an industry whose growth is cut short by a metals
/// shortage consumes the world's entire metal stockpile regardless of how many points it built
/// (UPDATE.PAS:969-970). When true, it consumes only the cost of the points it built. See
/// PORT_DESIGN.md, "Industry growth: unspent metals".
/// </param>
/// <param name="keepUnspentProductionMaterials">
/// When false (the default, matching v1.31), a ship or cargo build throttled by one raw material
/// still charges the materials checked before it for the unthrottled amount (UPDATE.PAS:895-916).
/// When true, every material is charged from the final amount. See PORT_DESIGN.md, "Production:
/// unspent materials".
/// </param>
public sealed partial class AnnualTickHandler(Random random, Action<string>? techDebugLog = null, bool keepUnspentIndustryMetals = false, bool keepUnspentProductionMaterials = false) : IAnnualTickHandler
{
    public void RunAnnualTick(Game game)
    {
        game.Year++;

        // Per-tick scratch accumulator for TotalRevolutionIndex. Pascal zeroes NewTotalRevIndex at
        // the top of UpdateUniverse (UPDATE.PAS:1445); only Rebellion writes to it (:657,671); and
        // UpdateEmpire SETS (not adds to) Empire.TotalRevIndex from it at the end of the tick (:432)
        // — so the value is replaced each year from that year's rebellion activity alone, not
        // accumulated across years. Committing it here (rather than waiting for the full UpdateEmpire
        // in a later commit) is what makes UpdateRevolution's TotalRevIndex(Emp) feedback read
        // (UPDATE.PAS:699) testable already.
        var newTotalRevIndex = new Dictionary<Empire, int>();

        foreach (var planet in game.Galaxy.Planets) {
            UpdateWorld(planet, game, newTotalRevIndex);
        }

        // Starbases run after every planet has completed its own full tick (UPDATE.PAS:1450-1466's
        // planet loop, then starbase loop) — SupplyLink pulls from neighbouring planets' this-year
        // cargo, not last year's.
        foreach (var starbase in game.Galaxy.Starbases) {
            UpdateStarbase(starbase, game, newTotalRevIndex);
        }

        // Auto-resupply (GitHub issue #85, no Pascal equivalent): after every planet/starbase has
        // finished this tick's own economy pipeline, so a source's candidate destinations have final
        // ShortfallsLastTick/starvation data to react to, not whatever was left over from last tick.
        AutoResupply.Apply(game);

        // Snapshot: UpdateConstruction removes a completed site from this same list mid-iteration.
        foreach (var site in game.Galaxy.ConstructionSites.ToList()) {
            UpdateConstruction(site, game);
        }

        // UPDATE.PAS:1481-1483: IF EmpireActive(Emp) THEN UpdateEmpire(Emp).
        foreach (var empire in game.Empires) {
            if (empire.Status == EmpireStatus.Eliminated) {
                continue;
            }

            empire.TotalRevolutionIndex = newTotalRevIndex.GetValueOrDefault(empire, 0);
            NewTechLevel(empire, game);
        }

        // UPDATE.PAS:1485: once per year, after every empire's own UpdateEmpire above -- not per-turn,
        // so a message with several recipients stays around for whichever one hasn't read it yet even
        // after another one has (Message.MarkRead's own doc comment).
        MessageLifecycle.DeleteReadMessages(game);
    }

    /// <summary>
    /// UPDATE.PAS:1355-1391, planet branch.
    /// <code>
    /// Production pipeline (ProduceRawMaterial/GetIndustrialDistribution/UpdateIndustry/Production)
    /// UpdateEfficiency
    /// UpdateTechLevel
    /// UpdatePopulation
    /// UseUpFood
    /// UseUpAmbrosia
    /// UpdateMilitary
    /// [deferred: UpdateDefenses]                                                           &lt;- between
    /// UpdateRevolution
    /// HostileLife (if Class == Hostile)
    /// </code>
    /// </summary>
    private void UpdateWorld(Planet planet, Game game, Dictionary<Empire, int> newTotalRevIndex)
    {
        // OtherReports (UPDATE.PAS:1131,1133,1358): one per-tick set, shared by RunProductionPipeline
        // (UpdateIndustry/Production) and UpdateDefenses — each resource type's shortfall report (see
        // ReportResourceShortfall) fires at most once per tick, not once per call site that hits it.
        var reportedShortfalls = new HashSet<CargoType>();

        var shipsBeforeProduction = new ShipCounts();
        foreach (var type in Enum.GetValues<ShipType>()) {
            shipsBeforeProduction[type] = planet.Ships[type];
        }
        var legionsBeforeProduction = planet.Cargo.Legions;
        var ninjaLegionsBeforeProduction = planet.Cargo.NinjaLegions;

        // UpdateWorld computes the world's Technology set once, before UpdateTechLevel/UseUpAmbrosia
        // can move Tech, and UpdateDefenses uses that set (UPDATE.PAS:1359-1369, 1387).
        var tickStartTech = EffectiveTechnologyLevel(planet);
        var tickStartOwner = planet.Owner;

        RunProductionPipeline(planet, reportedShortfalls);

        // Production redirection (GitHub issue #8, no Pascal equivalent -- see RedirectionSettings'
        // own doc comment): dispatch what was just produced before any later same-tick step (military,
        // revolution) can touch it.
        ProductionRedirection.Apply(planet, game, shipsBeforeProduction, legionsBeforeProduction, ninjaLegionsBeforeProduction);

        UpdateEfficiency(planet);
        UpdateTechLevel(planet);
        UpdatePopulation(planet);
        UseUpFood(planet, reportedShortfalls);
        UseUpAmbrosia(planet);
        UpdateMilitary(planet);
        UpdateDefenses(planet, reportedShortfalls, tickStartTech, tickStartOwner);
        planet.ShortfallsLastTick = reportedShortfalls;
        UpdateRevolution(planet, game, newTotalRevIndex);

        if (planet.Class == WorldClass.Hostile) {
            HostileLife(planet);
        }
    }

    /// <summary>
    /// UPDATE.PAS:1392-1430, starbase branch. UpdateEfficiency/UpdateTechLevel run unconditionally for
    /// every starbase (deferred: UpdateDefenses, UPDATE.PAS:1429 — lands with the combat phase, which
    /// needs it as baseline defensive state); the rest of the economy pipeline — production
    /// (SupplyLink/SurplusLink-bracketed) and population/food/ambrosia/military/revolution — runs only
    /// for industrial complexes (STyp=cmp), gating the *entire* pipeline on being a complex, not just
    /// production (UPDATE.PAS:1420-1427).
    /// </summary>
    private void UpdateStarbase(Starbase starbase, Game game, Dictionary<Empire, int> newTotalRevIndex)
    {
        var isComplex = starbase.Kind == StarbaseKind.IndustrialComplex;
        var reportedShortfalls = new HashSet<CargoType>();
        // Same tick-start Technology set as the planet path (UPDATE.PAS:1396-1401, used at :1429).
        var tickStartTech = EffectiveTechnologyLevel(starbase);
        var tickStartOwner = starbase.Owner;

        if (isComplex) {
            RunProductionPipeline(starbase, reportedShortfalls, () => SupplyLink(starbase, game.Galaxy), () => SurplusLink(starbase, game.Galaxy));
        }

        UpdateEfficiency(starbase);
        UpdateTechLevel(starbase);

        if (isComplex) {
            UpdatePopulation(starbase);
            UseUpFood(starbase, reportedShortfalls);
            UseUpAmbrosia(starbase);
            UpdateMilitary(starbase);
            UpdateRevolution(starbase, game, newTotalRevIndex);
        }

        // UpdateDefenses runs unconditionally for every starbase (UPDATE.PAS:1429), unlike the rest of
        // the economy pipeline above, which only runs for industrial complexes.
        UpdateDefenses(starbase, reportedShortfalls, tickStartTech, tickStartOwner);
        starbase.ShortfallsLastTick = reportedShortfalls;
    }

    /// <summary>
    /// Clamps a world's revolution index to [0,100] (PRIMINTR.PAS:ChangeRevIndex). Internal, not
    /// private: <see cref="Combat.CombatOutcome"/>'s ConquerWorld/ConquerEmpire need this same
    /// primitive — PRIMINTR.PAS is itself a shared unit both ATTACK.PAS and UPDATE.PAS USES, so this
    /// mirrors that shape rather than duplicating the clamp a second place.
    /// </summary>
    internal static void ChangeRevIndex(IEconomicWorld world, int change) =>
        world.RevolutionIndex = Math.Clamp(world.RevolutionIndex + change, 0, 100);

    /// <summary>Clamps a produced/consumed quantity to [0,MaxResources], truncating (Pascal source: MISC.PAS's ThgLmt).</summary>
    private static int ClampResource(double x) => PascalMath.ClampResource(x);

    /// <summary>Pascal's Round: nearest integer, with exact halves rounded to the nearest even integer (banker's rounding) — see PascalMath.PascalRound's own doc comment.</summary>
    private static int PascalRound(double x) => PascalMath.PascalRound(x);

    /// <summary>Random integer in [min,max] inclusive; returns min if the range is empty or inverted (INT.PAS:Rnd).</summary>
    private int Rnd(int min, int max) => PascalMath.Rnd(random, min, max);

    /// <summary>Randomly varies a value by up to variation% in either direction (Pascal source: INT.PAS's RndVar).</summary>
    private int Jitter(int value, int variation) => PascalMath.Jitter(random, value, variation);
}
