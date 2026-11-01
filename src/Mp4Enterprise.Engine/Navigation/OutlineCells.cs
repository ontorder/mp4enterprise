using Mp4Enterprise.Core;

namespace Mp4Enterprise.Engine.Navigation;

/// <summary>
/// The text of one row of an outline. <see cref="Mark"/> is the worst severity of the findings at or below the row, so a
/// collapsed row still shows that something inside it is wrong; <see cref="Tag"/> is a short category the display can
/// colour by (the picture type of a sample).
/// </summary>
internal readonly record struct OutlineCells(string Label, string Time, string Offset, string Size, string Info, Severity? Mark, string Tag = "")
{
    public static OutlineCells Unknown(string label) => new(label, "", "", "", "", null);
}
