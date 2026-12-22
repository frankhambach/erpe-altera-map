// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Tests.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Erpe.Altera.Map.Models;
using Erpe.Altera.Map.Services;
using Erpe.Testing;

using FluentAssertions;

using NetTopologySuite.Geometries;

using NUnit.Framework;

using Svg;

[TestFixture]
[TestOf(typeof(ThematicLayerService))]
public class ThematicLayerServiceTests
{
    private const string West = "0,0 40,0 40,100 0,100";

    private const string East = "40,0 100,0 100,100 40,100";

    [AutoCustomizedData]
    [Test]
    public void Read_ShouldNameTheRegions_WhenTheyAreNamedInAnyOfTheThreeWays(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        SvgDocument document = SvgDocument.FromSvg<SvgDocument>(
            """
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100">
              <g id="Character_Shapes">
                <g id="Some_Scene" data-name="Scene">
                  <path id="West_Arctic_Character" data-name="West Arctic" d="M0,0L9,0L9,9Z"/>
                  <path id="Hudson_Bay_Character" d="M0,0L9,0L9,9Z"/>
                </g>
                <g id="Red_Sea_Character"><path d="M0,0L9,0L9,9Z"/><path d="M20,0L29,0L29,9Z"/></g>
              </g>
              <g id="Rim"><path id="Edge" d="M0,0L9,0L9,9Z"/></g>
            </svg>
            """);

        ThematicDrawing drawing = CreateService(coordinateSequenceFactory).Read("Plants", document);

        drawing.Name.Should().Be("Plants");
        drawing.Regions.Select(region => region.Name).Should().Equal("West Arctic", "Hudson Bay", "Red Sea");
        drawing.Regions[2].Rings.Should().HaveCount(2, "both paths of the group are the one region");
    }

    [AutoCustomizedData]
    [Test]
    public void Read_ShouldThrow_WhenNoGroupHoldsShapes(CoordinateSequenceFactory coordinateSequenceFactory)
    {
        SvgDocument document = SvgDocument.FromSvg<SvgDocument>(
            """<svg xmlns="http://www.w3.org/2000/svg"><g id="Rim"/></svg>""");

        Action action = () => CreateService(coordinateSequenceFactory).Read("Plants", document);

        action.Should().Throw<InvalidOperationException>().WithMessage("*Plants*");
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldChangeNothing_WhenThereAreNoDrawings(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        (ArcGraph arcGraph, Country _) = CreateLand(coordinateSequenceFactory);
        Arc[] before = [.. arcGraph.Arcs];

        (ArcSplits splits, IReadOnlyList<ThematicLayer> layers) =
            CreateService(coordinateSequenceFactory).Assemble([], arcGraph);

        splits.Pieces.Should().BeEmpty();
        layers.Should().BeEmpty();
        arcGraph.Arcs.Should().Equal(before);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldDivideTheLandBetweenTheRegions_WhenTheyCoverIt(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);

        ThematicLayer layer = Assemble(coordinateSequenceFactory, arcGraph, land, ("West", [West]), ("East", [East]));

        GetArea(layer, "West").Should().BeApproximately(4000.0, 1E-6);
        GetArea(layer, "East").Should().BeApproximately(6000.0, 1E-6);
        VerifyPartition(land, layer);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldPutThePointOnTheCoast_WhenABorderEndsAHairShortOfIt(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        // The thematic maps carry the coast rounded, so a border ends beside it and not on it. The
        // coast is the country map's and stays exactly where it is.
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);
        ThematicLayerService service = CreateService(coordinateSequenceFactory);

        (ArcSplits splits, IReadOnlyList<ThematicLayer> layers) = service.Assemble(
            [
                CreateDrawing(
                    coordinateSequenceFactory,
                    ("West", ["0,0 40,0.0005 40,99.9995 0,100"]),
                    ("East", ["40,0.0005 100,0 100,100 40,99.9995"])),
            ],
            arcGraph);
        splits.Apply([land]);

        splits.Inserted.Should().HaveCount(2);
        splits.Inserted.SelectMany(segment => segment.Between)
            .Select(point => (point.X, point.Y))
            .Should()
            .BeEquivalentTo([(40.0, 0.0), (40.0, 100.0)]);
        VerifyPartition(land, layers[0]);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldGiveTheGapToTheNeighbour_WhenNoRegionCoversIt(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        // Ten units of land between the two that neither was drawn over. A notch in the west makes the
        // border there 110 units long against 100 in the east, so it is the west's.
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);

        ThematicLayer layer = Assemble(
            coordinateSequenceFactory,
            arcGraph,
            land,
            ("West", ["0,0 40,0 40,40 35,40 35,60 40,60 40,100 0,100"]),
            ("East", ["50,0 100,0 100,100 50,100"]));

        GetArea(layer, "West").Should().BeApproximately(5000.0, 1E-6);
        GetArea(layer, "East").Should().BeApproximately(5000.0, 1E-6);
        VerifyPartition(land, layer);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldMergeThePatch_WhenItIsTiny(CoordinateSequenceFactory coordinateSequenceFactory)
    {
        // Two patches of East inside West, 0.04 square units and 1. The first goes and the second
        // does not, and West has no hole left where the first one was.
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);
        const string Tiny = "10,10 10.2,10 10.2,10.2 10,10.2";
        const string Kept = "20,20 21,20 21,21 20,21";

        ThematicLayer layer = Assemble(
            coordinateSequenceFactory,
            arcGraph,
            land,
            ("West", [West, Tiny, Kept]),
            ("East", [East, Tiny, Kept]));

        GetArea(layer, "West").Should().BeApproximately(3999.0, 1E-6);
        GetArea(layer, "East").Should().BeApproximately(6001.0, 1E-6);
        layer.Regions.Single(region => region.Id == "West").Shapes.Single().Polygon.NumInteriorRings.Should().Be(1);
        VerifyPartition(land, layer);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldKeepTheRegion_WhenAllItHasIsTiny(CoordinateSequenceFactory coordinateSequenceFactory)
    {
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);
        const string Tiny = "10,10 10.2,10 10.2,10.2 10,10.2";

        ThematicLayer layer = Assemble(
            coordinateSequenceFactory,
            arcGraph,
            land,
            ("West", [West, Tiny]),
            ("East", [East]),
            ("Summit", [Tiny]));

        GetArea(layer, "Summit").Should().BeApproximately(0.04, 1E-6);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldKeepTheIslet_WhenItIsTinyAndHasNoNeighbour(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        const string Islet = "200,0 200.2,0 200.2,0.2 200,0.2";
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory, (ArcKind.Coast, Islet));

        ThematicLayer layer = Assemble(
            coordinateSequenceFactory,
            arcGraph,
            land,
            ("West", [West, Islet]),
            ("East", [East]));

        layer.Regions.Single(region => region.Id == "West").Shapes.Should().HaveCount(2);
        VerifyPartition(land, layer);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldGiveTheIslandToTheNearestRegion_WhenNothingIsDrawnOnIt(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        (ArcGraph arcGraph, Country land) = CreateLand(
            coordinateSequenceFactory,
            (ArcKind.Coast, "200,0 210,0 210,10 200,10"));

        ThematicLayer layer = Assemble(coordinateSequenceFactory, arcGraph, land, ("West", [West]), ("East", [East]));

        GetArea(layer, "East").Should().BeApproximately(6100.0, 1E-6);
        VerifyPartition(land, layer);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldLeaveTheLakeOut_WhenARegionIsDrawnOverIt(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        // The country map says where the lakes are, whatever a thematic map has drawn there. The
        // border between the two regions runs through the lake and ends at its shore on either side.
        (ArcGraph arcGraph, Country land) = CreateLand(
            coordinateSequenceFactory,
            (ArcKind.Lake, "30,40 50,40 50,60 30,60"));

        ThematicLayer layer = Assemble(coordinateSequenceFactory, arcGraph, land, ("West", [West]), ("East", [East]));

        GetArea(layer, "West").Should().BeApproximately(3800.0, 1E-6);
        GetArea(layer, "East").Should().BeApproximately(5800.0, 1E-6);
        VerifyPartition(land, layer);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldCutTheRegionAtTheCoast_WhenItIsDrawnOutToSea(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);

        ThematicLayer layer = Assemble(
            coordinateSequenceFactory,
            arcGraph,
            land,
            ("West", ["-10,-10 40,-10 40,110 -10,110"]),
            ("East", ["40,-10 120,-10 120,110 40,110"]));

        GetArea(layer, "West").Should().BeApproximately(4000.0, 1E-6);
        GetArea(layer, "East").Should().BeApproximately(6000.0, 1E-6);
        VerifyPartition(land, layer);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldShareTheCoastBetweenLayers_WhenTheirBordersMeetItInDifferentPlaces(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        // The borders of the two cross in the middle of the land and neither is cut there.
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);

        (ArcSplits splits, IReadOnlyList<ThematicLayer> layers) = CreateService(coordinateSequenceFactory).Assemble(
            [
                CreateDrawing(coordinateSequenceFactory, ("West", [West]), ("East", [East])),
                CreateDrawing(
                    coordinateSequenceFactory,
                    ("North", ["0,0 100,0 100,50 0,50"]),
                    ("South", ["0,50 100,50 100,100 0,100"])),
            ],
            arcGraph);
        splits.Apply([land]);

        foreach (ThematicLayer layer in layers)
        {
            layer.Graph.Arcs.Count(arc => arc.Kind == ArcKind.Region).Should().Be(1);
            layer.Graph.Arcs.Where(arc => arc.Kind == ArcKind.Coast)
                .Should()
                .BeEquivalentTo(arcGraph.Arcs, "both run along the land's own coast");
            VerifyPartition(land, layer);
        }
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldTakeTheFaceRoundTheRim_WhenTheLandItLiesOnIs(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        // The patch in the middle touches no shore, and has to be told by the region around it.
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);
        arcGraph.Faces.Single().LongitudeOffset = -360.0;
        const string Middle = "10,10 20,10 20,20 10,20";

        ThematicLayer layer = Assemble(
            coordinateSequenceFactory,
            arcGraph,
            land,
            ("West", [West, Middle]),
            ("East", [East, Middle]));

        layer.Graph.Faces.Should().HaveCount(3);
        layer.Graph.Faces.Should().OnlyContain(face => face.LongitudeOffset.Equals(-360.0));
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldDivideTheLand_WhenABorderIsBroughtToTheWrongSideOfACorner(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        // The border ends at the tip of a notch in the coast, and the rounding has put its end nearest
        // the side of the notch that faces away from where the border goes. From there it crosses the
        // other side half a thousandth of a unit on.
        (ArcGraph arcGraph, Country land) = CreateLand(
            coordinateSequenceFactory,
            "0,0 40,0 50,10 50,0 100,0 100,100 0,100");

        ThematicLayer layer = Assemble(
            coordinateSequenceFactory,
            arcGraph,
            land,
            ("West", ["0,0 40,0 50.0003,9.9995 40,100 0,100"]),
            ("East", ["50,0 100,0 100,100 40,100 50.0003,9.9995"]));

        GetArea(layer, "West").Should().BeApproximately(4500.0, 1.0);
        GetArea(layer, "East").Should().BeApproximately(5450.0, 1.0);
        VerifyPartition(land, layer);
    }

    [AutoCustomizedData]
    [Test]
    public void Assemble_ShouldKeepTheBorder_WhenTheLandBesideItWasLeftOutAtTheRim(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        // The rim cuts ten units off the eastern end of the island, and they are left out. A ray east
        // from the border leaves the land by the coast of a face that is not there any more.
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        TopologyService topologyService = new TopologyService(geometryFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);
        Node top = arcGraph.AddNode(new Coordinate(90.0, 0.0));
        Node bottom = arcGraph.AddNode(new Coordinate(90.0, 100.0));
        arcGraph.AddArc(
            ArcKind.Coast,
            top,
            bottom,
            coordinateSequenceFactory.Create([new Coordinate(0.0, 0.0), new Coordinate(0.0, 100.0)]));
        arcGraph.AddArc(
            ArcKind.Coast,
            top,
            bottom,
            coordinateSequenceFactory.Create([new Coordinate(100.0, 0.0), new Coordinate(100.0, 100.0)]));
        arcGraph.AddArc(ArcKind.Rim, top, bottom, coordinateSequenceFactory.Create(Array.Empty<Coordinate>()));
        topologyService.TraceFaces(arcGraph);
        Face beyond = arcGraph.Faces.OrderBy(face => Math.Abs(face.Shell.GetCoordinates().GetSignedArea())).First();
        arcGraph.Faces.Remove(beyond);
        Country land = new Country("Land", CountryType.UnitaryState);
        arcGraph.Faces.Single().Owner = land;
        new AssemblyService(geometryFactory, topologyService).Assemble(arcGraph, [land]);

        ThematicLayer layer = Assemble(coordinateSequenceFactory, arcGraph, land, ("West", [West]), ("East", [East]));

        GetArea(layer, "West").Should().BeApproximately(4000.0, 1E-6);
        GetArea(layer, "East").Should().BeApproximately(5000.0, 1E-6);
        VerifyPartition(land, layer);
    }

    [AutoCustomizedData]
    [Test]
    public void VerifyCoverage_ShouldFindTheGap_WhenARegionIsMissing(CoordinateSequenceFactory coordinateSequenceFactory)
    {
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);
        ThematicLayer layer = Assemble(coordinateSequenceFactory, arcGraph, land, ("West", [West]), ("East", [East]));

        int differing = new VerificationService().VerifyCoverage("Plants", [land], [layer.Regions[0]]);

        differing.Should().BeGreaterThan(0);
    }

    [AutoCustomizedData]
    [Test]
    public void Apply_ShouldWalkThePiecesBackwards_WhenTheArcIsReversed(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        (ArcGraph arcGraph, Country land) = CreateLand(coordinateSequenceFactory);
        Arc coast = arcGraph.Arcs.Single();
        (ArcSplits splits, IReadOnlyList<ThematicLayer> _) = CreateService(coordinateSequenceFactory).Assemble(
            [CreateDrawing(coordinateSequenceFactory, ("West", [West]), ("East", [East]))],
            arcGraph);

        List<Coordinate> forwards = splits.Apply([new DirectedArc(coast, false)]).GetCoordinates();
        List<Coordinate> backwards = splits.Apply([new DirectedArc(coast, true)]).GetCoordinates();

        land.Shapes.Should().ContainSingle();
        forwards.Should().HaveCount(6, "the four corners and the two ends of the border");
        backwards.Skip(1).Reverse().Prepend(backwards[0]).Should().Equal(forwards);
    }

    private static ThematicLayer Assemble(
        CoordinateSequenceFactory coordinateSequenceFactory,
        ArcGraph arcGraph,
        Country land,
        params (string Name, string[] Rings)[] regions)
    {
        (ArcSplits splits, IReadOnlyList<ThematicLayer> layers) = CreateService(coordinateSequenceFactory)
            .Assemble([CreateDrawing(coordinateSequenceFactory, regions)], arcGraph);
        splits.Apply([land]);

        return layers.Single();
    }

    // That the layer is a partition of the land: every border from both sides, and nothing bounded
    // that the land does not bound.
    private static void VerifyPartition(Country land, ThematicLayer layer)
    {
        VerificationService service = new VerificationService();
        SharingReport report = service.VerifySharing(layer.Regions, null);

        report.SameDirection.Should().Be(0);
        report.OwnCountry.Should().Be(0);
        report.Excess.Should().Be(0);
        service.VerifyCoverage(layer.Name, [land], layer.Regions).Should().Be(0);
    }

    private static double GetArea(ThematicLayer layer, string name)
    {
        return layer.Regions.Single(region => region.Id == name).Shapes.Sum(shape => shape.Polygon.Area);
    }

    // A square island a hundred units across and whatever else is asked for, all of it one country's.
    private static (ArcGraph ArcGraph, Country Land) CreateLand(
        CoordinateSequenceFactory coordinateSequenceFactory,
        params (ArcKind Kind, string Ring)[] others)
    {
        return CreateLand(coordinateSequenceFactory, "0,0 100,0 100,100 0,100", others);
    }

    private static (ArcGraph ArcGraph, Country Land) CreateLand(
        CoordinateSequenceFactory coordinateSequenceFactory,
        string coast,
        params (ArcKind Kind, string Ring)[] others)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        TopologyService topologyService = new TopologyService(geometryFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);
        foreach ((ArcKind kind, string ring) in others.Prepend((ArcKind.Coast, coast)))
        {
            arcGraph.AddArc(kind, CreateRing(coordinateSequenceFactory, ring));
        }

        topologyService.BuildFaces(arcGraph, 0.0, 0.0);
        Country land = new Country("Land", CountryType.UnitaryState);
        foreach (Face face in arcGraph.Faces.Where(face => face.Shell[0].Arc.Kind != ArcKind.Lake))
        {
            face.Owner = land;
        }

        new AssemblyService(geometryFactory, topologyService).Assemble(arcGraph, [land]);

        return (arcGraph, land);
    }

    private static ThematicDrawing CreateDrawing(
        CoordinateSequenceFactory coordinateSequenceFactory,
        params (string Name, string[] Rings)[] regions)
    {
        return new ThematicDrawing(
            "Plants",
            [
                .. regions.Select(
                    region => new RegionDrawing(
                        region.Name,
                        [.. region.Rings.Select(ring => CreateRing(coordinateSequenceFactory, ring))])),
            ]);
    }

    private static CoordinateSequence CreateRing(CoordinateSequenceFactory coordinateSequenceFactory, string points)
    {
        Coordinate[] coordinates =
        [
            .. points.Split(' ')
                .Select(point => point.Split(','))
                .Select(
                    point => new Coordinate(
                        double.Parse(point[0], CultureInfo.InvariantCulture),
                        double.Parse(point[1], CultureInfo.InvariantCulture))),
        ];

        return coordinateSequenceFactory.Create([.. coordinates, coordinates[0].Copy()]);
    }

    private static ThematicLayerService CreateService(CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        TopologyService topologyService = new TopologyService(geometryFactory);

        return new ThematicLayerService(
            geometryFactory,
            new SvgApproximationService(coordinateSequenceFactory),
            topologyService,
            new AssemblyService(geometryFactory, topologyService));
    }

    private static GeometryFactory CreateGeometryFactory(CoordinateSequenceFactory coordinateSequenceFactory)
    {
        return new GeometryFactory(new PrecisionModel(10000.0), 0, coordinateSequenceFactory);
    }
}