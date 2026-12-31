// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Commands;

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Erpe.Altera.Map.Contracts;
using Erpe.Altera.Map.Models;
using Erpe.Altera.Map.Services;

using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.IO.Converters;

using Serilog;

using Svg;

internal sealed class ConvertCommand : Command
{
    // Correction happens in SVG coordinates, because the defects being corrected are
    // drawing errors: they are uniform in SVG units and vary by roughly a factor of
    // ten with latitude once unprojected. This is the SVG-unit equivalent of the
    // 0.001 degrees used before, and the weld in phase 3 replaces it with the measured
    // tolerance of 0.5 units.
    // Six, not four. Four decimal degrees is about 0.0017 SVG units, some seventeen times
    // coarser than the grid the graph is noded on, so distinct nodes would land on top of
    // each other and leave degenerate rings behind. The file grows; the low and medium
    // outputs are where size is managed.
    private const int OutputDecimals = 6;

    // How close two tracers have to run, in SVG units, before one of them is taken for a
    // copy of the other. Chosen by measurement: of the 131,850 units of tracer on the
    // sample map, 1490.8 lie within 0.01 units of another tracer and those are the
    // duplicates. The answer is the same anywhere between 0.10 and 0.50, and two genuinely
    // distinct borders 0.25 units apart would be a corridor a seventh as wide as the gap
    // between consecutive drawn points.
    private const double DuplicateTolerance = 0.25;

    // How many points to leave an arc that closes on itself, whatever the tolerance says.
    // An island is one closed arc, and simplifying one down to a triangle loses it; this is
    // the floor the ring-based simplifier used before, kept so that the coarse outputs lose
    // no more of the small islands than they did.
    private const int ClosedArcMinimumPoints = 6;

    // How many points to leave an arc that does not close on itself, whatever the tolerance
    // says. Two is its own two nodes and nothing in between, so it is no floor at all: it is
    // what the simplifier already refuses to go below, since an arc's ends are the nodes it
    // meets its neighbours at.
    //
    // That is deliberate, and it reads oddly only until the ring guarantee in SelectRemoved is
    // taken into account. A ring of k arcs at this floor comes out as a k-gon over its nodes,
    // and at k of two that is a line: Gibraltar is one border arc and one coast arc and once
    // vanished whole at 0.01, taking the country out of the file with it. What keeps it now is
    // not a floor but the guarantee, which raises the floors of the arcs of any ring that comes
    // out enclosing nothing and simplifies again.
    //
    // Three was measured first and works, and it was the wrong instrument. It buys a vertex on
    // all 4,433 open arcs to avoid the guarantee raising one on four - Gibraltar's two and
    // Macau's two, which are the only arcs on this map that need it - and costs 19 KB of
    // out-low.json, 0.8%, for nothing the guarantee does not already promise. A blanket floor
    // is a guess about every ring made from no ring in particular; the guarantee asks the rings.
    //
    // So this is where simplification is allowed to start, and the guarantee is what it is not
    // allowed to finish below. ClosedArcMinimumPoints above is a different kind of thing and
    // stays: an island simplified to a triangle still encloses ground, so no guarantee would
    // save it, and 6 is about how much of an island is left rather than whether it is left.
    private const int OpenArcMinimumPoints = 2;

    private const double LowTolerance = 0.1;

    private const double MediumTolerance = 0.01;

    private const double HighTolerance = 0.001;

    // How far two view boxes may be apart and be the same page. They are written to seven decimals
    // by one export and to thirteen by another.
    private const double PageTolerance = 0.001;

    private const double SnapTolerance = 0.02;

    // How far two loose arc ends may be apart and still be taken for the same point, in SVG
    // units. Merging is the riskier of the two welds: it moves both ends, to the middle of
    // the group, and it chains transitively through union-find, so one generous tolerance
    // can gather up a whole group of ends that were never meant to meet. Merging also runs
    // first and consumes the ends it resolves, so the lower this is, the more of the work
    // falls to splitting, which is both commoner and safer.
    //
    // Measured by running the map at 1.0, 0.75, 0.5 and 0.25 with splitting at 3.0, and
    // counting the countries that come out with any geometry at all: 1201, 1205, 1209,
    // 1206. The 39 merges given up between 1.0 and 0.5 were wrong ones - ends that should
    // have attached partway along an arc, merged with another endpoint instead, which is
    // the failure the old comment here predicted at 1.5 and which was already happening at
    // 1.0. Below 0.5 it turns: at 0.25 three pairs that genuinely meet can no longer find
    // each other, and the enclosed land area rises by 2430 units, which is a boundary
    // closing where it should not. So this one is a peak rather than a plateau.
    private const double MergeTolerance = 0.5;

    // How far a loose arc end may reach to find the arc it was drawn to meet partway along,
    // in SVG units. The dominant case by better than ten to one, and the safer operation:
    // the end is threaded into that arc as a node and no existing vertex moves, so a wrong
    // split costs a kink in one arc and nothing else.
    //
    // It can therefore afford to reach much further than MergeTolerance, and the data says
    // exactly how far. Of the eight ends left loose at 1.0, seven have their nearest arc
    // between 1.0 and 2.79 units away and the eighth at 12.48, so anything between 2.8 and
    // 12.4 resolves the same seven and leaves the same one. Confirmed by running it: 3.0
    // and 5.0 produce identical output down to the face count. The remaining one is a
    // drawing error to be fixed in the map rather than reached for.
    private const double SplitTolerance = 3.0;

    private const string UnitaryStatesLayer = "Unitary States";

    private const string FederatedStatesLayer = "Federated States";

    private const string FederalStatesLayer = "Federal States";

    private const string EconomicZonesLayer = "Exclusive Economic Zones";

    private const string LandmassesLayer = "Landmasses";

    // The layers that are always there, whose names a thematic one cannot take.
    private static readonly string[] CountryLayers =
    [
        UnitaryStatesLayer,
        FederatedStatesLayer,
        FederalStatesLayer,
        EconomicZonesLayer,
        LandmassesLayer,
    ];

    private static readonly JsonSerializerOptions JsonSerializerOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters =
                {
                    // DoNotModify, because Orient below has already turned the rings and this
                    // would turn some of them back. Its default is to enforce RFC 7946 itself,
                    // and handed 0 clockwise shells it writes 3 of them - Marmoria, Chukcha and
                    // one of Anian's - so orienting before it is not enough on its own.
                    new GeoJsonConverterFactory(
                        false,
                        GeoJsonConverterFactory.DefaultIdPropertyName,
                        RingOrientationOption.DoNotModify),
                },
        };

    private readonly IAssemblyService assemblyService;

    private readonly ICoastlineService coastlineService;

    private readonly ICorrectionService correctionService;

    private readonly IDiagnosticsService diagnosticsService;

    private readonly IEconomicZoneService economicZoneService;

    private readonly IZoneAssemblyService zoneAssemblyService;

    private readonly IFaceAssignmentService faceAssignmentService;

    private readonly GeometryFactory geometryFactory;

    private readonly IProjectionService projectionService;

    private readonly IRimService rimService;

    private readonly ISimplificationService simplificationService;

    private readonly ISvgApproximationService svgApproximationService;

    private readonly IThematicLayerService thematicLayerService;

    private readonly ITopologyService topologyService;

    private readonly ITracerService tracerService;

    private readonly ITopoJsonService topoJsonService;

    private readonly IVerificationService verificationService;

    public ConvertCommand(
        ISvgApproximationService svgApproximationService,
        IProjectionService projectionService,
        ITracerService tracerService,
        ICoastlineService coastlineService,
        IAssemblyService assemblyService,
        ITopologyService topologyService,
        ICorrectionService correctionService,
        IFaceAssignmentService faceAssignmentService,
        ISimplificationService simplificationService,
        IDiagnosticsService diagnosticsService,
        ITopoJsonService topoJsonService,
        IVerificationService verificationService,
        IRimService rimService,
        IEconomicZoneService economicZoneService,
        IZoneAssemblyService zoneAssemblyService,
        IThematicLayerService thematicLayerService,
        GeometryFactory geometryFactory)
        : base("convert", "Convert an SVG world map to GeoJson.")
    {
        this.svgApproximationService = svgApproximationService;
        this.projectionService = projectionService;
        this.tracerService = tracerService;
        this.coastlineService = coastlineService;
        this.assemblyService = assemblyService;
        this.topologyService = topologyService;
        this.correctionService = correctionService;
        this.faceAssignmentService = faceAssignmentService;
        this.simplificationService = simplificationService;
        this.diagnosticsService = diagnosticsService;
        this.topoJsonService = topoJsonService;
        this.verificationService = verificationService;
        this.rimService = rimService;
        this.economicZoneService = economicZoneService;
        this.zoneAssemblyService = zoneAssemblyService;
        this.thematicLayerService = thematicLayerService;
        this.geometryFactory = geometryFactory;

        Option<FileInfo> inOption = new("--in", "The SVG file to read country shapes from.");
        Option<FileInfo> outOption = new("--out", "The GeoJson file to write.");
        Option<bool> debugOption = new(
            "--debug-svg",
            "Write the coastline, the welded borders, the faces and the dropped faces beside the output as SVG.");

        Option<LayerSource[]> layerOption = new(
            "--layer",
            ParseLayers,
            false,
            "A thematic map to add to the TopoJSON as a layer, as <name>=<SVG file>. Can be given more than once.")
            {
                Arity = ArgumentArity.ZeroOrMore,
            };

        this.AddOption(inOption);
        this.AddOption(outOption);
        this.AddOption(debugOption);
        this.AddOption(layerOption);
        this.SetHandler(this.HandleAsync, inOption, outOption, debugOption, layerOption);
    }

    // Checked before anything is read, since a mistyped path found at the end of the land costs the
    // whole of the land's run.
    private static LayerSource[] ParseLayers(ArgumentResult result)
    {
        List<LayerSource> layers = [];
        foreach (string value in result.Tokens.Select(token => token.Value))
        {
            int index = value.IndexOf('=', StringComparison.Ordinal);
            if ((index <= 0) || (index == (value.Length - 1)))
            {
                result.ErrorMessage = $"'{value}' is not a layer: it takes <name>=<SVG file>.";
                return [];
            }

            LayerSource layer = new LayerSource(value[..index].Trim(), new FileInfo(value[(index + 1)..].Trim()));
            if (!layer.File.Exists)
            {
                result.ErrorMessage = $"There is no file '{layer.File.FullName}' for the layer '{layer.Name}'.";
                return [];
            }

            if (CountryLayers.Contains(layer.Name) || layers.Exists(other => other.Name == layer.Name))
            {
                result.ErrorMessage = $"There is a layer called '{layer.Name}' already.";
                return [];
            }

            layers.Add(layer);
        }

        return [.. layers];
    }

    private static (string Name, CountryType Type)? GetName(SvgElement element, SvgElement[] shapesElements)
    {
        SvgElement? nameElement = element.ParentsAndSelf.TakeWhile(parent => !shapesElements.Contains(parent))
            .FirstOrDefault(parent => !string.IsNullOrEmpty(parent.ID)
                && !parent.ID.StartsWith("_x2A_", StringComparison.Ordinal)
                && !parent.ID.Equals("Islands", StringComparison.Ordinal)
                && !parent.ID.StartsWith("Islands_", StringComparison.Ordinal)
                && !parent.ID.Equals("Mainland", StringComparison.Ordinal)
                && !parent.ID.StartsWith("Mainland_", StringComparison.Ordinal)
                && !parent.ID.StartsWith("_x3C_Path_x3E", StringComparison.Ordinal)
                && !Regex.IsMatch(parent.ID, @"^(path|g)\d+$", RegexOptions.None, TimeSpan.FromSeconds(1.0)));
        if (nameElement == null)
        {
#pragma warning disable CA1303
            Console.WriteLine("No name element found for element with ID '{0}' {1}", element.ID, element.GetXML());
#pragma warning restore CA1303
            return null;
        }

        string? id = nameElement.ID;
        if (nameElement.TryGetAttribute("data-name", out string? dataName))
        {
            id = dataName;
        }

        if (id == null)
        {
            return null;
        }

        string name = Regex.Replace(id, @"[-_]\d+_?$", string.Empty)
            .Replace("_x27_", "'", StringComparison.Ordinal)
            .Replace("_x28_", "(", StringComparison.Ordinal)
            .Replace("_x29_", ")", StringComparison.Ordinal)
            .Replace("_x2A_", "*", StringComparison.Ordinal)
            .Replace("_x2B_", "+", StringComparison.Ordinal)
            .Replace("_", " ", StringComparison.Ordinal);
        int index = name.IndexOf(" (", StringComparison.InvariantCulture);
        if (index > 0)
        {
            name = name[..index];
        }

        index = name.IndexOf(" - ", StringComparison.InvariantCulture);
        if (index > 0)
        {
            name = name[..index];
        }

        if (name == $"USA")
        {
            name = "America+";
        }

        if (name.EndsWith('+'))
        {
            return (name[..^1], CountryType.FederatedState);
        }

        SvgElement? shapesElement = nameElement.ParentsAndSelf.FirstOrDefault(shapesElements.Contains);
        CountryType type = shapesElement?.ID switch
            {
                "Country_Shapes" => CountryType.UnitaryState,
                "Substate_Shapes" => CountryType.FederalState,
                _ => throw new InvalidOperationException($"Unexpected shapes element ID '{shapesElement?.ID}'."),
            };

        return (name, type);
    }

    // Which federation each substate belongs to. The substate layer groups its shapes one group per
    // federation, directly under Substate_Shapes, and names each group in its own way:
    // United_States_Substates for America, Grand_Praire_Confederacy_Substates for Ocarasta,
    // Nuvalut_Substates for Nunangats. So the group says which substates belong together, and the
    // country layer says whose they are: the country whose shapes contain the most of the group's
    // area, asked of one point inside each substate shape. The federation keeps the name and the
    // identity it has in the country layer, and becomes a federation if it was not marked as one -
    // Nunangats, Ocarasta, Belgium and the Caribbean Union are not. Its own shape is not used again.
    private static Dictionary<Country, Country> GetFederations(SvgElement[] shapesElements, Country[] countries)
    {
        SvgElement substateShapes = shapesElements.First(element => element.ID == "Substate_Shapes");
        Dictionary<string, Country> substates = [];
        foreach (Country country in countries.Where(country => country.Type == CountryType.FederalState))
        {
            substates.TryAdd(country.Id, country);
        }

        STRtree<(Polygon Polygon, Country Country)> nations = new STRtree<(Polygon Polygon, Country Country)>();
        foreach (Country country in countries.Where(country => country.Type != CountryType.FederalState))
        {
            foreach (Polygon polygon in country.Shapes.Select(shape => shape.Polygon))
            {
                nations.Insert(polygon.EnvelopeInternal, (polygon, country));
            }
        }

        Dictionary<Country, Country> federationOf = [];
        foreach (SvgElement group in substateShapes.Children)
        {
            Country[] members =
            [
                .. group.Descendants()
                    .Where(element => element.IsDrawnLinework())
                    .Select(element => GetName(element, shapesElements))
                    .Where(name => name is { Type: CountryType.FederalState })
                    .Select(name => name!.Value.Name)
                    .Distinct()
                    .Where(substates.ContainsKey)
                    .Select(name => substates[name]),
            ];
            Dictionary<Country, double> covered = [];
            foreach (Polygon part in members.SelectMany(member => member.Shapes).Select(shape => shape.Polygon))
            {
                Point point = part.InteriorPoint;
                foreach ((Polygon _, Country nation) in nations.Query(point.EnvelopeInternal)
                             .Where(candidate => candidate.Polygon.Contains(point)))
                {
                    covered[nation] = covered.GetValueOrDefault(nation) + part.Area;
                }
            }

            if (covered.Count == 0)
            {
                Log.Warning(
                    "The {Members} substates of {Group} lie in no country's shape and belong to no federation.",
                    members.Length,
                    group.ID);
                continue;
            }

            Country federation = covered.OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key.Id, StringComparer.Ordinal)
                .First()
                .Key;
            double total = members.Sum(member => member.Shapes.Sum(shape => shape.Polygon.Area));
            Log.Information(
                "{Federation} is made of the {Members} substates of {Group}, {Share:0.0%} of their area inside its "
                + "shape{Retyped}.",
                federation.Id,
                members.Length,
                group.ID,
                total > 0.0 ? covered[federation] / total : 0.0,
                federation.Type == CountryType.FederatedState ? string.Empty : ", and becomes a federation");
            federation.Type = CountryType.FederatedState;
            foreach (Country member in members)
            {
                federationOf.TryAdd(member, federation);
            }
        }

        return federationOf;
    }

    // The debug files sit beside the output and carry the same stem, so a run's stages stay
    // together and a second run with another output name does not overwrite them.
    private static FileInfo GetDebugFile(FileInfo outFile, string suffix)
    {
        return new FileInfo(
            outFile.DirectoryName
            + Path.DirectorySeparatorChar
            + Path.GetFileNameWithoutExtension(outFile.Name)
            + suffix
            + ".svg");
    }

    // RFC 7946 asks for counter-clockwise shells and clockwise holes, and in memory every ring is
    // wound the other way: 6480 of 6481 in the national layer, the odd one out being a ring of no
    // area. Not a defect, and not arbitrary either - 5f and 7a sort rings in the source map's
    // coordinates, where y runs down the page, and unprojecting turns y the other way up and every
    // ring with it. So something has to turn them all back on the way out.
    //
    // It used to be the serializer and the serializer got it wrong. It is told DoNotModify above,
    // because handed 0 clockwise shells it still writes 3, and the turning is done here instead
    // where it is a shoelace and a reversal rather than a question of what it makes of an awkward
    // ring.
    //
    // Measured over the national layer: one shell reached the file clockwise before this,
    // Marmoria, 961 points and 32.30 square degrees, and its borders are what made 807 segments
    // look as though two countries walked them the same way round. Both are 0 now, and of the 87
    // same-direction segments left every one is of zero length.
    //
    // A ring of no area is left alone, because there is nothing to turn, and reversing it changes
    // no coordinate. Namaquab's lake was one while the unprojection put degrees on a grid of
    // 0.0001, and Anian's islet beyond the rim was another until it was taken round the rim rather
    // than clamped onto it.
    private static Polygon Orient(Polygon polygon)
    {
        return polygon.Factory.CreatePolygon(
            Orient(polygon.Shell, false),
            [.. polygon.Holes.Select(hole => Orient(hole, true))]);
    }

    private static LinearRing Orient(LinearRing ring, bool isHole)
    {
        int winding = ring.Coordinates.GetWinding();
        if ((winding == 0) || ((winding > 0) != isHole))
        {
            return ring;
        }

        // The same coordinate objects in the other order. Both sides of a border share those
        // objects, which is what 7b set up, and turning a ring must not touch them.
        return ring.Factory.CreateLinearRing([.. ring.Coordinates.Reverse()]);
    }

    // A ring as the file will carry it rather than as it is held. Both writers round to six
    // decimals on the way out, and a ring thin enough loses the last of its area in that
    // rounding, so this is the only version of it worth asking which way round it runs.
    private static Coordinate[] Round(LinearRing ring)
    {
        return
        [
            .. ring.CoordinateSequence.ToCoordinateArray()
                .Select(
                    coordinate => new Coordinate(
                        Math.Round(coordinate.X, OutputDecimals),
                        Math.Round(coordinate.Y, OutputDecimals))),
        ];
    }

    // Beside the GeoJson and named after it, with the extension consumers expect.
    private static FileInfo GetTopoJsonFile(FileInfo outFile, string suffix)
    {
        return new FileInfo(
            outFile.DirectoryName
            + Path.DirectorySeparatorChar
            + Path.GetFileNameWithoutExtension(outFile.Name)
            + suffix
            + ".topojson");
    }

    private static FileInfo GetOutFile(FileInfo outFile, string suffix = "-no-substates")
    {
        return new FileInfo(
            outFile.DirectoryName
            + Path.DirectorySeparatorChar
            + Path.GetFileNameWithoutExtension(outFile.Name)
            + suffix
            + outFile.Extension);
    }

    // The document's own view box, used verbatim so that a debug file lands on exactly the
    // coordinates the source map uses and keeps the whitespace around the rim.
    private static Envelope GetView(SvgDocument document)
    {
        SvgViewBox viewBox = document.ViewBox;

        return new Envelope(
            viewBox.MinX,
            viewBox.MinX + viewBox.Width,
            viewBox.MinY,
            viewBox.MinY + viewBox.Height);
    }

    private static async Task WriteGeoJsonAsync(IEnumerable<Country> countries, FileInfo outFile)
    {
        FeatureCollection featureCollection = new FeatureCollection();
        featureCollection.Clear();
        foreach (Country country in countries)
        {
            Feature feature = new Feature
                {
                    Attributes = new AttributesTable(),
                    Geometry = new MultiPolygon(
                        [.. country.Shapes.Select(shape => Orient(shape.Polygon))]),
                };

            // Rounded as a copy. The filter sets the ordinates of the coordinates it is handed, and
            // those are the very objects the shapes hold, so rounding the shapes themselves would
            // round every later pass's input as well - and not the arcs', which simplification
            // decides by. Once the full detail was written, no coordinate a coarse pass meant to
            // drop matched one in a ring any more: the 0.001 and 0.01 files came out unsimplified,
            // larger than the full one, with 815,040 segments that were not shared. Unprojecting
            // onto a grid of 0.0001 degrees hid it, since six decimals of such a number is the same
            // number.
            feature.Geometry = feature.Geometry.Copy();
            feature.Geometry.Apply(new RoundCoordinateSequenceFilter());

            feature.Attributes.Add("id", country.Id);
            featureCollection.Add(feature);
        }

        await File.WriteAllTextAsync(
                outFile.FullName,
                JsonSerializer.Serialize(featureCollection, JsonSerializerOptions))
            .ConfigureAwait(false);
    }

    private static void AddZoneArc(ArcGraph zones, ArcKind kind, List<Coordinate> line)
    {
        if (line.Count >= 2)
        {
            zones.AddArc(kind, zones.CoordinateSequenceFactory.Create([.. line]));
        }
    }

    // The points a cut put into the shore, put into every shape that runs along it: the countries, the
    // substates, the landmasses and the zones were made while the shore was whole. In longitude and
    // latitude, since that is where all of them have the same numbers for it, and for either side
    // of the rim, since a shape taken round it has the same shore 360 degrees away.
    //
    // Nothing else about a shape changes. With the points taken out again the country files are the
    // ones a run without thematic maps writes.
    private static void Insert(
        IEnumerable<Country> countries,
        Dictionary<Arc, Coordinate[]> arcs,
        Dictionary<(double X, double Y, double NextX, double NextY), Coordinate[]> inserted)
    {
        if (inserted.Count == 0)
        {
            return;
        }

        foreach (Shape shape in countries.SelectMany(country => country.Shapes))
        {
            shape.Polygon = shape.Polygon.Factory.CreatePolygon(
                Insert(shape.Polygon.Shell, shape.Rings[0], arcs, inserted),
                [.. shape.Polygon.Holes.Select((hole, i) => Insert(hole, shape.Rings[i + 1], arcs, inserted))]);
        }
    }

    // Only the points the ring's own arcs have. The two edges of the map are one meridian and have
    // the same latitudes, so a cut in the one is found by its numbers in the other as well: it put
    // 11 points into Chukcha and Mammoth Island where the rim they meet had not been cut.
    private static LinearRing Insert(
        LinearRing ring,
        DirectedArc[] boundary,
        Dictionary<Arc, Coordinate[]> arcs,
        Dictionary<(double X, double Y, double NextX, double NextY), Coordinate[]> inserted)
    {
        Coordinate[] coordinates = ring.CoordinateSequence.ToCoordinateArray();
        HashSet<(double X, double Y)>? own = null;
        List<Coordinate> result = [coordinates[0]];
        for (int i = 1; i < coordinates.Length; ++i)
        {
            Coordinate start = coordinates[i - 1];
            Coordinate end = coordinates[i];
            if (inserted.TryGetValue((start.X, start.Y, end.X, end.Y), out Coordinate[]? between))
            {
                own ??= [.. boundary.SelectMany(directed => arcs[directed.Arc]).Select(point => (point.X, point.Y))];
                result.AddRange(
                    between.Where(coordinate => own.Contains((coordinate.X, coordinate.Y)))
                        .Select(coordinate => coordinate.Copy()));
            }

            result.Add(end);
        }

        return result.Count == coordinates.Length ? ring : ring.Factory.CreateLinearRing([.. result]);
    }

    private static int CountRings(IEnumerable<Country> countries)
    {
        return countries.SelectMany(country => country.Shapes)
            .Sum(shape => 1 + shape.Polygon.NumInteriorRings);
    }

    // Every stretch of boundary that is allowed to have only one side to it: the sea coast
    // and the lake shores, and the boundary of each face 7a had to leave out, since the
    // hole a dropped face leaves is bounded from the outside only. The rim as well, which
    // has its two sides 360 degrees apart once what lies beyond it is wrapped, so that each
    // copy of it is walked once - and walked once too where the far side was left out.
    private static Coordinate[][] GetOneSided(
        Dictionary<Arc, Coordinate[]> arcs,
        HashSet<(double X, double Y)>? removed,
        IEnumerable<Face> dropped)
    {
        HashSet<Arc> oneSided =
        [
            .. arcs.Keys.Where(arc => arc.Kind is ArcKind.Coast or ArcKind.Lake or ArcKind.Rim),
            .. dropped.SelectMany(face => face.Holes.Prepend(face.Shell))
                .SelectMany(ring => ring)
                .Select(directed => directed.Arc),
        ];

        return GetLines(arcs, oneSided, removed);
    }

    // Every stretch of boundary that may have only one side where the land and the zones are
    // checked together: the zones' outer limit, beyond which are the high seas; the rim, over land
    // or over water; the edge of each face left out; and the shores no zone lies beside.
    private static Coordinate[][] GetOneSidedAtSea(
        Dictionary<Arc, Coordinate[]> arcs,
        HashSet<(double X, double Y)>? removed,
        IEnumerable<Face> dropped,
        IEnumerable<Arc> unbordered)
    {
        HashSet<Arc> oneSided =
        [
            .. arcs.Keys.Where(arc => arc.Kind is ArcKind.Limit or ArcKind.Rim),
            .. unbordered,
            .. dropped.SelectMany(face => face.Holes.Prepend(face.Shell))
                .SelectMany(ring => ring)
                .Select(directed => directed.Arc),
        ];

        return GetLines(arcs, oneSided, removed);
    }

    private static Coordinate[][] GetLines(
        Dictionary<Arc, Coordinate[]> arcs,
        IEnumerable<Arc> oneSided,
        HashSet<(double X, double Y)>? removed)
    {
        return
        [
            .. oneSided.Where(arcs.ContainsKey)
                .Select(arc => removed == null
                    ? arcs[arc]
                    : arcs[arc].Where(coordinate => !removed.Contains((coordinate.X, coordinate.Y))).ToArray()),
        ];
    }

    // The national layer split by what a country is, the substates beside it, the zones and the land
    // as a whole. The unitary states and the federations together are the national layer, so the two
    // together are still a partition of the land, as the federal states are on their own and the
    // landmasses are; and the unitary states and the federal states together are the combined output,
    // a fourth. Each landmass is a geometry of its own, named by its shape, rather than the land one
    // MultiPolygon: a landmass is the thing a reader of this layer asks about. The thematic layers
    // come last, each a partition of the land of its own.
    private static (string Name, IReadOnlyList<Country> Countries)[] GetTopoJsonLayers(
        IEnumerable<Country> national,
        IReadOnlyList<Country> substates,
        IReadOnlyList<Country> economicZones,
        IEnumerable<Country> landmasses,
        IEnumerable<(string Name, Country[] Regions)> thematic)
    {
        return
        [
            (UnitaryStatesLayer, [.. national.Where(country => country.Type == CountryType.UnitaryState)]),
            (FederatedStatesLayer, [.. national.Where(country => country.Type == CountryType.FederatedState)]),
            (FederalStatesLayer, substates),
            (EconomicZonesLayer, economicZones),
            (LandmassesLayer,
                [
                    .. landmasses.SelectMany(country => country.Shapes)
                        .Select(shape => new Country(shape.Id, CountryType.UnitaryState, [shape])),
                ]),
            .. thematic.Select(layer => (layer.Name, (IReadOnlyList<Country>)layer.Regions)),
        ];
    }

    // The coasts and lake shores of the land that no zone lies beside, each counted once and named
    // by the country whose land it bounds. Every shore was given a zone, so these are where there is
    // no water beside the land to put one in. On this map that is 10 arcs of 97 segments: 93 of
    // Antarctica's coast along the edge of the map at the pole, and two coast arcs of 2 segments
    // with land on both sides, at Mukini and Burar and at Maranhao and Piaui, which GetShores takes
    // for no shore at all. Named rather than taken on trust, since a shore a zone should have
    // bordered and did not comes out here too: with holes placed by their first vertex, as they
    // were, the three islets the zones covered were listed beside these.
    private static HashSet<Arc> GetShoresWithoutZone(
        IEnumerable<Country> land,
        IEnumerable<Country> zones,
        Dictionary<Arc, Coordinate[]> arcs)
    {
        HashSet<Arc> bordered =
        [
            .. zones.SelectMany(country => country.Shapes)
                .SelectMany(shape => shape.Rings)
                .SelectMany(ring => ring)
                .Select(directed => directed.Arc),
        ];
        Dictionary<Arc, string> unbordered = [];
        foreach (Country country in land)
        {
            foreach (Arc arc in country.Shapes.SelectMany(shape => shape.Rings)
                         .SelectMany(ring => ring)
                         .Select(directed => directed.Arc)
                         .Where(arc => (arc.Kind is ArcKind.Coast or ArcKind.Lake) && !bordered.Contains(arc)))
            {
                unbordered.TryAdd(arc, country.Id);
            }
        }

        if (unbordered.Count > 0)
        {
            Log.Information(
                "{Arcs} coast and lake shore arcs of {Segments} segments have no zone beside them: {Which}.",
                unbordered.Count,
                unbordered.Keys.Sum(arc => arcs.TryGetValue(arc, out Coordinate[]? line) ? line.Length - 1 : 0),
                string.Join(
                    ", ",
                    unbordered.GroupBy(pair => pair.Value)
                        .Select(
                            group => string.Create(
                                CultureInfo.InvariantCulture,
                                $"{group.Sum(pair => arcs.TryGetValue(pair.Key, out Coordinate[]? line) ? line.Length - 1 : 0)} of {group.Key}'s from {GetStart(arcs, group.First().Key)}"))));
        }

        return [.. unbordered.Keys];
    }

    // Where an arc starts, in the coordinates it is written in.
    private static string GetStart(Dictionary<Arc, Coordinate[]> arcs, Arc arc)
    {
        return arcs.TryGetValue(arc, out Coordinate[]? line) && (line.Length > 0)
            ? string.Create(CultureInfo.InvariantCulture, $"{line[0].X:F4}, {line[0].Y:F4}")
            : "nowhere written";
    }

    // The rings a tolerance could cost their ground, each with the arcs whose floors are the only
    // way to keep it. Taken once for the whole run rather than once per tolerance, since it
    // depends on the geometry and not on the tolerance; per tolerance it cost 20 seconds of a
    // 120 second run and this way it costs nothing measurable.
    //
    // Only the rings that enclose something to begin with. A ring that encloses nothing before a
    // vertex is touched cannot be saved by any floor, so there is no point asking. Namaquab's lake
    // of 1.3e-7 square units was one while the unprojection put degrees on a grid of 0.0001.
    private static (LinearRing Ring, DirectedArc[] Arcs)[] GetProtectable(IEnumerable<Country> countries)
    {
        return
        [
            .. countries.SelectMany(country => country.Shapes)
                .SelectMany(
                    shape => shape.Polygon.Holes.Prepend<LinearRing>(shape.Polygon.Shell)
                        .Select((ring, index) => (Ring: ring, Index: index))
                        .Where(pair => shape.Rings.Count > pair.Index)
                        .Select(pair => (pair.Ring, Arcs: shape.Rings[pair.Index])))
                .Where(pair => Round(pair.Ring).GetWinding() != 0),
        ];
    }

    // The coordinates simplification takes out, decided arc by arc and collected into one
    // set. Dropping by coordinate rather than by position is what carries the decision to
    // both sides of a border: each side holds the same coordinates, so each side loses the
    // same ones.
    //
    // All the arcs in one call, because the rule that settles a shared coordinate needs to see
    // every arc that carries it, and because the floors it starts from are raised until no ring
    // comes out enclosing nothing. Both of those belong to the simplifier; what belongs here is
    // only what counts as a ring still being one, which is Survives below. There used to be a
    // second pass here putting the node coordinates back afterwards, and the shared-coordinate
    // rule covers them: no arc offers up its own ends, so some carrier always declines them.
    //
    // A shore the thematic maps have cut is given whole as well as in its pieces, so that a
    // coordinate goes only where both let it go: the countries keep what they keep without those maps,
    // since a cut lies on the line it was put into and is the first thing to go from it - all but 50
    // of 55,488 points at 0.1, which a floor raised on the whole arc had kept.
    // In pieces alone, each down to as little as its own floor, an islet of Hassia's cut three times
    // went from 0.0047 square degrees at 0.01 to 1e-8.
    //
    // On this map it raises 4 arcs at 0.01 and none at 0.001, in one round: Gibraltar's border
    // and coast and Macau's, which are the two rings that come out as a line otherwise.
    private HashSet<(double X, double Y)> SelectRemoved(
        Dictionary<Arc, Coordinate[]> arcs,
        (LinearRing Ring, DirectedArc[] Arcs)[] rings,
        ArcSplits splits,
        double tolerance)
    {
        Arc[] ordered = [.. arcs.Keys];
        Dictionary<Arc, int> indexes = ordered.Select((arc, index) => (arc, index))
            .ToDictionary(pair => pair.arc, pair => pair.index);
        (IReadOnlySet<(double X, double Y)> removed, int raised, int rounds) =
            this.simplificationService.SelectRemoved(
                [
                    .. ordered.Select(
                        arc => (arcs[arc], arc.IsClosed ? ClosedArcMinimumPoints : OpenArcMinimumPoints)),
                    .. splits.Pieces.Select(
                        pair => (pair.Value.SelectMany((part, i) => arcs[part].Skip(i > 0 ? 1 : 0)).ToArray(),
                            pair.Key.IsClosed ? ClosedArcMinimumPoints : OpenArcMinimumPoints)),
                ],
                [.. rings.Select(pair => pair.Arcs.Select(directed => indexes[directed.Arc]).Distinct().ToArray())],
                (ring, dropped) => this.Survives(rings[ring].Ring, dropped),
                tolerance);
        if (rounds > 0)
        {
            Log.Information(
                "Raised the floor on {Raised} arcs over {Rounds} rounds to keep every ring that enclosed "
                + "ground still enclosing it.",
                raised,
                rounds);
        }

        return [.. removed];
    }

    // Whether a ring is still a ring once those coordinates are gone, asked with the two tests
    // that actually drop one in Filter below, so that the floors cannot come to protect
    // something different from what is at risk.
    //
    // And still turning the way it did. A ring simplified inside out encloses something, but the
    // other way round: the writers then turn it over as they would any ring, and what comes out is a
    // hole whose arcs run against the land they bound. Two lakes did that at 0.1, each three lake
    // shore arcs between three countries, at Skoltland and Auckland and at Muskigumee and Michigan.
    // No country's ring showed it, since each walks a border as well and stays the right way round.
    // The landmass's hole is the lake shore alone, and that showed it.
    //
    // Asked of the ring as it is held as well as of the ring as it will be written, since the writers
    // turn it by the first and a reader sees the second. Rounding turns a ring over where it is thin
    // enough: 0.03 degrees long and 1e-8 square degrees did.
    private bool Survives(LinearRing ring, IReadOnlySet<(double X, double Y)> removed)
    {
        LinearRing? kept = this.Filter(ring, removed);

        return (kept != null)
            && (kept.Coordinates.GetWinding() == ring.Coordinates.GetWinding())
            && (Round(kept).GetWinding() == Round(ring).GetWinding());
    }

    // The countries with those coordinates taken out of them, and with whatever that leaves
    // unwritable left out as well. Two things can stop a ring being writable and both are
    // decided here, in one place, so that the GeoJson, the topology and the sharing check are
    // handed the same rings and cannot disagree about which exist.
    private Country[] Filter(IEnumerable<Country> countries, HashSet<(double X, double Y)> removed, string layer)
    {
        List<string> degenerate = [];
        List<string> lost = [];
        List<Country> filtered = [];
        foreach (Country country in countries)
        {
            List<Shape> shapes = [];
            foreach (Shape shape in country.Shapes)
            {
                Shape? kept = this.Filter(shape, removed, degenerate);
                if (kept != null)
                {
                    shapes.Add(kept);
                }
            }

            if (shapes.Count == 0)
            {
                lost.Add(country.Id);
                continue;
            }

            filtered.Add(new Country(country.Id, country.Type, shapes));
        }

        if (degenerate.Count > 0)
        {
            Log.Information(
                "Left {Rings} of {Layer}'s rings out because they enclose nothing in the coordinates they are "
                + "written in: {Which}.",
                degenerate.Count,
                layer,
                string.Join(", ", degenerate));
        }

        if (lost.Count > 0)
        {
            Log.Information(
                "{Countries} of {Layer}'s countries have no ring left to stand for them and are left out of it "
                + "rather than written with an empty geometry: {Which}.",
                lost.Count,
                layer,
                string.Join(", ", lost));
        }

        return [.. filtered];
    }

    // The shell and then the holes, each carrying the arcs it is made of beside it, because
    // Shape.Rings matches Polygon's rings one for one and that pairing is what lets the topology
    // write the same rings as the GeoJson. A ring dropped from one of them has to go from the
    // other, and a shape whose shell goes takes its holes with it.
    private Shape? Filter(Shape shape, HashSet<(double X, double Y)> removed, List<string> degenerate)
    {
        LinearRing[] rings = [shape.Polygon.Shell, .. shape.Polygon.Holes];
        List<LinearRing> kept = [];
        List<DirectedArc[]> arcs = [];
        for (int index = 0; index < rings.Length; ++index)
        {
            LinearRing? ring = this.Filter(rings[index], removed);

            // A ring with no inside is not a ring. A consumer asked to fill it has nothing to
            // fill, it runs its own line twice over, and which way round it goes says nothing.
            // Simplification thinning a shell down to a single there and back leaves one. A lake
            // of 1.3e-7 square units at Namaquab was a line while the unprojection put degrees on
            // a grid of 0.0001, and an islet drawn beyond the rim was another while every
            // longitude past 180 was clamped onto the antimeridian; neither is any more.
            if ((ring != null) && (Round(ring).GetWinding() == 0))
            {
                string role = index == 0
                    ? "shell"
                    : string.Create(CultureInfo.InvariantCulture, $"hole {index}");
                degenerate.Add($"{shape.Id}'s {role}");
                ring = null;
            }

            if (ring == null)
            {
                if (index == 0)
                {
                    return null;
                }

                continue;
            }

            kept.Add(ring);
            if (shape.Rings.Count > index)
            {
                arcs.Add(shape.Rings[index]);
            }
        }

        return new Shape(shape.Id, this.geometryFactory.CreatePolygon(kept[0], [.. kept.Skip(1)]), arcs);
    }

    // A ring that comes out of this with too little left to close is left out rather than
    // kept unsimplified: keeping it would be the one thing that breaks sharing, since its
    // neighbour would have dropped those coordinates and it would not.
    private LinearRing? Filter(LinearRing ring, IReadOnlySet<(double X, double Y)> removed)
    {
        Coordinate[] coordinates = ring.CoordinateSequence.ToCoordinateArray();
        List<Coordinate> kept = new List<Coordinate>();
        for (int i = 0; i < (coordinates.Length - 1); ++i)
        {
            if (!removed.Contains((coordinates[i].X, coordinates[i].Y)))
            {
                kept.Add(coordinates[i]);
            }
        }

        if (kept.Count < 3)
        {
            return null;
        }

        kept.Add(kept[0]);

        return this.geometryFactory.CreateLinearRing(kept.ToArray());
    }

    // Unprojects every shape in place, turning SVG coordinates into longitude and
    // latitude. Memoizing on the SVG coordinate is what makes borders match: two
    // shapes that share a vertex in SVG space are guaranteed the same output value,
    // because Unproject is only ever evaluated once per distinct input.
    //
    // A shape wrapped round the rim takes the offset of the arcs it is made of, which IRimService
    // has made the same for all of them, and adds it after the memo rather than in it. The memo
    // stays one longitude per coordinate, and the offset is the same addition on the same value
    // wherever that coordinate is written, in the shape or in the arc.
    private void Unproject(
        IEnumerable<Country> countries,
        Envelope sourceEnvelope,
        Dictionary<Coordinate, Coordinate> unprojected,
        IReadOnlyDictionary<Arc, double> offsets)
    {
        foreach (Shape shape in countries.SelectMany(country => country.Shapes))
        {
            double offset = shape.Rings.Count == 0 ? 0.0 : offsets.GetValueOrDefault(shape.Rings[0][0].Arc);
            shape.Polygon = this.geometryFactory.CreatePolygon(
                this.Unproject(shape.Polygon.Shell, sourceEnvelope, unprojected, offset),
                shape.Polygon.Holes.Select(hole => this.Unproject(hole, sourceEnvelope, unprojected, offset))
                    .ToArray());
        }
    }

    private LinearRing Unproject(
        LinearRing linearRing,
        Envelope sourceEnvelope,
        IDictionary<Coordinate, Coordinate> unprojected,
        double offset)
    {
        return this.geometryFactory.CreateLinearRing(
            linearRing.CoordinateSequence.ToCoordinateArray()
                .Select(coordinate => this.Unproject(coordinate, sourceEnvelope, unprojected, offset))
                .ToArray());
    }

    private Coordinate Unproject(
        Coordinate coordinate,
        Envelope sourceEnvelope,
        IDictionary<Coordinate, Coordinate> unprojected,
        double offset)
    {
        if (!unprojected.TryGetValue(coordinate, out Coordinate? result))
        {
            result = this.projectionService.Unproject(this.projectionService.Rescale(coordinate, sourceEnvelope));
            unprojected.Add(coordinate, result);
        }

        return offset.Equals(0.0) ? result.Copy() : new Coordinate(result.X + offset, result.Y);
    }

    // The rim goes into the memo first and at exactly 180 degrees, east or west, whatever Newton's
    // method makes of it. Its nodes are where the coast and the borders cross it, and those are
    // put on the noding grid in the source map's units, so they come back a hair either side of
    // the meridian. A coast ending at 180.0001 inside the rim would be past it, and once wrapped
    // the far side would meet it at -179.9999 instead of where it is. Exactly 180 is where both
    // sides meet, and offset by 360 it is exactly -180.
    private void UnprojectRim(
        ArcGraph arcGraph,
        Envelope sourceEnvelope,
        Dictionary<Coordinate, Coordinate> unprojected)
    {
        foreach (Coordinate coordinate in arcGraph.Arcs.Where(arc => arc.Kind == ArcKind.Rim)
                     .SelectMany(arc => arc.GetFullCoordinates()))
        {
            if (!unprojected.ContainsKey(coordinate))
            {
                Coordinate result = this.projectionService.Unproject(
                    this.projectionService.Rescale(coordinate, sourceEnvelope));
                unprojected.Add(coordinate, new Coordinate(result.X < 0.0 ? -180.0 : 180.0, result.Y));
            }
        }
    }

    // The points put into the shore by the segment they were put into, both ways along it, in
    // longitude and latitude and for either side of the rim.
    private Dictionary<(double X, double Y, double NextX, double NextY), Coordinate[]> GetInserted(
        ArcSplits splits,
        Envelope sourceEnvelope,
        Dictionary<Coordinate, Coordinate> unprojected)
    {
        Dictionary<(double X, double Y, double NextX, double NextY), Coordinate[]> inserted = [];
        foreach ((Coordinate start, Coordinate end, IReadOnlyList<Coordinate> between) in splits.Inserted)
        {
            foreach (double offset in new[] { 0.0, -360.0, 360.0 })
            {
                Coordinate[] line =
                [
                    .. between.Prepend(start)
                        .Append(end)
                        .Select(coordinate => this.Unproject(coordinate, sourceEnvelope, unprojected, offset)),
                ];
                inserted[(line[0].X, line[0].Y, line[^1].X, line[^1].Y)] = line[1..^1];
                inserted[(line[^1].X, line[^1].Y, line[0].X, line[0].Y)] = [.. line[1..^1].Reverse()];
            }
        }

        return inserted;
    }

    // The thematic maps, which have to be drawn on the country map's own page: nothing in them says
    // where on it the land lies but where it is drawn.
    private ThematicDrawing[] ReadLayers(IEnumerable<LayerSource> layers, Envelope view)
    {
        List<ThematicDrawing> drawings = [];
        foreach (LayerSource layer in layers)
        {
            SvgDocument document = SvgDocument.Open<SvgDocument>(layer.File.FullName);
            Envelope page = GetView(document);
            if ((Math.Abs(page.MinX - view.MinX) > PageTolerance)
                || (Math.Abs(page.MinY - view.MinY) > PageTolerance)
                || (Math.Abs(page.MaxX - view.MaxX) > PageTolerance)
                || (Math.Abs(page.MaxY - view.MaxY) > PageTolerance))
            {
                throw new InvalidOperationException(
                    $"The map of {layer.Name} is drawn on a page of {page} and the country map on one of {view}.");
            }

            drawings.Add(this.thematicLayerService.Read(layer.Name, document));
        }

        return [.. drawings];
    }

    // Every coast and lake shore arc with the country whose land lies behind it, in longitude and
    // latitude: the unitary state or the substate, asked of the faces before they are handed to
    // the federations. An arc on the edge of a face 5i left out has no face behind it any more and
    // is no shore of anybody's; an arc of a face taken round the rim is unprojected with the
    // face's offset, so that a zone is measured from where the land is and not from where it was
    // drawn.
    //
    // An arc with land on both sides is no shore, whatever its kind: two coast arcs on this map, 0.8
    // units between them, have a country's face on either side, and taken for shores they claimed
    // a land face for the sea.
    private IEnumerable<Shore> GetShores(ArcGraph arcGraph, Envelope sourceEnvelope)
    {
        Dictionary<Arc, (Face Face, bool IsReversed)> behind = [];
        HashSet<Arc> inland = [];
        foreach (Face face in arcGraph.Faces.Where(face => face.Owner != null))
        {
            foreach (DirectedArc directed in face.Holes.Prepend(face.Shell)
                         .SelectMany(ring => ring)
                         .Where(directed => directed.Arc.Kind is ArcKind.Coast or ArcKind.Lake))
            {
                if (!behind.TryAdd(directed.Arc, (face, directed.IsReversed)))
                {
                    inland.Add(directed.Arc);
                }
            }
        }

        return behind.Where(pair => !inland.Contains(pair.Key)).Select(
            pair => new Shore(
                pair.Value.Face.Owner!,
                pair.Key,
                [
                    .. pair.Key.GetFullCoordinates()
                        .Select(
                            coordinate => this.projectionService.Unproject(
                                this.projectionService.Rescale(coordinate, sourceEnvelope)))
                        .Select(
                            coordinate => new Coordinate(coordinate.X + pair.Value.Face.LongitudeOffset, coordinate.Y)),
                ],
                pair.Value.Face.LongitudeOffset,
                pair.Value.IsReversed));
    }

    // The zone boundaries back in the source map's coordinates, for the debug file and nothing
    // else. A line is cut where it crosses the antimeridian, so that it is not drawn the width of
    // the map back again.
    private IEnumerable<Arc> GetZoneArcs(IEnumerable<ZoneBoundary> boundaries, Envelope sourceEnvelope)
    {
        ArcGraph zones = new ArcGraph(this.geometryFactory.CoordinateSequenceFactory);
        foreach (ZoneBoundary boundary in boundaries)
        {
            List<Coordinate> line = [];
            for (int index = 0; index < boundary.Coordinates.Count; ++index)
            {
                Coordinate coordinate = boundary.Coordinates[index];
                if ((index > 0) && (Math.Abs(coordinate.X - boundary.Coordinates[index - 1].X) > 180.0))
                {
                    AddZoneArc(zones, boundary.Kind, line);
                    line = [];
                }

                line.Add(
                    this.projectionService.Unscale(this.projectionService.Project(coordinate), sourceEnvelope));
            }

            AddZoneArc(zones, boundary.Kind, line);
        }

        return zones.Arcs;
    }

    // Every drawn element of the rim, not only the paths: the two long curves are paths but the
    // top and bottom edges are lines, and a frame missing its top and bottom is worse than none.
    private CoordinateSequence[] GetRim(SvgDocument document)
    {
        return
        [
            .. document.Descendants()
                .First(element => element.ID == "Rim")
                .Descendants()
                .Where(element => element.IsDrawnLinework())
                .SelectMany(element => this.svgApproximationService.Approximate(element)),
        ];
    }

    private Envelope GetEnvelope(SvgDocument document)
    {
        List<Coordinate> rimPoints = document.Descendants()
            .First(element => element.ID == "Rim")
            .Descendants()
            .OfType<SvgPath>()
            .SelectMany(path => this.svgApproximationService.GetCoordinates(path))
            .ToList();
        return new Envelope(
            rimPoints.Min(point => point.X),
            rimPoints.Max(point => point.X),
            rimPoints.Min(point => point.Y),
            rimPoints.Max(point => point.Y));
    }

    private async Task HandleAsync(FileInfo inFile, FileInfo outFile, bool debugSvg, LayerSource[] layers)
    {
        SvgDocument document = SvgDocument.Open<SvgDocument>(inFile.FullName);
        Envelope sourceEnvelope = this.GetEnvelope(document);
        ThematicDrawing[] drawings = this.ReadLayers(layers, GetView(document));

        // The graph every later phase works on. The tracers go in here, the coast and the lake
        // shores join them in 3, and the faces traced from the lot of them in 5 are what the
        // output is assembled from - the drawn shapes only say which country each face is.
        ArcGraph arcGraph = new ArcGraph(this.geometryFactory.CoordinateSequenceFactory);
        this.tracerService.AddArcs(document, arcGraph);
        Log.Information(
            "Read {ArcCount} tracer arcs ({BorderCount} border, {SubstateCount} substate) on {NodeCount} nodes.",
            arcGraph.Arcs.Count,
            arcGraph.Arcs.Count(arc => arc.Kind == ArcKind.Border),
            arcGraph.Arcs.Count(arc => arc.Kind == ArcKind.Substate),
            arcGraph.Nodes.Count);

        // Before the coast is added and before welding: the duplicates are a defect of the
        // drawn tracer layers, which is also the only place they can arise, since the coast
        // comes out of a union and cannot repeat itself. Doing it first means the loose ends
        // left by the cut are resolved by the welding that follows rather than by a second
        // mechanism of its own.
        this.correctionService.Collapse(arcGraph, DuplicateTolerance);

        SvgElement[] shapesElements = document.Descendants()
            .Where(element => element.ID is "Country_Shapes" or "Substate_Shapes")
            .ToArray();

        (string Name, CountryType Type, CoordinateSequence[] CoordinateSequences)[] groupings = (await Task.WhenAll(
                shapesElements.SelectMany(shapesElement => shapesElement.Descendants())
                    .Where(element => element.IsDrawnLinework())
                    .GroupBy(element => GetName(element, shapesElements))
                    .Where(grouping => grouping.Key != null)
                    .Select(async grouping => (grouping.Key!.Value.Name, grouping.Key!.Value.Type,
                        Lines: await Task.Run(() =>
                                grouping.SelectMany(element => this.svgApproximationService.Approximate(element))

                                    // A ring needs at least three distinct points to enclose an area.
                                    .Where(coordinateSequence => coordinateSequence.Count >= 3)
                                    .Distinct(new CoordinateSequenceEqualityComparer())
                                    .ToArray())
                            .ConfigureAwait(false))))
            .ConfigureAwait(false)).ToArray();

        this.correctionService.Snap(
            groupings.SelectMany(grouping => grouping.CoordinateSequences)
                .SelectMany(coordinateSequence => coordinateSequence.ToCoordinateArray()),
            SnapTolerance);

        Country[] countries = groupings
            .Select(grouping => new Country(
                grouping.Name,
                grouping.Type,
                this.topologyService.Polygonize(
                        grouping.CoordinateSequences
                            .Select(coordinateSequence => this.topologyService.Close(coordinateSequence))
                            .Select(linearRing => this.topologyService.Unloop(linearRing))
                            .ToArray())
                    .Where(polygon => !polygon.IsEmpty)
                    .Select((polygon, index) => new Shape($"{grouping.Name}-{index}", polygon))))
            .ToArray();

        // A country divided into substates is made of them and of nothing else: its own shape says
        // which country the substates make up and what it is called, and no more. Two drawings of
        // one coast disagree by a hair in thousands of places - Nunangats' shape and its 14
        // substates' differ by 47.6 square units in 1524 pieces one way and 43.4 in 1461 the other,
        // America's by 39.9 and 38.9 - and taking the coast from the country's while the faces went
        // to the substates left pieces of land no substate claimed: 58 faces on this map, 52 of them
        // islets of Nunangats', each a country of its own in the substate layer.
        Dictionary<Country, Country> federationOf = GetFederations(shapesElements, countries);
        HashSet<Country> federations = [.. federationOf.Values];

        double enclosedArea = this.coastlineService.AddArcs(
            countries.Where(country => !federations.Contains(country))
                .SelectMany(country => country.Shapes)
                .Select(shape => shape.Polygon),
            arcGraph);

        this.correctionService.Weld(arcGraph, MergeTolerance, SplitTolerance);
        this.rimService.AddArcs(arcGraph, sourceEnvelope);

        // One file per stage rather than one per kind, and both of them framed on the source
        // document's own view box so they open on top of the map and on each other.
        //
        // Two stages, because the identifiers do not survive the one in between. 5a is the first
        // thing BuildFaces does and it splits arcs at their crossings, minting new identifiers as
        // it goes: on this map the highest goes from 11,125 to 11,717, so every arc the reports
        // after it name - the bridges of 5h above all - is absent from a file written before it.
        // The five bridges 5h reports are 11204, 11271, 11273, 11395 and 11421, and not one of
        // them could ever have been found in the file that used to be the only one written.
        CoordinateSequence[] rim = debugSvg ? this.GetRim(document) : [];
        Envelope? view = debugSvg ? GetView(document) : null;
        if (debugSvg)
        {
            await this.diagnosticsService.WriteArcsAsync(
                    arcGraph.Arcs,
                    rim,
                    view,
                    GetDebugFile(outFile, "-arcs-before"))
                .ConfigureAwait(false);
        }

        this.topologyService.BuildFaces(arcGraph, enclosedArea, MergeTolerance);

        if (debugSvg)
        {
            await this.diagnosticsService.WriteArcsAsync(
                    arcGraph.Arcs,
                    rim,
                    view,
                    GetDebugFile(outFile, "-arcs-after"))
                .ConfigureAwait(false);
        }

        // Before the faces are assigned, so that a face left out here is claimed by nobody and
        // absorbed into nobody, exactly as though it had never been drawn.
        IReadOnlyList<Face> beyondRim = this.rimService.Wrap(arcGraph, sourceEnvelope);

        // One pass, over the countries the map is finally made of: the unitary states and the
        // substates, a federation being nothing but its substates. Unclaimed faces are absorbed
        // into a neighbour, a substate as readily as a country, since between them they cover all
        // the land. The substates are assembled first, while the faces carry them; then each face
        // of a substate is handed to its federation and the national layer is assembled from that.
        Country[] finest = [.. countries.Where(country => !federations.Contains(country))];
        Country[] national = countries
            .Where(country => country.Type is CountryType.UnitaryState or CountryType.FederatedState)
            .ToArray();
        Country[] substates = countries.Where(country => country.Type is CountryType.FederalState).ToArray();

        this.faceAssignmentService.Assign(arcGraph, finest, true);
        IReadOnlyList<Face> substateDropped = this.assemblyService.Assemble(arcGraph, substates);

        // Between the two assemblies, the one point at which every face carries the unitary state
        // or the substate it belongs to, so that the zones are the substates' wherever a country is
        // divided into them and the country's everywhere else.
        Shore[] shores = [.. this.GetShores(arcGraph, sourceEnvelope)];
        Log.Information(
            "Took {Shores} shores for the economic zones: {Unitary} of unitary states and {Federal} of federal "
            + "states.",
            shores.Length,
            shores.Count(shore => shore.Owner.Type == CountryType.UnitaryState),
            shores.Count(shore => shore.Owner.Type == CountryType.FederalState));
        IReadOnlyList<ZoneBoundary> zones = this.economicZoneService.GetBoundaries(shores, sourceEnvelope);
        ZoneGraph water = this.economicZoneService.AddArcs(arcGraph, shores, zones, sourceEnvelope);

        // In the source map's coordinates, like the land, and taken through 7b with it.
        Country[] economicZones = [.. this.zoneAssemblyService.Assemble(water, arcGraph, shores, sourceEnvelope)];
        if (debugSvg)
        {
            // Before cutting, the lines as they are found on the sphere, over land as well as
            // water; after, the sea graph, with the shores and the rim it shares with the land graph,
            // and the faces traced from it. The two graphs mint from one set of identifiers, so
            // nothing in these files can be mistaken for an arc of the land.
            await this.diagnosticsService.WriteArcsAsync(
                    this.GetZoneArcs(zones, sourceEnvelope),
                    rim,
                    view,
                    GetDebugFile(outFile, "-zones"))
                .ConfigureAwait(false);
            await this.diagnosticsService.WriteArcsAsync(water.Graph.Arcs, rim, view, GetDebugFile(outFile, "-water"))
                .ConfigureAwait(false);
            await this.diagnosticsService.WriteFacesAsync(water.Graph.Faces, view, GetDebugFile(outFile, "-sea"))
                .ConfigureAwait(false);
        }

        foreach (Face face in arcGraph.Faces)
        {
            if ((face.Owner != null) && federationOf.TryGetValue(face.Owner, out Country? federation))
            {
                face.Owner = federation;
            }
        }

        IReadOnlyList<Face> droppedNational = [.. beyondRim, .. this.assemblyService.Assemble(arcGraph, national)];

        // The land as a whole: every face anyone owns, walked as one country, so that a landmass is
        // the shape its coast encloses and a lake is a hole in it. By the arcs, as every other shape
        // is, so a coast in it is the very arc the country beside it is made of; and the rim is not
        // dissolved here either, so a landmass it crosses comes out a shape either side, as its
        // countries do. Its type is never asked: it is written as a layer of its own and nothing
        // else reads it.
        Country landmass = new Country("Landmass", CountryType.UnitaryState);
        this.assemblyService.Assemble(arcGraph, landmass, [.. arcGraph.Faces.Where(face => face.Owner != null)]);
        IReadOnlyList<Face> dropped = droppedNational;

        if (debugSvg)
        {
            // With the national owners, which is what the faces carry from here on.
            await this.diagnosticsService.WriteFacesAsync(arcGraph.Faces, view, GetDebugFile(outFile, "-faces"))
                .ConfigureAwait(false);
        }

        if (debugSvg)
        {
            await this.diagnosticsService.WriteFacesAsync(
                    dropped.Union(substateDropped),
                    view,
                    GetDebugFile(outFile, "-dropped"))
                .ConfigureAwait(false);
        }

        // The thematic maps last, over the land as it finally is and once the economic zones have been
        // drawn from its shores. Each cuts the shore where one of its borders ends, and the zones
        // are measured from the shore arc by arc: cut first, it would have moved them. So what was
        // made of the whole arcs has their pieces put in instead, here by the arcs and after 7b by
        // the coordinates.
        (ArcSplits splits, IReadOnlyList<ThematicLayer> thematic) =
            this.thematicLayerService.Assemble(drawings, arcGraph);
        splits.Apply(water.Graph);
        splits.Apply([.. countries, landmass, .. economicZones]);
        droppedNational = [.. droppedNational.Select(splits.Apply)];
        substateDropped = [.. substateDropped.Select(splits.Apply)];
        Country[] regions = [.. thematic.SelectMany(layer => layer.Regions)];
        if (debugSvg)
        {
            foreach (ThematicLayer layer in thematic)
            {
                await this.diagnosticsService.WriteFacesAsync(
                        layer.Graph.Faces,
                        view,
                        GetDebugFile(outFile, $"-{layer.Name.Replace(' ', '-')}"))
                    .ConfigureAwait(false);
            }
        }

        // After both layers are assembled, since a stretch of rim is shared between them and
        // the copy a wrapped shape gets has to be the same copy in either.
        IReadOnlyDictionary<Arc, double> offsets = this.rimService.Twin(
            arcGraph,
            [.. countries, landmass, .. regions],
            [.. arcGraph.Faces, .. thematic.SelectMany(layer => layer.Graph.Faces)]);

        Dictionary<Coordinate, Coordinate> unprojected = new Dictionary<Coordinate, Coordinate>();
        this.UnprojectRim(arcGraph, sourceEnvelope, unprojected);
        this.Unproject([.. countries, landmass, .. regions], sourceEnvelope, unprojected, offsets);

        // The economic zones after the land, so that what the two have in common - the shores, which
        // are the land's own arcs - comes out of the memo as the land has it, and a coast is written
        // with the same numbers on either side of it. The zone boundaries' own points go in as the
        // longitude and latitude they were found at, and the rim over water at exactly 180 degrees as
        // the rim over land does. No zone is wrapped: each was measured where its land is and
        // projected inside the rim, so none takes an offset.
        foreach ((Coordinate projected, Coordinate geographic) in water.Geographic)
        {
            unprojected.TryAdd(projected, geographic);
        }

        this.UnprojectRim(water.Graph, sourceEnvelope, unprojected);
        this.Unproject(economicZones, sourceEnvelope, unprojected, new Dictionary<Arc, double>());

        // The arcs in the coordinates the output is written in. Simplification is measured
        // in the units of the tolerances, which are degrees, and taking the arcs through
        // the same memo as the shapes means an arc coordinate and the shape coordinate it
        // became are literally the same value.
        Dictionary<Arc, Coordinate[]> arcs = arcGraph.Arcs.ToDictionary(
            arc => arc,
            arc => arc.GetFullCoordinates()
                .Select(
                    coordinate => this.Unproject(
                        coordinate,
                        sourceEnvelope,
                        unprojected,
                        offsets.GetValueOrDefault(arc)))
                .ToArray());

        // And the sea's own: the zone boundaries and the rim over water. The shores and the rim over
        // land are the land's arcs and are there already, so a zone and the land beside it refer to
        // one arc in the topology as two countries either side of a border do.
        foreach (Arc arc in water.Graph.Arcs.Where(arc => !arcs.ContainsKey(arc)))
        {
            arcs.Add(
                arc,
                [.. arc.GetFullCoordinates().Select(coordinate => this.Unproject(coordinate, sourceEnvelope, unprojected, 0.0))]);
        }

        // And the borders between the regions of each thematic map, which are in its own graph.
        foreach (Arc arc in thematic.SelectMany(layer => layer.Graph.Arcs).Where(arc => !arcs.ContainsKey(arc)))
        {
            arcs.Add(
                arc,
                [
                    .. arc.GetFullCoordinates()
                        .Select(
                            coordinate => this.Unproject(
                                coordinate,
                                sourceEnvelope,
                                unprojected,
                                offsets.GetValueOrDefault(arc))),
                ]);
        }

        Insert(
            [.. countries, landmass, .. economicZones],
            arcs,
            this.GetInserted(splits, sourceEnvelope, unprojected));

        Country[] written = countries
            .Where(country => country.Type is CountryType.UnitaryState or CountryType.FederalState)
            .ToArray();

        // Nothing is thinned at full detail, so nothing is taken out by coordinate here; what
        // this pass is for is the rings that are not rings, which the same method decides. It
        // runs before the sharing check as well as before the writers, because a ring that is
        // not written should not be counted either.
        HashSet<(double X, double Y)> keepEveryCoordinate = [];
        national = this.Filter(national, keepEveryCoordinate, "the national layer");
        substates = this.Filter(substates, keepEveryCoordinate, "the substate layer");
        written = this.Filter(written, keepEveryCoordinate, "the combined output");
        economicZones = this.Filter(economicZones, keepEveryCoordinate, "the economic zones");
        Country[] landmasses = this.Filter([landmass], keepEveryCoordinate, "the landmasses");
        (string Name, Country[] Regions)[] thematicLayers =
        [
            .. thematic.Select(layer => (layer.Name, this.Filter(layer.Regions, keepEveryCoordinate, layer.Name))),
        ];

        // After unprojecting and before writing, so that what is checked is as close to
        // what is written as it can be. Rounding to the output decimals happens as the file
        // is written and can only bring two coordinates together, never separate them, so
        // sharing here is sharing in the file.
        //
        // One pass per layer, because each is a partition in its own right. The two
        // together are not: a border between two countries is also the edge of a substate,
        // so segments would legitimately come up three times.
        this.verificationService.VerifySharing(national, GetOneSided(arcs, null, droppedNational));
        this.verificationService.VerifySharing(substates, null);

        // And the land and the sea together, the partition the zones complete: every coast and lake
        // shore is used twice now, by the land and by the zone beside it, the other way round. The
        // unitary states and the substates, since the zones are theirs. What may have one side is
        // the zones' outer limit, the rim, the edge of a face left out, and a shore no zone lies
        // beside at all - see GetShoresWithoutZone. And since an island a zone has no hole for has
        // its coast used once like any other, the two are asked whether either lies inside the
        // other as well.
        Face[] droppedFaces = [.. droppedNational, .. substateDropped];
        HashSet<Arc> unbordered = GetShoresWithoutZone(written, economicZones, arcs);
        this.verificationService.VerifySharing(
            [.. written, .. economicZones],
            GetOneSidedAtSea(arcs, null, droppedFaces, unbordered));
        this.verificationService.VerifyDisjoint(written, economicZones);
        foreach ((string name, Country[] layerRegions) in thematicLayers)
        {
            this.verificationService.VerifySharing(layerRegions, GetOneSided(arcs, null, droppedFaces));
            this.verificationService.VerifyCoverage(name, landmasses, layerRegions);
        }

        await WriteGeoJsonAsync(written, outFile).ConfigureAwait(false);
        await WriteGeoJsonAsync(national, GetOutFile(outFile, "-no-substates")).ConfigureAwait(false);
        await WriteGeoJsonAsync(substates, GetOutFile(outFile, "-only-substates")).ConfigureAwait(false);
        await WriteGeoJsonAsync(economicZones, GetOutFile(outFile, "-zones")).ConfigureAwait(false);

        // One topology rather than the four files the GeoJson needs, because the layers go into it
        // as objects over one set of arcs. That is the whole point of the format: a national border
        // is also the edge of a substate, and a coast the edge of a zone, and here each is one arc
        // with two references instead of the same line written twice. It is also why out.json
        // carries segments used three times and this does not.
        await this.topoJsonService.WriteAsync(
                GetTopoJsonLayers(national, substates, economicZones, landmasses, thematicLayers),
                arcs,
                GetTopoJsonFile(outFile, string.Empty))
            .ConfigureAwait(false);

        // The zones' rings as well as the land's. A zone's shell runs along the coast, and a floor
        // raised on a coast arc to keep a zone a ring keeps the land beside it the same shape.
        (LinearRing Ring, DirectedArc[] Arcs)[] protectable = GetProtectable(
            [.. countries, .. economicZones, landmass, .. regions]);

        // The coarse outputs are simplified by arc and not by polygon: which vertices go is
        // decided once for each arc, and then those coordinates are dropped wherever they
        // appear. Simplifying each polygon on its own, as this did before, gives the two
        // countries either side of a border different geometry and undoes the one guarantee
        // the whole pipeline is built for.
        foreach ((string Suffix, double Tolerance) output in new[]
                     {
                         (Suffix: "-high", Tolerance: HighTolerance),
                         (Suffix: "-medium", Tolerance: MediumTolerance),
                         (Suffix: "-low", Tolerance: LowTolerance),
                     })
        {
            HashSet<(double X, double Y)> removed = this.SelectRemoved(arcs, protectable, splits, output.Tolerance);
            Log.Information(
                "Simplifying at {Tolerance} removes {Removed} of the {Total} distinct coordinates in the arcs.",
                output.Tolerance,
                removed.Count,
                arcs.Values.Sum(line => line.Length - 1));

            // Checked on the national layer rather than on what is written, because that is
            // the layer covering the land and so the only one with a coast to be compared
            // against. The coordinates dropped are the same for either set.
            Country[] simplified = this.Filter(national, removed, "the national layer");
            Country[] simplifiedSubstates = this.Filter(substates, removed, "the substate layer");
            Log.Information(
                "Simplifying leaves {Rings} of the {Total} rings of the national layer standing.",
                CountRings(simplified),
                CountRings(national));
            this.verificationService.VerifySharing(simplified, GetOneSided(arcs, removed, droppedNational));
            Country[] simplifiedWritten = this.Filter(written, removed, "the combined output");
            await WriteGeoJsonAsync(simplifiedWritten, GetOutFile(outFile, output.Suffix)).ConfigureAwait(false);
            Country[] simplifiedZones = this.Filter(economicZones, removed, "the economic zones");
            Country[] simplifiedLandmasses = this.Filter(landmasses, removed, "the landmasses");
            this.verificationService.VerifySharing(
                [.. simplifiedWritten, .. simplifiedZones],
                GetOneSidedAtSea(arcs, removed, droppedFaces, unbordered));
            (string Name, Country[] Regions)[] simplifiedThematic =
            [
                .. thematicLayers.Select(layer => (layer.Name, this.Filter(layer.Regions, removed, layer.Name))),
            ];
            foreach ((string name, Country[] layerRegions) in simplifiedThematic)
            {
                this.verificationService.VerifySharing(layerRegions, GetOneSided(arcs, removed, droppedFaces));
                this.verificationService.VerifyCoverage(name, simplifiedLandmasses, layerRegions);
            }

            await WriteGeoJsonAsync(simplifiedZones, GetOutFile(outFile, "-zones" + output.Suffix))
                .ConfigureAwait(false);

            // The same rings over shorter arcs. Which vertices went was decided once per arc, so
            // dropping them from the arcs is the whole of simplifying the topology: no reference
            // changes and the two sides of a border stay the same line.
            Dictionary<Arc, Coordinate[]> simplifiedArcs = arcs.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.Where(coordinate => !removed.Contains((coordinate.X, coordinate.Y))).ToArray());
            await this.topoJsonService.WriteAsync(
                    GetTopoJsonLayers(
                        simplified,
                        simplifiedSubstates,
                        simplifiedZones,
                        simplifiedLandmasses,
                        simplifiedThematic),
                    simplifiedArcs,
                    GetTopoJsonFile(outFile, output.Suffix))
                .ConfigureAwait(false);
        }
    }

    private sealed class CoordinateSequenceEqualityComparer : EqualityComparer<CoordinateSequence>
    {
        public override bool Equals(CoordinateSequence? x, CoordinateSequence? y)
        {
            return ((x == null) && (y == null))
                || ((x != null)
                    && (y != null)
                    && (x.Count == y.Count)
                    && Enumerable.Range(0, x.Count)
                        .All(index => x.GetCoordinate(index).Equals(y.GetCoordinate(index))));
        }

        public override int GetHashCode(CoordinateSequence obj)
        {
            return Enumerable.Range(0, obj.Count)
                .Aggregate(23, (hashCode, index) => HashCode.Combine(hashCode, obj.GetCoordinate(index).GetHashCode()));
        }
    }

    private sealed class RoundCoordinateSequenceFilter : ICoordinateSequenceFilter
    {
        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            Coordinate coordinate = seq.GetCoordinate(i);
            coordinate.X = Math.Round(coordinate.X, OutputDecimals);
            coordinate.Y = Math.Round(coordinate.Y, OutputDecimals);
            seq.SetOrdinate(i, Ordinate.X, coordinate.X);
            seq.SetOrdinate(i, Ordinate.Y, coordinate.Y);
        }
    }
}