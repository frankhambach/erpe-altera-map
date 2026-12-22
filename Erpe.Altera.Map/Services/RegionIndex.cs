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

// Which region of a thematic map a point was drawn in, by even-odd: a ray from the point crosses
// the rings of the region around it an odd number of times. The drawings are filled that way, and it
// needs no polygon, which is as well: one climate zone is a path of 400,000 points that walks its
// own line twice in 2293 places, and no overlay takes it.
//
// Every region in one index, so that one ray asks them all.
internal sealed class RegionIndex
{
    private readonly double maximumX = double.NegativeInfinity;

    private readonly List<(int Region, Coordinate Start, Coordinate End)> segments = [];

    private readonly STRtree<int> index = new STRtree<int>();

    public RegionIndex(IReadOnlyList<RegionDrawing> regions)
    {
        for (int region = 0; region < regions.Count; ++region)
        {
            foreach (Coordinate[] ring in regions[region].Rings.Select(ring => ring.ToCoordinateArray()))
            {
                for (int i = 0; i < ring.Length; ++i)
                {
                    // The last point back to the first closes a ring that was not drawn closed, and
                    // is a segment of no length, which no ray crosses, where it was.
                    Coordinate start = ring[i];
                    Coordinate end = ring[(i + 1) % ring.Length];
                    if (start.Y.Equals(end.Y))
                    {
                        continue;
                    }

                    this.index.Insert(new Envelope(start, end), this.segments.Count);
                    this.segments.Add((region, start, end));
                    this.maximumX = Math.Max(this.maximumX, Math.Max(start.X, end.X));
                }
            }
        }
    }

    // The regions around the point, lowest first. One on a sound map, none where nothing was drawn.
    public IReadOnlyList<int> Find(Coordinate point)
    {
        if (point.X >= this.maximumX)
        {
            return [];
        }

        return
        [
            .. this.index.Query(new Envelope(point.X, this.maximumX, point.Y, point.Y))
                .Select(i => this.segments[i])
                .Where(segment => IsCrossedByRay(segment.Start, segment.End, point))
                .GroupBy(segment => segment.Region)
                .Where(crossings => (crossings.Count() % 2) == 1)
                .Select(crossings => crossings.Key)
                .Order(),
        ];
    }

    // The region whose line runs nearest the point, for land that nothing was drawn on or beside.
    // Every segment is asked, since it is not known how far there is to go and it is not asked often.
    public int FindNearest(Coordinate point)
    {
        return this.segments.MinBy(segment => DistanceComputer.PointToSegment(point, segment.Start, segment.End)).Region;
    }

    // Half-open in y, so that a ray through a vertex counts it for one of the two segments meeting
    // there and not both.
    private static bool IsCrossedByRay(Coordinate start, Coordinate end, Coordinate point)
    {
        return (start.Y > point.Y) != (end.Y > point.Y)
            && ((start.X + ((point.Y - start.Y) / (end.Y - start.Y) * (end.X - start.X))) > point.X);
    }
}