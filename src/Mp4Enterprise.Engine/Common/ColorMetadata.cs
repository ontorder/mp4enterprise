namespace Mp4Enterprise.Engine.Common;

/// <summary>SMPTE ST 2086 mastering display colour volume as carried by the mdcv box and by the H.264/H.265 SEI. Raw units are kept so nothing is lost to rounding.</summary>
/// <param name="PrimariesX">Chromaticity x of the three primaries in 0.00002 units, in the order they appear in the syntax.</param>
/// <param name="PrimariesY">Chromaticity y of the three primaries in 0.00002 units, in the order they appear in the syntax.</param>
/// <param name="WhiteX">White point x in 0.00002 units.</param>
/// <param name="WhiteY">White point y in 0.00002 units.</param>
/// <param name="MaxLuminance">Maximum mastering luminance in 0.0001 cd/m2 units.</param>
/// <param name="MinLuminance">Minimum mastering luminance in 0.0001 cd/m2 units.</param>
internal sealed record MasteringDisplay(int[] PrimariesX, int[] PrimariesY, int WhiteX, int WhiteY, uint MaxLuminance, uint MinLuminance)
{
    public double MaxNits => MaxLuminance / 10000.0;
    public double MinNits => MinLuminance / 10000.0;
}

/// <summary>Content light level information (CTA-861.3): MaxCLL and MaxFALL in cd/m2.</summary>
internal readonly record struct ContentLightLevel(ushort MaxContentLightLevel, ushort MaxFrameAverageLightLevel);
