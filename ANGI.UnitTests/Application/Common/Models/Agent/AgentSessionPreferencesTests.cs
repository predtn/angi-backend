using ANGI.Application.Common.Models.Agent;
using FluentAssertions;

namespace ANGI.UnitTests.Application.Common.Models.Agent;

/// <summary>Verifies how stated tastes shape the ranking vector sent to reco.</summary>
public sealed class AgentSessionPreferencesTests
{
    // Dimensions: sweet, sour, salty, bitter, umami, spicy, cooling, astringent, fatty, fresh, rich, aromatic.
    // A rich profile (many dimensions at 1): a stated taste must still lead it, which halving the others did not achieve.
    private static readonly double[] Profile = [0.5, 0, 0.5, 0, 1, 0.5, 1, 0, 0.25, 0.875, 1, 1];

    /// <summary>Builds initialized preferences on <see cref="Profile"/>.</summary>
    private static AgentSessionPreferences Prefs() => new() { Initialized = true, BaselineVector = Profile };

    /// <summary>The share of the vector's squared length held by one dimension: how much of cosine's direction it decides.</summary>
    private static double Share(double[] vector, int index) => vector[index] * vector[index] / vector.Sum(value => value * value);

    // TEST-01: A wanted taste takes its level and every unmentioned dimension keeps a tenth of its profile value, so the stated taste leads the direction.
    /// <summary>Ensures spicy 0.75 on a profile at 0.5 becomes 0.75 while cooling 1 becomes 0.1 and the stated taste holds most of the vector.</summary>
    [Fact]
    public void Apply_WantedTaste_LeadsOverUnmentionedOnes()
    {
        // STEP-01: Apply spicy 0.75 to the profile and keep the effective vector.
        var vector = AgentTasteOntology.Apply(Prefs(), [new("spicy", 0.75)]).EffectiveVector!;

        // STEP-02: Assert spicy is 0.75, cooling and fresh are a tenth of the profile, and spicy holds over 80% of the squared length.
        vector[5].Should().Be(0.75);
        vector[6].Should().BeApproximately(0.1, 1e-9);
        vector[9].Should().BeApproximately(0.0875, 1e-9);
        Share(vector, 5).Should().BeGreaterThan(0.8);
    }

    // TEST-02: A wanted taste already stronger in the profile than the stated level is not lowered by it.
    /// <summary>Ensures umami 0.75 on a profile at 1 stays 1.</summary>
    [Fact]
    public void Apply_WantedTasteStrongerInProfile_KeepsProfileValue()
    {
        // STEP-01: Apply umami 0.75 and keep the effective vector.
        var vector = AgentTasteOntology.Apply(Prefs(), [new("umami", 0.75)]).EffectiveVector!;

        // STEP-02: Assert umami is 1.
        vector[4].Should().Be(1);
    }

    // TEST-03: none (0) is -1 so dishes with that taste rank lower; light and medium are a small pull from the centre (0.3 of the way to the level);
    // strong and dominant stay as levels.
    /// <summary>Ensures each level of the scale maps to its value when the profile has none of the taste, around centre 0 and centre 0.18.</summary>
    [Theory]
    [InlineData(0, 0, -1)]
    [InlineData(0.25, 0, 0.075)]
    [InlineData(0.5, 0, 0.15)]
    [InlineData(0.75, 0, 0.75)]
    [InlineData(1, 0, 1)]
    [InlineData(0.25, 0.18, 0.201)]
    [InlineData(0.5, 0.18, 0.276)]
    public void Level_EachScaleLevel_MapsToItsValue(double level, double centre, double expected)
    {
        // STEP-01: Assert Level of the level over a profile value of 0 is the expected value.
        AgentTasteOntology.Level(level, 0, centre).Should().BeApproximately(expected, 1e-9);
    }

    // TEST-04: "cay nhẹ" keeps spicy above the centre, so reco leans to mildly spicy dishes instead of dropping spice (it was -0.5 before).
    /// <summary>Ensures spicy 0.25 with a centre of 0.18 gives a value above 0.18 and below the strong level.</summary>
    [Fact]
    public void Apply_LightTaste_StaysAboveCentre()
    {
        // STEP-01: Apply spicy 0.25 with a neutral vector of 0.18 everywhere.
        var neutral = Enumerable.Repeat(0.18, 12).ToArray();
        var vector = AgentTasteOntology.Apply(Prefs(), [new("spicy", 0.25)], neutral).EffectiveVector!;

        // STEP-02: Assert spicy is between the centre and 0.75.
        vector[5].Should().BeGreaterThan(0.18).And.BeLessThan(0.75);
    }

    // TEST-05: An unwanted taste the profile likes becomes negative, and a wanted taste beside it still leads.
    /// <summary>Ensures "thích cay, không ngọt" gives sweet -1 and spicy 0.75 on a profile with sweet 0.5.</summary>
    [Fact]
    public void Apply_UnwantedTaste_BecomesNegative()
    {
        // STEP-01: Apply spicy 0.75 and sweet 0 and keep the effective vector.
        var vector = AgentTasteOntology.Apply(Prefs(), [new("spicy", 0.75), new("sweet", 0)]).EffectiveVector!;

        // STEP-02: Assert sweet is -1, spicy is 0.75 and umami is a tenth of its profile value.
        vector[0].Should().Be(-1);
        vector[5].Should().Be(0.75);
        vector[4].Should().BeApproximately(0.1, 1e-9);
    }

    // TEST-06: No vector value is ever above 1, whatever the stated level or the profile value.
    /// <summary>Ensures "rất cay" (1) on a profile at 0.8 stays 1 and nothing exceeds 1.</summary>
    [Fact]
    public void Apply_StrongestLevel_NeverExceedsOne()
    {
        // STEP-01: Apply spicy 1 to a profile with spicy 0.8 and keep the effective vector.
        var profile = Profile.ToArray();
        profile[5] = 0.8;
        var vector = AgentTasteOntology.Apply(new() { Initialized = true, BaselineVector = profile }, [new("spicy", 1)]).EffectiveVector!;

        // STEP-02: Assert spicy is 1 and the largest value is 1.
        vector[5].Should().Be(1);
        vector.Max().Should().Be(1);
    }

    // TEST-07: With a neutral vector, unmentioned dimensions move to within a tenth of their distance from it instead of from zero.
    /// <summary>Ensures cooling 1 with neutral 0.2 becomes 0.28 (0.2 + 0.1 * 0.8) and a stated taste is unaffected by the neutral.</summary>
    [Fact]
    public void Apply_WithNeutral_MovesUnmentionedTowardIt()
    {
        // STEP-01: Build a neutral vector of 0.2 everywhere and apply spicy 0.75 with it.
        var neutral = Enumerable.Repeat(0.2, 12).ToArray();
        var vector = AgentTasteOntology.Apply(Prefs(), [new("spicy", 0.75)], neutral).EffectiveVector!;

        // STEP-02: Assert cooling is 0.28, bitter (profile 0) is 0.18 and spicy is 0.75.
        vector[6].Should().BeApproximately(0.28, 1e-9);
        vector[3].Should().BeApproximately(0.18, 1e-9);
        vector[5].Should().Be(0.75);
    }

    // TEST-08: A neutral vector of the wrong length is ignored and zero is used.
    /// <summary>Ensures a 3-value neutral gives the same vector as no neutral.</summary>
    [Fact]
    public void Apply_NeutralWrongLength_UsesZero()
    {
        // STEP-01: Apply spicy 0.75 with a short neutral and without one.
        var withShort = AgentTasteOntology.Apply(Prefs(), [new("spicy", 0.75)], [0.5, 0.5, 0.5]).EffectiveVector!;
        var withNone = AgentTasteOntology.Apply(Prefs(), [new("spicy", 0.75)]).EffectiveVector!;

        // STEP-02: Assert both vectors are equal.
        withShort.Should().Equal(withNone);
    }

    // TEST-09: An unknown dimension is ignored and does not count as a stated taste.
    /// <summary>Ensures a target on an unknown dimension leaves the profile unchanged.</summary>
    [Fact]
    public void Apply_UnknownDimension_KeepsProfile()
    {
        // STEP-01: Assert applying an unknown dimension returns the profile unchanged.
        AgentTasteOntology.Apply(Prefs(), [new("smoky", 0.75)]).EffectiveVector.Should().Equal(Profile);
    }

    // TEST-10: With no stated taste the profile is used as it is.
    /// <summary>Ensures no targets leave every dimension unchanged.</summary>
    [Fact]
    public void Apply_NoTargets_KeepsProfile()
    {
        // STEP-01: Assert applying no targets returns the profile unchanged.
        AgentTasteOntology.Apply(Prefs(), []).EffectiveVector.Should().Equal(Profile);
    }

    // TEST-11: Without a profile a stated taste alone still gives a vector, and an all-zero result gives none.
    /// <summary>Ensures no baseline with spicy 0.75 gives spicy 0.75 and zeros elsewhere, and no baseline with no targets gives null.</summary>
    [Fact]
    public void Apply_NoBaseline_UsesStatedTasteOnly()
    {
        // STEP-01: Apply spicy 0.75 and no targets to preferences without a baseline.
        var stated = AgentTasteOntology.Apply(new() { Initialized = true }, [new("spicy", 0.75)]).EffectiveVector!;
        var none = AgentTasteOntology.Apply(new() { Initialized = true }, []).EffectiveVector;

        // STEP-02: Assert spicy is 0.75 with every other value 0, and the empty case is null.
        stated[5].Should().Be(0.75);
        stated.Where((_, index) => index != 5).Should().OnlyContain(value => value == 0);
        none.Should().BeNull();
    }

    // TEST-12: The centre reco sends with the profile (config 7) is the neutral point: unstated tastes move towards it, and with no profile they sit on it.
    /// <summary>Ensures a stored CenterVector is used when no neutral is passed, and that a user without a profile gets the centre on every unstated taste.</summary>
    [Fact]
    public void Apply_StoredCenter_IsTheNeutralPoint()
    {
        // STEP-01: Prepare a centre of 0.3 everywhere, then apply spicy 0.75 with a 0.8 profile and with no profile.
        var centre = Enumerable.Repeat(0.3, 12).ToArray();
        var withProfile = AgentTasteOntology.Apply(new() { Initialized = true, BaselineVector = Enumerable.Repeat(0.8, 12).ToArray(), CenterVector = centre }, [new("spicy", 0.75)]).EffectiveVector!;
        var noProfile = AgentTasteOntology.Apply(new() { Initialized = true, CenterVector = centre }, [new("spicy", 0.75)]).EffectiveVector!;

        // STEP-02: Assert spicy keeps the profile's 0.8, unstated tastes are 0.35 with the profile and 0.3 without it.
        withProfile[5].Should().Be(0.8);
        withProfile[0].Should().BeApproximately(0.35, 1e-9);
        noProfile[5].Should().Be(0.75);
        noProfile.Where((_, index) => index != 5).Should().OnlyContain(value => Math.Abs(value - 0.3) < 1e-9);
    }

    // TEST-13: With a centre but neither a profile nor a stated taste there is no vector, because the centre alone means no preference at all.
    /// <summary>Ensures the centre is never sent as if it were a taste: reco compares v − centre, which would be zero.</summary>
    [Fact]
    public void Apply_CenterWithoutProfileOrTaste_GivesNoVector()
    {
        // STEP-01: Apply no targets to preferences holding only a centre.
        var vector = AgentTasteOntology.Apply(new() { Initialized = true, CenterVector = Enumerable.Repeat(0.3, 12).ToArray() }, []).EffectiveVector;

        // STEP-02: Assert there is no vector.
        vector.Should().BeNull();
    }

    // TEST-14: Only light and medium levels are aimed at; strong levels and không keep reco's order.
    /// <summary>Ensures MiddleTargets keeps nhẹ and vừa with their dimension index and drops không, nhiều and unknown dimensions.</summary>
    [Fact]
    public void MiddleTargets_KeepsOnlyLightAndMedium()
    {
        // STEP-01: Read targets of every kind.
        var middle = AgentTasteOntology.MiddleTargets([new("spicy", 0.25), new("sour", 0.5), new("sweet", 0.75), new("salty", 0), new("crunchy", 0.25)]);

        // STEP-02: Assert spicy 0.25 and sour 0.5 remain.
        middle.Should().Equal((5, 0.25), (1, 0.5));
    }

    // TEST-15: The dishes of the stated level come first, reco's order kept within each group; a dish meeting both of two levels comes before one meeting one.
    /// <summary>Ensures LevelFirst orders by how many stated levels a dish meets, stably, and treats a dish without a vector as meeting none.</summary>
    [Fact]
    public void LevelFirst_BringsStatedLevelForward()
    {
        // STEP-01: Prepare five ranked dishes: 1 spicy 0.75, 2 spicy 0.25, 3 no vector, 4 spicy 0.25 and sour 0.5, 5 spicy 0.
        static double[] Vector(double spicy, double sour) { var vector = new double[12]; vector[5] = spicy; vector[1] = sour; return vector; }
        var vectors = new Dictionary<int, double[]> { [1] = Vector(0.75, 0), [2] = Vector(0.25, 0), [4] = Vector(0.25, 0.5), [5] = Vector(0, 0) };

        // STEP-02: Order for a light spicy level, then for light spicy with medium sour, then for a strong level only.
        var light = AgentTasteOntology.LevelFirst([1, 2, 3, 4, 5], [(5, 0.25)], vectors);
        var both = AgentTasteOntology.LevelFirst([1, 2, 3, 4, 5], [(5, 0.25), (1, 0.5)], vectors);
        var none = AgentTasteOntology.LevelFirst([1, 2, 3, 4, 5], AgentTasteOntology.MiddleTargets([new("spicy", 0.75)]), vectors);

        // STEP-03: Assert the orders.
        light.Should().Equal(2, 4, 1, 3, 5);
        both.Should().Equal(4, 2, 1, 3, 5);
        none.Should().Equal(1, 2, 3, 4, 5);
    }
}
