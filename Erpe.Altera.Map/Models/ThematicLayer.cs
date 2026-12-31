// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Models;

using System.Collections.Generic;

// A thematic map fitted to the land. The graph is its own, with the land graph's shores and rim in
// it and the borders between its regions, and its faces are the land's alone: water is taken out.
// The regions are countries only in that they are shapes made of arcs with a name, which is all
// that 7a and everything after it asks of one.
public sealed record ThematicLayer(string Name, ArcGraph Graph, IReadOnlyList<Country> Regions);