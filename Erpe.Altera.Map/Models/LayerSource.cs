// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Models;

using System.IO;

// A thematic map to read beside the country map, and the name its layer is written under.
public sealed record LayerSource(string Name, FileInfo File);