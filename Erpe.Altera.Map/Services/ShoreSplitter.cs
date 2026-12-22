// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Services;

using System;
using System.Collections.Generic;
using System.Linq;

using Erpe.Altera.Map.Models;

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

// The shores and the rim of the land, and where thematic borders meet them. The places are gathered
// from every thematic map first and the arcs cut once at the end, so that the maps share the pieces
// and a coast stays one line in the topology however many layers run along it.
//
// The shore is never moved. A border that ends beside it is brought to it, and the point put into
// the shore lies on the segment that was there.
internal sealed class ShoreSplitter
{
    // How near a vertex a cut has to come to be taken for a cut at that vertex, and how near two cuts
    // of one segment to be taken for one: a step of the noding grid, below which the piece between
    // them has no direction to be traced by.
    private const double Grid = 0.0001;

    private readonly ArcGraph arcGraph;

    private readonly Dictionary<Arc, List<Cut>> cuts = [];

    private readonly STRtree<Segment> segments = new STRtree<Segment>();

    public ShoreSplitter(ArcGraph arcGraph)
    {
        this.arcGraph = arcGraph;
        foreach (Arc arc in arcGraph.Arcs.Where(arc => arc.Kind is ArcKind.Coast or ArcKind.Lake or ArcKind.Rim))
        {
            Coordinate[] coordinates = arc.GetFullCoordinates();
            for (int i = 0; i < (coordinates.Length - 1); ++i)
            {
                this.segments.Insert(
                    new Envelope(coordinates[i], coordinates[i + 1]),
                    new Segment(arc, i, coordinates[i], coordinates[i + 1]));
            }
        }

        // Built now, so that it can be asked from several threads at once afterwards.
        this.segments.Build();
    }

    // The place on the shore nearest a point, or null where none is within the tolerance. Ties go to
    // the lower arc and then the earlier segment, not to whichever the index returns first: a point
    // at a vertex is as near to both segments there.
    public (Segment Segment, double Distance)? Locate(Coordinate point, double tolerance)
    {
        Envelope envelope = new Envelope(point);
        envelope.ExpandBy(tolerance);
        (Segment Segment, double Distance)? best = null;
        foreach (Segment segment in this.segments.Query(envelope))
        {
            double distance = DistanceComputer.PointToSegment(point, segment.Start, segment.End);
            if ((distance <= tolerance)
                && ((best == null)
                    || (distance < best.Value.Distance)
                    || ((distance <= best.Value.Distance)
                        && ((segment.Arc.Id, segment.Index).CompareTo((best.Value.Segment.Arc.Id, best.Value.Segment.Index))
                            < 0))))
            {
                best = (segment, distance);
            }
        }

        return best;
    }

    // Every segment of the shore that could touch the one between two points, in a fixed order.
    public IEnumerable<Segment> Query(Coordinate start, Coordinate end)
    {
        return this.segments.Query(new Envelope(start, end))
            .OrderBy(segment => segment.Arc.Id)
            .ThenBy(segment => segment.Index);
    }

    // The node at the point of a segment nearest the one given: the arc's own node or one of its
    // vertices where it is as good as there, and otherwise a new point on the segment.
    public Node GetNode(Segment segment, Coordinate point)
    {
        LineSegment line = new LineSegment(segment.Start, segment.End);
        Coordinate on = line.ClosestPoint(point).Copy();
        int index = segment.Index;
        double along = 0.0;
        if (on.Distance(segment.Start) <= Grid)
        {
            on = segment.Start;
        }
        else if (on.Distance(segment.End) <= Grid)
        {
            on = segment.End;
            ++index;
        }
        else
        {
            along = on.Distance(segment.Start);
        }

        // By coordinate as well as by position, since the coast carries a few points twice over at
        // the end of an arc.
        if (on.Equals2D(segment.Arc.StartNode.Coordinate))
        {
            return segment.Arc.StartNode;
        }

        if (on.Equals2D(segment.Arc.EndNode.Coordinate))
        {
            return segment.Arc.EndNode;
        }

        if (!this.cuts.TryGetValue(segment.Arc, out List<Cut>? made))
        {
            made = [];
            this.cuts.Add(segment.Arc, made);
        }

        int existing = made.FindIndex(cut => (cut.Index == index) && (Math.Abs(cut.Along - along) <= Grid));
        if (existing >= 0)
        {
            return made[existing].Node;
        }

        Node node = this.arcGraph.AddNode(on);
        made.Add(new Cut(index, along, node));

        return node;
    }

    // Cuts the arcs, in the graph and in its faces.
    public ArcSplits Apply()
    {
        Dictionary<Arc, IReadOnlyList<Arc>> pieces = [];
        List<(Coordinate Start, Coordinate End, IReadOnlyList<Coordinate> Between)> inserted = [];
        foreach ((Arc arc, List<Cut> made) in this.cuts.OrderBy(pair => pair.Key.Id))
        {
            Coordinate[] coordinates = arc.GetFullCoordinates();
            List<Arc> parts = [];
            Node start = arc.StartNode;
            int from = 1;
            foreach (Cut cut in made.OrderBy(cut => cut.Index).ThenBy(cut => cut.Along))
            {
                // A cut at a vertex takes that vertex for its node, so the piece before it stops one
                // short of it.
                int to = cut.Along > 0.0 ? cut.Index + 1 : cut.Index;
                parts.Add(this.AddPiece(arc, start, cut.Node, coordinates[from..Math.Max(from, to)]));
                start = cut.Node;
                from = cut.Index + 1;
            }

            parts.Add(this.AddPiece(arc, start, arc.EndNode, coordinates[from..^1]));
            pieces.Add(arc, parts);
            inserted.AddRange(
                made.Where(cut => cut.Along > 0.0)
                    .GroupBy(cut => cut.Index)
                    .OrderBy(group => group.Key)
                    .Select(
                        group => (coordinates[group.Key], coordinates[group.Key + 1],
                            (IReadOnlyList<Coordinate>)[.. group.OrderBy(cut => cut.Along).Select(cut => cut.Node.Coordinate)])));
        }

        ArcSplits splits = new ArcSplits(pieces, inserted);

        // The pieces were added to the graph as they were made, and applying the splits puts them in
        // the place of the whole arcs.
        HashSet<Arc> fresh = [.. pieces.Values.SelectMany(parts => parts)];
        Arc[] before = [.. this.arcGraph.Arcs.Where(arc => !fresh.Contains(arc))];
        this.arcGraph.Arcs.Clear();
        foreach (Arc arc in before)
        {
            this.arcGraph.Arcs.Add(arc);
        }

        splits.Apply(this.arcGraph);

        return splits;
    }

    private Arc AddPiece(Arc arc, Node start, Node end, Coordinate[] interior)
    {
        return this.arcGraph.AddArc(arc.Kind, start, end, this.arcGraph.CoordinateSequenceFactory.Create(interior));
    }

    internal readonly record struct Segment(Arc Arc, int Index, Coordinate Start, Coordinate End);

    // Along is how far past the vertex the cut lies, and nothing for a cut at the vertex itself.
    private readonly record struct Cut(int Index, double Along, Node Node);
}