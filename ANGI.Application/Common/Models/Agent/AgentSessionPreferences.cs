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

    /// <summary>
    /// The ranking vector for the stated targets, one dimension at a time and never by adding vectors:
    /// each stated taste takes its value from <see cref="Level"/> (nhiều its level, không −1, nhẹ and vừa a small pull from the centre); a taste they did not mention keeps <see cref="UnstatedWeight"/> of its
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
            vector[index] = Level(target.Target, baseline[index], centre[index]);
        }
        // STEP-03: When a taste was stated, move every other dimension to UnstatedWeight of its distance from centre.
        if (stated.Count > 0)
            for (var index = 0; index < vector.Length; index++)
                if (!stated.Contains(index)) vector[index] = centre[index] + UnstatedWeight * (baseline[index] - centre[index]);
        // STEP-04: Return preferences with EffectiveVector, or null when every dimension is zero or when neither a profile nor a stated taste gives one.
        return preferences with { EffectiveVector = vector.Any(x => x != 0) && (preferences.BaselineVector is not null || stated.Count > 0) ? vector : null };
    }

    /// <summary>
    /// How far a light or medium taste (nhẹ 0.25, vừa 0.5) moves from the centre towards its level. Reco compares directions around the centre, so a small
    /// pull asks for dishes a little above the average dish in that taste instead of the strongest ones. Chosen on the Hà Nội catalog (1,038 dishes,
    /// 8 dimensions, a flat and a rich profile): the top 10 held the asked level 89/160 times for nhẹ and 96/160 for vừa, against 67 and 29 before.
    /// </summary>
    public const double MiddleShare = 0.3;

    /// <summary>
    /// The value of one stated taste. nhiều and rất nhiều (0.75 and up) take their level, never below the profile's. không (0) is −1, so dishes with that
    /// taste rank lower. nhẹ and vừa sit between: centre + <see cref="MiddleShare"/>·(level − centre), and <see cref="LevelFirst"/> then brings the dishes
    /// of exactly that level forward.
    /// </summary>
    public static double Level(double target, double profile, double centre = 0) =>
        target >= StrongLevel ? Math.Max(target, profile) : target <= 0 ? -1 : centre + MiddleShare * (target - centre);

    /// <summary>The lowest level taken as it is (nhiều).</summary>
    public const double StrongLevel = 0.75;

    /// <summary>The stated tastes of a light or medium level (nhẹ, vừa), as dimension index and level; the ones <see cref="LevelFirst"/> aims at.</summary>
    public static (int Index, double Level)[] MiddleTargets(IEnumerable<AgentTasteTarget> targets) =>
        [.. targets.Where(target => target.Target > 0 && target.Target < StrongLevel)
            .Select(target => (Index: Array.IndexOf(Dimensions, target.Dimension), Level: target.Target)).Where(target => target.Index >= 0)];

    /// <summary>
    /// Orders reco's ranking so the dishes whose own value equals each light or medium taste stated come first ("cay nhẹ" puts the dishes of spicy 0.25
    /// first), reco's order kept within each group. Reco ranks by cosine, which can ask for more of a taste or less of it but cannot aim at a middle level.
    /// A dish meeting more of the stated levels comes before one meeting fewer; a dish without a taste vector meets none. Strong levels and không keep
    /// reco's order. On the Hà Nội catalog the top 10 then held the asked level 240/240 times for nhẹ and vừa (8 dimensions, 3 profiles), against 122 and 139.
    /// </summary>
    public static int[] LevelFirst(IReadOnlyList<int> ranked, IReadOnlyList<(int Index, double Level)> middle, IReadOnlyDictionary<int, double[]>? vectors)
    {
        // STEP-01: Keep reco's order when there is no level to meet or no vector to read.
        if (middle.Count == 0 || vectors is null || vectors.Count == 0) return [.. ranked];
        // STEP-02: Count the stated levels each dish meets exactly.
        int Met(int dishId) => vectors.TryGetValue(dishId, out var vector)
            ? middle.Count(target => target.Index < vector.Length && Math.Abs(vector[target.Index] - target.Level) < 1e-6) : 0;
        // STEP-03: Order by that count; OrderByDescending is stable, so reco's order stands within each count.
        return [.. ranked.OrderByDescending(Met)];
    }
}
