// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Models;

using System.Collections.Generic;

using NetTopologySuite.Geometries;

// One region of a thematic map as it is drawn. The rings are filled even-odd, so which of them is
// a hole in which is for the reader to work out and is nowhere said.
public sealed record RegionDrawing(string Name, IReadOnlyList<CoordinateSequence> Rings);