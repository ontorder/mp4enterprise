namespace Mp4Enterprise.Engine.Codecs.Avc;

/// <summary>The limits of one level that this library checks (H.264 table A-1): macroblock rate, frame size and decoded picture buffer size.</summary>
internal readonly record struct AvcLevelLimits(string Name, long MaxMacroblocksPerSecond, long MaxFrameSizeInMacroblocks, long MaxDpbMacroblocks)
{
    /// <summary>Largest number of frames the level's decoded picture buffer holds for a frame of this size (capped at 16).</summary>
    public long MaxDpbFrames(long frameSizeInMacroblocks) =>
        frameSizeInMacroblocks <= 0 ? 16 : Math.Min(MaxDpbMacroblocks / frameSizeInMacroblocks, 16);
}

/// <summary>Level table. The values are those of FFmpeg's libavcodec/h264_levels.c (verified against the source); MaxBR and MaxCPB are left out because they depend on the HRD.</summary>
internal static class AvcLevels
{
    private static readonly (int LevelIdc, AvcLevelLimits Limits)[] Table =
    [
        (10, new("1", 1_485, 99, 396)),
        (11, new("1.1", 3_000, 396, 900)),
        (12, new("1.2", 6_000, 396, 2_376)),
        (13, new("1.3", 11_880, 396, 2_376)),
        (20, new("2", 11_880, 396, 2_376)),
        (21, new("2.1", 19_800, 792, 4_752)),
        (22, new("2.2", 20_250, 1_620, 8_100)),
        (30, new("3", 40_500, 1_620, 8_100)),
        (31, new("3.1", 108_000, 3_600, 18_000)),
        (32, new("3.2", 216_000, 5_120, 20_480)),
        (40, new("4", 245_760, 8_192, 32_768)),
        (41, new("4.1", 245_760, 8_192, 32_768)),
        (42, new("4.2", 522_240, 8_704, 34_816)),
        (50, new("5", 589_824, 22_080, 110_400)),
        (51, new("5.1", 983_040, 36_864, 184_320)),
        (52, new("5.2", 2_073_600, 36_864, 184_320)),
        (60, new("6", 4_177_920, 139_264, 696_320)),
        (61, new("6.1", 8_355_840, 139_264, 696_320)),
        (62, new("6.2", 16_711_680, 139_264, 696_320))
    ];

    private static readonly AvcLevelLimits LevelOneB = new("1b", 1_485, 99, 396);

    /// <summary>The limits of the level a SPS declares, or null for a level_idc the table does not know.</summary>
    /// <remarks>Level 1b is level_idc 9, or level_idc 11 with constraint_set3_flag in the Baseline, Main and Extended profiles.</remarks>
    public static AvcLevelLimits? Find(int levelIdc, int profileIdc, bool constraintSet3)
    {
        if (levelIdc == 9 || (levelIdc == 11 && constraintSet3 && profileIdc is 66 or 77 or 88)) return LevelOneB;
        foreach (var (idc, limits) in Table)
            if (idc == levelIdc) return limits;
        return null;
    }
}

/// <summary>Coding tools that the main profiles do not include, for the profile-constraint rule.</summary>
internal static class AvcProfileLimits
{
    private const AvcFeature NoErrorResilience = AvcFeature.SliceGroups | AvcFeature.ArbitrarySliceOrder | AvcFeature.RedundantSlices;

    /// <summary>
    /// The tools the profile does not allow, among those the walker detects. Baseline excludes B slices, CABAC, the 8x8 transform and weighted
    /// prediction (and, as Constrained Baseline, flexible macroblock ordering, arbitrary slice order and redundant slices); Main excludes the 8x8
    /// transform and the error-resilience tools; Extended excludes CABAC and the 8x8 transform; the High family excludes the error-resilience tools.
    /// </summary>
    public static AvcFeature Forbidden(int profileIdc, bool constraintSet1) => profileIdc switch
    {
        66 => AvcFeature.BSlices | AvcFeature.Cabac | AvcFeature.Transform8x8 | AvcFeature.WeightedPrediction | (constraintSet1 ? NoErrorResilience : AvcFeature.None),
        77 => AvcFeature.Transform8x8 | NoErrorResilience,
        88 => AvcFeature.Cabac | AvcFeature.Transform8x8,
        100 or 110 or 122 or 244 or 44 => NoErrorResilience,
        _ => AvcFeature.None
    };

    public static string Describe(AvcFeature feature) => feature switch
    {
        AvcFeature.BSlices => "B slices",
        AvcFeature.Cabac => "CABAC entropy coding",
        AvcFeature.Transform8x8 => "the 8x8 transform",
        AvcFeature.WeightedPrediction => "weighted prediction",
        AvcFeature.SliceGroups => "slice groups (flexible macroblock ordering)",
        AvcFeature.ArbitrarySliceOrder => "arbitrary slice order",
        AvcFeature.RedundantSlices => "redundant slices",
        _ => feature.ToString()
    };
}
