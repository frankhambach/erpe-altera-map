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

// The borders between the regions of a thematic map, out of the rings the regions are drawn as.
//
// Two regions side by side are drawn with the same points along the border they share, so the
// border is there twice and is one line once the two are laid on each other. What is left over is
// the edge of the land, which every map has drawn for itself and which is not wanted: the land's
// own shore is there already. So a stretch that runs along the shore is dropped, and the rest is
// strung into arcs, brought to the shore where it ends at it, and cut off where it leaves the land.
internal sealed class ThematicBorders
{
    // How near the shore a point has to lie to be on it, in units of the source map. The maps are
    // drawn over the country map's own coast and carry it rounded to three decimals or four, so
    // what this has to cover is rounding. Measured over the ends of the borders: all 123 of the
    // zoogeographical map's lie within 0.00064 of the shore and all 309 of the phytogeographical
    // map's within 0.00059, and of the climate map's 14,204, all but 131. The length of the drawn
    // edge that lies on the shore is the same to a hundredth of a percent anywhere between 0.001
    // and 0.05, so the exact figure decides nothing.
    private const double ShoreTolerance = 0.002;

    private readonly ArcGraph graph;

    private readonly ShoreIndex land;

    private readonly string name;

    private readonly ShoreSplitter shore;

    private readonly ITopologyService topologyService;

    private ThematicBorders(
        string name,
        ArcGraph graph,
        ShoreSplitter shore,
        ShoreIndex land,
        ITopologyService topologyService)
    {
        this.name = name;
        this.graph = graph;
        this.shore = shore;
        this.land = land;
        this.topologyService = topologyService;
    }

    // The borders of one map in a graph of their own, minting from the land graph's identifiers,
    // with the nodes they meet the shore at being the shore's. The shore is not in the graph yet,
    // because it is not cut until every map has said where.
    public static ArcGraph Create(
        ThematicDrawing drawing,
        ArcGraph arcGraph,
        ShoreSplitter shore,
        ShoreIndex land,
        ITopologyService topologyService)
    {
        ThematicBorders borders = new ThematicBorders(
            drawing.Name,
            new ArcGraph(arcGraph),
            shore,
            land,
            topologyService);
        borders.AddChains(drawing);
        borders.Fit();

        return borders.graph;
    }

    private static Coordinate GetMiddle(Coordinate start, Coordinate end)
    {
        return new Coordinate((start.X + end.X) / 2.0, (start.Y + end.Y) / 2.0);
    }

    private static double GetLength(Coordinate[] line)
    {
        double length = 0.0;
        for (int i = 1; i < line.Length; ++i)
        {
            length += line[i].Distance(line[i - 1]);
        }

        return length;
    }

    // The middle of the longest segment, which is the point of a line that says most surely which
    // side of a shore it runs on.
    private static Coordinate GetInnerPoint(Coordinate[] line)
    {
        int longest = 0;
        for (int i = 1; i < (line.Length - 1); ++i)
        {
            if (line[i].Distance(line[i + 1]) > line[longest].Distance(line[longest + 1]))
            {
                longest = i;
            }
        }

        return GetMiddle(line[longest], line[longest + 1]);
    }

    // The segments that are not shore, each once, strung into lines between the points where
    // something other than two of them meets. A point on the shore ends a line as well, whatever
    // meets there: the shore has to be cut at it.
    private void AddChains(ThematicDrawing drawing)
    {
        Dictionary<(double X, double Y), int> indexes = [];
        List<Coordinate> points = [];
        HashSet<(int Start, int End)> edges = [];
        int GetIndex(Coordinate coordinate)
        {
            if (!indexes.TryGetValue((coordinate.X, coordinate.Y), out int index))
            {
                index = points.Count;
                indexes.Add((coordinate.X, coordinate.Y), index);
                points.Add(coordinate);
            }

            return index;
        }

        foreach (Coordinate[] ring in drawing.Regions.SelectMany(region => region.Rings)
                     .Select(ring => ring.ToCoordinateArray()))
        {
            int previous = GetIndex(ring[^1]);
            foreach (int current in ring.Select(GetIndex))
            {
                if (previous != current)
                {
                    edges.Add((Math.Min(previous, current), Math.Max(previous, current)));
                }

                previous = current;
            }
        }

        bool[] isOnShore =
        [
            .. points.AsParallel().AsOrdered().Select(point => this.shore.Locate(point, ShoreTolerance) != null),
        ];
        (int Start, int End)[] borders =
        [
            .. edges.AsParallel()
                .AsOrdered()
                .Where(
                    edge => !isOnShore[edge.Start]
                        || !isOnShore[edge.End]
                        || (this.shore.Locate(GetMiddle(points[edge.Start], points[edge.End]), ShoreTolerance) == null))
                .OrderBy(edge => edge.Start)
                .ThenBy(edge => edge.End),
        ];

        List<int>[] incident = [.. points.Select(_ => new List<int>(2))];
        for (int i = 0; i < borders.Length; ++i)
        {
            incident[borders[i].Start].Add(i);
            incident[borders[i].End].Add(i);
        }

        bool IsNode(int point)
        {
            return isOnShore[point] || (incident[point].Count != 2);
        }

        Dictionary<int, Node> nodes = [];
        Node GetNode(int point)
        {
            if (!nodes.TryGetValue(point, out Node? node))
            {
                node = this.graph.AddNode(points[point]);
                nodes.Add(point, node);
            }

            return node;
        }

        // From every node first, and what is left after that is rings nothing else touches, which
        // start wherever they were read first.
        bool[] walked = new bool[borders.Length];
        foreach (int start in Enumerable.Range(0, points.Count)
                     .Where(point => incident[point].Count > 0)
                     .OrderByDescending(IsNode))
        {
            foreach (int first in incident[start].Where(edge => !walked[edge]))
            {
                List<Coordinate> interior = [];
                int edge = first;
                int point = start;
                while (true)
                {
                    walked[edge] = true;
                    point = borders[edge].Start == point ? borders[edge].End : borders[edge].Start;
                    if ((point == start) || IsNode(point))
                    {
                        break;
                    }

                    interior.Add(points[point]);
                    edge = incident[point][0] == edge ? incident[point][1] : incident[point][0];
                }

                this.graph.AddArc(
                    ArcKind.Region,
                    GetNode(start),
                    GetNode(point),
                    this.graph.CoordinateSequenceFactory.Create([.. interior]));
            }
        }

        Log.Information(
            "Read {Regions} regions of {Layer} from {Segments} segments, {Shore} of them along the shore, and strung "
            + "the rest into {Arcs} borders.",
            drawing.Regions.Count,
            this.name,
            edges.Count,
            edges.Count - borders.Length,
            this.graph.Arcs.Count);
    }

    // Noded against each other first, then brought to the shore, and against it last: a border that
    // ends a hair short of the shore or past it is one that ends on it, and only what crosses it
    // anywhere else goes out over the water.
    private void Fit()
    {
        int crossings = this.topologyService.NodeArcs(this.graph);

        Dictionary<Node, Node> onShore = [];
        foreach (Node node in this.graph.Arcs.SelectMany(arc => new[] { arc.StartNode, arc.EndNode }).Distinct())
        {
            if (this.shore.Locate(node.Coordinate, ShoreTolerance) is { } place)
            {
                onShore.Add(node, this.shore.GetNode(place.Segment, node.Coordinate));
            }
        }

        foreach (Arc arc in this.graph.Arcs)
        {
            arc.StartNode = onShore.GetValueOrDefault(arc.StartNode, arc.StartNode);
            arc.EndNode = onShore.GetValueOrDefault(arc.EndNode, arc.EndNode);
        }

        HashSet<Node> anchored = [.. onShore.Values];
        Arc[] whole = [.. this.graph.Arcs];
        this.graph.Arcs.Clear();
        int cut = 0;
        int seaward = 0;
        double seawardLength = 0.0;
        foreach (Arc arc in whole)
        {
            List<(Node Start, Node End, Coordinate[] Interior)> parts = this.Cut(arc, anchored);
            cut += parts.Count - 1;
            foreach ((Node start, Node end, Coordinate[] interior) in parts)
            {
                if ((start == end) && (interior.Length < 2))
                {
                    continue;
                }

                Coordinate[] line = [start.Coordinate, .. interior, end.Coordinate];
                double length = GetLength(line);
                if ((length <= (2.0 * ShoreTolerance)) && anchored.Contains(start) && anchored.Contains(end))
                {
                    // From the shore to the shore again within its tolerance: the border does not
                    // leave it here, and starts at the far end of this.
                    continue;
                }

                if (this.land.IsOverWater(GetInnerPoint(line)))
                {
                    ++seaward;
                    seawardLength += length;
                    continue;
                }

                this.graph.AddArc(ArcKind.Region, start, end, this.graph.CoordinateSequenceFactory.Create(interior));
            }
        }

        (int loose, double looseLength, double longest) = this.RemoveLoose(anchored);
        Log.Information(
            "Noded {Crossings} crossings between the borders of {Layer}, brought {Ends} of their ends to the shore, cut "
            + "them where they cross it {Cut} times and dropped {Seaward} pieces of {SeawardLength:0.##} units over the "
            + "water and {Loose} of {LooseLength:0.##} that end on nothing, the longest {Longest:0.##}.",
            crossings,
            this.name,
            onShore.Count,
            cut,
            seaward,
            seawardLength,
            loose,
            looseLength,
            longest);
    }

    // A border in pieces between the places where it crosses the shore or the rim, one beside its own
    // end included: a border that starts on the shore and crosses it a thousandth of a unit on
    // leaves its node on the side of the water, and the faces either side of it are traced as one.
    private List<(Node Start, Node End, Coordinate[] Interior)> Cut(Arc arc, HashSet<Node> anchored)
    {
        Coordinate[] line = arc.GetFullCoordinates();
        LineIntersector intersector = new RobustLineIntersector();
        List<(int Index, double Along, Node Node)> places = [];
        for (int i = 0; i < (line.Length - 1); ++i)
        {
            foreach (ShoreSplitter.Segment segment in this.shore.Query(line[i], line[i + 1]))
            {
                intersector.ComputeIntersection(line[i], line[i + 1], segment.Start, segment.End);
                if (!intersector.HasIntersection)
                {
                    continue;
                }

                Node node = this.shore.GetNode(segment, intersector.GetIntersection(0));
                anchored.Add(node);
                places.Add((i, node.Coordinate.Distance(line[i]), node));
            }
        }

        List<(Node Start, Node End, Coordinate[] Interior)> parts = [];
        Node start = arc.StartNode;
        int from = 1;
        foreach ((int index, double _, Node node) in places.OrderBy(place => place.Index).ThenBy(place => place.Along))
        {
            // The same node twice in a row is the border passing a vertex of the shore, which two of
            // its segments answer for.
            if ((node == start) && (from == (index + 1)))
            {
                continue;
            }

            parts.Add((start, node, line[from..Math.Max(from, index + 1)]));
            start = node;
            from = index + 1;
        }

        // Nothing is left where the last crossing was the end itself.
        if ((parts.Count == 0) || (start != arc.EndNode) || (from < (line.Length - 1)))
        {
            parts.Add((start, arc.EndNode, line[from..^1]));
        }

        return parts;
    }

    // A border with nothing at one end divides nothing from nothing, and neither does what is left
    // loose once it has gone.
    private (int Count, double Length, double Longest) RemoveLoose(HashSet<Node> anchored)
    {
        Dictionary<Node, List<Arc>> arcs = [];
        foreach (Arc arc in this.graph.Arcs)
        {
            foreach (Node node in new[] { arc.StartNode, arc.EndNode })
            {
                if (!arcs.TryGetValue(node, out List<Arc>? at))
                {
                    at = [];
                    arcs.Add(node, at);
                }

                at.Add(arc);
            }
        }

        Queue<Node> ends = new Queue<Node>(arcs.Keys.Where(node => (arcs[node].Count == 1) && !anchored.Contains(node)));
        HashSet<Arc> loose = [];
        double length = 0.0;
        double longest = 0.0;
        while (ends.TryDequeue(out Node? node))
        {
            if (arcs[node].Count != 1)
            {
                continue;
            }

            Arc arc = arcs[node][0];
            loose.Add(arc);
            double own = GetLength(arc.GetFullCoordinates());
            length += own;
            longest = Math.Max(longest, own);
            Node other = arc.StartNode == node ? arc.EndNode : arc.StartNode;
            arcs[node].Remove(arc);
            arcs[other].Remove(arc);
            if ((arcs[other].Count == 1) && !anchored.Contains(other))
            {
                ends.Enqueue(other);
            }
        }

        Arc[] kept = [.. this.graph.Arcs.Where(arc => !loose.Contains(arc))];
        this.graph.Arcs.Clear();
        foreach (Arc arc in kept)
        {
            this.graph.Arcs.Add(arc);
        }

        return (loose.Count, length, longest);
    }
}