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

    // TEST-03: Levels below 0.5 become negative so dishes strong in that taste rank lower: none (0) -> -1, light (0.25) -> -0.5; 0.5, 0.75 and 1 stay as levels.
    /// <summary>Ensures each level of the scale maps to its value when the profile has none of the taste.</summary>
    [Theory]
    [InlineData(0, -1)]
    [InlineData(0.25, -0.5)]
    [InlineData(0.5, 0.5)]
    [InlineData(0.75, 0.75)]
    [InlineData(1, 1)]
    public void Level_EachScaleLevel_MapsToItsValue(double level, double expected)
    {
        // STEP-01: Assert Level of the level over a profile value of 0 is the expected value.
        AgentTasteOntology.Level(level, 0).Should().Be(expected);
    }

    // TEST-04: An unwanted taste the profile likes becomes negative, and a wanted taste beside it still leads.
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

    // TEST-05: No vector value is ever above 1, whatever the stated level or the profile value.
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

    // TEST-06: With a neutral vector, unmentioned dimensions move to within a tenth of their distance from it instead of from zero.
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

    // TEST-07: A neutral vector of the wrong length is ignored and zero is used.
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

    // TEST-08: An unknown dimension is ignored and does not count as a stated taste.
    /// <summary>Ensures a target on an unknown dimension leaves the profile unchanged.</summary>
    [Fact]
    public void Apply_UnknownDimension_KeepsProfile()
    {
        // STEP-01: Assert applying an unknown dimension returns the profile unchanged.
        AgentTasteOntology.Apply(Prefs(), [new("smoky", 0.75)]).EffectiveVector.Should().Equal(Profile);
    }

    // TEST-09: With no stated taste the profile is used as it is.
    /// <summary>Ensures no targets leave every dimension unchanged.</summary>
    [Fact]
    public void Apply_NoTargets_KeepsProfile()
    {
        // STEP-01: Assert applying no targets returns the profile unchanged.
        AgentTasteOntology.Apply(Prefs(), []).EffectiveVector.Should().Equal(Profile);
    }

    // TEST-10: Without a profile a stated taste alone still gives a vector, and an all-zero result gives none.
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

    // TEST-11: The centre reco sends with the profile (config 7) is the neutral point: unstated tastes move towards it, and with no profile they sit on it.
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

    // TEST-12: With a centre but neither a profile nor a stated taste there is no vector, because the centre alone means no preference at all.
    /// <summary>Ensures the centre is never sent as if it were a taste: reco compares v − centre, which would be zero.</summary>
    [Fact]
    public void Apply_CenterWithoutProfileOrTaste_GivesNoVector()
    {
        // STEP-01: Apply no targets to preferences holding only a centre.
        var vector = AgentTasteOntology.Apply(new() { Initialized = true, CenterVector = Enumerable.Repeat(0.3, 12).ToArray() }, []).EffectiveVector;

        // STEP-02: Assert there is no vector.
        vector.Should().BeNull();
    }
}
