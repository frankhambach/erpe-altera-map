// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Models;

using System;
using System.Collections.Generic;

// Lines rather than rings: runs of arcs that bound nothing on their own, written into a topology
// as a LineString or a MultiLineString over the same arcs as the polygons. Each line is walked the
// way it is to be written, and the writer leaves the direction of every arc in it as it is given.
public sealed class Linework(string id, IEnumerable<DirectedArc[]> lines)
{
    public string Id { get; } = id;

    public IReadOnlyList<DirectedArc[]> Lines { get; } = [.. lines ?? throw new ArgumentNullException(nameof(lines))];
}
