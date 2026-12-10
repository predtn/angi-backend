namespace ANGI.Application.Common.Models.Agent;

/// <summary>Backend-owned profile snapshot and request vector, independent of long-term feedback.</summary>
public sealed record AgentSessionPreferences
{
    public int OntologyVersion { get; init; } = 1;
    public double[]? BaselineVector { get; init; }
    public double[]? EffectiveVector { get; init; }
    /// <summary>The vector reco treats as no preference, read with the profile: the mean dish vector while reco ranks by the cosine centred on it, otherwise null (zero).</summary>
    public double[]? CenterVector { get; init; }
    public DateTime? ProfileUpdatedAt { get; init; }
    public DateTime? ProfileReadAt { get; init; }
    public bool Initialized { get; init; }
}

/// <summary>A user-specified target; an omitted dimension inherits its profile value. <paramref name="LevelQuote"/> holds the user's own words for the level while the model proposes it, and is never stored.</summary>
public sealed record AgentTasteTarget(string Dimension, double Target, string? LevelQuote = null);

/// <summary>Fixed ontology and deterministic application of validated taste targets.</summary>
public static class AgentTasteOntology
{
    public static readonly string[] Dimensions = ["sweet", "sour", "salty", "bitter", "umami", "spicy",
        "cooling", "astringent", "fatty", "fresh", "rich", "aromatic"];
    public static readonly double[] Scale = [0, .25, .5, .75, 1];

    public static bool ValidVector(double[]? vector) => vector is null || vector.Length == 12 && vector.All(double.IsFinite);

    /// <summary>
    /// How much of a taste the user did not mention stays in the ranking vector once they stated another one. Reco ranks by cosine, which compares only
    /// the proportions of the dimensions, so the eleven unmentioned dimensions of a rich profile together outweigh the stated one unless they shrink this far.
    /// Written as a moving average, an unmentioned dimension moves 90% of the way to neutral: U' = U + 0.9·(neutral − U).
    /// </summary>
    public const double UnstatedWeight = 0.1;

    /// <summary>The level below which a stated taste is one the user wants less of (nhẹ 0.25, không 0).</summary>
    public const double WantedLevel = 0.5;

    /// <summary>
    /// The ranking vector for the stated targets, one dimension at a time and never by adding vectors:
    /// a taste the user wants (0.5 and up) takes its level, never below their profile; a taste they want less of becomes negative, so dishes strong in it
    /// rank lower instead of merely earning nothing (không 0 → −1, nhẹ 0.25 → −0.5); a taste they did not mention keeps <see cref="UnstatedWeight"/> of its
    /// distance from <paramref name="neutral"/>, so the profile only orders dishes that already fit the stated tastes.
    /// </summary>
    /// <param name="neutral">The vector reco treats as no preference: zero for a plain cosine, the mean dish vector for a cosine centred on it. Null uses the
    /// preferences' own <see cref="AgentSessionPreferences.CenterVector"/>, then zero. With no profile the centre stands in for it.</param>
    public static AgentSessionPreferences Apply(AgentSessionPreferences preferences, AgentTasteTarget[] targets, double[]? neutral = null)
    {
        // STEP-01: Prepare centre (neutral, the stored centre or zero), baseline (the profile or the centre), vector as a copy of baseline and stated as an empty set.
        var centre = neutral is { Length: 12 } ? neutral : preferences.CenterVector is { Length: 12 } stored ? stored : new double[12];
        var baseline = preferences.BaselineVector ?? centre;
        var vector = baseline.ToArray();
        var stated = new HashSet<int>();
        // STEP-02: Set each stated dimension to its level through Level and remember it in stated.
        foreach (var target in targets)
        {
            var index = Array.IndexOf(Dimensions, target.Dimension);
            if (index < 0) continue;
            stated.Add(index);
            vector[index] = Level(target.Target, baseline[index]);
        }
        // STEP-03: When a taste was stated, move every other dimension to UnstatedWeight of its distance from centre.
        if (stated.Count > 0)
            for (var index = 0; index < vector.Length; index++)
                if (!stated.Contains(index)) vector[index] = centre[index] + UnstatedWeight * (baseline[index] - centre[index]);
        // STEP-04: Return preferences with EffectiveVector, or null when every dimension is zero or when neither a profile nor a stated taste gives one.
        return preferences with { EffectiveVector = vector.Any(x => x != 0) && (preferences.BaselineVector is not null || stated.Count > 0) ? vector : null };
    }

    /// <summary>The value of one stated taste: a wanted level, never below the profile's; a level below <see cref="WantedLevel"/> as −(1 − 2·level).</summary>
    public static double Level(double target, double profile) => target >= WantedLevel ? Math.Max(target, profile) : -(1 - 2 * target);
}
