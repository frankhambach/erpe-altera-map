// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Models;

using System.Collections.Generic;

// A thematic map as it is drawn, before any of it is fitted to the land: the climate zones, say,
// each with its rings in the source map's coordinates.
public sealed record ThematicDrawing(string Name, IReadOnlyList<RegionDrawing> Regions);