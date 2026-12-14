using Reconstructed4021.Core;
using Reconstructed4021.Core.Entities;
using Reconstructed4021.Core.Galaxy;
using Reconstructed4021.Core.Presentation;
using Reconstructed4021.Core.Turns;
using Reconstructed4021.Core.Types;
using Reconstructed4021.Panemonde;
using Reconstructed4021.Panemonde.Widgets;
using Screens = Reconstructed4021.Tui.Screens;


namespace Reconstructed4021.Tui.Overlays;


// WorldInfoWindow, ported from Reconstructed4021.Tui: one of the player's own worlds, shown as a
// TabFrame with Close Up/Production/Designate always present and ISSP/Redirect added only for a
// Planet (a starbase has no settable ISSP dial or redirection field to edit -- see
// WorldCloseUpTabView/RedirectTabView's own doc comments). Esc dismisses and D:Deploy is intercepted
// globally regardless of which tab is showing (matching GameShell.ShowWorldInfo's own external
// window.KeyDown handler, which runs the same way ahead of any tab-specific key handling) -- every
// other key belongs to whichever tab is showing (arrows/Enter for its own editing).
internal sealed class WorldInfoOverlay : IOverlay
{
    private const int FrameWidth = 88;
    private const int FrameHeight = 24;

    private const ConsoleColor BorderFg = ConsoleColor.Gray; // SYSWBorder = 7.
    private const ConsoleColor BorderBg = ConsoleColor.Black;
    private const ConsoleColor ContentFg = ConsoleColor.Gray; // SYSDispWind = 23.
    private const ConsoleColor ContentBg = ConsoleColor.DarkBlue;
    private const ConsoleColor SelectedFg = ConsoleColor.Black; // SYSDispSelect = 112.
    private const ConsoleColor SelectedBg = ConsoleColor.Gray;

    private enum TabKind { CloseUp, Production, Issp, Designate, Redirect, Resupply }
    private enum ResupplyFocus { Enabled, MaxAmount, Panels }
    private enum ResupplyPanel { Priority, Normal, Never }

    private readonly IEconomicWorld _world;
    private readonly Empire _viewer;
    private readonly Game _game;
    private readonly Random _random;
    private readonly bool _keepUnspentIndustryMetals;
    private readonly bool _keepUnspentProductionMaterials;
    private readonly Action _refresh;
    private readonly Action<string, string> _showInfo;
    private readonly Action<IOverlay> _push;
    private readonly Action<IEconomicWorld> _deployFleet;
    private readonly Action<ISectorObject> _onGoToMap;
    private readonly Action<Planet> _pickRedirectDestination;

    private readonly TabKind[] _tabKinds;
    private readonly TabFrame _frame;
    private readonly ListBox<WorldTypeChoice>? _designateList;

    private int _isspRow;
    private int _redirectRow;
    private ResupplyFocus _resupplyFocus;
    private ResupplyPanel _resupplyPanel;
    private int _resupplyCargoIndex;
    private ListBox<Planet>? _priorityList;
    private ListBox<Planet>? _normalList;
    private ListBox<Planet>? _neverList;

    private WorldProductionPreview.Result? _productionCache;
    private bool _productionDirty = true;

    public bool IsDismissed { get; private set; }

    public WorldInfoOverlay(IEconomicWorld world, Empire viewer, Game game, Random random, bool keepUnspentIndustryMetals, bool keepUnspentProductionMaterials,
        Action refresh, Action<string, string> showInfo, Action<IOverlay> push, Action<IEconomicWorld> deployFleet, Action<ISectorObject> onGoToMap,
        Action<Planet> pickRedirectDestination, string initialTab = "Close Up")
    {
        _world = world;
        _viewer = viewer;
        _game = game;
        _random = random;
        _keepUnspentIndustryMetals = keepUnspentIndustryMetals;
        _keepUnspentProductionMaterials = keepUnspentProductionMaterials;
        _refresh = refresh;
        _showInfo = showInfo;
        _push = push;
        _deployFleet = deployFleet;
        _onGoToMap = onGoToMap;
        _pickRedirectDestination = pickRedirectDestination;

        var isPlanet = world is Planet;
        List<TabKind> kinds = [TabKind.CloseUp, TabKind.Production];
        if (isPlanet)
        {
            kinds.Add(TabKind.Issp);
        }

        kinds.Add(TabKind.Designate);
        if (isPlanet)
        {
            kinds.Add(TabKind.Redirect);
        }

        if (world is Planet resupplySource && ResupplySettings.EligibleCargo(resupplySource.Type).Count > 0)
        {
            kinds.Add(TabKind.Resupply);
        }

        _tabKinds = [.. kinds];
        _frame = new TabFrame(_tabKinds.Select(TabLabel).ToArray());
        _designateList = BuildDesignateList();
        if (world is Planet { } withResupply)
        {
            RebuildDestLists(withResupply);
        }

        var initialIndex = Array.IndexOf(_tabKinds, ParseInitialTab(initialTab));
        if (initialIndex >= 0)
        {
            _frame.SelectIndex(initialIndex);
        }
    }

    private static string TabLabel(TabKind kind) => kind switch
    {
        TabKind.CloseUp => "Close Up",
        TabKind.Production => "Production",
        TabKind.Issp => "ISSP",
        TabKind.Designate => "Designate",
        TabKind.Redirect => "Redirect",
        TabKind.Resupply => "Resupply",
        _ => kind.ToString(),
    };

    private static TabKind ParseInitialTab(string tab) => tab switch
    {
        "CloseUp" or "Close Up" => TabKind.CloseUp,
        "Production" => TabKind.Production,
        "ISSP" => TabKind.Issp,
        "Designate" => TabKind.Designate,
        "Redirect" => TabKind.Redirect,
        "Resupply" => TabKind.Resupply,
        _ => TabKind.CloseUp,
    };

    public void HandleKey(ConsoleKeyInfo key)
    {
        if (_frame.HandleKey(key))
        {
            return;
        }

        if (key.Key == ConsoleKey.Escape)
        {
            IsDismissed = true;
            return;
        }

        // Ctrl+PageUp/PageDown already went through _frame.HandleKey above; anything else with Ctrl
        // held falls through here and must never match the bare 'D' check below.
        if (!key.Modifiers.HasFlag(ConsoleModifiers.Control) && char.ToUpperInvariant(key.KeyChar) == 'D')
        {
            IsDismissed = true;
            _deployFleet(_world);
            return;
        }

        // F2/F10 are global here too, same as D above -- matching GameShell.ShowWorldInfo's own
        // window.KeyDown handler running ahead of any tab-specific key handling. On the Redirect tab,
        // F10 is "pick destination" instead (issue #61) rather than go-to-map -- that tab has no other
        // use for the map, and Enter no longer doubles for this there.
        if (key.Key == ConsoleKey.F2)
        {
            _push(new TextPromptOverlay("Name", "New name (blank to clear):", _world.Names.GetValueOrDefault(_viewer, string.Empty), newName =>
            {
                if (newName.Length == 0)
                {
                    _world.Names.Remove(_viewer);
                }
                else
                {
                    _world.Names[_viewer] = newName;
                }
            }));
            return;
        }

        if (key.Key == ConsoleKey.F10)
        {
            switch (_tabKinds[_frame.ActiveIndex])
            {
                case TabKind.Redirect:
                    IsDismissed = true;
                    _pickRedirectDestination((Planet)_world);
                    return;
                default:
                    IsDismissed = true;
                    _onGoToMap(_world);
                    return;
            }
        }

        switch (_tabKinds[_frame.ActiveIndex])
        {
            case TabKind.Issp:
                HandleIsspKey(key);
                break;
            case TabKind.Designate:
                HandleDesignateKey(key);
                break;
            case TabKind.Redirect:
                HandleRedirectKey(key);
                break;
            case TabKind.Resupply:
                HandleResupplyKey(key);
                break;
        }
    }

    public void Draw(FrameBuffer fb)
    {
        var width = Math.Min(FrameWidth, fb.Width);
        var height = Math.Min(FrameHeight, fb.Height);
        var x = Math.Max(0, (fb.Width - width) / 2);
        var y = Math.Max(0, (fb.Height - height) / 2);

        var name = CloseUpOverlay.DisplayName(_world, _viewer);
        _frame.Draw(fb, x, y, width, height, name, BorderFg, BorderBg, ConsoleColor.White, BorderBg);

        var cx = x + 1;
        var cy = y + 1;
        var cw = width - 2;
        var ch = height - 2;
        for (var row = 0; row < ch; row++)
        {
            fb.DrawText(cx, cy + row, new string(' ', cw), ContentFg, ContentBg);
        }

        switch (_tabKinds[_frame.ActiveIndex])
        {
            case TabKind.CloseUp:
                DrawCloseUp(fb, cx, cy, cw, ch);
                break;
            case TabKind.Production:
                DrawProduction(fb, cx, cy, cw, ch);
                break;
            case TabKind.Issp:
                DrawIssp(fb, cx, cy, cw, ch);
                break;
            case TabKind.Designate:
                DrawDesignate(fb, cx, cy, cw, ch);
                break;
            case TabKind.Redirect:
                DrawRedirect(fb, cx, cy, cw, ch);
                break;
            case TabKind.Resupply:
                DrawResupply(fb, cx, cy, cw, ch);
                break;
        }
    }

    // Every field this feeds sits at a fixed row/column transcribed from real Pascal's own fixed
    // 80x24-DOS-screen layout -- on a terminal smaller than this frame's own natural size (88x24,
    // clamped in Draw), a row past the bottom border would otherwise draw straight over it instead of
    // just being omitted. Real Pascal never needed this (its screen could never be smaller than the
    // layout it drew); this port's own equivalent, not a restoration.
    private static void DrawClipped(FrameBuffer fb, int cx, int cy, int cw, int ch, int x, int y, string text, ConsoleColor fg = ContentFg)
    {
        if (x >= cw || y >= ch)
        {
            return;
        }

        fb.DrawText(cx + x, cy + y, text, fg, ContentBg, maxWidth: cw - x);
    }

    // WorldCloseUpTabView: CLSCOMM.PAS's own DisplayBasicInfo/DisplayCargoInfo/DisplayMilitaryInfo/
    // DisplayBackground with every owned/scouted branch collapsed to its owned-and-scouted case --
    // ownership is a given here, unlike CloseUpOverlay's own general-purpose redaction.
    private void DrawCloseUp(FrameBuffer fb, int cx, int cy, int cw, int ch)
    {
        void At(int x, int y, string text) => DrawClipped(fb, cx, cy, cw, ch, x, y, text);
        var world = _world;

        At(1, 0, " Cls:"); At(1, 1, "Tech:"); At(1, 2, " Pop:");
        At(23, 0, "Eff:"); At(23, 1, "Amb:"); At(23, 2, "Rev:");
        At(7, 0, CloseUpWindowText.WorldClassNames[world.EffectiveClass]);
        At(7, 1, CloseUpWindowText.TechLevelNames[world.TechLevel]);
        At(7, 2, world.Population.ToString());
        At(28, 0, $"{world.Efficiency}%");
        At(28, 1, world.IsAddictedToAmbrosia ? "yes" : "no");
        At(28, 2, world.RevolutionIndex.ToString());

        At(51, 0, "amb  che  met  sup  tri");
        At(49, 1, $"{world.Cargo.Ambrosia,5}{world.Cargo.Chemicals,5}{world.Cargo.Metals,5}{world.Cargo.Supplies,5}{world.Cargo.Trillum,5}");

        At(2, 4, "fgt  hkr  jmp  jtn  pen  str  trn    men  nnj    LAM  def  GDM  ion");
        var s = world.Ships;
        var c = world.Cargo;
        var d = world.Defenses;
        At(0, 5,
            $"{s.Fighters,5}{s.HunterKillers,5}{s.Jumpships,5}{s.Jumptransports,5}{s.Penetrators,5}{s.Starships,5}{s.Transports,5}" +
            $"  {c.Legions,5}{c.NinjaLegions,5}" +
            $"  {d.Lams,5}{d.DefenseSatellites,5}{d.Gdms,5}{d.IonCannons,5}");

        if (world is Planet { Redirection.Destination: { } redirectDestination })
        {
            var origin = _viewer.Capital?.Location ?? new Coordinate(0, 0);
            At(1, 7, $"Redirecting new production -> ({RelativeCoordinate.Format(redirectDestination, origin)})");
        }

        if (Game.FindWorldBackgroundText(_game, world, _viewer, conquer: false) is { } background)
        {
            for (var i = 0; i < background.Count; i++)
            {
                At(1, 8 + i, background[i]);
            }
        }

        At(1, ch - 1, "D: deploy   F2:rename  F10:map   Esc: close");
    }

    // ProductionWindow.Rebuild -- recomputed only when the Production tab becomes active or a value
    // it depends on (an ISSP dial) changes; WorldProductionPreview.Compute clones the world and runs
    // the real production pipeline, real work worth not repeating every frame.
    private static readonly (string Label, IndustryType Type)[] ProductionColumnsTemplate =
    [
        ("Bio", IndustryType.Bioindustry),
        ("Che", IndustryType.Chemical),
        ("Min", IndustryType.Mining),
        ("SY-", IndustryType.ShipyardGeneral),
        ("Sup", IndustryType.Supply),
        ("Tri", IndustryType.TrillumMining),
    ];

    private void DrawProduction(FrameBuffer fb, int cx, int cy, int cw, int ch)
    {
        if (_productionDirty || _productionCache is null)
        {
            _productionCache = WorldProductionPreview.Compute(_world, new Random(0), _keepUnspentIndustryMetals, _keepUnspentProductionMaterials);
            _productionDirty = false;
        }

        var preview = _productionCache;
        void At(int x, int y, string text) => DrawClipped(fb, cx, cy, cw, ch, x, y, text);

        var columns = (IReadOnlyList<(string Label, IndustryType Type)>)
            [.. ProductionColumnsTemplate[..3], ("SY-", ActiveShipyardIndustry(_world.Type)), .. ProductionColumnsTemplate[4..]];

        At(1, 0, " Cls:"); At(7, 0, CloseUpWindowText.WorldClassNames[_world.EffectiveClass]);
        At(23, 0, "Tech:"); At(29, 0, CloseUpWindowText.TechLevelNames[_world.TechLevel]);
        At(45, 0, "Pop:"); At(50, 0, _world.Population.ToString());
        At(62, 0, "Eff:"); At(67, 0, $"{_world.Efficiency}%");

        const int labelWidth = 10;
        string Row(string label, IEnumerable<string> cells) => label.PadRight(labelWidth) + string.Concat(cells.Select(cell => cell.PadLeft(5)));
        string RowWithGloss(string label, IEnumerable<string> cells, string gloss) => Row(label, cells) + "   " + gloss;

        At(0, 2, Row("", columns.Select(c => c.Label)));
        At(0, 3, RowWithGloss("ISSP:", columns.Select(c => IsspCell(_world, c.Type)), "target self-sufficiency %"));
        At(0, 4, RowWithGloss("ClsAdj:", columns.Select(c => $"{AnnualTickHandler.ClassIndustryAdjustment[(_world.EffectiveClass, c.Type)]}%"), "world-class industry modifier"));
        At(0, 5, RowWithGloss("Target%:", columns.Select(c => $"{preview.Distribution[c.Type]:0}%"), "this tick's output share"));
        At(0, 6, RowWithGloss("Opt:", columns.Select(c => $"{preview.OptimalIndustry[c.Type]}"), "optimal at full output"));
        At(0, 7, RowWithGloss("Current:", columns.Select(c => $"{_world.Industry[c.Type]}"), "industry level right now"));
        At(0, 8, RowWithGloss("Next Tick:", columns.Select(c => $"{preview.ProjectedIndustry[c.Type]}"), "level after next turn runs"));

        var ships = Enum.GetValues<ShipType>();
        At(0, 10, Row("", ships.Select(ResourceAbbreviation.Of)));
        At(0, 11, Row("Current:", ships.Select(sh => $"{_world.Ships[sh]}")));
        At(0, 12, Row("Next Tick:", ships.Select(sh => $"{preview.ProjectedShips[sh]}")));

        var cargoTypes = Enum.GetValues<CargoType>();
        At(0, 14, Row("", cargoTypes.Select(ResourceAbbreviation.Of)));
        At(0, 15, Row("Current:", cargoTypes.Select(ct => $"{_world.Cargo[ct]}")));
        At(0, 16, Row("Next Tick:", cargoTypes.Select(ct => $"{preview.ProjectedCargo[ct]}")));

        // Redraws whichever Current cell(s) the real tick just run actually came up short on, in red
        // -- IEconomicWorld.ShortfallsLastTick, distinct from ShortThisTick above (that's a forward
        // simulation of what next tick would need, this is what last tick actually got).
        for (var i = 0; i < cargoTypes.Length; i++)
        {
            if (!_world.ShortfallsLastTick.Contains(cargoTypes[i]))
            {
                continue;
            }

            DrawClipped(fb, cx, cy, cw, ch, labelWidth + i * 5, 15, $"{_world.Cargo[cargoTypes[i]]}".PadLeft(5), ConsoleColor.Red);
        }

        At(0, 17, $"Trillum reserves: {_world.TrillumReserve}  ->  {preview.ProjectedTrillumReserve}");
        At(0, 18, preview.ShortThisTick.Count == 0
            ? "Short this tick: none"
            : $"Short this tick: {string.Join(", ", preview.ShortThisTick.Select(ResourceAbbreviation.Of))}");

        string[] legend =
        [
            "fgt fighters      hkr hunter-killers",
            "jmp jumpships     jtn jumptransports",
            "pen penetrators   str starships",
            "trn transports",
            "",
            "che chemicals     met metals",
            "sup supplies      tri trillum",
            "men troops        nnj ninja legion",
            "amb ambrosia",
        ];
        for (var i = 0; i < legend.Length; i++)
        {
            At(50, 10 + i, legend[i]);
        }
    }

    private static IndustryType ActiveShipyardIndustry(WorldType type)
    {
        var principal = WorldDesignation.PrincipalIndustry[type];
        return principal is IndustryType.ShipyardGeneral or IndustryType.ShipyardJump
            or IndustryType.ShipyardStarship or IndustryType.ShipyardTransport
            ? principal
            : IndustryType.ShipyardGeneral;
    }

    private static string IsspCell(IEconomicWorld world, IndustryType type) => type switch
    {
        IndustryType.Chemical or IndustryType.Mining or IndustryType.Supply or IndustryType.TrillumMining
            => SelfSufficiencySettings.DisplayPercent(world.SelfSufficiencyIndex(type)),
        _ => "---",
    };

    // IsspEditor -- 4-row stepper over SelfSufficiencySettings, planet-only. Left/Right nudges the
    // selected row (clamped, no wrap); Up/Down/PageUp/PageDown moves the row cursor (wraps).
    private static readonly string[] IsspBandDescriptions =
    [
        "1%  (imports 99% of need)",
        "10%  (imports 90% of need)",
        "25%  (imports 75% of need)",
        "50%  (imports 50% of need)",
        "75%  (imports 25% of need)",
        "100%  (no import/export)",
        "150%  (exports 33% of production)",
        "200%  (exports 50% of production)",
        "300%  (exports 67% of production)",
        "400%  (exports 75% of production)",
        "500%  (exports 80% of production)",
    ];

    private static readonly (string Name, Func<SelfSufficiencySettings, int> Get, Action<SelfSufficiencySettings, int> Set)[] IsspRows =
    [
        ("Chemical industry:", s => s.Chemical, (s, v) => s.Chemical = v),
        ("Mining industry:", s => s.Metal, (s, v) => s.Metal = v),
        ("Supply industry:", s => s.Supply, (s, v) => s.Supply = v),
        ("Trillum industry:", s => s.Trillum, (s, v) => s.Trillum = v),
    ];

    private void DrawIssp(FrameBuffer fb, int cx, int cy, int cw, int ch)
    {
        void At(int x, int y, string text) => DrawClipped(fb, cx, cy, cw, ch, x, y, text);
        At(1, 0, "How much of a raw material a world produces relative to what it needs. Below 100%,");
        At(1, 1, "the shortfall must be shipped in by transport; above 100%, the surplus sits there");
        At(1, 2, "for you to ship out.");

        var settings = ((Planet)_world).SelfSufficiency;
        for (var i = 0; i < IsspRows.Length; i++)
        {
            var (name, get, _) = IsspRows[i];
            var text = $"{name,-19}{IsspBandDescriptions[get(settings)]}";
            var selected = i == _isspRow;
            var visible = text.Length > cw - 1 ? text[..(cw - 1)] : text.PadRight(cw - 1);
            fb.DrawText(cx + 1, cy + 5 + i, visible, selected ? SelectedFg : ContentFg, selected ? SelectedBg : ContentBg);
        }

        At(1, ch - 1, "Up/Down: select industry   Left/Right: change");
    }

    private void HandleIsspKey(ConsoleKeyInfo key)
    {
        var settings = ((Planet)_world).SelfSufficiency;
        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
            {
                var (_, get, set) = IsspRows[_isspRow];
                var value = get(settings);
                if (value > 0)
                {
                    set(settings, value - 1);
                    _productionDirty = true;
                }

                return;
            }
            case ConsoleKey.RightArrow:
            {
                var (_, get, set) = IsspRows[_isspRow];
                var value = get(settings);
                if (value < SelfSufficiencySettings.Multipliers.Length - 1)
                {
                    set(settings, value + 1);
                    _productionDirty = true;
                }

                return;
            }
            case ConsoleKey.UpArrow:
            case ConsoleKey.PageUp:
                _isspRow = _isspRow == 0 ? IsspRows.Length - 1 : _isspRow - 1;
                return;
            case ConsoleKey.DownArrow:
            case ConsoleKey.PageDown:
                _isspRow = (_isspRow + 1) % IsspRows.Length;
                return;
        }
    }

    // DesignateTabView -- a persistent list (ListBox<T>) over every WorldType the world's own tech
    // level and class qualify for; Enter runs the same risk-confirm chain GameShell.ConfirmDesignate
    // does before actually mutating anything (WorldDesignation.Redesignate).
    private sealed record WorldTypeChoice(WorldType Type, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly HashSet<WorldType> NeverDesignable =
    [
        WorldType.Outpost, WorldType.BaseStarbase, WorldType.JumpshipBaseStarbase,
        WorldType.StarshipBaseStarbase, WorldType.TransportBaseStarbase, WorldType.RawMaterialMineStarbase,
        WorldType.Terraform,
    ];

    private ListBox<WorldTypeChoice> BuildDesignateList()
    {
        var cls = _world.EffectiveClass;
        var choices = Enum.GetValues<WorldType>()
            .Where(t => !NeverDesignable.Contains(t))
            .Where(t => WorldDesignation.MinTechForType[t] <= _world.TechLevel)
            .Where(t => t != WorldType.Ambrosia || cls is WorldClass.Ambrosia or WorldClass.Paradise)
            .Select(t => new WorldTypeChoice(t, MenuLine(t, cls)))
            .ToList();
        return new ListBox<WorldTypeChoice>(choices, c => c.Label);
    }

    private static string MenuLine(WorldType type, WorldClass cls)
    {
        var name = WorldDesignation.TypeName(type);
        var capitalized = char.ToUpperInvariant(name[0]) + name[1..];
        var industry = type switch
        {
            WorldType.University => "(research)",
            WorldType.RawMaterialMine or WorldType.RawMaterialMineStarbase => "raw material mining",
            WorldType.Capital => "administration",
            _ => IndustryConstants.Name(WorldDesignation.PrincipalIndustry[type]),
        };
        var suitability = AnnualTickHandler.ClassIndustryAdjustment[(cls, WorldDesignation.PrincipalIndustry[type])];
        return $"{capitalized,-30}{industry,-22}{suitability,4}%";
    }

    private void DrawDesignate(FrameBuffer fb, int cx, int cy, int cw, int ch)
    {
        var header = $"{"World Type",-30}{"Main Industry",-22}{"Suit.",4}";
        DrawClipped(fb, cx, cy, cw, ch, 0, 0, header);

        const int hintLines = 4;
        var listHeight = Math.Max(1, ch - 1 - hintLines);
        _designateList!.Draw(fb, cx, cy + 1, cw, listHeight, ContentFg, ContentBg, SelectedFg, SelectedBg);

        var hint = _designateList.SelectedItem is { } sel ? WorldDesignation.DesignationHint(_world, sel.Type) : string.Empty;
        var wrapped = WrapText(hint, cw);
        for (var i = 0; i < hintLines && i < wrapped.Count; i++)
        {
            DrawClipped(fb, cx, cy, cw, ch, 0, ch - hintLines + i, wrapped[i]);
        }
    }

    private static List<string> WrapText(string text, int width)
    {
        var lines = new List<string>();
        var current = string.Empty;
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = current.Length == 0 ? word : $"{current} {word}";
            if (candidate.Length > width && current.Length > 0)
            {
                lines.Add(current);
                current = word;
            }
            else
            {
                current = candidate;
            }
        }

        if (current.Length > 0)
        {
            lines.Add(current);
        }

        return lines;
    }

    private void HandleDesignateKey(ConsoleKeyInfo key)
    {
        if (_designateList!.HandleKey(key))
        {
            return;
        }

        // Re-selecting the world's own current type is a true no-op (issue #58) -- skipped before
        // ConfirmDesignate's own risk-confirm chain even runs, unlike WorldDesignation.Redesignate
        // itself (WorldOwnership.Liberate relies on that one still applying its side effect).
        if (key.Key == ConsoleKey.Enter && _designateList.SelectedItem is { Type: var newType } selected && newType != _world.Type)
        {
            ConfirmDesignate(selected.Type);
        }
    }

    // GameShell.ConfirmDesignate's own risk-confirm chain (DESIGN.PAS:785-832) -- at most one warning
    // fires, in this exact order; a null warning designates immediately, matching real Pascal's own
    // "no objection" fall-through.
    private void ConfirmDesignate(WorldType newType)
    {
        var world = _world;
        var cls = world.EffectiveClass;
        var myLord = Honorifics.MyLord(_viewer.IsEmpress);
        var displayName = DisplayName(world);

        var warning = newType switch
        {
            WorldType.Capital =>
                $"{myLord}, changing the capital will result in short-term loss of efficiency\nand increased unrest among the people of the empire.",
            _ when world is Starbase { Kind: StarbaseKind.IndustrialComplex } && newType is not
                (WorldType.Base or WorldType.JumpshipBase or WorldType.StarshipBase or WorldType.TransportBase or WorldType.Capital or WorldType.NinjaWorld) =>
                $"But {myLord}, an industrial complex would be wasted on such a trivial designation.",
            WorldType.University when world.TechLevel < _viewer.Capital!.TechLevel =>
                $"But {myLord}, {displayName} is not yet as advanced as the capital.\nAs a university world it wouldn't be of much use.",
            WorldType.Mine or WorldType.RawMaterialMine or WorldType.TrillumMine when cls is WorldClass.GasGiant or WorldClass.Ice or WorldClass.Ocean or WorldClass.Poisonous =>
                $"{myLord}, the environment of {displayName} is not really suited to\nlarge scale mining operations.",
            WorldType.Agricultural when cls is WorldClass.Arid or WorldClass.Artificial or WorldClass.Barren or WorldClass.Desert or WorldClass.Ice or WorldClass.Poisonous or WorldClass.Underground or WorldClass.Volcanic =>
                $"I hope you will reconsider, {myLord}, {displayName} would not be\nan ideal agricultural world.",
            _ => null,
        };

        if (warning is null)
        {
            FinishDesignate(newType);
            return;
        }

        _push(new ConfirmOverlay("Designate", $"{warning}\nAre you sure about this command?", yes =>
        {
            if (yes)
            {
                FinishDesignate(newType);
            }
        }));
    }

    private void FinishDesignate(WorldType newType)
    {
        WorldDesignation.Redesignate(_world, newType, _random);
        _refresh();
        _productionDirty = true;
        _showInfo("Designate",
            $"{DisplayName(_world)} has been designated as {DesignationArticleName(newType)}.\n" +
            $"All industries are being re-distributed.  New efficiency: {_world.Efficiency}%");
    }

    private string DisplayName(ISectorObject obj) => CloseUpOverlay.DisplayName(obj, _viewer);

    private static string DesignationArticleName(WorldType type) => type switch
    {
        WorldType.Agricultural => "an agricultural world",
        WorldType.Ambrosia => "an ambrosia world",
        WorldType.Base => "a base planet",
        WorldType.BaseStarbase => "a specialized base planet",
        WorldType.Capital => "the capital of the empire",
        WorldType.Chemical => "a chemical factory world",
        WorldType.Independent => "an independent world",
        WorldType.JumpshipBase => "a jumpship complex",
        WorldType.JumpshipBaseStarbase => "a specialized jumpship complex",
        WorldType.Mine => "a metal-mining world",
        WorldType.NinjaWorld => "a ninja world",
        WorldType.Outpost => "an outpost",
        WorldType.RawMaterialMine => "a mining world",
        WorldType.RawMaterialMineStarbase => "a specialized mining world",
        WorldType.StarshipBase => "a starship complex",
        WorldType.StarshipBaseStarbase => "a specialized starship complex",
        WorldType.TransportBase => "a warpship complex",
        WorldType.TransportBaseStarbase => "a specialized warpship complex",
        WorldType.University => "a research university world",
        WorldType.Terraform => "a terraforming world",
        WorldType.TrillumMine => "a trillum-mining world",
        _ => type.ToString(),
    };

    // RedirectTabView -- planet-only. F10 hands off to _pickRedirectDestination
    // (GalaxyMapScreen.PickRedirectDestination), the same map-cursor BeginPick mode Deploy Fleet's own
    // destination pick uses -- this overlay dismisses itself first (BeginPick's own doc comment
    // requires an empty stack) and reopens back on this tab once a destination is confirmed.
    private sealed record RedirectRow(string Name, Func<RedirectionSettings, RedirectionMode> Get, Action<RedirectionSettings, RedirectionMode> Set, RedirectionMode[] Cycle);

    private static RedirectRow ShipRow(string name, ShipType type, RedirectionMode[] cycle) => new(
        name,
        s => s.Ships.GetValueOrDefault(type, RedirectionMode.No),
        (s, v) => s.Ships[type] = v,
        cycle);

    private static readonly RedirectionMode[] YesNo = [RedirectionMode.No, RedirectionMode.Yes];
    private static readonly RedirectionMode[] YesNoAsNeeded = [RedirectionMode.No, RedirectionMode.Yes, RedirectionMode.AsNeeded];

    private static readonly RedirectRow[] RedirectRows =
    [
        ShipRow("Fighters:", ShipType.Fighter, YesNo),
        ShipRow("Hunter-killers:", ShipType.HunterKiller, YesNo),
        ShipRow("Jumpships:", ShipType.Jumpship, YesNo),
        ShipRow("Jumptransports:", ShipType.Jumptransport, YesNoAsNeeded),
        ShipRow("Penetrators:", ShipType.Penetrator, YesNo),
        ShipRow("Starships:", ShipType.Starship, YesNo),
        ShipRow("Transports:", ShipType.Transport, YesNoAsNeeded),
        new("Legions:", s => s.IncludeLegions ? RedirectionMode.Yes : RedirectionMode.No,
            (s, v) => s.IncludeLegions = v == RedirectionMode.Yes, YesNo),
        new("Ninja legions:", s => s.IncludeNinjaLegions ? RedirectionMode.Yes : RedirectionMode.No,
            (s, v) => s.IncludeNinjaLegions = v == RedirectionMode.Yes, YesNo),
        new("Join on arrival:", s => s.JoinOnArrival ? RedirectionMode.Yes : RedirectionMode.No,
            (s, v) => s.JoinOnArrival = v == RedirectionMode.Yes, YesNo),
        new("Preserve overflow:", s => s.PreserveOverflowOnJoin ? RedirectionMode.Yes : RedirectionMode.No,
            (s, v) => s.PreserveOverflowOnJoin = v == RedirectionMode.Yes, YesNo),
    ];

    private static string RedirectModeText(RedirectionMode mode) => mode switch
    {
        RedirectionMode.No => "No",
        RedirectionMode.Yes => "Yes",
        RedirectionMode.AsNeeded => "As needed",
        _ => mode.ToString(),
    };

    private void DrawRedirect(FrameBuffer fb, int cx, int cy, int cw, int ch)
    {
        void At(int x, int y, string text) => DrawClipped(fb, cx, cy, cw, ch, x, y, text);
        At(1, 0, "Newly produced ships/legions/ninja are auto-dispatched here every turn -- never");
        At(1, 1, "the planet's existing stockpile.");

        var settings = ((Planet)_world).Redirection;
        var origin = _viewer.Capital?.Location ?? new Coordinate(0, 0);
        At(1, 3, settings.Destination is { } d
            ? $"Destination: ({RelativeCoordinate.Format(d, origin)})"
            : "Destination: not set");

        for (var i = 0; i < RedirectRows.Length; i++)
        {
            var row = RedirectRows[i];
            var text = $"{row.Name,-19}{RedirectModeText(row.Get(settings))}";
            var selected = i == _redirectRow;
            var visible = text.Length > cw - 1 ? text[..(cw - 1)] : text.PadRight(cw - 1);
            fb.DrawText(cx + 1, cy + 5 + i, visible, selected ? SelectedFg : ContentFg, selected ? SelectedBg : ContentBg);
        }

        At(1, ch - 1, "Up/Down: select   Left/Right: change   F10: pick dest.   X: clear dest.");
    }

    private void HandleRedirectKey(ConsoleKeyInfo key)
    {
        var settings = ((Planet)_world).Redirection;
        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
                CycleRedirectRow(settings, -1);
                return;
            case ConsoleKey.RightArrow:
                CycleRedirectRow(settings, 1);
                return;
            case ConsoleKey.UpArrow:
            case ConsoleKey.PageUp:
                _redirectRow = _redirectRow == 0 ? RedirectRows.Length - 1 : _redirectRow - 1;
                return;
            case ConsoleKey.DownArrow:
            case ConsoleKey.PageDown:
                _redirectRow = (_redirectRow + 1) % RedirectRows.Length;
                return;
        }

        if (key.KeyChar is 'x' or 'X')
        {
            settings.Destination = null;
        }
    }

    private void CycleRedirectRow(RedirectionSettings settings, int direction)
    {
        var row = RedirectRows[_redirectRow];
        var cycle = row.Cycle;
        var current = Array.IndexOf(cycle, row.Get(settings));
        if (current < 0)
        {
            current = 0;
        }

        var next = ((current + direction) % cycle.Length + cycle.Length) % cycle.Length;
        row.Set(settings, cycle[next]);
    }

    // ResupplyTabView (issue #85) -- planet-only, shown only when WorldType is one of the seven
    // ResupplySettings.EligibleCargo recognizes. Enabled/MaxAmount are two fixed header rows (cycled
    // with Up/Down like the ISSP/Redirect rows above); below them, three side-by-side panels --
    // Priority (settings.Priority, hand order), Normal ("everything else," never hand-managed), Never
    // (settings.Never) -- mirror AutoResupply.Groups exactly, so what the player sees here is what the
    // dispatch algorithm actually sees. Every owned world always shows up in exactly one panel (moved
    // in/out via Ctrl+Left/Right below), so there's no separate "add a destination" flow to begin with
    // -- replacing the previous F10 map-cursor-pick (issue feedback: picking one world at a time was
    // tedious, and an empty list gave no visual indication which panel had focus at all).
    private void RebuildDestLists(Planet planet)
    {
        var (priority, normal, never) = AutoResupply.Groups(planet, _game);
        _priorityList = new ListBox<Planet>(priority, FormatResupplyRow);
        _normalList = new ListBox<Planet>(normal, FormatResupplyRow);
        _neverList = new ListBox<Planet>(never, FormatResupplyRow);
    }

    // Glyph column reuses GalaxyMapScreen's own DATACNST.PAS-derived table (WorldTypeGlyphs) rather
    // than a second copy; name/coordinate reuses DisplayName, same fallback CloseUpOverlay's own
    // several inline uses already share.
    private string FormatResupplyRow(Planet p)
    {
        var glyph = Screens.GalaxyMapScreen.WorldTypeGlyphs[(int)p.Type];
        var name = DisplayName(p);
        return $"{glyph} {name,-14} {p.Population,6}";
    }

    private ListBox<Planet> ActiveResupplyBox() => _resupplyPanel switch
    {
        ResupplyPanel.Priority => _priorityList!,
        ResupplyPanel.Normal => _normalList!,
        _ => _neverList!,
    };

    private void DrawResupply(FrameBuffer fb, int cx, int cy, int cw, int ch)
    {
        void At(int x, int y, string text) => DrawClipped(fb, cx, cy, cw, ch, x, y, text);
        var planet = (Planet)_world;
        var settings = planet.Resupply;

        void Row(int y, string label, string value, ResupplyFocus focus)
        {
            var text = $"{label,-19}{value}";
            var selected = _resupplyFocus == focus;
            var visible = text.Length > cw - 1 ? text[..(cw - 1)] : text.PadRight(cw - 1);
            fb.DrawText(cx + 1, cy + y, visible, selected ? SelectedFg : ContentFg, selected ? SelectedBg : ContentBg);
        }

        Row(0, "Enabled:", settings.Enabled ? "Yes" : "No", ResupplyFocus.Enabled);
        // One cell per cargo this world type may ship, side by side; Left/Right picks the cell.
        const string MaxLabel = "Max per dispatch:";
        var maxRowFocused = _resupplyFocus == ResupplyFocus.MaxAmount;
        fb.DrawText(cx + 1, cy + 1, MaxLabel.PadRight(cw - 1), ContentFg, ContentBg, maxWidth: cw - 1);
        var cellX = 1 + MaxLabel.Length + 2;
        var eligible = ResupplySettings.EligibleCargo(planet.Type);
        for (var i = 0; i < eligible.Count; i++)
        {
            var cap = settings.MaxFor(eligible[i]);
            var cell = $"{eligible[i]}: {(cap > 0 ? cap.ToString() : "any")}";
            var cellSelected = maxRowFocused && i == _resupplyCargoIndex;
            fb.DrawText(cx + cellX, cy + 1, cell, cellSelected ? SelectedFg : ContentFg, cellSelected ? SelectedBg : ContentBg, maxWidth: Math.Max(0, cw - cellX));
            cellX += cell.Length + 2;
        }

        const int panelTop = 3;
        var listHeight = Math.Max(1, ch - panelTop - 4);
        var colWidth = (cw - 2) / 3;
        var divider1X = colWidth;
        var divider2X = 2 * colWidth + 1;

        // The header itself carries the focus highlight, not just the selected row inside it -- an
        // empty panel has no row to highlight at all, which was the original complaint (no visible
        // indication of which panel had focus). The underline right below it is a second, redundant
        // cue at the user's own request: solid for the focused panel, dashed for the other two.
        void Panel(int col, string header, ListBox<Planet> box, ResupplyPanel panel)
        {
            var x = col * (colWidth + 1);
            var focused = _resupplyFocus == ResupplyFocus.Panels && _resupplyPanel == panel;
            fb.DrawText(cx + x, cy + panelTop, header.PadRight(colWidth), focused ? SelectedFg : ConsoleColor.White, focused ? SelectedBg : ContentBg, maxWidth: colWidth);
            fb.DrawText(cx + x, cy + panelTop + 1, new string(focused ? '─' : '┄', colWidth), ContentFg, ContentBg);
            box.Draw(fb, cx + x, cy + panelTop + 2, colWidth, listHeight, ContentFg, ContentBg, focused ? SelectedFg : ContentFg, focused ? SelectedBg : ContentBg);
        }

        Panel(0, "Priority", _priorityList!, ResupplyPanel.Priority);
        Panel(1, "Normal (auto-ranked)", _normalList!, ResupplyPanel.Normal);
        Panel(2, "Never", _neverList!, ResupplyPanel.Never);

        // Vertical dividers in the gap column between panels, spanning header+underline+every list row.
        for (var row = panelTop; row < panelTop + 2 + listHeight; row++)
        {
            At(divider1X, row, "│");
            At(divider2X, row, "│");
        }

        At(1, ch - 2, "glyph  world (name or coords)   population");
        At(1, ch - 1, "L/R:panel  U/D:select  Ctrl+L/R:move  Ctrl+U/D:reorder  Esc:close");
    }

    private void HandleResupplyKey(ConsoleKeyInfo key)
    {
        var planet = (Planet)_world;
        var settings = planet.Resupply;

        if (_resupplyFocus == ResupplyFocus.Panels)
        {
            if (key.Modifiers.HasFlag(ConsoleModifiers.Control))
            {
                switch (key.Key)
                {
                    case ConsoleKey.LeftArrow:
                        MoveSelectedResupplyWorld(planet, -1);
                        return;
                    case ConsoleKey.RightArrow:
                        MoveSelectedResupplyWorld(planet, 1);
                        return;
                    case ConsoleKey.UpArrow:
                        ReorderPriority(planet, -1);
                        return;
                    case ConsoleKey.DownArrow:
                        ReorderPriority(planet, 1);
                        return;
                }
                return;
            }

            switch (key.Key)
            {
                case ConsoleKey.LeftArrow:
                    if (_resupplyPanel > ResupplyPanel.Priority)
                    {
                        _resupplyPanel--;
                    }
                    return;
                case ConsoleKey.RightArrow:
                    if (_resupplyPanel < ResupplyPanel.Never)
                    {
                        _resupplyPanel++;
                    }
                    return;
                case ConsoleKey.UpArrow:
                    if (ActiveResupplyBox().SelectedIndex > 0)
                    {
                        ActiveResupplyBox().HandleKey(key);
                    }
                    else
                    {
                        _resupplyFocus = ResupplyFocus.MaxAmount;
                    }
                    return;
                case ConsoleKey.DownArrow:
                    ActiveResupplyBox().HandleKey(key);
                    return;
            }
            return;
        }

        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                if (_resupplyFocus == ResupplyFocus.MaxAmount)
                {
                    _resupplyFocus = ResupplyFocus.Enabled;
                }
                return;
            case ConsoleKey.DownArrow:
                _resupplyFocus = _resupplyFocus == ResupplyFocus.Enabled ? ResupplyFocus.MaxAmount : ResupplyFocus.Panels;
                return;
            case ConsoleKey.LeftArrow:
            case ConsoleKey.RightArrow:
                if (_resupplyFocus == ResupplyFocus.Enabled)
                {
                    settings.Enabled = !settings.Enabled;
                }
                else if (_resupplyFocus == ResupplyFocus.MaxAmount)
                {
                    var count = ResupplySettings.EligibleCargo(planet.Type).Count;
                    var step = key.Key == ConsoleKey.LeftArrow ? -1 : 1;
                    _resupplyCargoIndex = Math.Clamp(_resupplyCargoIndex + step, 0, count - 1);
                }
                return;
            case ConsoleKey.Enter when _resupplyFocus == ResupplyFocus.MaxAmount:
                var eligible = ResupplySettings.EligibleCargo(planet.Type);
                var cargo = eligible[Math.Min(_resupplyCargoIndex, eligible.Count - 1)];
                var current = settings.MaxFor(cargo);
                _push(new TextPromptOverlay($"Max {cargo} Per Dispatch", $"{cargo} cap per dispatch (blank/0 = unlimited):",
                    current > 0 ? current.ToString() : string.Empty, text =>
                    {
                        settings.SetMax(cargo, int.TryParse(text, out var value) ? value : 0);
                    }));
                return;
        }
    }

    // Ctrl+Left/Right (issue feedback): the three panels sit left-to-right Priority/Normal/Never, so
    // "move" is always one column over -- Priority has nowhere further left, Never nowhere further
    // right. The moved world leaves the active panel; the cursor stays put (clamped) rather than
    // following it into its new column.
    private void MoveSelectedResupplyWorld(Planet planet, int direction)
    {
        var box = ActiveResupplyBox();
        if (box.SelectedItem is not { } selected)
        {
            return;
        }

        ResupplyPanel? target = (_resupplyPanel, direction) switch
        {
            (ResupplyPanel.Priority, > 0) => ResupplyPanel.Normal,
            (ResupplyPanel.Normal, < 0) => ResupplyPanel.Priority,
            (ResupplyPanel.Normal, > 0) => ResupplyPanel.Never,
            (ResupplyPanel.Never, < 0) => ResupplyPanel.Normal,
            _ => null,
        };
        if (target is not { } destinationPanel)
        {
            return;
        }

        var settings = planet.Resupply;
        settings.Priority.Remove(selected.Location);
        settings.Never.Remove(selected.Location);
        if (destinationPanel == ResupplyPanel.Priority)
        {
            settings.Priority.Add(selected.Location);
        }
        else if (destinationPanel == ResupplyPanel.Never)
        {
            settings.Never.Add(selected.Location);
        }

        var oldIndex = box.SelectedIndex;
        RebuildDestLists(planet);
        ActiveResupplyBox().MoveTo(oldIndex);
    }

    private void ReorderPriority(Planet planet, int direction)
    {
        if (_resupplyPanel != ResupplyPanel.Priority)
        {
            return;
        }

        var list = planet.Resupply.Priority;
        var index = _priorityList!.SelectedIndex;
        var newIndex = index + direction;
        if (list.Count == 0 || newIndex < 0 || newIndex >= list.Count)
        {
            return;
        }

        (list[index], list[newIndex]) = (list[newIndex], list[index]);
        RebuildDestLists(planet);
        _priorityList!.MoveTo(newIndex);
    }
}
