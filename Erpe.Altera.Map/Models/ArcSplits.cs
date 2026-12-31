// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Models;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

using NetTopologySuite.Geometries;

// Arcs of the land that were cut where a thematic border meets them, and what to put in their
// place. The land is assembled before any of them is cut, so everything made of the whole arcs has
// to be told: the rings, the faces and the graphs here, by the arcs, and the polygons once they
// are unprojected, by the coordinates in Inserted.
//
// The polygons separately and later, because the same shore is held in more than one set of
// coordinates until then. A zone beside land taken round the rim carries a copy of its coast put
// where the land lies, and only in longitude and latitude are the two the same numbers.
public sealed class ArcSplits(
    IReadOnlyDictionary<Arc, IReadOnlyList<Arc>> pieces,
    IReadOnlyList<(Coordinate Start, Coordinate End, IReadOnlyList<Coordinate> Between)> inserted)
{
    // The segments that gained a point, with the points in the order they come between the two. A cut
    // at a vertex the arc already had puts in nothing and is not here.
    public IReadOnlyList<(Coordinate Start, Coordinate End, IReadOnlyList<Coordinate> Between)> Inserted { get; } =
        inserted;

    // Each arc that was cut with its pieces, from its start to its end.
    public IReadOnlyDictionary<Arc, IReadOnlyList<Arc>> Pieces { get; } = pieces;

    public DirectedArc[] Apply(IEnumerable<DirectedArc> ring)
    {
        ArgumentNullException.ThrowIfNull(ring);

        List<DirectedArc> result = [];
        foreach (DirectedArc directed in ring)
        {
            if (!this.Pieces.TryGetValue(directed.Arc, out IReadOnlyList<Arc>? parts))
            {
                result.Add(directed);
                continue;
            }

            result.AddRange(
                (directed.IsReversed ? parts.Reverse() : parts).Select(part => new DirectedArc(part, directed.IsReversed)));
        }

        return [.. result];
    }

    public Face Apply(Face face)
    {
        ArgumentNullException.ThrowIfNull(face);

        if (!face.Holes.Prepend(face.Shell).Any(ring => ring.Any(directed => this.Pieces.ContainsKey(directed.Arc))))
        {
            return face;
        }

        return new Face(
            face.Id,
            [.. this.Apply(face.Shell)],
            [.. face.Holes.Select(hole => ImmutableArray.Create(this.Apply(hole)))])
            {
                LongitudeOffset = face.LongitudeOffset,
                Owner = face.Owner,
            };
    }

    public void Apply(IEnumerable<Country> countries)
    {
        ArgumentNullException.ThrowIfNull(countries);

        foreach (IList<Shape> shapes in countries.Select(country => country.Shapes))
        {
            for (int i = 0; i < shapes.Count; ++i)
            {
                shapes[i] = new Shape(shapes[i].Id, shapes[i].Polygon, shapes[i].Rings.Select(this.Apply));
            }
        }
    }

    // The whole arcs taken out of a graph and their pieces put in. Out as well as in, since an arc
    // left beside its own pieces would have a say in what simplification drops.
    public void Apply(ArcGraph arcGraph)
    {
        ArgumentNullException.ThrowIfNull(arcGraph);

        if (this.Pieces.Count == 0)
        {
            return;
        }

        Arc[] arcs = [.. arcGraph.Arcs];
        arcGraph.Arcs.Clear();
        foreach (Arc arc in arcs.SelectMany(
                     arc => this.Pieces.TryGetValue(arc, out IReadOnlyList<Arc>? parts) ? parts : [arc]))
        {
            arcGraph.Arcs.Add(arc);
        }

        for (int i = 0; i < arcGraph.Faces.Count; ++i)
        {
            arcGraph.Faces[i] = this.Apply(arcGraph.Faces[i]);
        }
    }
}