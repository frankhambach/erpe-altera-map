// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Services;

using System;
using System.Collections.Generic;
using System.Linq;

using Erpe.Altera.Map.Models;

using NetTopologySuite.Geometries;

// Gives away the patches of a thematic map that belong to nobody or are too small to keep. A patch
// is what one region covers in one piece: the faces of it that touch along a border, which is one
// face nearly always, and it goes to the neighbour it has the longest border with.
//
// A patch with no neighbour stays, whatever its size, since it is an island and there is nothing
// beside it to give it to. So does the largest patch of each region, so that none goes missing from
// the map for being small.
internal sealed class PatchMerger
{
    private readonly double[] areas;

    private readonly Dictionary<int, double>[] borders;

    private readonly IList<Face> faces;

    private readonly List<int>[] members;

    private readonly int[] parents;

    private PatchMerger(IList<Face> faces)
    {
        this.faces = faces;
        this.areas = [.. faces.Select(GetArea)];
        this.borders = [.. faces.Select(_ => new Dictionary<int, double>())];
        this.members = [.. faces.Select((_, i) => new List<int> { i })];
        this.parents = [.. faces.Select((_, i) => i)];
    }

    // Returns how many patches nobody had claimed and how many were too small, and how much ground
    // each kind came to.
    public static (int Unclaimed, double UnclaimedArea, int Small, double SmallArea) Merge(IList<Face> faces, double minimumArea)
    {
        PatchMerger merger = new PatchMerger(faces);
        merger.Connect();
        (int unclaimed, double unclaimedArea) = merger.Merge(patch => merger.faces[patch].Owner == null);
        HashSet<int> largest =
        [
            .. merger.GetPatches()
                .Where(patch => faces[patch].Owner != null)
                .GroupBy(patch => faces[patch].Owner)
                .Select(
                    patches => patches.OrderByDescending(patch => merger.areas[patch]).ThenBy(patch => patch).First()),
        ];
        (int small, double smallArea) = merger.Merge(
            patch => (merger.areas[patch] < minimumArea) && !largest.Contains(patch));

        return (unclaimed, unclaimedArea, small, smallArea);
    }

    private static double GetArea(Face face)
    {
        return Math.Abs(face.Shell.GetCoordinates().GetSignedArea())
            - face.Holes.Sum(hole => Math.Abs(hole.GetCoordinates().GetSignedArea()));
    }

    private static double GetLength(Arc arc)
    {
        Coordinate[] coordinates = arc.GetFullCoordinates();
        double length = 0.0;
        for (int i = 1; i < coordinates.Length; ++i)
        {
            length += coordinates[i].Distance(coordinates[i - 1]);
        }

        return length;
    }

    // The length of border between every two faces, and faces of one region side by side made one
    // patch. Not across the rim, whose two sides are the far ends of the map.
    private void Connect()
    {
        Dictionary<DirectedArc, int> sides = [];
        for (int i = 0; i < this.faces.Count; ++i)
        {
            foreach (DirectedArc directed in this.faces[i].Holes.Prepend(this.faces[i].Shell).SelectMany(ring => ring))
            {
                sides[directed] = i;
            }
        }

        foreach ((DirectedArc directed, int one) in sides.Where(
                     pair => !pair.Key.IsReversed && (pair.Key.Arc.Kind != ArcKind.Rim)))
        {
            if (sides.TryGetValue(new DirectedArc(directed.Arc, true), out int other) && (one != other))
            {
                double length = GetLength(directed.Arc);
                this.borders[one][other] = this.borders[one].GetValueOrDefault(other) + length;
                this.borders[other][one] = this.borders[other].GetValueOrDefault(one) + length;
            }
        }

        for (int i = 0; i < this.faces.Count; ++i)
        {
            this.JoinOwn(i);
        }
    }

    private int Find(int face)
    {
        while (this.parents[face] != face)
        {
            this.parents[face] = this.parents[this.parents[face]];
            face = this.parents[face];
        }

        return face;
    }

    private IEnumerable<int> GetPatches()
    {
        return Enumerable.Range(0, this.faces.Count).Where(face => this.parents[face] == face);
    }

    // Makes one patch of two, under the larger of them, so that the largest patch of a region is
    // still found under the number it was found under before.
    private int Join(int one, int other)
    {
        (int kept, int gone) =
            (this.areas[one], other).CompareTo((this.areas[other], one)) >= 0 ? (one, other) : (other, one);
        this.parents[gone] = kept;
        this.areas[kept] += this.areas[gone];
        this.members[kept].AddRange(this.members[gone]);
        this.members[gone].Clear();
        this.borders[kept].Remove(gone);
        this.borders[gone].Remove(kept);
        foreach ((int neighbour, double length) in this.borders[gone])
        {
            this.borders[kept][neighbour] = this.borders[kept].GetValueOrDefault(neighbour) + length;
            this.borders[neighbour].Remove(gone);
            this.borders[neighbour][kept] = this.borders[kept][neighbour];
        }

        this.borders[gone].Clear();

        return kept;
    }

    // Joins a patch to every neighbour of the same region.
    private void JoinOwn(int face)
    {
        int patch = this.Find(face);
        while (true)
        {
            int own = this.borders[patch]
                .Keys.Where(neighbour => this.faces[neighbour].Owner == this.faces[patch].Owner)
                .DefaultIfEmpty(-1)
                .Min();
            if (own < 0)
            {
                return;
            }

            patch = this.Join(patch, own);
        }
    }

    // The smallest first, so that a patch among several as small is offered what they have become
    // rather than what they were.
    private (int Count, double Area) Merge(Func<int, bool> isWanted)
    {
        PriorityQueue<int, (double Area, int Patch)> queue = new PriorityQueue<int, (double Area, int Patch)>();
        foreach (int patch in this.GetPatches().Where(isWanted))
        {
            queue.Enqueue(patch, (this.areas[patch], patch));
        }

        int count = 0;
        double area = 0.0;
        while (queue.TryDequeue(out int patch, out (double Area, int Patch) queued))
        {
            // One that has grown since it was queued is asked again at its new size.
            if ((this.parents[patch] != patch) || !isWanted(patch))
            {
                continue;
            }

            if (this.areas[patch] > queued.Area)
            {
                queue.Enqueue(patch, (this.areas[patch], patch));
                continue;
            }

            int[] neighbours = [.. this.borders[patch].Keys.Where(neighbour => this.faces[neighbour].Owner != null)];
            if (neighbours.Length == 0)
            {
                continue;
            }

            int best = neighbours.OrderByDescending(neighbour => this.borders[patch][neighbour])
                .ThenBy(neighbour => neighbour)
                .First();
            ++count;
            area += this.areas[patch];
            foreach (int member in this.members[patch])
            {
                this.faces[member].Owner = this.faces[best].Owner;
            }

            this.JoinOwn(patch);
        }

        return (count, area);
    }
}