# CLAUDE.md

Guidance for working in this repository.

## What this is

A .NET 9 CLI (`erpe-altera-map`) that turns an Atlas Altera SVG world map into GeoJson and TopoJSON. One command, `convert`. See `README.md` for usage and the files it writes.

The goal is a **planar partition**: a border exists once, and both countries either side of it are built from the very same `Coordinate` objects. Every design decision follows from that. In particular, geometry is **never** repaired by overlay — no `Union`, `Buffer(0)` or snapping to fix up shared edges — because a general overlay re-nodes its input and writes a new edge wherever it decides two are not quite the same. That one change, replacing a union with a walk over the arcs, took the unaccounted boundary from 5,567 segments to 2.

## How the conversion works

The input is not a partition. The drawn country shapes overlap, leave gaps, and each carries its own version of every border it shares. The pipeline throws those versions away and rebuilds the map from a graph of **arcs** — lines between **nodes** where three or more of them meet — so that a border is one arc with a country on each side.

Everything until 7b happens in **SVG coordinates**, on the fixed precision grid `Program.cs` installs; both are conventions rather than choices a new step may revisit, and the section below says why. `Program.cs` also wires the services through `Microsoft.Extensions.DependencyInjection`.

### The steps, and what implements each

`Commands/ConvertCommand.HandleAsync` runs the whole pipeline in this order. **The numbers are the labels the code comments use**, so a comment that says "3c has already filled the slits" or "5a mints identifiers as it splits" means the rows below.

| | What happens | Where |
| --- | --- | --- |
| **1** | **Read the drawing.** | |
| 1a | Approximate curves and `<line>`, `<rect>`, `<polygon>` as lines, De Casteljau at 0.01 units | `SvgApproximationService.Approximate` |
| 1b | Drop linework under 0.1 units — a length filter, because a point count throws away a legitimate two-point segment and keeps a sub-pixel speck | `SvgApproximationService` |
| 1c | Leave out an element the author hid; `display="none"` says it is not part of the map | `SvgElementExtensions.IsDrawnLinework` |
| 1d | Read `Border_Tracers` and `Substate_Tracers` into arcs on shared nodes, both layers into one graph | `TracerService.AddArcs` |
| 1e | Build the drawn country polygons: snap, close each sub-path, unloop self-intersections, polygonize | `CorrectionService.Snap`, `TopologyService.Close` → `Unloop` → `Polygonize` |
| 1f | Tie each group under `Substate_Shapes` to the country whose shape contains its substates, and make that country a federation of them. It keeps its own name — Ocarasta, not Grand Praire Confederacy — and its shape is never used again: a federation is its substates | `ConvertCommand.GetFederations` |
| **2** | **Cut out what a tracer draws twice.** | `CorrectionService.Collapse` |
| 2a | Cut a needle: a stretch a tracer draws out and back along itself, which no face can lie on one side of | `RemoveNeedles` |
| 2b | Collapse a stretch that repeats *another* tracer onto the copy that is kept, leaving the ends loose for step 4 | `FindDuplicates`, `ApplyRemovals` |
| **3** | **Build the coastline.** | `CoastlineService.AddArcs` |
| 3a | Union the unitary states' and the substates' polygons into the landmass, never a federation's own shape. The two drawings of one coast disagree by a hair in thousands of places, and taking the coast from the federation while the faces went to the substates left islets no substate claimed | `UnaryUnionNG` |
| 3b | Take each shell as one closed coast arc, whole; step 5 splits it where a tracer meets it | `AddArc(ArcKind.Coast)` |
| 3c | Fill a slit: a gap between two shapes that reaches the sea is not a hole but a cut in the shell, and the ground beside it would otherwise be enclosed by nothing | `FillSlits` |
| 3d | Divide each hole at its necks where a border lies at them, then tell a lake from a gap piece by piece — by hydraulic radius, and by whether a border runs the piece's whole length — and keep the lake as its own kind of arc. A gap between two substates that runs into a lake is the same hole as the lake, and judged whole it lost three lakes | `SplitAtNecks`, `GetAreaToLengthRatio`, `GetTracerCrossing` |
| 3e | Cut the needles out of the coast and lake rings, where two shapes disagree about the water's edge by a hair | `RemoveNeedles` |
| 3e' | Close the wedges: where one shape's coast overshoots along the other's and doubles back, a hair off it, the water between is up to 7 km deep and metres wide. 3c and 3e ask for a vertex coming back to a vertex, and here the tip lies opposite the middle of a segment. Then carry a border that ended at the far end of one out to its mouth | `CloseWedges`, `LeadTracers` |
| 3f | Cut a tracer back to the lake shore, since a border drawn across water would shave a sliver off the lake | `ClipTracers` |
| 3g | Cut a tracer off the sea shore where it was drawn along it, and drop what is left seaward | `ClipShoreRuns` |
| **4** | **Weld the loose ends.** | `CorrectionService.Weld` |
| 4a | Merge ends within 0.5 units into one node, with union-find so a chain resolves whole | `MergeLooseEnds` |
| 4b | Drop the arcs that merging collapses, before the splitting runs, so their ends become loose again | `RemoveCollapsedArcs` |
| 4c | Thread an end into the arc it reaches within 3 units, splitting that arc at a new node, which takes the place of the vertex beyond it. The vertex a ring starts at is no exception: kept as well, the ring ran out to the end and back. The dominant case by seven to one | `FindSplit`, `ApplySplits` |
| 4d | Express a split that lands on a vertex against *that* vertex, or the next one along is discarded. Ties go to the lower identifier, never to the index's order | `CreateSplit`, `IsPreferred` |
| 4e | Report an end that reaches nothing rather than guessing — reaching further invents a border | `Weld` |
| 4f | Apply the tolerance to ends only, never to interior vertices, which would staircase real coastline | `Weld` |
| 4g | Add the rim — the antimeridian, traced from the projection down both edges and carried a unit past each pole — as `ArcKind.Rim`. After welding, so no end is threaded into a line nobody drew | `RimService.AddArcs` |
| **5** | **Node and trace the faces.** | `TopologyService.BuildFaces` |
| 5a | Node the crossings, making each crossing point precise. This mints new arc identifiers. Then keep only the stretches of rim over land, by even-odd against the coast and lake shores | `NodeCrossings`, `RemoveRimOverWater` |
| 5b | Contract the arcs the grid cannot represent and merge nodes that share a coordinate exactly | `ContractDegenerateArcs`, `MergeCoincidentNodes` |
| 5c | Drop an arc that is another arc drawn a second time, told by the sliver the two enclose. Against the rim the test is 0.01 rather than 0.15 and the rim is the one kept: that cuts the hairlines where Antarctica's coast is the drawn rim, and leaves land drawn past the rim to 5i | `RemoveDuplicateArcs`, `GetMaximumSliverRadius` |
| 5d | Drop a closed arc that leaves its node and comes back along its own line, where both half-edges claim one direction | `RemoveRetracedArcs` |
| 5e | Prune an arc with nothing on the far end of it — an overshoot past a crossing encloses nothing | `RemoveDanglingArcs` |
| 5f | Trace every ring by walking half-edges: at each node, one step clockwise from the way back | `TraceRings` |
| 5g | Assign the outlines — which rings are faces and which bound the ocean — and check the total against what the coastline encloses | `AddFaces` |
| 5h | Report the arcs that separate nothing: both sides in one ring means a chain that never closed | `ReportSeparatingNothing` |
| 5i | Give each face beyond the rim the offset that takes it round the globe, or leave it out where its far side is ground already drawn — the halves of Chukcha and Mammoth Island, which overshoot onto each other | `RimService.Wrap` |
| **6** | **Assign the faces to countries.** | `FaceAssignmentService.Assign` |
| 6a | Tell water from land by what bounds a face, not by how it nests: a face bounded only by lake shore is water — unless it has land on every side and is too thin to be a lake, a speck 5a's rounding closed where lake shore lines cross, which is land and goes on to 6b and 6c | `Assign`, `GetWater` |
| 6b | Claim a face by how much of it a country covers, matching faces to countries rather than to single shapes | `Assign` |
| 6c | Absorb an unclaimed land face into the neighbour it shares the most border with | `Assign` |
| **7** | **Assemble and write.** | |
| 7a | Dissolve each country by **walking the arcs** that bound its faces — never by unioning them. The rim is never dissolved, so a country it crosses comes out as a shape either side | `AssemblyService.Assemble`, `TopologyService.DissolveFaces` |
| 7a' | Give each wrapped shape its own copy of the rim arcs it meets, since the two sides are written 360 degrees apart, and return each arc's offset | `RimService.Twin` |
| 7b | Unproject, memoized per SVG coordinate, so both sides of a border get literally the same numbers. The rim goes into the memo first at exactly ±180, and a wrapped shape's offset is added after the memo. Nothing is clamped, and nothing is put on the precision grid: in degrees its 0.0001 is 11 m, coarser than 7c | `ConvertCommand.Unproject`, `UnprojectRim`, `WinkelTripelProjectionService` |
| 7c | Round to six decimals, not four: four is coarser than the noding grid and would put distinct nodes on top of each other. The writer rounds a copy, since the coordinates it is handed are the shapes' own and every later pass reads them | `ConvertCommand.Round` |
| 7d | Turn every ring the way RFC 7946 asks, decided in output coordinates | `ConvertCommand.Orient`, `RingExtensions.GetWinding` |
| 7e | Leave out a ring that encloses nothing as written, and a country left with no ring | `ConvertCommand.Filter` |
| 7f | For the coarse outputs, simplify once per arc and drop by coordinate value, so both sides lose the same vertices | `SimplificationService.SelectRemoved` |
| 7g | Raise the arcs' floors and simplify again until no ring that enclosed ground comes out enclosing nothing | `SelectRemoved`, the fixpoint |
| 7h | Write the GeoJson, and the same partition as a topology sharing one set of arcs: the national layer split into `Unitary States` and `Federated States`, the substates as `Federal States`, the `Exclusive Economic Zones`, and `Landmasses` — every face anyone owns walked as one country after the national layer, so that each landmass is a polygon of the land's own arcs with its lakes as holes, cut at the rim like the countries | `ConvertCommand.WriteGeoJsonAsync`, `GetTopoJsonLayers`, `IAssemblyService.Assemble`, `TopoJsonService.WriteAsync` |
| **8** | **Verify.** | `VerificationService.VerifySharing` |
| 8a | Count every segment of the output and check each inland one is used exactly twice, from opposite sides, with the same coordinates | `VerifySharing` |
| 8b | Account for the segments used once — coast, lake shore, or the edge of a face left out — and report what is left | `VerifySharing` |
| 8c | Count the land and the economic zones together the same way: every coast and lake shore used twice now, by the land and by the zone beside it. What may have one side is the zones' outer limit, the rim, the edge of a face left out, and a shore no zone lies beside, which is listed by country and place | `VerifySharing`, `ConvertCommand.GetShoresWithoutZone` |
| 8d | Ask whether a point inside each shape of the land lies inside a zone, and the other way round — an island a zone has no hole for has its coast used once like any other coast, and 8c cannot see it | `VerifyDisjoint` |

Step 6 runs once, over the countries the map is finally made of: the unitary states and the substates, with unclaimed faces absorbed into a neighbour of either kind. 7a then runs once per layer: the substates are assembled while the faces carry them, every substate's face is handed to its federation, and the national layer is assembled from that. From 7b on the two are carried together, and each output is written three times over — the national layer, the substate layer and the two combined, which is unitary states and substates and is a partition of the land like the other two. Steps 7e to 8 then repeat at tolerances of 0.001, 0.01 and 0.1 for the coarse outputs, written as `-high`, `-medium` and `-low`.

`--debug-svg` writes seven files, and one more of its faces for each thematic layer, in the coordinates of the source map, framed on its own view box, through `IDiagnosticsService`: the arcs before and after face tracing, every face, and the faces left out; and for the economic zones their boundaries as found, before they are cut back to the water (`-zones`), the sea graph's arcs (`-water`) and its faces once the land's are taken out (`-sea`). Both arc files are written because 5a mints new identifiers as it splits arcs at their crossings, so anything the later reports name by number is absent from the earlier file.

### The economic zones

Each unitary state and each substate with a shore is given its exclusive economic zone: the water within 200 nautical miles, 370.4 km, of its shores on a sphere of 6371 km, divided from its neighbours' by median lines. Lakes are water like the sea, and a lake two countries share is divided between them the same way. There is no threshold below which an islet goes without a zone. A federation has none of its own: its substates' zones are its zone.

The zones are drawn **between the two assemblies of 7a** — after the faces are assigned and the substates assembled, before each substate's faces are handed to its federation — since that is the one point at which every face carries the unitary state or the substate whose shore it is. From 7b on they are carried with the land.

The rows have no numbers: no comment names a zone step by one, and each says which method it is about instead.

| What happens | Where |
| --- | --- |
| **Shores.** | |
| Take every coast and lake shore arc with land on exactly one side as a shore of the country behind it, in longitude and latitude, with the face's offset where the land was taken round the rim. An arc with land on both sides is no shore | `ConvertCommand.GetShores` |
| **Boundaries, on the sphere.** | `EconomicZoneService.GetBoundaries` |
| Sample every shore every kilometre along the sphere, placed on the drawn segment and then unprojected. Not at the node of an open arc, which two countries share: there a pair of samples at 1 m, 2 m, 4 m and on, each pair exactly the same distance from the node, so that the median between two countries leaves the shore where their border meets it; and a sample at each corner of the shore within that reach | `Sample`, `GetOffsets`, `GetCornerOffsets`, `ShoreLine.LocateFromStart` |
| Triangulate: Delaunay on the stereographic image of the samples from the point of open ocean furthest from any shore, which is spherical Delaunay exactly, with a ring of 32 sentinels about that point and the samples put in along a Hilbert curve | `FindPole`, `AddSentinels`, `Triangulation` |
| Resample a stretch of shore where its samples are spaced more than half as far apart as the nearest sample of another country, at a quarter of that distance, down to channels 0.05 km wide. Narrower than that is two shapes disagreeing about the shore, and is reported | `FindUnresolved`, `Refine`, `FindSlivers` |
| Read the Voronoi diagram off the triangulation. A median line is an edge between samples of two countries, cut to the limit in closed form, cos d = cos h cos t; the limit is each sample's circle of 370.4 km where it lies inside the sample's own cell | `Diagram.AddMedians`, `AddLimits` |
| Chain the pieces into boundaries that run between points where something changes, drop vertices lying on top of the one before, and give each boundary its two sides by the length of it each piece speaks for | `Diagram.Chain`, `Thin`, `GetSides` |
| **Cut back to the water.** | `EconomicZoneService.AddArcs` |
| Cut each boundary at the antimeridian at exactly ±180, project it into the source map, and record the longitude and latitude of every point for 7b | `SplitAtAntimeridian`, `ZoneGraph.Geographic` |
| Keep the runs over water, by even-odd against the coast and lake shores, asked only where a segment touches the shore. A segment that crosses the shore with water at both ends has passed over land and ends the run | `WaterCut.Classify`, `ShoreIndex` |
| Fix a median line's end to the land graph's own node where its two countries' shores meet — within 0.05 units of where it crosses the shore, or within 0.25 where the way there crosses no shore — or, within 1.5, up the middle of the water between the two shores where one of them doubles back in front of the node; and otherwise leave it loose and report it | `WaterCut.Anchor`, `FindWay`, `GetMeetings` |
| **The sea graph.** | `ZoneAssemblyService.Assemble` |
| Put in the shores and the rim over land, which are the land graph's own arcs and are never changed; a copy of every shore of land taken round the rim, put where the land lies; and the rim over water, cut at every node it has to meet | `AddWrapped`, `AddRim` |
| Trace the faces and give each the owner its boundary speaks for, by length: a shore says land if walked the way the land walks it and its country if the other way, a median line the country on that side, a limit its country or the high seas. The land faces are taken out | `ITopologyService.TraceFaces`, `Assign`, `Vote` |
| Assemble each zone by walking the arcs, as 7a does the land, and swap every copy in it back for the land's own arc | `IAssemblyService.Assemble` |
| **Written** with the land: 7b takes the boundaries' points back as recorded and the rim over water at exactly ±180, 7e to 7h filter, simplify and write them as `map-zones*.json` and an `Exclusive Economic Zones` object in every topology, and 8c and 8d check them against the land | `ConvertCommand.HandleAsync` |

Three things about it that are easy to get wrong:

* **The source map mirrors left and right.** A `ZoneBoundary` says which country is on its left and its right as it runs in longitude and latitude, east and north. The source map's y runs down the page, so the face to the left of an arc in the map is the zone to the *right* of its boundary.
* **The boundaries are found in degrees and cut in the source map.** On the sphere because a distance is a distance there, as unit vectors (`SphereVector`) so nothing has a pole or a seam; in the source map's units because what they are cut against is the land as drawn, and every tolerance above is a drawing's.
* **The sea graph is a graph of its own with the land's arcs in it.** It is made with `new ArcGraph(arcGraph)`, which shares the identifiers, so no arc of the sea can be mistaken for one of the land in a report or a debug file; and nothing in it nodes, merges or prunes, since that would change the land's arcs.

### The thematic layers

`--layer "<name>=<file>"`, any number of times, adds a thematic map to the four topologies as an object of its own, and to nothing else: there is no GeoJson of it. The coast and the lakes are the country map's, and what a thematic map has drawn there is thrown away. Without the option a run writes what it wrote before there was one, byte for byte.

It runs **after the economic zones and the landmasses are assembled and before 7a'**. Cutting the shore before the zones would move them, since they are sampled along each shore arc by arc. So what was made of the whole arcs has the pieces put in afterwards: the shapes' rings by `ArcSplits.Apply`, and their polygons once unprojected.

| What happens | Where |
| --- | --- |
| Read the one group whose identifier ends in `_Shapes`, a region per `data-name`, or per identifier less the level at its end. Nothing of the levels above is read | `ThematicLayerService.Read` |
| Lay the regions' outlines on each other, each segment once, drop what runs along the shore within 0.002 units, and string the rest into arcs of `ArcKind.Region`, ending at every point on the shore | `ThematicBorders.AddChains` |
| Node the borders against each other and nothing else, bring their ends to the shore, cut them wherever they cross it, and drop what is over water and what ends on nothing | `ThematicBorders.Fit`, `ITopologyService.NodeArcs` |
| Cut the shore once for every map together. A cut adds a point on the segment that is there and moves none | `ShoreSplitter` |
| Trace each map in a graph of its own, `new ArcGraph(arcGraph)` with the land's coast, lake and rim arcs in it, and keep the faces on the side of the shore the land's own faces walk | `ThematicLayerService.RemoveWater` |
| Give each face the region a point inside it lies in, even-odd as the maps are drawn; one in none to the neighbour it shares the most border with; and a patch below 0.1 square units likewise, but never an island or all a region has | `RegionIndex`, `PatchMerger` |
| Assemble the regions by walking the arcs, as 7a does, and carry them through 7b to 7h with the land | `IAssemblyService.Assemble` |
| Check that the arcs bounding the layer from one side are exactly those bounding the landmasses, beside the sharing check | `VerificationService.VerifyCoverage` |

Five things about it that were got wrong once:

* **What counts as shore when asking for water** is every arc that does not have land on both sides, and not only those with land on one. The coast of a face left out at the rim has it on neither, and without it 835 units of border in the rows of Chukcha and Mammoth Island were taken for water, which gave a sixth of West Arctic to Alaska with every check still passing. The checks see a gap or an overlap and not a wrong name; comparing each region's area with its source is what found it.
* **A border is cut where it crosses the shore beside its own end too.** One end of the climate map's 12,519 was brought to the wrong side of a corner of the coast and crossed it again 0.0006 units on, and the island it was on lost its largest face.
* **The two edges of the map are one meridian**, so a point put into the rim on one is found by its longitude and latitude on the other. A point goes only into a ring whose own arcs have it.
* **A cut shore is simplified whole as well as in its pieces**, and a coordinate goes only where both let it go. In pieces alone each went down to its own floor, and at 0.1 the countries lost 6520 points they keep without the layers, 560 of their rings more than half their area. The sharing checks saw nothing, since both sides lost the same.
* **A layer's borders are never noded against the countries' or another layer's.** They share the shore and nothing else, or every layer would put points into every other's borders.

### The models

* `Arc` — interior coordinates plus two *mutable* `Node` references, so welding can re-point an end without rebuilding anything. `GetFullCoordinates()` is start node + interior + end node. `IsClosed` is `StartNode == EndNode`. `ArcKind` is `Border`, `Substate`, `Coast`, `Lake` or `Rim`, in the sea graph also `Median` or `Limit`, and in a thematic map's graph also `Region`.
* `DirectedArc(Arc, bool IsReversed)` — a half-edge. `StartNode`/`EndNode` flip with `IsReversed`.
* `Face(Shell, Holes)` — rings of `DirectedArc`, with an `Owner` once step 6 has run and a `LongitudeOffset` of ±360 once 5i has found it beyond the rim.
* `ArcGraph` — the arcs, nodes and faces, and the only place identifiers are minted.
* `Country` holds `Shape`s, and a `Shape` carries both its `Polygon` and the `DirectedArc` rings it was walked from. That is what lets the TopoJSON fall out of the graph rather than be recovered by comparing coordinates.
* `Shore` — a coast or lake shore arc with its country, its coordinates in longitude and latitude, its face's offset and which way the land walks it. `ZoneBoundary` — a median line or a stretch of limit in longitude and latitude, with its two countries and which is on which side, a null right side being the high seas. `ZoneGraph` — the boundaries cut back to the water, as arcs of the sea graph, with the boundary each came from and the longitude and latitude each point was projected from.
* `ThematicDrawing` — a thematic map as drawn, its regions as rings. `ThematicLayer` — the same fitted to the land: its graph and its regions, which are `Country` objects like any other. `ArcSplits` — the pieces each shore arc was cut into, and the points put into it.
* `RingExtensions` — the single winding rule. `GetWinding()` answers 1 / −1 / 0, the 0 meaning "encloses nothing" within a band of 1e-12. **Both writers go through it** so neither can disagree with the other about a ring.

The recurring discriminator across the whole pipeline is the **hydraulic radius**, area over perimeter: it has units of length and scales linearly, so it measures thinness and smallness at once and needs no separate area test. It tells lakes from gaps, real rings from slivers, needles from shapes, and collapsed stubs from corners.

## Build, run, test

```bash
C:/Users/frank/.dotnet/dotnet.exe build Erpe.Altera.Map/Erpe.Altera.Map.csproj -v q --nologo
C:/Users/frank/.dotnet/dotnet.exe test Erpe.Altera.Map.Tests/Erpe.Altera.Map.Tests.csproj --nologo -v q
C:/Users/frank/.dotnet/dotnet.exe run --project Erpe.Altera.Map/Erpe.Altera.Map.csproj --no-build -- \
  convert --in "C:/Users/frank/Downloads/Altera_Data_Generating_Map_20261014.svg" --out <dir>/map.json \
  --layer "Climate Zones=C:/Users/frank/Downloads/altera-climate-20261126-flat.svg"
```

A full run is about four minutes, a minute and a half of it the economic zones. Write outputs to the scratchpad, not into the repo.

**The test suite passes clean: 1091 tests, 0 failures.** It carried 44 failures for a long time — 43 `Unproject*` in `WinkelTripelProjectionServiceTests` and 1 `GetCoordinates*` in `SvgApproximationServiceTests` — but every one of them was a wrong expectation rather than a defect in the pipeline, and correcting them took the total from 1010 to 1008 by removing two tests that asserted nothing. **0 failing is the baseline now**; a failure is a real regression and none is expected, so do not wave one through as pre-existing, and say the total when reporting ("1091 passing, 0 failing").

## Conventions that will fail the build if ignored

* **Analyzers are errors.** `Erpe.Analyzers` brings StyleCop and Sonar. The ones hit most often: SA1117 (parameters all on one line or each on its own), SA1202/SA1204 (public before private, static before instance), SA1508/SA1513 (blank lines around braces), SA1118 (no multi-line argument), SA1210 (usings ordered), S1144 (no unused private member — so a helper must be used in the same change that adds it), S1244 (no `==` on doubles; use `.Equals` or a range), S3358 (no nested ternary), S6605 (`Array.Exists` over `Any`), S125 (no commented-out code), CA1062 (a public method validates its arguments), CA1859, CA2007, CA1822/S2325, VSTHRD110, CA1861.
* **Nearly every `.cs` file is UTF-8 with a BOM** — 53 of the 59 tracked ones — and the working tree uses CRLF throughout (`core.autocrlf` is on, so git stores LF either way). The six without one are `AssemblyInfo.cs`, `IAssemblyService.cs`, `ICorrectionService.cs`, `ITracerService.cs`, `TracerService.cs` and `SvgApproximationServiceTests.cs`; they never had one, so leave them as they are rather than tidying them in passing, and give a new file the BOM. `sed -i` and most scripted edits strip the BOM, convert the line endings, or both — as does the `Write` tool, which emits neither BOM nor CRLF. Check with `file <path>` after writing a file any way other than `Edit`: a lost BOM is a real change, and an LF working-tree copy makes git warn on staging. Markdown has no BOM.
* **Commits are signed.** Verify with `git log --show-signature -1`.
* **Correction happens in SVG coordinates**, right up to 7b. The defects being corrected are drawing errors: they are uniform in SVG units and vary by a factor of ten with latitude once unprojected, so a tolerance in degrees snaps far harder near the poles than at the equator. Do not move the unprojection earlier, and do not introduce a tolerance in degrees.
* **The precision grid is a resolution, not a tolerance.** `Program.cs` installs a global `PrecisionModel(10000.0)` — 0.0001 units, about 0.65 m here — and only the crossing points 5a makes are ever put on it; drawn coordinates come off the SVG as they are. Within one arc the grid says what is too small to have a direction. Between two nodes it says nothing: merging nodes a grid step apart was measured and joins chains the map never joined, taking the countries with no geometry from 6 to 18. It is never applied to degrees, where its 0.0001 is 11 m: `Unproject` once rounded onto it, a leftover from a pipeline that unprojected first, and every coordinate in the files had four decimals whatever 7c wrote.
* **Geometry is built, not repaired.** A new step that reaches for `Union`, `Buffer(0)` or a snap to tidy shared edges is the wrong step; walk the arcs instead.
* Comments carry the *reasoning and the measurement*, not a restatement of the code. This is the house style and it is why the comments are long. Every threshold says what was measured to choose it and what the figures either side of it were, because a threshold without that is a number nobody can safely change. Match it.

## Invariants to preserve

Breaking any of these is a regression even if the build and tests pass:

1. **Borders are shared exactly.** `IVerificationService.VerifySharing` runs in-pipeline per layer; inland segments must be used twice from opposite sides. Simplification decides **once per arc** and drops by coordinate value, which is what carries one decision to both sides. Never simplify a ring.
2. **A coordinate is removed only if every arc carrying it offers it up.** A minimum point count is a promise about one arc, and removing by value breaks it wherever two arcs share a coordinate.
3. **No ring that enclosed ground may come out enclosing nothing.** `ISimplificationService` raises the arcs' floors and simplifies again until none does.
4. **Rings are wound for RFC 7946** — counter-clockwise shells, clockwise holes, decided in *output* coordinates. The source map has y running down the page, so unprojecting turns every ring over. NetTopologySuite's serializer is told `RingOrientationOption.DoNotModify` because it gets this wrong: handed 0 clockwise shells it writes 3.
5. **The GeoJson and the TopoJSON agree**, geometry and direction, for every country.

## Working style this project expects

**Measure; do not reason and move on.** This is the single most useful habit here, because reasoning has given the wrong answer repeatedly — most sharply over the ring winding, where orienting before the serializer made the file *worse* and only instrumenting what went in against what came out found the cause. Before and after a change, run the pipeline and diff the reports; `cmp` on the written files is often the clearest evidence, and "byte-identical" is a real result worth reporting.

The productive technique for a bad face or a missing country is the **window dump**: take the country, log every arc, node, departure angle and ring around it, and follow the traversal step by step until it turns the wrong way. Nine cases were read that way and gave nine different causes, none of them guessable from the report that announced it.

Four traps worth knowing:

* **Stale binaries.** A build error means the run you just did used the old binary. Check the build succeeded before trusting a measurement — a `--no-build` run after a failed build has produced a whole misleading comparison this way.
* **Instrument, then revert.** Probes go in, get measured, and come out. Verify the tree afterwards with `git status --short`; the working tree normally carries only the user's own changes (a `stylecop.json` deletion and some untracked files).
* **Arbitrary tie-breaks are load-bearing.** Where two candidates are equidistant, or two arcs coincident, the answer has to come from the arcs' own identifiers and not from the order an index happens to return. An `STRtree`'s order changes whenever anything is added anywhere, and a tie decided by it moved borders hundreds of units away from the change that disturbed it.
* **The input file is edited in place under the same name.** It changed on 15 October between one measurement and the next, which invalidated a day's figures; check its timestamp before trusting a comparison against an earlier run.

## State and open items

Measured on `Altera_Data_Generating_Map 20261022.svg`, the export of 22 October. Note the space in the name where the earlier one had an underscore.

* **1225 countries** in the national layer, 365 substates in the substate layer and 1574 in the combined output, every one of them with geometry. 16 federations are made of their substates, four of them — Nunangats, Belgium, Ocarasta and Caribbea — not marked as federations in the country layer.
* **6954 faces** traced, covering 5,854,359.1 of the 5,855,115.7 square units the coastline encloses. 461 lakes, after the holes were divided at 4564 necks into 8788 pieces. 462 faces are left as water: the 461 lakes, and a loop of no area where a lake shore crosses itself, which is part of its lake and reaches no file. 2 unclaimed faces, both drawn gaps, are absorbed into their neighbours. The speck of lake shore at Michigan and Muskigumee that 6a was taught to take for land no longer arises, nor does a second loop: both came of wedges.
* **25 wedges are closed**, 7.93 units of line, the longest 2.23 and none more than 0.0202 units across its mouth, and 3 borders are carried to the mouth of theirs: Egypt and Katesh, Siam and Khumer, Orlamsquab and Natalia. Measured over the finished shores none more acute than 0.07 radians is left. It moves 3.9 of the land's 148.6 million square kilometres, most of it the four lakes whose first vertex moves with the weld
* **No arc separates nothing**, and no arc end is left loose.
* The sharing check, over 1,357,340 segments: 271,036 shared exactly from both sides, and **0 wound the same way, 0 used twice by one country, 0 used by three or more rings**. **0 segments are unaccounted for**, at every tolerance. The 3 there used to be were Bruni's islet inside Kuti, drawn with its node on Kuti's lake shore: placed by that vertex alone it was inside no face and Kuti was written over it, and an outline or a hole is now placed by the first of its vertices that lies on no other ring. The combined output is a partition as well — 0 segments used three times and 0 wound the same way, checked by reading the file — where it used to carry Nunangats on top of its own substates.
* **The economic zones of 1117 countries** — 6061 shores of unitary states and 704 of substates, 1,325,377 samples and 4476 more in 4 rounds of refinement — make 2737 median lines and 773 stretches of limit, cut back to 2844 arcs over water. 1079 median line ends are fixed to their node and none is left loose or has to be joined to it from further off, which 9 did before the wedges were closed; 0 zone arcs cross the shore or each other; the sea graph traces into 6967 faces with 1 outline bounding none, the map's own; the zones are 1726 shapes with 5169 holes, and no face is left out.
* **The land and the economic zones are one partition.** Over 2,919,029 segments, 1,287,714 are shared exactly and 0 are unaccounted for, at every tolerance, with 0 wound the same way and 0 used three times. 10 shore arcs of 97 segments have no zone beside them: Antarctica's coast along the edge of the map at the pole, and two coast arcs with land on both sides at Mukini and at Maranhao. No shape of the land or of the zones lies inside one of the other kind, of 8163.
* **Every ring survives every tolerance**: 6456 of 6456 in the national layer at 0.001, at 0.01 and at 0.1, the floor raised on 2 arcs, on 30 and on 180 to keep it so. At 0.1 the guarantee asks that a ring keep its winding and not only that it enclose something: two lakes made of lake shore alone came out inside out there, which only the landmasses showed, and keeping them the right way round took 51 arcs more when it was added. The economic zones' rings are protected as well, which is what takes it from 2 and 10: a floor raised on a coast to keep a zone a ring keeps the land beside it the same shape.
* **The landmasses are 5210 polygons with 461 holes**, one for each lake, at every tolerance. Their arcs are exactly the arcs the unitary states and the substates use once, each walked the same way, and they enclose the same area. Nothing reports this; it is checked by reading the written file.
* **No ring encloses nothing** and none is dropped on the way out. Namaquab-0's hole 1 was, until the unprojection stopped putting degrees on the grid, and Anian-23's shell was until it stopped clamping at longitude 180.
* **0 clockwise shells and 0 counter-clockwise holes** — 6095 shells and 361 holes, all the right way round. Nothing reports this; it is checked by reading the written file.
* **Every longitude lies in [-180, 180]**, in all three resolutions. Nine shapes are drawn past the rim. Anian-23 lies wholly beyond it and is taken round whole; the far parts of Anian-21, -22 and -43 are cut at the rim and taken round, 4 faces in all; the overshoots of Chukcha's and Mammoth Island's two halves land on the other half and are left out, 4 faces and 133.6 square units; Antarctica's hairlines along both edges are cut in 5c. Nothing reports the range either. The southern edge comes out at -89.999998 rather than -90, which is Newton's method's answer at the pole now that nothing rounds it.

With the three thematic maps of 26 November and earlier, `altera-climate-20261126-flat.svg`, `Altera_Zoogeography_2026.svg` and `Altera_Phytogeography_2026.svg`, given as layers:

* **30 climate zones, 47 zoogeographical and 169 phytogeographical ones, every one with ground**, in 22,057, 5309 and 5444 faces. All three cover the land without a gap, bounded by the same 19,834 arcs as the landmasses, with 0 segments unaccounted for, at every tolerance.
* **Each region has the area it has in its source**, to 0.05% for the large ones and 0.73% for the worst, Perica of 91 square units. Nothing reports this; it is checked by reading the written file.
* **2779 patches of the climate map were merged for their size**, 119 square units in all, and 17 and 16 of the other two. 195 pieces of its borders lay over water, 146.8 units, and 32 of 13 units ended on nothing.
* **The shore is cut in 2209 arcs, with 13,025 points put into it.** The full-detail country, substate and zone files are those of a run without layers with those points added and nothing else changed. At 0.1 the combined file has 72,999 points against 55,483.
* The topologies are 41.1, 9.8, 6.1 and 4.8 MB, against 22.9, 4.7, 2.5 and 1.7 without layers, most of it the climate map.

The run finishes with **no errors**. Its 28 warnings are the per-case reports of what it corrected — 14 duplicated tracer stretches and 10 tracers cut back off the shore, each named with where it is — one that is the first open item below, and three from the economic zones: the 8 places of the second open item, 2 shore samples that coincided, and 596 pieces of boundary outvoted about their sides.

Open:

* **2 holes land in the band the gap threshold was chosen to avoid**, between 0.10 and 0.19 on the area-to-length ratio, which was empty on the earlier export. Lakes and gaps are no longer cleanly separated on this one. `CoastlineService`'s constants say what that figure rests on; it wants watching rather than nudging.
* **8 places where two countries' shores come within 0.05 km of each other away from any node they share**, which a median line cannot divide: Umbrilam/Tatungilam, Qausuittuq/Avanarsuaq, Yiedland/Lithuany, Maharath/Hashan, Gujarat/Sanjan, Kapudira/Lanfong, Qitiq/Qulalliq and Nauka/Aleut, each named in the log with where. They are shapes that disagree about the shore, to be put right in the map. There were 13 before 3e', and at four of the five that went, and at Orlamsquab/Natalia, the wedge kept the median line from its node and gave one country the other's zone. **No sharing check saw it**, since every shore still had a zone beside it: what shows it is a loose median end or a disputed face in the log, or comparing the owner of the land with the owner of the zone along every shore.
* **596 pieces of zone boundary are outvoted about their sides**, a piece of some length that puts the countries the other way round from the rest of its chain. The vote by length settles every one of them; the figure wants watching rather than chasing.
* **2 faces are claimed by more than one country**, both too small to be reported individually.
* **One lake is drawn smaller by the substates** than by its country: 57.3 square units against 60.2, at about 1901, 1037 in the source map. That is the drawing and not the pipeline, which gives back every other lake the country shapes have.
* **`Unproject` answers in radians near the centre of the map.** Within about 0.00006 degrees of longitude 0, latitude 0 its Newton step has no denominator, and the fallback returns the iterate unconverted and put on the grid. Nothing on this map lies there, and the run logs it as an error if anything does.
* **74 patches of the climate map's land are in no zone** and go to a neighbour: 32.9 square units, nearly all of it at ten spots in Australia around 4300, 3600 in the source map, each bordering ET only. The map is to be put right there. About 20 of them, and 22 in each of the other two maps, are wedges 3e' closed, which no map has drawn: 0.03 square units together, and no region's area moves by more than 0.0005% for them.
* **The biomes map is not in yet.** It should need no code, only a `--layer`, if it has a group ending in `_Shapes` like the others.
* **A hidden group would still be read.** The visibility rule asks the element, not its ancestors, and hiding a whole layer is what Illustrator does.

Known input errors are fixed in the source SVG by the user, not worked around here — duplicate Martinique and Iouanorre shapes went that way, as did an island present in the Substates layer but missing from the Country layer, and the tracer whose absence left Iveria and Ossetia sharing a face was drawn on 15 October, which took the arcs separating nothing from 4 to 1. Hiding an element counts as saying it is not part of the map: two hidden paths in `Border_Tracers` took the last of those away.
