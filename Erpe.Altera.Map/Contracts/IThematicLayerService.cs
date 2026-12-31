// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Contracts;

using System.Collections.Generic;

using Erpe.Altera.Map.Models;

using Svg;

// Maps of something other than countries over the same land: climate zones, or the regions of plants
// and animals. The land is the country map's and is not up for discussion: a thematic map says only
// where one of its regions ends and the next begins.
public interface IThematicLayerService
{
    // The regions of a thematic map, from the one group in it whose identifier ends in _Shapes.
    ThematicDrawing Read(string name, SvgDocument document);

    // The regions of every drawing as shapes over the land's own arcs, which cover the land without
    // a gap and leave the lakes out. Run once the land is assembled, since it reads the owners of
    // its faces, and it cuts the land's shores and rim where a border between two regions meets
    // them: arcGraph has the pieces afterwards, and everything else made of its arcs has to be
    // taken through the splits that are returned.
    (ArcSplits Splits, IReadOnlyList<ThematicLayer> Layers) Assemble(
        IReadOnlyList<ThematicDrawing> drawings,
        ArcGraph arcGraph);
}