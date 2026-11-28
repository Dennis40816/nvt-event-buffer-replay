// Copyright (c) 2026 Dennis Liu. All rights reserved.

using Nvt.Replay.Rendering;

namespace Nvt.Replay.Tests;

public sealed class ReplayLabelLayoutRegressionTests
{
    [Fact]
    [Trait("Contract", "docs/ui-accessibility.md: Paint rejects point/label intersections")]
    public void CustomPointRadiusRejectsNearbyCandidatesInsideEnlargedEnvelope()
    {
        var bounds = new ReplayLabelBounds(0, 0, 600, 600);
        var request = new ReplayLabelRequest(1, 300, 300, 80, 20, ReplayLabelAnchor.North);

        var standard = Assert.Single(ReplayLabelLayout.Place(bounds, [request]));
        var enlarged = Assert.Single(ReplayLabelLayout.Place(bounds, [request], pointRadius: 52));

        // Default N: (300-80/2, 300-20-40)=(260,240), bottom 260 < 300-23=277.
        // Radius 52 protects [248,352] on both axes, rejecting N, NE and NW at distance 40.
        // Next N uses 40*1.75=70: y=300-20-70=210, bottom 230 < 248.
        Assert.Equal(new ReplayLabelBounds(260, 240, 80, 20), standard.Bounds);
        Assert.Equal(new ReplayLabelBounds(260, 210, 80, 20), enlarged.Bounds);
        Assert.Equal(ReplayLabelAnchor.North, enlarged.Anchor);
    }

    [Fact]
    [Trait("Contract", "docs/ui-accessibility.md: Paint uses non-overlapping label slots")]
    public void CustomLabelGapRejectsOtherwiseClearNearbyCandidate()
    {
        var bounds = new ReplayLabelBounds(0, 0, 800, 600);
        var requests = new[]
        {
            new ReplayLabelRequest(1, 300, 300, 100, 20, ReplayLabelAnchor.North),
            new ReplayLabelRequest(2, 408, 300, 100, 20, ReplayLabelAnchor.North),
        };

        var standard = ReplayLabelLayout.Place(bounds, requests);
        var widened = ReplayLabelLayout.Place(bounds, requests, labelGap: 12);

        // N origins: x1=300-50=250, x2=408-50=358; y=300-20-40=240.
        // Separation 358-(250+100)=8 accepts gap 5 but rejects gap 12.
        // The second label's next anchor NE is (408+40, 300-20-40)=(448,240).
        Assert.Equal(2, standard.Count);
        Assert.Equal(2, widened.Count);
        Assert.Equal(new ReplayLabelBounds(250, 240, 100, 20), standard[0].Bounds);
        Assert.Equal(new ReplayLabelBounds(358, 240, 100, 20), standard[1].Bounds);
        Assert.Equal(new ReplayLabelBounds(250, 240, 100, 20), widened[0].Bounds);
        Assert.Equal(new ReplayLabelBounds(448, 240, 100, 20), widened[1].Bounds);
        Assert.Equal(ReplayLabelAnchor.NorthEast, widened[1].Anchor);
    }

    [Theory]
    [Trait("Contract", "docs/ui-accessibility.md: Paint, MP4 Preview and exported MP4 share deterministic label layout")]
    [InlineData(ReplayLabelAnchor.North, 260, 240)]
    [InlineData(ReplayLabelAnchor.NorthEast, 340, 240)]
    [InlineData(ReplayLabelAnchor.East, 340, 290)]
    [InlineData(ReplayLabelAnchor.SouthEast, 340, 340)]
    [InlineData(ReplayLabelAnchor.South, 260, 340)]
    [InlineData(ReplayLabelAnchor.SouthWest, 180, 340)]
    [InlineData(ReplayLabelAnchor.West, 180, 290)]
    [InlineData(ReplayLabelAnchor.NorthWest, 180, 240)]
    public void PreferredAnchorsUseHandDerivedNearbyBounds(ReplayLabelAnchor anchor, double x, double y)
    {
        var bounds = new ReplayLabelBounds(0, 0, 600, 600);
        var request = new ReplayLabelRequest(7, 300, 300, 80, 20, anchor);

        var placement = Assert.Single(ReplayLabelLayout.Place(bounds, [request]));

        // N/S: x=300-80/2=260; y=300-20-40=240 or 300+40=340.
        // E/W: x=300+40=340 or 300-80-40=180; y=300-20/2=290.
        // Diagonals combine the E/W x with the N/S y; all clear the radius-23 point.
        Assert.Equal(new ReplayLabelBounds(x, y, 80, 20), placement.Bounds);
        Assert.Equal(anchor, placement.Anchor);
    }

    [Fact]
    [Trait("Contract", "docs/ui-accessibility.md: Paint, MP4 Preview and exported MP4 share deterministic label layout")]
    public void ObstacleDeflectionMatchesHandDerivedPlacementAfterUnrelatedCall()
    {
        var bounds = new ReplayLabelBounds(0, 0, 600, 600);
        var request = new ReplayLabelRequest(7, 300, 300, 80, 20, ReplayLabelAnchor.East);
        var obstacles = new[] { new ReplayLabelBounds(340, 290, 80, 20) };

        var first = Assert.Single(ReplayLabelLayout.Place(bounds, [request], obstacles: obstacles));
        _ = ReplayLabelLayout.Place(new ReplayLabelBounds(0, 0, 200, 200),
            [new ReplayLabelRequest(99, 100, 100, 40, 20, ReplayLabelAnchor.West)]);
        var repeated = Assert.Single(ReplayLabelLayout.Place(bounds, [request], obstacles: obstacles));

        // E=(300+40, 300-20/2)=(340,290) is blocked. Next SE=(300+40,300+40)=(340,340).
        // Its top 340 > obstacle bottom 310+1; clamping contact (300,300) gives leader (340,340).
        var expected = new ReplayLabelPlacement(7, new ReplayLabelBounds(340, 340, 80, 20),
            340, 340, ReplayLabelAnchor.SouthEast);
        Assert.Equal(expected, first);
        Assert.Equal(expected, repeated);
    }
}
