// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Services;

using System;
using System.Collections.Generic;
using System.Linq;

using Erpe.Altera.Map.Contracts;
using Erpe.Altera.Map.Models;

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

using Serilog;

using Svg;

// Fits thematic maps to the land. Each is traced in a graph of its own, over the land's shores and
// rim, as the economic zones are over the shores: the borders of one map are not noded against the
// countries' or another map's, so that no layer puts a point into another's borders. What they do
// share is the shore, which is cut once at the ends of all of their borders together.
public sealed class ThematicLayerService : IThematicLayerService
{
    // How small a patch may be and still be kept, in square units of the source map: 0.1 is about 4
    // square kilometres. Asked for rather than measured. Of the climate map's 22,173 faces, 3082 lie
    // below it, and there is no gap in their sizes to put a figure in.
    private const double MinimumPatchArea = 0.1;

    private const string ShapesSuffix = "_Shapes";

    private readonly IAssemblyService assemblyService;

    private readonly GeometryFactory geometryFactory;

    private readonly ISvgApproximationService svgApproximationService;

    private readonly ITopologyService topologyService;

    public ThematicLayerService(
        GeometryFactory geometryFactory,
        ISvgApproximationService svgApproximationService,
        ITopologyService topologyService,
        IAssemblyService assemblyService)
    {
        ArgumentNullException.ThrowIfNull(geometryFactory);
        ArgumentNullException.ThrowIfNull(svgApproximationService);
        ArgumentNullException.ThrowIfNull(topologyService);
        ArgumentNullException.ThrowIfNull(assemblyService);

        this.geometryFactory = geometryFactory;
        this.svgApproximationService = svgApproximationService;
        this.topologyService = topologyService;
        this.assemblyService = assemblyService;
    }

    public (ArcSplits Splits, IReadOnlyList<ThematicLayer> Layers) Assemble(
        IReadOnlyList<ThematicDrawing> drawings,
        ArcGraph arcGraph)
    {
        ArgumentNullException.ThrowIfNull(drawings);
        ArgumentNullException.ThrowIfNull(arcGraph);

        if (drawings.Count == 0)
        {
            return (new ArcSplits(new Dictionary<Arc, IReadOnlyList<Arc>>(), []), []);
        }

        // A coast with land on both sides is no shore, and a ray that crosses it has not left the
        // land. There are two on this map, and counted as shore they turned land into water all along
        // the rows they lie in, a lake of 4506 square units among it.
        //
        // Only those. A coast with land on neither side bounds a face left out at the rim, and is
        // still where the ray leaves the land: without it 835 units of border were taken for water in
        // the rows of Chukcha's and Mammoth Island's overshoots.
        Dictionary<DirectedArc, Face> land = GetLand(arcGraph);
        ShoreIndex shores = new ShoreIndex(
            arcGraph.Arcs.Where(
                arc => !land.ContainsKey(new DirectedArc(arc, false)) || !land.ContainsKey(new DirectedArc(arc, true))));
        ShoreSplitter splitter = new ShoreSplitter(arcGraph);
        ArcGraph[] graphs =
        [
            .. drawings.Select(
                drawing => ThematicBorders.Create(drawing, arcGraph, splitter, shores, this.topologyService)),
        ];

        ArcSplits splits = splitter.Apply();
        Log.Information(
            "Cut {Arcs} arcs of the shore and the rim into {Pieces} where thematic borders meet them, putting {Points} "
            + "points into them.",
            splits.Pieces.Count,
            splits.Pieces.Values.Sum(parts => parts.Count),
            splits.Inserted.Sum(segment => segment.Between.Count));

        land = GetLand(arcGraph);

        return (splits, [.. drawings.Select((drawing, i) => this.Assemble(drawing, graphs[i], arcGraph, land))]);
    }

    public ThematicDrawing Read(string name, SvgDocument document)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(document);

        SvgElement[] groups =
        [
            .. document.Descendants()
                .Where(element => element.ID?.EndsWith(ShapesSuffix, StringComparison.Ordinal) == true),
        ];
        if (groups.Length != 1)
        {
            throw new InvalidOperationException(
                $"The map of {name} has {groups.Length} groups whose identifier ends in {ShapesSuffix}, and it takes one.");
        }

        string level = $"_{groups[0].ID[..^ShapesSuffix.Length]}";
        List<RegionDrawing> regions = [];
        foreach (IGrouping<string, SvgElement> region in groups[0].Descendants()
                     .Where(element => element.IsDrawnLinework())
                     .GroupBy(element => GetName(element, groups[0], level)))
        {
            // Three points enclose something and two do not.
            CoordinateSequence[] rings =
            [
                .. region.SelectMany(this.svgApproximationService.Approximate).Where(ring => ring.Count >= 3),
            ];
            if (rings.Length > 0)
            {
                regions.Add(new RegionDrawing(region.Key, rings));
            }
        }

        return new ThematicDrawing(name, regions);
    }

    // The name the author gave the region, from the shape itself or the nearest group around it that
    // has one. An identifier cannot have a space in it and says which level of the map it names, as
    // West_Arctic_Character does in Character_Shapes, so a data-name is taken before it and what is
    // taken from it is put back into words.
    private static string GetName(SvgElement element, SvgElement group, string level)
    {
        foreach (SvgElement parent in element.ParentsAndSelf.TakeWhile(parent => parent != group))
        {
            if (parent.TryGetAttribute("data-name", out string? name) && !string.IsNullOrWhiteSpace(name))
            {
                return name.Replace('_', ' ');
            }

            if (!string.IsNullOrEmpty(parent.ID))
            {
                string id = parent.ID.EndsWith(level, StringComparison.Ordinal) ? parent.ID[..^level.Length] : parent.ID;

                return id.Replace('_', ' ');
            }
        }

        throw new InvalidOperationException($"A shape in {group.ID} has no name, nor has any group around it.");
    }

    // The face of the land on each side of an arc that has one. A face nobody owns is water.
    private static Dictionary<DirectedArc, Face> GetLand(ArcGraph arcGraph)
    {
        Dictionary<DirectedArc, Face> land = [];
        foreach (Face face in arcGraph.Faces.Where(face => face.Owner != null))
        {
            foreach (DirectedArc directed in face.Holes.Prepend(face.Shell).SelectMany(ring => ring))
            {
                land[directed] = face;
            }
        }

        return land;
    }

    // Takes everything that is not land out of the graph, told by the shore: the land is on the side
    // of it the land's own faces walk. A face with no shore to it lies among others, and is land,
    // since no border was kept over water.
    //
    // And gives each face the offset of the land it lies on, so that what lies beyond the rim is
    // taken round with it. A face with no shore has it from the face beside it.
    private static int RemoveWater(ArcGraph graph, Dictionary<DirectedArc, Face> land)
    {
        List<Face> kept = [];
        Dictionary<DirectedArc, Face> sides = [];
        Queue<Face> wrapped = new Queue<Face>();
        int water = 0;
        foreach (Face face in graph.Faces)
        {
            DirectedArc[] boundary = [.. face.Holes.Prepend(face.Shell).SelectMany(ring => ring)];
            DirectedArc[] shore = [.. boundary.Where(directed => directed.Arc.Kind != ArcKind.Region)];
            Face? ground = shore.Select(directed => land.GetValueOrDefault(directed)).FirstOrDefault(side => side != null);
            if ((shore.Length > 0) && (ground == null))
            {
                ++water;
                continue;
            }

            kept.Add(face);
            foreach (DirectedArc directed in boundary)
            {
                sides[directed] = face;
            }

            if ((ground != null) && !ground.LongitudeOffset.Equals(0.0))
            {
                face.LongitudeOffset = ground.LongitudeOffset;
                wrapped.Enqueue(face);
            }
        }

        while (wrapped.TryDequeue(out Face? face))
        {
            foreach (DirectedArc directed in face.Holes.Prepend(face.Shell)
                         .SelectMany(ring => ring)
                         .Where(directed => directed.Arc.Kind != ArcKind.Rim))
            {
                if (sides.TryGetValue(new DirectedArc(directed.Arc, !directed.IsReversed), out Face? beside)
                    && beside.LongitudeOffset.Equals(0.0))
                {
                    beside.LongitudeOffset = face.LongitudeOffset;
                    wrapped.Enqueue(beside);
                }
            }
        }

        graph.Faces.Clear();
        foreach (Face face in kept)
        {
            graph.Faces.Add(face);
        }

        return water;
    }

    private ThematicLayer Assemble(
        ThematicDrawing drawing,
        ArcGraph graph,
        ArcGraph arcGraph,
        Dictionary<DirectedArc, Face> land)
    {
        foreach (Arc arc in arcGraph.Arcs.Where(arc => arc.Kind is ArcKind.Coast or ArcKind.Lake or ArcKind.Rim))
        {
            graph.Arcs.Add(arc);
        }

        this.topologyService.TraceFaces(graph);
        int water = RemoveWater(graph, land);

        Country[] regions = [.. drawing.Regions.Select(region => new Country(region.Name, CountryType.UnitaryState))];
        RegionIndex index = new RegionIndex(drawing.Regions);
        int[][] found =
        [
            .. graph.Faces.AsParallel().AsOrdered().Select(face => this.Find(index, face)),
        ];
        int contested = 0;
        for (int i = 0; i < found.Length; ++i)
        {
            contested += found[i].Length > 1 ? 1 : 0;
            graph.Faces[i].Owner = found[i].Length > 0 ? regions[found[i][0]] : null;
        }

        (int unclaimed, double unclaimedArea, int small, double smallArea) =
            PatchMerger.Merge(graph.Faces, MinimumPatchArea);
        int alone = 0;
        foreach (Face face in graph.Faces.Where(face => face.Owner == null))
        {
            face.Owner = regions[index.FindNearest(face.Shell[0].StartNode.Coordinate)];
            ++alone;
        }

        Log.Information(
            "Traced {Layer} into {Faces} faces of land and {Water} of water. {Contested} of them lie in more than one "
            + "region; {Unclaimed} patches in none, {UnclaimedArea:0.##} square units in all, went to the neighbour "
            + "they share the most border with and {Alone} faces with no neighbour to the nearest region; {Small} "
            + "patches below {Minimum} square units, {SmallArea:0.##} in all, were merged into the neighbour they share "
            + "the most border with.",
            drawing.Name,
            graph.Faces.Count,
            water,
            contested,
            unclaimed,
            unclaimedArea,
            alone,
            small,
            MinimumPatchArea,
            smallArea);

        this.assemblyService.Assemble(graph, regions);
        string[] missing = [.. regions.Where(region => region.Shapes.Count == 0).Select(region => region.Id)];
        if (missing.Length > 0)
        {
            Log.Error(
                "{Missing} of the {Regions} regions of {Layer} have no ground: {Which}.",
                missing.Length,
                regions.Length,
                drawing.Name,
                string.Join(", ", missing));
        }

        return new ThematicLayer(drawing.Name, graph, regions);
    }

    private int[] Find(RegionIndex index, Face face)
    {
        List<Coordinate> shell = face.Shell.GetCoordinates();
        if (shell.Count < 3)
        {
            return [];
        }

        Polygon polygon = this.geometryFactory.CreatePolygon(
            this.geometryFactory.CreateLinearRing([.. shell, shell[0]]),
            [
                .. face.Holes.Select(hole => hole.GetCoordinates())
                    .Where(hole => hole.Count >= 3)
                    .Select(hole => this.geometryFactory.CreateLinearRing([.. hole, hole[0]])),
            ]);

        // As the algorithm finds it, and not Polygon.InteriorPoint, which puts it on the noding grid
        // and in a sliver could move it out.
        return [.. index.Find(InteriorPoint.GetInteriorCoord(polygon))];
    }
}