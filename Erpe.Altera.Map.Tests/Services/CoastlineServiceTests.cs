// Copyright (c) Frank Hambach. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Erpe.Altera.Map.Tests.Services;

using System;
using System.Linq;

using Erpe.Altera.Map.Models;
using Erpe.Altera.Map.Services;
using Erpe.Testing;

using FluentAssertions;

using NetTopologySuite.Geometries;

using NUnit.Framework;

[TestFixture]
[TestOf(typeof(CoastlineService))]
public class CoastlineServiceTests
{
    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldAddOneCoastArc_WhenASinglePolygonIsProvided(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        new CoastlineService(geometryFactory).AddArcs([CreateSquare(geometryFactory, 0, 0, 100)], arcGraph);

        Arc arc = arcGraph.Arcs.Should().ContainSingle().Subject;
        arc.Kind.Should().Be(ArcKind.Coast);
        arc.IsClosed.Should().BeTrue();
        arcGraph.Nodes.Should().ContainSingle();
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldAddOneCoastArc_WhenTwoPolygonsShareAnEdge(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The shared edge is an internal border, which the tracer layer supplies instead, so
        // unioning has to leave only the outline of the pair.
        new CoastlineService(geometryFactory).AddArcs(
            [CreateSquare(geometryFactory, 0, 0, 50), CreateSquare(geometryFactory, 50, 0, 50)],
            arcGraph);

        arcGraph.Arcs.Should().ContainSingle();
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepHoleAsALakeShore_WhenHoleIsFatEnoughToBeALake(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // A 10 by 10 hole has an area to length ratio of 2.5, far above the gap threshold.
        new CoastlineService(geometryFactory).AddArcs(
            [CreatePolygonWithHole(geometryFactory, 40, 40, 10, 10)],
            arcGraph);

        arcGraph.Arcs.Should().HaveCount(2);

        // The shell is sea coast and the hole is a lake shore. Face assignment later uses
        // that difference to tell water from an enclave.
        arcGraph.Arcs.Select(arc => arc.Kind).Should().BeEquivalentTo([ArcKind.Coast, ArcKind.Lake]);
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldDiscardHole_WhenHoleIsThinEnoughToBeAGap(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // A 20 by 0.1 sliver has an area to length ratio of about 0.05, below the threshold.
        new CoastlineService(geometryFactory).AddArcs(
            [CreatePolygonWithHole(geometryFactory, 40, 40, 20, 0.1)],
            arcGraph);

        arcGraph.Arcs.Should().ContainSingle("the shell is coast but the sliver is a gap");
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldDiscardHole_WhenHoleIsLargeButThin(CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // Area 18 is larger than several kept lakes, but the ratio is 0.0989. This is the
        // case a plain area threshold would misclassify, and the reason the test is a ratio.
        new CoastlineService(geometryFactory).AddArcs(
            [CreatePolygonWithHole(geometryFactory, 10, 45, 90, 0.2)],
            arcGraph);

        arcGraph.Arcs.Should().ContainSingle();
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldDiscardHole_WhenABorderRunsThroughItsWholeLength(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // 20 long and half a unit wide comes to 0.24 on the area to length ratio, above the
        // 0.15 that tells a gap from a lake, so the ratio alone keeps this as water. A border
        // running its whole length says otherwise: that is the gap between two shapes that
        // should have met along it. Padun and Kunmin shared a face for exactly this reason.
        arcGraph.AddArc(
            ArcKind.Border,
            coordinateSequenceFactory.Create([new Coordinate(5.0, 45.25), new Coordinate(35.0, 45.25)]));

        new CoastlineService(geometryFactory).AddArcs(
            [CreatePolygonWithHole(geometryFactory, 10.0, 45.0, 20.0, 0.5)],
            arcGraph);

        arcGraph.Arcs.Should().NotContain(arc => arc.Kind == ArcKind.Lake);
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepHole_WhenABorderOnlyReachesIntoIt(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The same hole, with half a unit of border reaching into it rather than twenty running
        // along it. Borders are drawn over water all the time, which 3f trims back, and
        // that must not be read as the hole being land.
        arcGraph.AddArc(
            ArcKind.Border,
            coordinateSequenceFactory.Create([new Coordinate(5.0, 45.25), new Coordinate(10.5, 45.25)]));

        new CoastlineService(geometryFactory).AddArcs(
            [CreatePolygonWithHole(geometryFactory, 10.0, 45.0, 20.0, 0.5)],
            arcGraph);

        arcGraph.Arcs.Should().Contain(arc => arc.Kind == ArcKind.Lake);
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldFillSlit_WhenAGapBetweenTwoShapesReachesTheSea(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // Two shapes that should have met along x = 40 leave a wedge between them 0.03 wide
        // and 20 deep. Because the wedge opens onto the sea the union keeps it as a slit in
        // the shell, where the gap test only ever sees a hole, and the ground beside it is
        // left enclosed by nothing.
        double area = new CoastlineService(geometryFactory).AddArcs(
            [CreateNotchedSquare(geometryFactory, 40.0, 0.03, 20.0)],
            arcGraph);

        Arc arc = arcGraph.Arcs.Should().ContainSingle().Subject;
        arc.GetFullCoordinates().Should().NotContain(coordinate => (coordinate.Y > 0.0) && (coordinate.Y < 100.0));

        // The ground the slit used to take out of the land counts towards what the faces
        // have to come to, since the coast no longer goes round it.
        area.Should().BeApproximately(10000.0, 0.01);
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepInlet_WhenTheRunEnclosesEnoughWater(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // 0.45 wide and 1.2 deep comes to 0.19 on the area to length ratio, where the gaps
        // between shapes reach 0.054 at the widest. That is a narrow inlet of sea, and the
        // coast has to keep going round it.
        new CoastlineService(geometryFactory).AddArcs(
            [CreateNotchedSquare(geometryFactory, 40.0, 0.45, 1.2)],
            arcGraph);

        Arc arc = arcGraph.Arcs.Should().ContainSingle().Subject;
        arc.GetFullCoordinates().Should().Contain(coordinate => (coordinate.Y > 1.0) && (coordinate.Y < 99.0));
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepSpit_WhenTheRunEnclosesLand(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The same shape the other way up: a spit 0.03 wide reaching 20 units out to sea.
        // It doubles back on itself exactly as a slit does and is every bit as thin, but it
        // encloses land, and however thin it is it belongs to the country.
        new CoastlineService(geometryFactory).AddArcs(
            [CreateNotchedSquare(geometryFactory, 40.0, 0.03, -20.0)],
            arcGraph);

        Arc arc = arcGraph.Arcs.Should().ContainSingle().Subject;
        arc.GetFullCoordinates().Should().Contain(coordinate => coordinate.Y < 0.0);
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldCloseTheWedge_WhenOneCoastOvershootsAlongTheMiddleOfTheOther(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The western coast runs on along the eastern one for a unit, 0.001 off it at its tip, and
        // doubles back. The tip has no vertex of the other coast anywhere near it, and the border ends
        // at the far end of the wedge, where the two shapes part, as at Egypt and Katesh.
        arcGraph.AddArc(
            ArcKind.Border,
            coordinateSequenceFactory.Create([new Coordinate(50.0, 20.0), new Coordinate(50.0, 0.0)]));

        double area = new CoastlineService(geometryFactory).AddArcs(
            CreateShapesWithAnOvershoot(geometryFactory, 0.001),
            arcGraph);

        Coordinate[] coast = arcGraph.Arcs.Should()
            .ContainSingle(arc => arc.Kind == ArcKind.Coast)
            .Which.GetFullCoordinates();
        coast.Should().NotContain(coordinate => coordinate.Equals2D(new Coordinate(50.0, 0.0)), "that is land now");
        coast.Should().Contain(coordinate => coordinate.Equals2D(new Coordinate(51.0, -0.001)), "the coast itself stays");
        area.Should().BeApproximately(geometryFactory.CreatePolygon(coast).Area, 1e-9);

        Arc border = arcGraph.Arcs.Should().ContainSingle(arc => arc.Kind == ArcKind.Border).Subject;
        border.StartNode.Coordinate.Equals2D(new Coordinate(50.0, 20.0)).Should().BeTrue();
        border.EndNode.Coordinate.Distance(new Coordinate(51.0, 0.0)).Should().BeLessThan(1e-6, "it goes on to the mouth");
        coast.Should().Contain(coordinate => coordinate.Equals2D(border.EndNode.Coordinate), "it ends on the coast");
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepTheInlet_WhenTheOvershootLeavesARealAngle(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The same overshoot a tenth of a unit off over one unit: six degrees of open water.
        new CoastlineService(geometryFactory).AddArcs(CreateShapesWithAnOvershoot(geometryFactory, 0.1), arcGraph);

        arcGraph.Arcs.Should()
            .ContainSingle()
            .Which.GetFullCoordinates()
            .Should()
            .Contain(coordinate => coordinate.Equals2D(new Coordinate(50.0, 0.0)));
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepTheSpit_WhenItIsAsThinAsAWedge(CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // A spit a unit long and 0.02 wide where it leaves the coast is the wedge the other way round,
        // and land.
        new CoastlineService(geometryFactory).AddArcs(
            [
                geometryFactory.CreatePolygon(
                    geometryFactory.CreateLinearRing(
                        [
                            new Coordinate(0.0, 0.0),
                            new Coordinate(50.0, 0.0),
                            new Coordinate(50.01, -1.0),
                            new Coordinate(50.02, 0.0),
                            new Coordinate(100.0, 0.0),
                            new Coordinate(100.0, 100.0),
                            new Coordinate(0.0, 100.0),
                            new Coordinate(0.0, 0.0),
                        ])),
            ],
            arcGraph);

        arcGraph.Arcs.Should()
            .ContainSingle()
            .Which.GetFullCoordinates()
            .Should()
            .Contain(coordinate => coordinate.Equals2D(new Coordinate(50.01, -1.0)));
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldThrowArgumentNullException_WhenArcGraphIsNull(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);

        Action action = () => new CoastlineService(geometryFactory).AddArcs([], null!);

        action.Should().Throw<ArgumentNullException>();
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldThrowArgumentNullException_WhenPolygonsAreNull(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);

        Action action = () => new CoastlineService(geometryFactory)
            .AddArcs(null!, new ArcGraph(coordinateSequenceFactory));

        action.Should().Throw<ArgumentNullException>();
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldCutTheNeedle_WhenALakeShoreDrawsOneLineTwice(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // Two shapes disagreeing about the water's edge by 0.0002 units leave the lake shore
        // walking half a unit out and back, which encloses 5e-05 over a run of 1. Whatever is
        // assembled from the ring then walks that half unit twice, once in each direction,
        // which is Dematia's segment used twice by one country.
        new CoastlineService(geometryFactory).AddArcs(
            [CreateLakeWithANeedle(geometryFactory, 0.0002)],
            arcGraph);

        arcGraph.Arcs.Should()
            .ContainSingle(arc => arc.Kind == ArcKind.Lake)
            .Which.GetFullCoordinates()
            .Should()
            .NotContain(
                coordinate => coordinate.Equals2D(new Coordinate(44.5, 50.0)),
                "the tip of the needle is the only vertex that was out there");
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepTheRun_WhenALakeShoreComesBackRoundSomething(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The same run 0.02 units wide rather than 0.0002, which encloses 0.005 over the same
        // run of 1 and is a shape rather than a line drawn twice. A ring comes back on itself
        // all over this map and almost always has something inside it when it does.
        new CoastlineService(geometryFactory).AddArcs([CreateLakeWithANeedle(geometryFactory, 0.02)], arcGraph);

        arcGraph.Arcs.Should()
            .ContainSingle(arc => arc.Kind == ArcKind.Lake)
            .Which.GetFullCoordinates()
            .Should()
            .Contain(
                coordinate => coordinate.Equals2D(new Coordinate(44.5, 50.0)),
                "what the run encloses is what says whether it is a needle");
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldCutTheTracerBack_WhenItIsDrawnAlongASlitInTheShore(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The border between the two shapes, drawn down the left wall of the slit they leave
        // where they reach the sea. The slit comes back after 0.81 units, under the 1 unit the
        // fill asks for, so it stays in the shell - and the border and the shore then carry the
        // same 0.4 units twice over, which is a segment three rings use at once.
        arcGraph.AddArc(
            ArcKind.Border,
            coordinateSequenceFactory.Create([new Coordinate(50.0, 0.0), new Coordinate(50.0, 20.0)]));

        new CoastlineService(geometryFactory).AddArcs(CreateShapesWithASlit(geometryFactory), arcGraph);

        Arc border = arcGraph.Arcs.Should().ContainSingle(arc => arc.Kind == ArcKind.Border).Subject;
        border.GetFullCoordinates()[0].Y.Should().BeApproximately(0.4, 0.01, "the stretch in the water is gone");
        border.GetFullCoordinates()[^1].Y.Should().Be(20.0, "the stretch inland is not the cut's to take");
        arcGraph.Arcs.Should()
            .ContainSingle(arc => arc.Kind == ArcKind.Coast)
            .Which.GetFullCoordinates()
            .Should()
            .Contain(
                coordinate => coordinate.Equals2D(new Coordinate(50.0, 0.4)),
                "the shore keeps the slit; it is the border that was drawn in the water");
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldLeaveTheTracerWhole_WhenItOnlyEndsAtTheShore(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // A border reaching the coast crosses the margin the cut is made against and loses a
        // sliver of its last segment to it. That is every border that reaches the sea, and
        // pulling them all back by a hair was measured to cost two countries their geometry.
        arcGraph.AddArc(
            ArcKind.Border,
            coordinateSequenceFactory.Create([new Coordinate(25.0, 0.0), new Coordinate(25.0, 20.0)]));

        new CoastlineService(geometryFactory).AddArcs(CreateShapesWithASlit(geometryFactory), arcGraph);

        arcGraph.Arcs.Should()
            .ContainSingle(arc => arc.Kind == ArcKind.Border)
            .Which.GetFullCoordinates()[0]
            .Equals2D(new Coordinate(25.0, 0.0))
            .Should()
            .BeTrue("the end is on the shore, which is where a border should end");
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldDropThePiece_WhenTheCutLeavesItSeawardOfTheCoast(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The same border, drawn a unit out to sea before it comes ashore and runs up the slit.
        // Cutting the run out leaves that unit with the water on both sides of it, bounding
        // nothing, so it goes with the run rather than being left to dangle.
        arcGraph.AddArc(
            ArcKind.Border,
            coordinateSequenceFactory.Create(
                [new Coordinate(50.0, -1.0), new Coordinate(50.0, 0.0), new Coordinate(50.0, 20.0)]));

        new CoastlineService(geometryFactory).AddArcs(CreateShapesWithASlit(geometryFactory), arcGraph);

        arcGraph.Arcs.Should().ContainSingle(arc => arc.Kind == ArcKind.Border);
        arcGraph.Arcs.Where(arc => arc.Kind == ArcKind.Border)
            .SelectMany(arc => arc.GetFullCoordinates())
            .Should()
            .OnlyContain(coordinate => coordinate.Y > 0.0);
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepTheLake_WhenAGapAlongABorderRunsIntoIt(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // Two shapes that do not quite meet along the border at y = 45 leave a gap 0.05 wide,
        // and it runs 20 units into the side of a lake. Judged whole the hole is the lake and the
        // gap together, and the border along the gap crosses it 16.6 times over against the 6 a
        // lake is allowed: it was a gap, and the lake went to the land. Divided at the neck where
        // the gap meets the lake, the lake is judged on its own and kept, without the gap.
        arcGraph.AddArc(
            ArcKind.Border,
            coordinateSequenceFactory.Create([new Coordinate(15.0, 45.0), new Coordinate(41.0, 45.0)]));

        new CoastlineService(geometryFactory).AddArcs([CreateLakeWithAnArm(geometryFactory)], arcGraph);

        Arc lake = arcGraph.Arcs.Should().ContainSingle(arc => arc.Kind == ArcKind.Lake).Subject;
        geometryFactory.CreatePolygon(lake.GetFullCoordinates())
            .Area.Should()
            .BeApproximately(100.0, 0.01, "the gap is cut off at its mouth and the lake is the 10 by 10 square");
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepTheArmWithTheLake_WhenNoBorderRunsAlongIt(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The same shape with no border near it: a lake with a long narrow arm of its own, which
        // is water and stays with the lake. A neck is only taken where a border lies at it.
        new CoastlineService(geometryFactory).AddArcs([CreateLakeWithAnArm(geometryFactory)], arcGraph);

        Arc lake = arcGraph.Arcs.Should().ContainSingle(arc => arc.Kind == ArcKind.Lake).Subject;
        geometryFactory.CreatePolygon(lake.GetFullCoordinates())
            .Area.Should()
            .BeApproximately(101.0, 0.01, "the arm is part of the lake");
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldCloseTheNeckWhereTheReturnComesNearest_WhenSeveralVerticesComeBackWithinTheWidth(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // The arm's far wall has a vertex 0.2 short of the mouth as well as the one at it. The
        // first is the first to come back within half a unit, but closing there would leave a
        // corner of the arm on the lake: the neck is taken at the second, straight across.
        arcGraph.AddArc(
            ArcKind.Border,
            coordinateSequenceFactory.Create([new Coordinate(15.0, 45.0), new Coordinate(41.0, 45.0)]));

        new CoastlineService(geometryFactory).AddArcs(
            [CreateLakeWithAnArm(geometryFactory, new Coordinate(39.8, 44.975))],
            arcGraph);

        // Closed at the first, the lake would keep that vertex and 0.005 square units of the arm.
        Arc lake = arcGraph.Arcs.Should().ContainSingle(arc => arc.Kind == ArcKind.Lake).Subject;
        lake.GetFullCoordinates()
            .Should()
            .NotContain(
                coordinate => coordinate.Equals2D(new Coordinate(39.8, 44.975)),
                "the gap is cut off straight across its mouth");
        geometryFactory.CreatePolygon(lake.GetFullCoordinates()).Area.Should().BeApproximately(100.0, 1E-9);
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldKeepTheHoleAsALake_WhenItsRatioLiesBetweenTheGapAndLakeBands(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // 0.36 by 40 measures 0.178 on the area to length ratio: above the 0.15 a gap is held
        // to, and inside the band between 0.10 and 0.19 that is reported as no longer cleanly
        // separating the two. It is kept, and the report is a warning rather than a decision.
        new CoastlineService(geometryFactory).AddArcs(
            [CreatePolygonWithHole(geometryFactory, 30.0, 30.0, 0.36, 40.0)],
            arcGraph);

        arcGraph.Arcs.Should().ContainSingle(arc => arc.Kind == ArcKind.Lake);
    }

    [AutoCustomizedData]
    [Test]
    public void AddArcs_ShouldLeaveTheTracersWhole_WhenTheyPassTheLakeBy(
        CoordinateSequenceFactory coordinateSequenceFactory)
    {
        GeometryFactory geometryFactory = CreateGeometryFactory(coordinateSequenceFactory);
        ArcGraph arcGraph = new ArcGraph(coordinateSequenceFactory);

        // One border nowhere near the lake, and one that goes round its corner: its envelope
        // takes in the lake's, but the line itself keeps five units off the shore.
        Coordinate[] far = [new Coordinate(10.0, 10.0), new Coordinate(10.0, 30.0)];
        Coordinate[] round = [new Coordinate(35.0, 55.0), new Coordinate(55.0, 55.0), new Coordinate(55.0, 35.0)];
        arcGraph.AddArc(ArcKind.Border, coordinateSequenceFactory.Create(far));
        arcGraph.AddArc(ArcKind.Substate, coordinateSequenceFactory.Create(round));

        new CoastlineService(geometryFactory).AddArcs(
            [CreatePolygonWithHole(geometryFactory, 40.0, 40.0, 10.0, 10.0)],
            arcGraph);

        arcGraph.Arcs.Should().ContainSingle(arc => arc.Kind == ArcKind.Lake);
        arcGraph.Arcs.Single(arc => arc.Kind == ArcKind.Border).GetFullCoordinates().Should().Equal(far);
        arcGraph.Arcs.Single(arc => arc.Kind == ArcKind.Substate).GetFullCoordinates().Should().Equal(round);
    }

    // A 10 by 10 lake at 40, 40 with an arm 0.05 wide running 20 units west from its western
    // shore along y = 45, and any further vertices given along its far wall before the mouth.
    private static Polygon CreateLakeWithAnArm(GeometryFactory geometryFactory, params Coordinate[] farWall)
    {
        return geometryFactory.CreatePolygon(
            CreateRing(geometryFactory, 0, 0, 100, 100),
            [
                geometryFactory.CreateLinearRing(
                    [
                        new Coordinate(40.0, 40.0),
                        new Coordinate(50.0, 40.0),
                        new Coordinate(50.0, 50.0),
                        new Coordinate(40.0, 50.0),
                        new Coordinate(40.0, 45.025),
                        new Coordinate(20.0, 45.025),
                        new Coordinate(20.0, 44.975),
                        .. farWall,
                        new Coordinate(40.0, 44.975),
                        new Coordinate(40.0, 40.0),
                    ]),
            ]);
    }

    // A 10 by 10 lake, fat enough for 3d to keep as water, whose shore runs half a unit west
    // from 45, 50 and comes back `width` units away from where it set out.
    private static Polygon CreateLakeWithANeedle(GeometryFactory geometryFactory, double width)
    {
        return geometryFactory.CreatePolygon(
            CreateRing(geometryFactory, 0, 0, 100, 100),
            [
                geometryFactory.CreateLinearRing(
                    [
                        new Coordinate(40.0, 40.0),
                        new Coordinate(50.0, 40.0),
                        new Coordinate(50.0, 50.0),
                        new Coordinate(45.0, 50.0),
                        new Coordinate(44.5, 50.0),
                        new Coordinate(45.0, 50.0 + width),
                        new Coordinate(40.0, 50.0),
                        new Coordinate(40.0, 40.0),
                    ]),
            ]);
    }

    // Two shapes that meet along x = 50 down to the sea at y = 0, where the western one runs on for a
    // unit along the coast of the eastern one, that far off it at the tip, before it doubles back.
    private static Polygon[] CreateShapesWithAnOvershoot(GeometryFactory geometryFactory, double width)
    {
        return
        [
            geometryFactory.CreatePolygon(
                geometryFactory.CreateLinearRing(
                    [
                        new Coordinate(0.0, 0.0),
                        new Coordinate(49.0, -1.0),
                        new Coordinate(51.0, -width),
                        new Coordinate(50.0, 0.0),
                        new Coordinate(50.0, 100.0),
                        new Coordinate(0.0, 100.0),
                        new Coordinate(0.0, 0.0),
                    ])),
            geometryFactory.CreatePolygon(
                geometryFactory.CreateLinearRing(
                    [
                        new Coordinate(50.0, 0.0),
                        new Coordinate(100.0, 0.0),
                        new Coordinate(100.0, 100.0),
                        new Coordinate(50.0, 100.0),
                        new Coordinate(50.0, 0.0),
                    ])),
        ];
    }

    // Two shapes that meet along x = 50 and part company where they reach the sea at y = 0,
    // leaving a wedge 0.1 units wide at the mouth and 0.4 deep. The union walks up the left
    // wall and back down the right, which is a slit in the shell 0.81 units long.
    private static Polygon[] CreateShapesWithASlit(GeometryFactory geometryFactory)
    {
        return
        [
            geometryFactory.CreatePolygon(
                geometryFactory.CreateLinearRing(
                    [
                        new Coordinate(0.0, 0.0),
                        new Coordinate(50.0, 0.0),
                        new Coordinate(50.0, 100.0),
                        new Coordinate(0.0, 100.0),
                        new Coordinate(0.0, 0.0),
                    ])),
            geometryFactory.CreatePolygon(
                geometryFactory.CreateLinearRing(
                    [
                        new Coordinate(50.1, 0.0),
                        new Coordinate(100.0, 0.0),
                        new Coordinate(100.0, 100.0),
                        new Coordinate(50.0, 100.0),
                        new Coordinate(50.0, 0.4),
                        new Coordinate(50.1, 0.0),
                    ])),
        ];
    }

    private static GeometryFactory CreateGeometryFactory(CoordinateSequenceFactory coordinateSequenceFactory)
    {
        // Matches the fixed model Program.cs installs, rather than letting the fixture
        // invent a scale that would quantise the coordinates used here.
        return new GeometryFactory(new PrecisionModel(10000.0), 0, coordinateSequenceFactory);
    }

    private static Polygon CreateNotchedSquare(
        GeometryFactory geometryFactory,
        double notchX,
        double notchWidth,
        double notchDepth)
    {
        return geometryFactory.CreatePolygon(
            geometryFactory.CreateLinearRing(
                [
                    new Coordinate(0.0, 0.0),
                    new Coordinate(notchX, 0.0),
                    new Coordinate(notchX, notchDepth),
                    new Coordinate(notchX + notchWidth, notchDepth),
                    new Coordinate(notchX + notchWidth, 0.0),
                    new Coordinate(100.0, 0.0),
                    new Coordinate(100.0, 100.0),
                    new Coordinate(0.0, 100.0),
                    new Coordinate(0.0, 0.0),
                ]));
    }

    private static Polygon CreatePolygonWithHole(
        GeometryFactory geometryFactory,
        double holeX,
        double holeY,
        double holeWidth,
        double holeHeight)
    {
        return geometryFactory.CreatePolygon(
            CreateRing(geometryFactory, 0, 0, 100, 100),
            [CreateRing(geometryFactory, holeX, holeY, holeWidth, holeHeight)]);
    }

    private static LinearRing CreateRing(
        GeometryFactory geometryFactory,
        double x,
        double y,
        double width,
        double height)
    {
        return geometryFactory.CreateLinearRing(
            [
                new Coordinate(x, y),
                new Coordinate(x + width, y),
                new Coordinate(x + width, y + height),
                new Coordinate(x, y + height),
                new Coordinate(x, y),
            ]);
    }

    private static Polygon CreateSquare(GeometryFactory geometryFactory, double x, double y, double size)
    {
        return geometryFactory.CreatePolygon(CreateRing(geometryFactory, x, y, size, size));
    }
}
